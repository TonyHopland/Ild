using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Tests.WorkItemServer;
using ILD.WorkItemServer;
using ILD.WorkItemServer.Domain;
using ILD.WorkItemServer.Dtos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace ILD.Tests.Integration;

/// <summary>
/// An ILD on a real WorkItem server beside another ILD. Both have a repository with the id <see cref="SharedId"/>, but not
/// the same one. This one has the loops Build and Docs and the AI agent Reviewer.
/// </summary>
internal sealed class SharedBoardHost : IAsyncDisposable
{
    public const string OwnersAddress = "example.com/owner/repo";

    private readonly WorkItemServerFactory _board = WorkItemServerFactory.ForParallelCalls("test-key");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ild-shared-board", Guid.NewGuid().ToString("N"));

    public Mock<ILoopEngine> Engine { get; } = new();
    public Mock<IWorkItemNotifier> Notifier { get; } = new();
    public Mock<IWorkItemScheduler> Scheduler { get; } = new();
    public ApiFactory Ild { get; }
    public HttpClient Human { get; private set; } = null!;

    /// <summary>The id the other ILD's <see cref="OwnersAddress"/> has, and here another repository.</summary>
    public Guid SharedId { get; } = Guid.NewGuid();

    /// <summary>This ILD's own repository at <see cref="OwnersAddress"/>.</summary>
    public Guid OwnersId { get; } = Guid.NewGuid();

    public Guid ReviewerId { get; } = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public SharedBoardHost()
    {
        // The client reads names in a scope of its own, also for background work: one shared SqliteConnection does not survive that.
        var database = SqliteDatabaseFile.Create(_root);
        Ild = new ApiFactory(configureServices: services =>
        {
            SqliteDatabaseFile.Use(services, database);
            services.ReplaceSingleton(Notifier.Object);
            services.ReplaceSingleton(Scheduler.Object);
            services.ReplaceSingleton(Engine.Object);
            services.RemoveAll<IWorkItemServerClient>();
            services.AddHttpClient<IWorkItemServerClient, WorkItemServerClient>()
                .ConfigurePrimaryHttpMessageHandler(() => _board.Server.CreateHandler());
        });
    }

    public async Task<SharedBoardHost> StartAsync()
    {
        Human = await Ild.CreateAuthenticatedClientAsync();
        var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "p", Type = "forgejo", Url = "https://example.com", CreatedAt = DateTime.UtcNow };
        var ai = new AiProvider { Id = Guid.NewGuid(), Name = "ai", Type = "claude-code", CreatedAt = DateTime.UtcNow };
        await AddAsync(
            provider,
            new Repository { Id = SharedId, Name = "unrelated", CloneUrl = "https://example.com/other/unrelated.git", RemoteProviderId = provider.Id },
            new Repository { Id = OwnersId, Name = "owners", CloneUrl = "git@example.com:Owner/Repo.git", RemoteProviderId = provider.Id },
            new LoopTemplate { Id = Guid.NewGuid(), Name = "Build" },
            new LoopTemplate { Id = Guid.NewGuid(), Name = "Docs" },
            ai,
            new AiAgent { Id = ReviewerId, AiProviderId = ai.Id, Name = "Reviewer", CreatedAt = DateTime.UtcNow });
        // The seeded loops were announced as they were made.
        Notifier.Invocations.Clear();
        return this;
    }

    public async Task AddAsync(params object[] entities)
    {
        using var scope = Ild.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.AddRange(entities);
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>An item as another ILD leaves it on the board.</summary>
    public async Task<string> WrittenElsewhereAsync(
        string title, Guid? repositoryId, string? address, WorkItemStatus status = WorkItemStatus.Ready, string? loopName = "Build",
        string[]? tags = null, Guid? agentId = null, string? agentName = null)
    {
        using var client = _board.AuthedClient();
        var block = address is null && loopName is null && agentName is null
            ? null
            : new IldBlockDto { Version = 4, RepositoryAddress = address, LoopName = loopName, AgentName = agentName };
        var created = await client.PostAsJsonAsync("/workitems", new CreateWorkItemRequest
        {
            Title = title, ForceStatus = status, RepositoryId = repositoryId, Tags = tags, Ild = block,
        }, Ct);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync(Ct));
        var id = (await ReadAsync(created)).GetProperty("id").GetString()!;
        if (agentId is null) return id;
        var pinned = await client.PutAsJsonAsync($"/workitems/{id}",
            new UpdateWorkItemRequest { AiProviderOverride = AiProviderOverrideMode.OverrideAll, AiProviderOverrideId = agentId, Ild = block }, Ct);
        Assert.True(pinned.IsSuccessStatusCode, await pinned.Content.ReadAsStringAsync(Ct));
        return id;
    }

    /// <summary>Stores tags as they are, past what the server does on a save: an item an earlier version wrote.</summary>
    public async Task StoreTagsAsync(string id, string tagsJson)
    {
        using var scope = _board.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkItemServerDbContext>();
        // Past SaveChanges, which wants an actor for the history.
        await db.WorkItems.Where(w => w.Id == id).ExecuteUpdateAsync(set => set.SetProperty(w => w.TagsJson, tagsJson), Ct);
    }

    public async Task<JsonElement> GetAsync(string id) => await ReadAsync(await Human.GetAsync($"/api/v1/workitems/{id}", Ct));

    public Task<HttpResponseMessage> PutAsync(string id, object changes) => Human.PutAsJsonAsync($"/api/v1/workitems/{id}", changes, Ct);

    public Task<HttpResponseMessage> MoveAsync(string id, string targetStatus)
        => Human.PostAsJsonAsync($"/api/v1/workitems/{id}/transition", new { targetStatus }, Ct);

    public Task<HttpResponseMessage> StartItemAsync(string id) => Human.PostAsJsonAsync($"/api/v1/workitems/{id}/start", new { }, Ct);

    public async Task<PollCycleResult> SchedulerPassAsync()
    {
        using var scope = Ild.Services.CreateScope();
        var opts = await scope.ServiceProvider.GetRequiredService<IWorkItemServerOptionsResolver>().ResolveForRepositoryAsync(null, Ct);
        return await scope.ServiceProvider.GetRequiredService<IRemoteWorkItemCoordinator>()
            .RunPollCycleAsync(opts, maxConcurrent: 10, claimReadyItems: true, Ct);
    }

    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).Clone();

    /// <summary>The kind and name of an item's start block, or nulls.</summary>
    public static (string? Kind, string? Name) Block(JsonElement item)
        => item.GetProperty("startBlock") is { ValueKind: JsonValueKind.Object } block
            ? (block.GetProperty("kind").GetString(), block.GetProperty("name").GetString())
            : default;

    public async ValueTask DisposeAsync()
    {
        await Ild.DisposeAsync();
        await _board.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
