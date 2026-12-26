using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace ILD.Tests;

public class RemoteWorkItemStartupReconcilerTests
{
    [Fact]
    public async Task WaitingHuman_run_is_left_alive_so_heartbeats_resume_after_restart()
    {
        // A run parked at a Human/PR node has run.Status == WaitingHuman, not
        // Running. The scheduler derives its heartbeat set from the runs still
        // alive, so cancelling this one would stop the item being heartbeated —
        // the stale reclaimer would then flip it to Ready ~15 minutes after a
        // human resumes it and a second concurrent run gets claimed for the
        // same work item.
        var (db, run) = SeedRun(LoopRunStatus.WaitingHuman);
        using var _ = db;
        var recovery = new Mock<IRecoveryManager>();

        await RunReconcilerAsync(db, recovery,
            ServerReturns(run.WorkItemId, RemoteWorkItemStatus.HumanFeedback));

        recovery.Verify(r => r.RecoverRunAsync(It.IsAny<Guid>()), Times.Never);
        Assert.Equal(LoopRunStatus.WaitingHuman, FreshStatus(db, run.Id));
    }

    [Fact]
    public async Task Running_item_is_recovered_through_the_recovery_manager()
    {
        var (db, run) = SeedRun(LoopRunStatus.Running);
        using var _ = db;
        var recovery = new Mock<IRecoveryManager>();

        await RunReconcilerAsync(db, recovery,
            ServerReturns(run.WorkItemId, RemoteWorkItemStatus.Running));

        // Via RecoveryManager (policy-aware), not a blind engine resume.
        recovery.Verify(r => r.RecoverRunAsync(run.Id), Times.Once);
        Assert.Equal(LoopRunStatus.Running, FreshStatus(db, run.Id));
    }

