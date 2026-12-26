using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Tests.WorkItemServer;
using ILD.WorkItemServer.Domain;
using ILD.WorkItemServer.Dtos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace ILD.Tests.Integration;

/// <summary>
/// An ILD on a real WorkItem server beside another ILD (ADR-0057). Both have a repository with the id
/// <see cref="Host.SharedId"/>, but not the same one: only an item's address may say which repository it is about.
/// </summary>
// A host per test: the address fill and a scheduler pass act on every item of the board.
public sealed class WorkItemRepositoryByAddressApiTests
{
    private const string OwnersAddress = "example.com/owner/repo";
    private const string AddressFill = "/api/v1/repositories/address-fill";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Host : IAsyncDisposable
    {
        private readonly WorkItemServerFactory _board = new("test-key");

        public Mock<ILoopEngine> Engine { get; } = new();
        public Mock<IWorkItemNotifier> Notifier { get; } = new();
        public Mock<IWorkItemScheduler> Scheduler { get; } = new();
        public ApiFactory Ild { get; }
        public HttpClient Human { get; private set; } = null!;

        /// <summary>The id the other ILD's <see cref="OwnersAddress"/> has, and here another repository.</summary>
        public Guid SharedId { get; } = Guid.NewGuid();

        /// <summary>This ILD's own repository at <see cref="OwnersAddress"/>.</summary>
        public Guid OwnersId { get; } = Guid.NewGuid();

        public Host()
        {
            var resolver = new Mock<ILoopTemplateResolver>();
            resolver.Setup(r => r.Resolve(It.IsAny<IReadOnlyList<string>>()))
                .Returns(new LoopTemplateResolution(LoopTemplateResolutionKind.Single, Guid.NewGuid(), []));
            Ild = new ApiFactory(configureServices: services =>
            {
                services.ReplaceSingleton(Notifier.Object);
                services.ReplaceSingleton(Scheduler.Object);
                services.ReplaceSingleton(Engine.Object);
                services.ReplaceSingleton(resolver.Object);
                services.RemoveAll<IWorkItemServerClient>();
                services.AddHttpClient<IWorkItemServerClient, WorkItemServerClient>()
                    .ConfigurePrimaryHttpMessageHandler(() => _board.Server.CreateHandler());
            });
        }

        public async Task<Host> StartAsync()
        {
            Human = await Ild.CreateAuthenticatedClientAsync();
            using var scope = Ild.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "p", Type = "forgejo", Url = "https://example.com", CreatedAt = DateTime.UtcNow };
            db.RemoteProviders.Add(provider);
            db.Repositories.AddRange(
                new Repository { Id = SharedId, Name = "unrelated", CloneUrl = "https://example.com/other/unrelated.git", RemoteProviderId = provider.Id },
                new Repository { Id = OwnersId, Name = "owners", CloneUrl = "git@example.com:Owner/Repo.git", RemoteProviderId = provider.Id });
            await db.SaveChangesAsync(Ct);
            return this;
        }

