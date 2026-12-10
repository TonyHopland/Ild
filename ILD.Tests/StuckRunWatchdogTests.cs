using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

public class StuckRunWatchdogTests
{
    [Fact]
    public async Task Recovers_run_running_with_no_live_driver()
    {
        using var db = new TestDb();
        var (version, _) = SeedTemplate(db);
        var run = SeedRun(db, version.Id, LoopRunStatus.Running,
            updatedAt: DateTime.UtcNow.AddMinutes(-10));

        var engine = EngineWithActiveRuns(/* none */);
        var recovery = RecoveryReturning(true);
        var workItems = WorkItemsReturning(RemoteWorkItemStatus.Running);

        await BuildWatchdog(db, engine.Object, recovery.Object, workItems.Object).SweepOnceAsync(CancellationToken.None);

        recovery.Verify(r => r.RecoverRunAsync(run.Id), Times.Once);
    }

    [Fact]
    public async Task Never_touches_a_live_long_running_job()
    {
        // The key safety property: a job with a live driving task is exempt no
        // matter how long it has been running (stale UpdatedAt below).
        using var db = new TestDb();
        var (version, _) = SeedTemplate(db);
        var run = SeedRun(db, version.Id, LoopRunStatus.Running,
            updatedAt: DateTime.UtcNow.AddHours(-5));

        var engine = EngineWithActiveRuns(run.Id); // a task is driving it
        var recovery = RecoveryReturning(true);
        var workItems = WorkItemsReturning(RemoteWorkItemStatus.Running);

        await BuildWatchdog(db, engine.Object, recovery.Object, workItems.Object).SweepOnceAsync(CancellationToken.None);

        recovery.Verify(r => r.RecoverRunAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task Skips_run_within_launch_grace_window()
    {
        // Running, no driver yet, but the row was just written — this is the
        // sub-second window between a status write and its task registering, not
        // a stuck run. Must not be recovered.
        using var db = new TestDb();
        var (version, _) = SeedTemplate(db);
        SeedRun(db, version.Id, LoopRunStatus.Running, updatedAt: DateTime.UtcNow);

        var engine = EngineWithActiveRuns(/* none */);
        var recovery = RecoveryReturning(true);
        var workItems = WorkItemsReturning(RemoteWorkItemStatus.Running);

        await BuildWatchdog(db, engine.Object, recovery.Object, workItems.Object).SweepOnceAsync(CancellationToken.None);

        recovery.Verify(r => r.RecoverRunAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task Skips_paused_run()
    {
        using var db = new TestDb();
        var (version, _) = SeedTemplate(db);
        SeedRun(db, version.Id, LoopRunStatus.Running,
            updatedAt: DateTime.UtcNow.AddMinutes(-10), isPaused: true);

        var engine = EngineWithActiveRuns(/* none */);
        var recovery = RecoveryReturning(true);
        var workItems = WorkItemsReturning(RemoteWorkItemStatus.Running);

        await BuildWatchdog(db, engine.Object, recovery.Object, workItems.Object).SweepOnceAsync(CancellationToken.None);

        recovery.Verify(r => r.RecoverRunAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task Skips_run_whose_work_item_is_parked_waiting_for_ild()
    {
        // A run parked by the capacity gate leaves the run row Running with no
        // driver on purpose; its work item is WaitingForIld and the scheduler
        // owns the resume. The watchdog must not bounce it.
        using var db = new TestDb();
        var (version, _) = SeedTemplate(db);
        SeedRun(db, version.Id, LoopRunStatus.Running,
            updatedAt: DateTime.UtcNow.AddMinutes(-10));

        var engine = EngineWithActiveRuns(/* none */);
        var recovery = RecoveryReturning(true);
        var workItems = WorkItemsReturning(RemoteWorkItemStatus.WaitingForIld);

        await BuildWatchdog(db, engine.Object, recovery.Object, workItems.Object).SweepOnceAsync(CancellationToken.None);

        recovery.Verify(r => r.RecoverRunAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task Skips_run_whose_work_item_is_gone()
    {
        using var db = new TestDb();
        var (version, _) = SeedTemplate(db);
        SeedRun(db, version.Id, LoopRunStatus.Running,
            updatedAt: DateTime.UtcNow.AddMinutes(-10));

        var engine = EngineWithActiveRuns(/* none */);
        var recovery = RecoveryReturning(true);
        var workItems = new Mock<IWorkItemManager>();
        workItems.Setup(x => x.GetWorkItemAsync(It.IsAny<string>())).ReturnsAsync((WorkItemView?)null);

        await BuildWatchdog(db, engine.Object, recovery.Object, workItems.Object).SweepOnceAsync(CancellationToken.None);

        recovery.Verify(r => r.RecoverRunAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task Reconciles_run_stuck_Running_with_completedAt_and_multiple_running_nodes()
    {
        // The issue #39 invalid state: a run finalized (CompletedAt stamped) but
        // left Running, with two AI nodes stuck Running and no live driver. The
        // watchdog must finalize it — not re-drive it — and unstick the work item.
        using var db = new TestDb();
        var (version, _) = SeedTemplate(db);
        var run = SeedRun(db, version.Id, LoopRunStatus.Running,
            updatedAt: DateTime.UtcNow.AddMinutes(-10));
        SeedRunNode(db, version.Id, run.Id, LoopRunNodeStatus.Running);
        SeedRunNode(db, version.Id, run.Id, LoopRunNodeStatus.Running);

        // Write CompletedAt directly: the save-boundary guard strips it from a
        // Running run, so an ExecuteUpdate reproduces the already-stuck row.
        var completedAt = DateTime.UtcNow.AddMinutes(-9);
        await db.Fresh().LoopRuns.Where(r => r.Id == run.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.CompletedAt, completedAt), TestContext.Current.CancellationToken);

        var engine = EngineWithActiveRuns(/* none */);
        var recovery = RecoveryReturning(true);
        var workItems = WorkItemsReturning(RemoteWorkItemStatus.Running);

        // A dedicated store over a fresh context so the watchdog's read reflects
        // the row's DB state, not the seeding context's tracked (CompletedAt-less)
        // instance.
        var checks = new Mock<IRunChecks>();
        var watchdog = BuildWatchdog(new LoopRunStore(db.Fresh()), engine.Object, recovery.Object, workItems.Object, checks: checks.Object);
        await watchdog.SweepOnceAsync(CancellationToken.None);

        // Finalized, not re-driven, and the checks it started are stopped.
        checks.Verify(c => c.CancelRunAsync(run.Id), Times.Once);
        recovery.Verify(r => r.RecoverRunAsync(It.IsAny<Guid>()), Times.Never);
        workItems.Verify(w => w.TransitionAsync(It.IsAny<WorkItemActor>(), run.WorkItemId, RemoteWorkItemStatus.HumanFeedback,
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string?>()), Times.Once);

        var healed = db.Fresh().LoopRuns.AsNoTracking().First(r => r.Id == run.Id);
        Assert.Equal(LoopRunStatus.Failed, healed.Status);
        Assert.NotNull(healed.CompletedAt); // the finish time is preserved

        var nodes = db.Fresh().LoopRunNodes.AsNoTracking().Where(n => n.LoopRunId == run.Id).ToList();
        Assert.Equal(2, nodes.Count);
        Assert.All(nodes, n => Assert.Equal(LoopRunNodeStatus.Interrupted, n.Status));
    }

    [Fact]
    public async Task A_run_whose_end_is_already_recorded_still_leaves_the_Running_column()
    {
        // Every ending transition records its end, so a completed-yet-Running run
        // usually has one already and the heal's own failure event is refused.
        // That record is a side effect; moving the work item is the heal.
        using var db = new TestDb();
        var (version, _) = SeedTemplate(db);
        var run = SeedRun(db, version.Id, LoopRunStatus.Running, updatedAt: DateTime.UtcNow.AddMinutes(-10));
        var events = new EventLogService(db.EventLogs, new NoopRunNotifier());
        await events.AppendAsync(run.Id, EventType.LoopRunCompleted, "Run completed");
        await db.Fresh().LoopRuns.Where(r => r.Id == run.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.CompletedAt, DateTime.UtcNow.AddMinutes(-9)), TestContext.Current.CancellationToken);
        var workItems = WorkItemsReturning(RemoteWorkItemStatus.Running);

        await BuildWatchdog(new LoopRunStore(db.Fresh()), EngineWithActiveRuns().Object,
            RecoveryReturning(true).Object, workItems.Object, events)
            .SweepOnceAsync(CancellationToken.None);

        Assert.Equal(LoopRunStatus.Failed, db.Fresh().LoopRuns.AsNoTracking().First(r => r.Id == run.Id).Status);
        workItems.Verify(w => w.TransitionAsync(It.IsAny<WorkItemActor>(), run.WorkItemId, RemoteWorkItemStatus.HumanFeedback,
            It.IsAny<string?>(), It.IsAny<string?>(), run.Id, It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task A_failing_reconcile_does_not_abort_the_sweep_for_other_runs()
    {
        // A throw while healing one completed-yet-Running run must not strand the
        // other orphaned runs in the same sweep (Copilot review on PR #69).
        using var db = new TestDb();
        var (version, _) = SeedTemplate(db);

        // Stuck run whose heal throws (its work-item transition blows up).
        var stuck = SeedRun(db, version.Id, LoopRunStatus.Running,
            updatedAt: DateTime.UtcNow.AddMinutes(-10));
        await db.Fresh().LoopRuns.Where(r => r.Id == stuck.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.CompletedAt, DateTime.UtcNow.AddMinutes(-9)), TestContext.Current.CancellationToken);

        // A healthy orphan that must still be recovered.
        var orphan = SeedRun(db, version.Id, LoopRunStatus.Running,
            updatedAt: DateTime.UtcNow.AddMinutes(-10));

        var engine = EngineWithActiveRuns(/* none */);
        var recovery = RecoveryReturning(true);
        var workItems = new Mock<IWorkItemManager>();
        workItems.Setup(x => x.GetWorkItemAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => new WorkItemView { Id = id, Status = RemoteWorkItemStatus.Running });
        workItems.Setup(x => x.TransitionAsync(It.IsAny<WorkItemActor>(), stuck.WorkItemId, It.IsAny<RemoteWorkItemStatus>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .ThrowsAsync(new InvalidOperationException("transition failed"));

        var watchdog = BuildWatchdog(new LoopRunStore(db.Fresh()), engine.Object, recovery.Object, workItems.Object);

        // The sweep completes despite the heal throwing, and the healthy orphan is
        // still recovered.
        await watchdog.SweepOnceAsync(CancellationToken.None);
        recovery.Verify(r => r.RecoverRunAsync(orphan.Id), Times.Once);

    }

    [Fact]
    public async Task Recovers_a_shutdown_halted_run_that_startup_never_picked_up()
    {
        // The backstop, and it is not optional: startup reconciliation is skipped
        // wholesale when the work-item server is unreachable — what happens when
        // one deploy rolls both containers — and swallows its own failures.
        // Without this the tidiest possible shutdown could park a run forever.
        using var db = new TestDb();
        var (version, _) = SeedTemplate(db);
        var run = SeedRun(db, version.Id, LoopRunStatus.WaitingHuman,
            updatedAt: DateTime.UtcNow.AddMinutes(-10),
            isHalted: true, haltReason: HaltReason.Shutdown);

        var engine = EngineWithActiveRuns(/* none */);
        var recovery = RecoveryReturning(true);
        var workItems = WorkItemsReturning(RemoteWorkItemStatus.Running);

        await BuildWatchdog(db, engine.Object, recovery.Object, workItems.Object).SweepOnceAsync(CancellationToken.None);

        recovery.Verify(r => r.RecoverRunAsync(run.Id), Times.Once);
    }

    [Fact]
    public async Task Never_touches_a_human_halted_run()
    {
        // Same row shape as above but no shutdown stamp — a person halted this
        // one and is waiting to steer it. Sweeping it up would resume it out from
        // under them a minute later.
        using var db = new TestDb();
        var (version, _) = SeedTemplate(db);
        SeedRun(db, version.Id, LoopRunStatus.WaitingHuman,
            updatedAt: DateTime.UtcNow.AddMinutes(-10), isHalted: true, haltReason: null);

        var engine = EngineWithActiveRuns(/* none */);
        var recovery = RecoveryReturning(true);
        var workItems = WorkItemsReturning(RemoteWorkItemStatus.Running);

        await BuildWatchdog(db, engine.Object, recovery.Object, workItems.Object).SweepOnceAsync(CancellationToken.None);

        recovery.Verify(r => r.RecoverRunAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task Does_not_heal_a_shutdown_halted_run_that_carries_a_completion_timestamp()
    {
        // CompletedAt alone used to trigger the completed-yet-Running heal. A
        // parked run is WaitingHuman, so it is not in that invalid state at all —
        // and healing it would fail the very run the drain parked to keep.
        using var db = new TestDb();
        var (version, _) = SeedTemplate(db);
        var run = SeedRun(db, version.Id, LoopRunStatus.WaitingHuman,
            updatedAt: DateTime.UtcNow.AddMinutes(-10),
            isHalted: true, haltReason: HaltReason.Shutdown);
        var completedAt = DateTime.UtcNow.AddMinutes(-9);
        await db.Fresh().LoopRuns.Where(r => r.Id == run.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.CompletedAt, completedAt), TestContext.Current.CancellationToken);

        var engine = EngineWithActiveRuns(/* none */);
        var recovery = RecoveryReturning(true);
        var workItems = WorkItemsReturning(RemoteWorkItemStatus.Running);

        await BuildWatchdog(new LoopRunStore(db.Fresh()), engine.Object, recovery.Object, workItems.Object)
            .SweepOnceAsync(CancellationToken.None);

        recovery.Verify(r => r.RecoverRunAsync(run.Id), Times.Once);
        Assert.Equal(LoopRunStatus.WaitingHuman, db.Fresh().LoopRuns.AsNoTracking().First(r => r.Id == run.Id).Status);
    }

    private static (LoopTemplateVersion version, LoopTemplate template) SeedTemplate(TestDb db)
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t", RecoveryPolicy = RecoveryPolicy.AutoResume };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        db.Context.LoopTemplates.Add(template);
        db.Context.LoopTemplateVersions.Add(version);
        db.Context.SaveChanges();
        return (version, template);
    }

    private static LoopRun SeedRun(TestDb db, Guid versionId, LoopRunStatus status,
        DateTime updatedAt, bool isPaused = false, bool isHalted = false, HaltReason? haltReason = null)
    {
        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = Guid.NewGuid().ToString(),
            LoopTemplateVersionId = versionId,
            RecoveryPolicy = RecoveryPolicy.AutoResume,
            Status = status,
            IsPaused = isPaused,
            IsHalted = isHalted,
            HaltReason = haltReason,
            StartedAt = updatedAt,
            CreatedAt = updatedAt,
            // TouchUpdatedAt only stamps Modified entries, so this explicit value
            // survives the initial Add+SaveChanges.
            UpdatedAt = updatedAt,
        };
        db.Context.LoopRuns.Add(run);
        db.Context.SaveChanges();
        return run;
    }

    private static Mock<ILoopEngine> EngineWithActiveRuns(params Guid[] active)
    {
        var m = new Mock<ILoopEngine>();
        m.Setup(e => e.GetActiveRunIdsAsync()).ReturnsAsync(active);
        return m;
    }

    private static Mock<IRecoveryManager> RecoveryReturning(bool result)
    {
        var m = new Mock<IRecoveryManager>();
        m.Setup(r => r.RecoverRunAsync(It.IsAny<Guid>())).ReturnsAsync(result);
        return m;
    }

    private static Mock<IWorkItemManager> WorkItemsReturning(RemoteWorkItemStatus status)
    {
        var m = new Mock<IWorkItemManager>();
        m.Setup(x => x.GetWorkItemAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => new WorkItemView { Id = id, Status = status });
        return m;
    }

    private static LoopRunNode SeedRunNode(TestDb db, Guid versionId, Guid runId, LoopRunNodeStatus status)
    {
        var node = new LoopNode
        {
            Id = Guid.NewGuid(),
            LoopTemplateVersionId = versionId,
            NodeType = NodeType.AI,
        };
        db.Context.LoopNodes.Add(node);
        var runNode = new LoopRunNode
        {
            Id = Guid.NewGuid(),
            LoopRunId = runId,
            LoopNodeId = node.Id,
            Status = status,
            StartedAt = DateTime.UtcNow.AddMinutes(-8),
        };
        db.Context.LoopRunNodes.Add(runNode);
        db.Context.SaveChanges();
        return runNode;
    }

    private static StuckRunWatchdog BuildWatchdog(TestDb db, ILoopEngine engine, IRecoveryManager recovery, IWorkItemManager workItems)
        => BuildWatchdog(db.LoopRuns, engine, recovery, workItems);

    private static StuckRunWatchdog BuildWatchdog(
        ILoopRunStore runStore, ILoopEngine engine, IRecoveryManager recovery, IWorkItemManager workItems,
        IEventLogService? eventLog = null, IRunChecks? checks = null)
    {
        var services = new ServiceCollection();
        if (checks is not null)
            services.AddSingleton(checks);
        services.AddSingleton(runStore);
        services.AddSingleton(recovery);
        services.AddSingleton(workItems);
        services.AddSingleton(eventLog ?? new Mock<IEventLogService>().Object);
        var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        return new StuckRunWatchdog(scopes, engine, TestActors.Instance, NullLogger<StuckRunWatchdog>.Instance);
    }
}