    [Theory]
    [InlineData(LoopRunStatus.Running, null)]
    // A clean shutdown parks the run; it waits for no person.
    [InlineData(LoopRunStatus.WaitingHuman, HaltReason.Shutdown)]
    public async Task Item_back_in_Ready_is_claimed_again_and_its_run_recovered(LoopRunStatus status, HaltReason? haltReason)
    {
        var (db, run) = SeedRun(status, isHalted: haltReason is not null, haltReason: haltReason);
        using var _ = db;
        var recovery = new Mock<IRecoveryManager>();
        var workItems = WorkItems(claim: true);

        await RunReconcilerAsync(db, recovery,
            ServerReturns(run.WorkItemId, RemoteWorkItemStatus.Ready), workItems: workItems);

        VerifyMoved(workItems, run, RemoteWorkItemStatus.Running);
        workItems.Verify(w => w.TransitionAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), RemoteWorkItemStatus.HumanFeedback,
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string?>()), Times.Never);
        recovery.Verify(r => r.RecoverRunAsync(run.Id), Times.Once);
        Assert.Equal(status, FreshStatus(db, run.Id));
    }

    [Fact]
    public async Task Run_is_cancelled_when_somebody_else_took_its_item()
    {
        var (db, run) = SeedRun(LoopRunStatus.Running);
        using var _ = db;
        var recovery = new Mock<IRecoveryManager>();

        await RunReconcilerAsync(db, recovery,
            ServerReturns(run.WorkItemId, RemoteWorkItemStatus.Ready), workItems: WorkItems(claim: false));

        recovery.Verify(r => r.RecoverRunAsync(It.IsAny<Guid>()), Times.Never);
        Assert.Equal(LoopRunStatus.Cancelled, FreshStatus(db, run.Id));
    }

    [Fact]
    public async Task Done_item_ends_the_local_run()
    {
        var (db, run) = SeedRun(LoopRunStatus.Running);
        using var _ = db;

        await RunReconcilerAsync(db, new Mock<IRecoveryManager>(),
            ServerReturns(run.WorkItemId, RemoteWorkItemStatus.Done));

        Assert.Equal(LoopRunStatus.Cancelled, FreshStatus(db, run.Id));
    }

    [Fact]
    public async Task Waiting_run_taken_back_still_waits_for_its_person_with_its_buttons()
    {
        var (db, run) = SeedRun(LoopRunStatus.WaitingHuman);
        using var _ = db;
        ParkAtHumanNode(db, run, "approve");
        var recovery = new Mock<IRecoveryManager>();
        var workItems = WorkItems(claim: true);

        await RunReconcilerAsync(db, recovery,
            ServerReturns(run.WorkItemId, RemoteWorkItemStatus.Ready), workItems: workItems);

        VerifyMoved(workItems, run, RemoteWorkItemStatus.HumanFeedback, actions: "approve");
        recovery.Verify(r => r.RecoverRunAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task Missing_server_item_cancels_the_local_run()
    {
        var (db, run) = SeedRun(LoopRunStatus.Running);
        using var _ = db;
        var recovery = new Mock<IRecoveryManager>();

        await RunReconcilerAsync(db, recovery, ServerReturns(run.WorkItemId, status: null));

        Assert.Equal(LoopRunStatus.Cancelled, FreshStatus(db, run.Id));
    }

    [Fact]
    public async Task Shutdown_halted_run_is_resumed_when_the_server_still_says_Running()
    {
        // The one WaitingHuman run with no pending signal coming: what it was
        // waiting for was this process starting again. Through the recovery
        // manager, so its policy and worktree health still get a say.
        var (db, run) = SeedRun(LoopRunStatus.WaitingHuman, isHalted: true, haltReason: HaltReason.Shutdown);
        using var _ = db;
        var recovery = new Mock<IRecoveryManager>();

        await RunReconcilerAsync(db, recovery,
            ServerReturns(run.WorkItemId, RemoteWorkItemStatus.Running));

        recovery.Verify(r => r.RecoverRunAsync(run.Id), Times.Once);
    }

    [Fact]
    public async Task Human_halted_run_is_left_parked_even_when_the_server_says_Running()
    {
        // A person is waiting to steer it. The work item stays Running on the
        // server because the halt path parks the item in HumanFeedback and the
        // server may not have caught up — either way this is not ours to resume.
        var (db, run) = SeedRun(LoopRunStatus.WaitingHuman, isHalted: true, haltReason: null);
        using var _ = db;
        var recovery = new Mock<IRecoveryManager>();

        await RunReconcilerAsync(db, recovery,
            ServerReturns(run.WorkItemId, RemoteWorkItemStatus.Running));

        recovery.Verify(r => r.RecoverRunAsync(It.IsAny<Guid>()), Times.Never);
        Assert.Equal(LoopRunStatus.WaitingHuman, FreshStatus(db, run.Id));
    }

    // ----- plumbing -----

    private static (TestDb db, LoopRun run) SeedRun(
        LoopRunStatus status, bool isHalted = false, HaltReason? haltReason = null)
    {
        var db = new TestDb();
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        db.Context.LoopTemplates.Add(template);
        db.Context.LoopTemplateVersions.Add(version);
        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = $"WI-{Guid.NewGuid():N}",
            LoopTemplateVersionId = version.Id,
            Status = status,
            StartedAt = DateTime.UtcNow,
            IsHalted = isHalted,
            HaltReason = haltReason,
        };
        db.Context.LoopRuns.Add(run);
        db.Context.SaveChanges();
        return (db, run);
    }

    private static Mock<IWorkItemServerClient> ServerReturns(string workItemId, RemoteWorkItemStatus? status)
    {
        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemotePollResponse
            {
                ActiveItems = status is null ? [] : [new RemoteWorkItem { Id = workItemId, Status = status.Value }],
            });
        return client;
    }

    private static Mock<IWorkItemManager> WorkItems(bool claim)
    {
        var workItems = new Mock<IWorkItemManager>();
        workItems.Setup(w => w.TransitionAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<RemoteWorkItemStatus>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .ReturnsAsync(claim);
        return workItems;
    }

    private static void VerifyMoved(Mock<IWorkItemManager> workItems, LoopRun run, RemoteWorkItemStatus status, string? actions = null)
        => workItems.Verify(w => w.TransitionAsync(It.IsAny<WorkItemActor>(), run.WorkItemId, status,
            It.IsAny<string?>(), actions, run.Id, It.IsAny<string?>()), Times.Once);

    private static void ParkAtHumanNode(TestDb db, LoopRun run, string answer)
    {
        var ask = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = run.LoopTemplateVersionId, Label = "ask", NodeType = NodeType.Human };
        var next = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = run.LoopTemplateVersionId, Label = "next", NodeType = NodeType.Cleanup };
        db.Context.LoopNodes.AddRange(ask, next);
        db.Context.LoopNodeEdges.Add(new LoopNodeEdge
        {
            Id = Guid.NewGuid(), SourceNodeId = ask.Id, TargetNodeId = next.Id, EdgeType = EdgeType.Custom, Name = answer,
        });
        db.Context.LoopRunNodes.Add(new LoopRunNode
        {
            Id = Guid.NewGuid(), LoopRunId = run.Id, LoopNodeId = ask.Id, Status = LoopRunNodeStatus.WaitingHuman, StartedAt = DateTime.UtcNow,
        });
        run.CurrentNodeId = ask.Id;
        run.HumanFeedbackReason = HumanFeedbackReasons.HumanInputNeeded;
        db.Context.SaveChanges();
    }

    private static LoopRunStatus FreshStatus(TestDb db, Guid runId)
        => db.Fresh().LoopRuns.First(r => r.Id == runId).Status;

    /// <summary>
    /// An engine whose <c>StopRunAsync</c> ends the row the way the real one
    /// does — terminal status, completion timestamp, reason — so these cases
    /// keep asserting the outcome the reconciler is responsible for rather than
    /// the call it makes to get there.
    /// </summary>
    private static Mock<ILoopEngine> EngineEndingRuns(TestDb db)
    {
        var engine = new Mock<ILoopEngine>();
        engine.Setup(e => e.StopRunAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Guid?>()))
              .Returns(async (Guid runId, string reason, Guid? _) =>
              {
                  using var fresh = db.Fresh();
                  var r = fresh.LoopRuns.First(x => x.Id == runId);
                  r.Status = LoopRunStatus.Cancelled;
                  r.CompletedAt ??= DateTime.UtcNow;
                  r.HumanFeedbackReason = reason;
                  await fresh.SaveChangesAsync();
                  return (string?)r.WorkItemId;
              });
        return engine;
    }

    private static async Task RunReconcilerAsync(
        TestDb db,
        Mock<IRecoveryManager> recovery,
        Mock<IWorkItemServerClient> client,
        Mock<ILoopEngine>? engine = null,
        Mock<IWorkItemManager>? workItems = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoopRunStore>(db.LoopRuns);
        services.AddSingleton(recovery.Object);
        services.AddSingleton(client.Object);
        services.AddSingleton((engine ?? EngineEndingRuns(db)).Object);
        services.AddSingleton((workItems ?? WorkItems(claim: true)).Object);
        services.AddSingleton(TestActors.Instance);
        services.AddSingleton<WorkItemTakeBack>();
        using var sp = services.BuildServiceProvider();

        var options = new Mock<IOptionsMonitor<WorkItemSchedulerOptions>>();
        options.Setup(o => o.CurrentValue).Returns(new WorkItemSchedulerOptions
        {
            Enabled = true,
            BaseUrl = "http://server",
            ApiKey = "key",
        });

        var reconciler = new RemoteWorkItemStartupReconciler(
            sp.GetRequiredService<IServiceScopeFactory>(),
            options.Object,
            NullLogger<RemoteWorkItemStartupReconciler>.Instance);

        await reconciler.StartAsync(CancellationToken.None);
    }
}