        /// <summary>An item as another ILD leaves it on the board.</summary>
        public async Task<string> WrittenElsewhereAsync(string title, Guid? repositoryId, string? address, WorkItemStatus status = WorkItemStatus.Ready)
        {
            using var client = _board.AuthedClient();
            var created = await client.PostAsJsonAsync("/workitems", new CreateWorkItemRequest
            {
                Title = title, ForceStatus = status, RepositoryId = repositoryId,
                Ild = address is null ? null : new IldBlockDto { Version = 3, RepositoryAddress = address },
            }, Ct);
            Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync(Ct));
            return (await ReadAsync(created)).GetProperty("id").GetString()!;
        }

        public async Task<JsonElement> GetAsync(string id) => await ReadAsync(await Human.GetAsync($"/api/v1/workitems/{id}", Ct));

        public Task<HttpResponseMessage> StartItemAsync(string id) => Human.PostAsJsonAsync($"/api/v1/workitems/{id}/start", new { }, Ct);

        public async Task<PollCycleResult> SchedulerPassAsync()
        {
            using var scope = Ild.Services.CreateScope();
            var opts = await scope.ServiceProvider.GetRequiredService<IWorkItemServerOptionsResolver>().ResolveForRepositoryAsync(null, Ct);
            return await scope.ServiceProvider.GetRequiredService<IRemoteWorkItemCoordinator>()
                .RunPollCycleAsync(opts, maxConcurrent: 10, claimReadyItems: true, Ct);
        }

        public async ValueTask DisposeAsync()
        {
            await Ild.DisposeAsync();
            await _board.DisposeAsync();
        }
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).Clone();

    private static string? BlockKind(JsonElement item)
        => item.GetProperty("startBlock") is { ValueKind: JsonValueKind.Object } block ? block.GetProperty("kind").GetString() : null;

    [Fact]
    public async Task An_item_belongs_to_the_repository_with_its_address_and_never_to_the_one_with_its_id()
    {
        await using var host = await new Host().StartAsync();
        var item = await host.WrittenElsewhereAsync("theirs", host.SharedId, OwnersAddress);

        var read = await host.GetAsync(item);
        Assert.Equal((host.OwnersId, OwnersAddress), (read.GetProperty("repositoryId").GetGuid(), read.GetProperty("repositoryAddress").GetString()));
        Assert.Equal(JsonValueKind.Null, read.GetProperty("startBlock").ValueKind);
        Assert.Equal(host.OwnersId, Assert.Single((await host.SchedulerPassAsync()).Claimed).RepositoryId);
    }

    [Fact]
    public async Task An_item_whose_address_is_not_here_stays_ready_untouched_and_holds_nothing_back()
    {
        await using var host = await new Host().StartAsync();
        var startable = await host.WrittenElsewhereAsync("startable", host.SharedId, OwnersAddress);
        var missing = await host.WrittenElsewhereAsync("missing", host.SharedId, "example.com/not/here");
        var aboutNone = await host.WrittenElsewhereAsync("about no repository", repositoryId: null, address: null);
        var before = await host.GetAsync(missing);

        Assert.Equal([startable, aboutNone], (await host.SchedulerPassAsync()).Claimed.Select(w => w.Id).Order());
        var refused = await host.StartItemAsync(missing);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("no repository with the work item's repository address", (await ReadAsync(refused)).GetProperty("error").GetString());
        var after = await host.GetAsync(missing);
        Assert.Equal(before.GetRawText(), after.GetRawText());
        Assert.Equal(("Ready", "missingRepository"), (after.GetProperty("status").GetString(), BlockKind(after)));
        Assert.Equal(JsonValueKind.Null, after.GetProperty("repositoryId").ValueKind);
        var page = await ReadAsync(await host.Human.GetAsync("/api/v1/workitems/page?status=Ready", Ct));
        var card = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal("missingRepository", BlockKind(card));
        Assert.Equal(JsonValueKind.Null, card.GetProperty("repositoryId").ValueKind);
        host.Engine.Verify(e => e.StartRunAsync(missing, It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_item_from_before_addresses_starts_only_once_a_person_has_filled_them_in()
    {
        await using var host = await new Host().StartAsync();
        var legacy = await host.WrittenElsewhereAsync("legacy", host.OwnersId, address: null);
        await host.WrittenElsewhereAsync("finished", host.OwnersId, address: null, status: WorkItemStatus.Done);
        var lost = await host.WrittenElsewhereAsync("lost", Guid.NewGuid(), address: null, status: WorkItemStatus.Backlog);
        await host.WrittenElsewhereAsync("lost and finished", Guid.NewGuid(), address: null, status: WorkItemStatus.Done);

        Assert.Empty((await host.SchedulerPassAsync()).Claimed);
        Assert.Equal(HttpStatusCode.Conflict, (await host.StartItemAsync(legacy)).StatusCode);
        var waiting = await host.GetAsync(legacy);
        Assert.Equal("noRepositoryAddress", BlockKind(waiting));
        Assert.Equal(JsonValueKind.Null, waiting.GetProperty("repositoryAddress").ValueKind);

        var preview = await ReadAsync(await host.Human.GetAsync(AddressFill, Ct));
        Assert.Equal(2, preview.GetProperty("total").GetInt32());
        var filled = Assert.Single(preview.GetProperty("repositories").EnumerateArray());
        Assert.Equal((host.OwnersId, "owners", OwnersAddress, 2), (filled.GetProperty("id").GetGuid(), filled.GetProperty("name").GetString(),
            filled.GetProperty("address").GetString(), filled.GetProperty("items").GetInt32()));
        var unmapped = preview.GetProperty("unmapped");
        Assert.Equal(1, unmapped.GetProperty("total").GetInt32());
        Assert.Equal(lost, Assert.Single(unmapped.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());

        var written = await ReadAsync(await host.Human.PostAsJsonAsync(AddressFill, new { }, Ct));

        Assert.Equal(2, written.GetProperty("written").GetInt32());
        Assert.Equal(0, (await ReadAsync(await host.Human.GetAsync(AddressFill, Ct))).GetProperty("total").GetInt32());
        host.Notifier.Verify(n => n.WorkItemBoardReorderedAsync(null), Times.Once);
        host.Scheduler.Verify(s => s.Pulse(), Times.AtLeastOnce);
        Assert.Equal(HttpStatusCode.OK, (await host.StartItemAsync(legacy)).StatusCode);
        Assert.Equal(host.OwnersId, (await host.GetAsync(legacy)).GetProperty("repositoryId").GetGuid());
    }

    private static HttpClient AgentOf(ApiFactory ild)
    {
        var client = ild.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ild.Services.IssueAgentToken());
        return client;
    }

    [Fact]
    public async Task Only_a_signed_in_person_sees_or_fills_in_addresses()
    {
        await using var host = await new Host().StartAsync();

        foreach (var (client, refusal) in new[]
                 {
                     (host.Ild.CreateClient(), HttpStatusCode.Unauthorized), (AgentOf(host.Ild), HttpStatusCode.Forbidden),
                 })
        {
            Assert.Equal(refusal, (await client.GetAsync(AddressFill, Ct)).StatusCode);
            Assert.Equal(refusal, (await client.PostAsJsonAsync(AddressFill, new { }, Ct)).StatusCode);
        }
    }
}
