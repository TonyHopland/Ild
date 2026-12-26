using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Tests.WorkItemServer;
using ILD.WorkItemServer.Domain;
using ILD.WorkItemServer.Dtos;
using ILD.WorkItemServer.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using WorkItemStatus = ILD.WorkItemServer.Domain.WorkItemStatus;

namespace ILD.Tests.Integration;

/// <summary>Two ILDs, each with a database and a data folder of its own, on one real WorkItem server (ADR-0059).</summary>
public sealed class TwoIldsOneBoardTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly WorkItemServerFactory _board = new("test-key");
    private readonly Ild _laptop;
    private readonly Ild _gamingPc;

    public TwoIldsOneBoardTests()
    {
        _laptop = new Ild("Laptop", _board);
        _gamingPc = new Ild("Gaming PC", _board);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _laptop.DisposeAsync();
        await _gamingPc.DisposeAsync();
        await _board.DisposeAsync();
    }

    [Fact]
    public async Task An_item_is_one_ilds_until_it_stops_answering_and_its_run_ends_when_the_other_took_it()
    {
        var id = await NewItemAsync(WorkItemStatus.Ready);
        await _laptop.SchedulerPassAsync();
        await _gamingPc.SchedulerPassAsync();
        Assert.Equal(1, (await _laptop.RunOfAsync(id))!.ClaimNumber);
        Assert.Null(await _gamingPc.RunOfAsync(id));

        var person = await _gamingPc.Factory.CreateAuthenticatedClientAsync();
        var refused = await person.PutAsJsonAsync($"/api/v1/workitems/{id}", new { title = "Mine", description = "" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("Laptop", (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("claimedBy").GetString());

        await LapseAsync(id);
        await _laptop.SettleAsync();
        Assert.Equal(("Laptop", 1L, WorkItemStatus.Running), await ClaimAsync(id));

        await LapseAsync(id);
        await _gamingPc.SchedulerPassAsync();
        await _laptop.SettleAsync();
        Assert.Equal(("Gaming PC", 2L, WorkItemStatus.Running), await ClaimAsync(id));
        var lost = await _laptop.RunOfAsync(id);
        Assert.Equal((LoopRunStatus.Cancelled, "Claimed by Gaming PC"), (lost!.Status, lost.HumanFeedbackReason));
    }

    [Fact]
    public async Task A_run_from_before_claims_keeps_its_item_after_the_upgrade()
    {
        var id = await NewItemAsync(WorkItemStatus.Ready);
        using (var old = _board.AuthedClient())
            (await old.PostAsJsonAsync($"/workitems/{id}/transition", new { targetStatus = (int)WorkItemStatus.Running }, Ct)).EnsureSuccessStatusCode();
        await _laptop.AddRunAsync(id, claimNumber: null);

        await _laptop.SettleAsync();

        Assert.Equal(("Laptop", 0L, WorkItemStatus.Running), await ClaimAsync(id));
        Assert.Equal(LoopRunStatus.Running, (await _laptop.RunOfAsync(id))!.Status);
    }

    private async Task<string> NewItemAsync(WorkItemStatus status)
    {
        using var client = _board.AuthedClient();
        var created = await client.PostAsJsonAsync("/workitems", new CreateWorkItemRequest { Title = "x", ForceStatus = status }, Ct);
        created.EnsureSuccessStatusCode();
        return (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString()!;
    }

    private async Task<(string? Holder, long Number, WorkItemStatus Status)> ClaimAsync(string id)
    {
        await using var db = _board.NewDbContext();
        var item = await db.WorkItems.SingleAsync(w => w.Id == id, Ct);
        return ((await db.Instances.SingleOrDefaultAsync(i => i.Id == item.ClaimInstanceId, Ct))?.Name, item.ClaimNumber, item.Status);
    }

    private async Task LapseAsync(string id)
    {
        await using var db = _board.NewDbContext();
        await db.WorkItems.Where(w => w.Id == id).ExecuteUpdateAsync(s => s.SetProperty(w => w.LastHeartbeatAt, DateTime.UtcNow.AddMinutes(-16)), Ct);
        Assert.Equal(1, await new WorkItemService(db, TimeProvider.System).SweepAsync(db, DateTime.UtcNow, Ct));
    }

    private sealed class Ild : IAsyncDisposable
    {
        public ApiFactory Factory { get; }

        public Ild(string name, WorkItemServerFactory board)
        {
            var resolver = new Mock<ILoopTemplateResolver>();
            resolver.Setup(r => r.Resolve(It.IsAny<IReadOnlyList<string>>()))
                .Returns(new LoopTemplateResolution(LoopTemplateResolutionKind.Single, Guid.NewGuid(), []));
            var engine = new Mock<ILoopEngine>();
            engine.Setup(e => e.GetActiveRunIdsAsync()).ReturnsAsync([]);
            engine.Setup(e => e.StartRunAsync(It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
                .Returns((string id, long? number, CancellationToken _) => AddRunAsync(id, number));
            engine.Setup(e => e.StopRunAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Guid?>()))
                .Returns(async (Guid runId, string reason, Guid? _) => await InDatabaseAsync(async db =>
                {
                    var run = await db.LoopRuns.SingleAsync(r => r.Id == runId, Ct);
                    (run.Status, run.HumanFeedbackReason) = (LoopRunStatus.Cancelled, reason);
                    await db.SaveChangesAsync(Ct);
                    return (string?)run.WorkItemId;
                }));
            Factory = new ApiFactory(
                new Dictionary<string, string?> { [InstanceIdentity.NameVariable] = name },
                services =>
                {
                    services.ReplaceSingleton(engine.Object);
                    services.ReplaceSingleton(resolver.Object);
                    services.RemoveAll<IWorkItemServerClient>();
                    services.AddHttpClient<IWorkItemServerClient, WorkItemServerClient>()
                        .ConfigurePrimaryHttpMessageHandler(() => board.Server.CreateHandler());
                });
        }

        public async Task SchedulerPassAsync()
        {
            using var scope = Factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IRemoteWorkItemCoordinator>()
                .RunPollCycleAsync(await OptionsAsync(scope), maxConcurrent: 10, claimReadyItems: true, Ct);
        }

        public async Task SettleAsync()
        {
            using var scope = Factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IWorkItemClaims>().SettleAllAsync(await OptionsAsync(scope), Ct);
        }

        public Task AddRunAsync(string workItemId, long? claimNumber) => InDatabaseAsync(async db =>
        {
            var template = new LoopTemplate { Id = Guid.NewGuid(), Name = $"t-{Guid.NewGuid():N}" };
            var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
            var node = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = version.Id, Label = "ai", NodeType = NodeType.AI };
            var run = new LoopRun
            {
                Id = Guid.NewGuid(), WorkItemId = workItemId, LoopTemplateVersionId = version.Id, Status = LoopRunStatus.Running,
                StartedAt = DateTime.UtcNow, ClaimNumber = claimNumber,
            };
            db.AddRange(template, version, node, run,
                new LoopRunNode { Id = Guid.NewGuid(), LoopRunId = run.Id, LoopNodeId = node.Id, Status = LoopRunNodeStatus.Running, StartedAt = DateTime.UtcNow });
            return await db.SaveChangesAsync(Ct);
        });

        public Task<LoopRun?> RunOfAsync(string workItemId)
            => InDatabaseAsync(db => db.LoopRuns.AsNoTracking().SingleOrDefaultAsync(r => r.WorkItemId == workItemId, Ct));

        private async Task<T> InDatabaseAsync<T>(Func<AppDbContext, Task<T>> work)
        {
            using var scope = Factory.Services.CreateScope();
            return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        }

        private static Task<WorkItemServerOptions> OptionsAsync(IServiceScope scope)
            => scope.ServiceProvider.GetRequiredService<IWorkItemServerOptionsResolver>().ResolveForRepositoryAsync(null, Ct);

        public ValueTask DisposeAsync() => Factory.DisposeAsync();
    }
}
