using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;
using Moq;

namespace ILD.Tests.WorkItemServer;

public sealed class RemoteWorkItemCoordinatorTests
{
    private static readonly WorkItemServerOptions Opts = new() { BaseUrl = "http://x", ApiKey = "k" };

    private static RemoteWorkItem Item(string id, RemoteWorkItemStatus status, params string[] tags) => new()
    {
        Id = id, Title = "w", Status = status, Tags = tags,
    };

    /// <summary>
    /// A run store reporting no live local runs — the default for cases that
    /// aren't about the concurrency gate. Both reads always have to be stubbed:
    /// unstubbed, Moq hands back null rather than an empty collection.
    /// </summary>
    private static ILoopRunStore NoLiveRuns() => NoLiveRunsMock().Object;

    private static Mock<ILoopRunStore> NoLiveRunsMock()
    {
        var store = new Mock<ILoopRunStore>();
        store.Setup(s => s.GetActiveWorkItemIdsAsync()).ReturnsAsync(Array.Empty<string>());
        store.Setup(s => s.GetActiveRunRepositoriesAsync()).ReturnsAsync(new Dictionary<string, Guid>());
        return store;
    }

    [Fact]
    public async Task Claims_ready_items_when_template_resolves_uniquely()
    {
        var ready = Item(Guid.NewGuid().ToString(), RemoteWorkItemStatus.Ready, "build");

        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemotePollResponse { ReadyItems = new[] { ready } });
        client.Setup(c => c.TransitionAsync(Opts, ready.Id,
                It.Is<RemoteTransitionRequest>(r => r.TargetStatus == RemoteWorkItemStatus.Running),
                It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemoteTransitionResponse { Success = true, ActualStatus = RemoteWorkItemStatus.Running });

        var engine = new Mock<ILoopEngine>();
        var resolver = new Mock<ILoopTemplateResolver>();
        resolver.Setup(r => r.Resolve(It.IsAny<IReadOnlyList<string>>()))
                .Returns(new LoopTemplateResolution(LoopTemplateResolutionKind.Single, Guid.NewGuid(), Array.Empty<string>()));

        var sut = new RemoteWorkItemCoordinator(client.Object, resolver.Object, engine.Object, NoLiveRuns(), TestActors.Instance);
        var result = await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);

        Assert.Single(result.Claimed);
        // The claim's whole point is the local run behind it — that run is what
        // holds the slot and keeps the item heartbeated from here on.
        engine.Verify(e => e.StartRunAsync(ready.Id, It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(LoopTemplateResolutionKind.None, "No loop")]
    [InlineData(LoopTemplateResolutionKind.Ambiguous, "Multiple loop templates")]
    public async Task Escalates_to_humanfeedback_when_the_template_does_not_resolve_uniquely(
        LoopTemplateResolutionKind kind, string reason)
    {
        var ready = Item(Guid.NewGuid().ToString(), RemoteWorkItemStatus.Ready, "build", "deploy");
        RemoteTransitionRequest? captured = null;

        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemotePollResponse { ReadyItems = new[] { ready } });
        client.Setup(c => c.TransitionAsync(Opts, ready.Id, It.IsAny<RemoteTransitionRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .Callback<WorkItemServerOptions, string, RemoteTransitionRequest, WorkItemActor, CancellationToken>((_, _, r, _, _) => captured = r)
              .ReturnsAsync(new RemoteTransitionResponse { Success = true, ActualStatus = RemoteWorkItemStatus.HumanFeedback });

        var engine = new Mock<ILoopEngine>();
        var resolver = new Mock<ILoopTemplateResolver>();
        resolver.Setup(r => r.Resolve(It.IsAny<IReadOnlyList<string>>()))
                .Returns(new LoopTemplateResolution(kind, null, new[] { "build", "deploy" }));

        var runs = NoLiveRunsMock();
        var notifier = new Mock<IWorkItemNotifier>();
        var sut = new RemoteWorkItemCoordinator(client.Object, resolver.Object, engine.Object, runs.Object, TestActors.Instance,
            workItemNotifier: notifier.Object);
        var result = await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);

        Assert.Single(result.EscalatedToHumanFeedback);
        Assert.Equal(RemoteWorkItemStatus.HumanFeedback, captured!.TargetStatus);
        runs.Verify(s => s.SetWorkItemStatusReasonAsync(ready.Id, It.Is<string>(r => r.Contains(reason))), Times.Once);
        notifier.Verify(n => n.WorkItemStateChangedAsync(ready.Id,
            RemoteWorkItemStatus.Ready, RemoteWorkItemStatus.HumanFeedback), Times.Once);
    }

    [Theory]
    [InlineData(LoopTemplateResolutionKind.None)]
    [InlineData(LoopTemplateResolutionKind.Ambiguous)]
    public async Task Failed_template_escalation_leaves_item_ready_without_local_side_effects(LoopTemplateResolutionKind kind)
    {
        var ready = Item(NewId(), RemoteWorkItemStatus.Ready, "unknown");
        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemotePollResponse { ReadyItems = new[] { ready } });
        client.Setup(c => c.TransitionAsync(Opts, ready.Id,
                It.Is<RemoteTransitionRequest>(r => r.TargetStatus == RemoteWorkItemStatus.HumanFeedback),
                It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemoteTransitionResponse { Success = false, ActualStatus = RemoteWorkItemStatus.Ready });

        var resolver = new Mock<ILoopTemplateResolver>();
        resolver.Setup(r => r.Resolve(It.IsAny<IReadOnlyList<string>>()))
                .Returns(new LoopTemplateResolution(kind, null, Array.Empty<string>()));
        var runs = NoLiveRunsMock();
        var notifier = new Mock<IWorkItemNotifier>();
        var sut = new RemoteWorkItemCoordinator(client.Object, resolver.Object, new Mock<ILoopEngine>().Object,
            runs.Object, TestActors.Instance, workItemNotifier: notifier.Object);

        var result = await sut.RunPollCycleAsync(Opts, maxConcurrent: 1, ct: TestContext.Current.CancellationToken);

        Assert.Empty(result.EscalatedToHumanFeedback);
        Assert.Empty(result.SlotHolders);
        runs.Verify(s => s.SetWorkItemStatusReasonAsync(ready.Id, It.IsAny<string>()), Times.Never);
        notifier.Verify(n => n.WorkItemStateChangedAsync(ready.Id,
            It.IsAny<RemoteWorkItemStatus>(), It.IsAny<RemoteWorkItemStatus>()), Times.Never);
    }

    [Fact]
    public async Task Resumes_waiting_for_ild_items_to_running()
    {
        var waiting = Item(Guid.NewGuid().ToString(), RemoteWorkItemStatus.WaitingForIld);

        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemotePollResponse { ActiveItems = new[] { waiting } });
        client.Setup(c => c.TransitionAsync(Opts, waiting.Id,
                It.Is<RemoteTransitionRequest>(r => r.TargetStatus == RemoteWorkItemStatus.Running),
                It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemoteTransitionResponse { Success = true, ActualStatus = RemoteWorkItemStatus.Running });

        var engine = new Mock<ILoopEngine>();
        var resolver = new Mock<ILoopTemplateResolver>();
        var runStore = NoLiveRunsMock();
        var run = new LoopRun { Id = Guid.NewGuid(), WorkItemId = waiting.Id, Status = LoopRunStatus.Running };
        runStore.Setup(s => s.GetActiveByWorkItemAsync(waiting.Id)).ReturnsAsync(run);
        var sut = new RemoteWorkItemCoordinator(client.Object, resolver.Object, engine.Object, runStore.Object, TestActors.Instance);
        var result = await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);

        Assert.Single(result.Resumed);
        engine.Verify(e => e.ResumeRecoveredRunAsync(run.Id), Times.Once);
    }

    [Fact]
    public async Task Leaves_a_waiting_for_ild_item_alone_when_it_has_no_live_run()
    {
        // The item says it is waiting on ILD, but nothing here is alive to pick
        // it up — its newest run has ended. Moving it to Running would leave it
        // there with nothing driving it.
        var waiting = Item(Guid.NewGuid().ToString(), RemoteWorkItemStatus.WaitingForIld);

        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemotePollResponse { ActiveItems = new[] { waiting } });
        client.Setup(c => c.TransitionAsync(Opts, waiting.Id, It.IsAny<RemoteTransitionRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemoteTransitionResponse { Success = true, ActualStatus = RemoteWorkItemStatus.Running });

        var runStore = NoLiveRunsMock();
        var ended = new LoopRun { Id = Guid.NewGuid(), WorkItemId = waiting.Id, Status = LoopRunStatus.Failed };
        runStore.Setup(s => s.GetLatestByWorkItemAsync(waiting.Id)).ReturnsAsync(ended);
        var engine = new Mock<ILoopEngine>();
        var notifier = new Mock<IWorkItemNotifier>();
        var sut = new RemoteWorkItemCoordinator(
            client.Object, new Mock<ILoopTemplateResolver>().Object, engine.Object, runStore.Object, TestActors.Instance,
            workItemNotifier: notifier.Object);

        var result = await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);

        Assert.Empty(result.Resumed);
        client.Verify(c => c.TransitionAsync(Opts, waiting.Id, It.IsAny<RemoteTransitionRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()), Times.Never);
        notifier.Verify(n => n.WorkItemStateChangedAsync(waiting.Id, It.IsAny<RemoteWorkItemStatus>(), It.IsAny<RemoteWorkItemStatus>()), Times.Never);
        engine.Verify(e => e.ResumeRecoveredRunAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task Respects_max_concurrent_cap()
    {
        var ready1 = Item(Guid.NewGuid().ToString(), RemoteWorkItemStatus.Ready, "build");
        var ready2 = Item(Guid.NewGuid().ToString(), RemoteWorkItemStatus.Ready, "build");

        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemotePollResponse { ReadyItems = new[] { ready1, ready2 } });
        client.Setup(c => c.TransitionAsync(Opts, It.IsAny<string>(), It.IsAny<RemoteTransitionRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemoteTransitionResponse { Success = true, ActualStatus = RemoteWorkItemStatus.Running });

        var engine = new Mock<ILoopEngine>();
        var resolver = new Mock<ILoopTemplateResolver>();
        resolver.Setup(r => r.Resolve(It.IsAny<IReadOnlyList<string>>()))
                .Returns(new LoopTemplateResolution(LoopTemplateResolutionKind.Single, Guid.NewGuid(), Array.Empty<string>()));

        var sut = new RemoteWorkItemCoordinator(client.Object, resolver.Object, engine.Object, NoLiveRuns(), TestActors.Instance);
        var result = await sut.RunPollCycleAsync(Opts, maxConcurrent: 1, ct: TestContext.Current.CancellationToken);

        Assert.Single(result.Claimed);
        engine.Verify(e => e.StartRunAsync(It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Skips_claim_when_server_reports_failure()
    {
        var ready = Item(Guid.NewGuid().ToString(), RemoteWorkItemStatus.Ready, "build");

        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemotePollResponse { ReadyItems = new[] { ready } });
        client.Setup(c => c.TransitionAsync(Opts, ready.Id, It.IsAny<RemoteTransitionRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemoteTransitionResponse { Success = false, ActualStatus = RemoteWorkItemStatus.Ready });

        var engine = new Mock<ILoopEngine>();
        var resolver = new Mock<ILoopTemplateResolver>();
        resolver.Setup(r => r.Resolve(It.IsAny<IReadOnlyList<string>>()))
                .Returns(new LoopTemplateResolution(LoopTemplateResolutionKind.Single, Guid.NewGuid(), Array.Empty<string>()));

        var sut = new RemoteWorkItemCoordinator(client.Object, resolver.Object, engine.Object, NoLiveRuns(), TestActors.Instance);
        var result = await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);

        Assert.Empty(result.Claimed);
        engine.Verify(e => e.StartRunAsync(It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Stops_heartbeating_an_item_once_its_run_is_over()
    {
        // A finished item leaves the heartbeat because its run is gone, not
        // because the server called it Done — the same release path as every
        // other terminal status.
        var done = Item(NewId(), RemoteWorkItemStatus.Done);

        var (client, heartbeats) = ScriptedClient(
            new RemotePollResponse { ActiveItems = new[] { done } });

        var activeRuns = NoActiveRuns();
        activeRuns.Add(done.Id);
        var sut = Coordinator(client, RunStoreWithActive(activeRuns));

        await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);
        activeRuns.Clear(); // the run completed
        await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);

        Assert.Equal(new[] { done.Id }, heartbeats[0]);
        Assert.Empty(heartbeats[1]);
    }

    [Fact]
    public async Task Reports_active_humanfeedback_for_grace_polling()
    {
        var hf = Item(Guid.NewGuid().ToString(), RemoteWorkItemStatus.HumanFeedback);

        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemotePollResponse { ActiveItems = new[] { hf } });

        var engine = new Mock<ILoopEngine>();
        var resolver = new Mock<ILoopTemplateResolver>();
        var sut = new RemoteWorkItemCoordinator(client.Object, resolver.Object, engine.Object, NoLiveRuns(), TestActors.Instance);
        var result = await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);

        Assert.True(result.HasActiveHumanFeedback);
    }

    [Fact]
    public async Task Notifies_signalr_when_claiming_ready_item()
    {
        var ready = Item(Guid.NewGuid().ToString(), RemoteWorkItemStatus.Ready, "build");

        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemotePollResponse { ReadyItems = new[] { ready } });
        client.Setup(c => c.TransitionAsync(Opts, ready.Id, It.IsAny<RemoteTransitionRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemoteTransitionResponse { Success = true, ActualStatus = RemoteWorkItemStatus.Running });

        var engine = new Mock<ILoopEngine>();
        var resolver = new Mock<ILoopTemplateResolver>();
        resolver.Setup(r => r.Resolve(It.IsAny<IReadOnlyList<string>>()))
                .Returns(new LoopTemplateResolution(LoopTemplateResolutionKind.Single, Guid.NewGuid(), Array.Empty<string>()));

        var notifier = new Mock<IWorkItemNotifier>();
        var sut = new RemoteWorkItemCoordinator(
            client.Object, resolver.Object, engine.Object, NoLiveRuns(), TestActors.Instance,
            workItemNotifier: notifier.Object);

        await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);

        notifier.Verify(n => n.WorkItemStateChangedAsync(
            ready.Id, RemoteWorkItemStatus.Ready, RemoteWorkItemStatus.Running), Times.Once);
    }

    [Fact]
    public async Task Notifies_signalr_when_resuming_waiting_for_ild_item()
    {
        var waiting = Item(Guid.NewGuid().ToString(), RemoteWorkItemStatus.WaitingForIld);

        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemotePollResponse { ActiveItems = new[] { waiting } });
        client.Setup(c => c.TransitionAsync(Opts, waiting.Id,
                It.Is<RemoteTransitionRequest>(r => r.TargetStatus == RemoteWorkItemStatus.Running),
                It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemoteTransitionResponse { Success = true, ActualStatus = RemoteWorkItemStatus.Running });

        var engine = new Mock<ILoopEngine>();
        var resolver = new Mock<ILoopTemplateResolver>();

        var notifier = new Mock<IWorkItemNotifier>();
        var runStore = NoLiveRunsMock();
        runStore.Setup(s => s.GetActiveByWorkItemAsync(waiting.Id))
                .ReturnsAsync(new LoopRun { Id = Guid.NewGuid(), WorkItemId = waiting.Id, Status = LoopRunStatus.Running });
        var sut = new RemoteWorkItemCoordinator(
            client.Object, resolver.Object, engine.Object, runStore.Object, TestActors.Instance,
            workItemNotifier: notifier.Object);

        await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);

        notifier.Verify(n => n.WorkItemStateChangedAsync(
            waiting.Id, RemoteWorkItemStatus.WaitingForIld, RemoteWorkItemStatus.Running), Times.Once);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task Recovers_a_run_whose_item_was_taken_back_only_when_it_was_cut_off(bool driven, bool atCapacityGate, bool recovered)
    {
        var run = new LoopRun { Id = Guid.NewGuid(), WorkItemId = NewId(), Status = LoopRunStatus.Running };
        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemotePollResponse());
        var runStore = NoLiveRunsMock();
        runStore.Setup(s => s.GetByIdAsync(run.Id)).ReturnsAsync(run);
        // The capacity gate parks a run before any node of it is under way.
        runStore.Setup(s => s.GetRunningNodeIdAsync(run.Id)).ReturnsAsync(atCapacityGate ? null : Guid.NewGuid());
        var engine = new Mock<ILoopEngine>();
        engine.Setup(e => e.GetActiveRunIdsAsync()).ReturnsAsync(driven ? [run.Id] : []);
        var recovery = new Mock<IRecoveryManager>();
        var sut = new RemoteWorkItemCoordinator(client.Object, new Mock<ILoopTemplateResolver>().Object, engine.Object,
            runStore.Object, TestActors.Instance, claims: Claims(new ClaimSweep(true, [run.Id], [])), recovery: recovery.Object);

        await sut.RunPollCycleAsync(Opts, maxConcurrent: 1, claimReadyItems: false, ct: TestContext.Current.CancellationToken);

        recovery.Verify(r => r.RecoverRunAsync(run.Id), recovered ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task Takes_no_new_work_from_a_server_that_does_not_know_claims()
    {
        var ready = Item(NewId(), RemoteWorkItemStatus.Ready, "build");
        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemotePollResponse { ReadyItems = [ready] });
        var sut = new RemoteWorkItemCoordinator(client.Object, new Mock<ILoopTemplateResolver>().Object, new Mock<ILoopEngine>().Object,
            NoLiveRunsMock().Object, TestActors.Instance, claims: Claims(new ClaimSweep(false, [], [])));

        await sut.RunPollCycleAsync(Opts, maxConcurrent: 1, ct: TestContext.Current.CancellationToken);
        var byHand = await sut.StartIgnoringRepositoryLimitAsync(Opts, ready.Id, 1, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(HandStartResult.ServerTooOld, byHand);
        client.Verify(c => c.TransitionAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<string>(), It.IsAny<RemoteTransitionRequest>(),
            It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static IWorkItemClaims Claims(ClaimSweep sweep)
    {
        var claims = new Mock<IWorkItemClaims>();
        claims.Setup(c => c.SettleAllAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(sweep);
        return claims.Object;
    }

    [Fact]
    public async Task Does_not_claim_ready_items_when_paused()
    {
        var ready = Item(Guid.NewGuid().ToString(), RemoteWorkItemStatus.Ready, "build");

        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemotePollResponse { ReadyItems = new[] { ready } });

        var engine = new Mock<ILoopEngine>();
        var resolver = new Mock<ILoopTemplateResolver>();
        resolver.Setup(r => r.Resolve(It.IsAny<IReadOnlyList<string>>()))
                .Returns(new LoopTemplateResolution(LoopTemplateResolutionKind.Single, Guid.NewGuid(), Array.Empty<string>()));

        var sut = new RemoteWorkItemCoordinator(client.Object, resolver.Object, engine.Object, NoLiveRuns(), TestActors.Instance);
        var result = await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, claimReadyItems: false, ct: TestContext.Current.CancellationToken);

        Assert.Empty(result.Claimed);
        // Nothing should have been transitioned (no claim, no escalation) and no
        // run started — Ready items are left untouched for a human to promote.
        client.Verify(c => c.TransitionAsync(Opts, It.IsAny<string>(), It.IsAny<RemoteTransitionRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()), Times.Never);
        engine.Verify(e => e.StartRunAsync(It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task When_paused_still_resumes_waiting_for_ild_and_closes_finished_runs()
    {
        // Everything except Ready→Running auto-promotion must keep working while
        // paused: a parked WaitingForIld run still resumes, a run behind an item
        // the server has finished is still closed, and a Ready item is left
        // untouched. Pause suppresses auto-promotion, not housekeeping — a
        // paused board that stopped releasing slots would come back from the
        // pause already stuck.
        var waiting = Item(NewId(), RemoteWorkItemStatus.WaitingForIld);
        var done = Item(NewId(), RemoteWorkItemStatus.Done);
        var ready = Item(NewId(), RemoteWorkItemStatus.Ready, "build");

        var (client, heartbeats) = ScriptedClient(new RemotePollResponse
        {
            ActiveItems = new[] { waiting, done },
            ReadyItems = new[] { ready },
        });

        // Both runs are alive going in; the Done item's is the one this pass
        // has to close.
        var activeRuns = NoActiveRuns();
        activeRuns.Add(waiting.Id);
        activeRuns.Add(done.Id);
        var doneRun = new LoopRun { Id = Guid.NewGuid(), WorkItemId = done.Id, Status = LoopRunStatus.WaitingHuman };
        var runStore = RunStoreWithActive(activeRuns);
        runStore.Setup(s => s.GetActiveByWorkItemAsync(done.Id)).ReturnsAsync(doneRun);
        runStore.Setup(s => s.GetActiveByWorkItemAsync(waiting.Id))
                .ReturnsAsync(new LoopRun { Id = Guid.NewGuid(), WorkItemId = waiting.Id, Status = LoopRunStatus.Running });
        var engine = new Mock<ILoopEngine>();

        var result = await Coordinator(client, runStore, engine)
            .RunPollCycleAsync(Opts, maxConcurrent: 5, claimReadyItems: false, ct: TestContext.Current.CancellationToken);

        Assert.Single(result.Resumed);
        Assert.Empty(result.Claimed);
        engine.Verify(e => e.StopRunAsync(doneRun.Id, It.IsAny<string>(), It.IsAny<Guid?>()), Times.Once);
        Assert.DoesNotContain(done.Id, result.SlotHolders);
        // The heartbeat is the derived set and nothing else — the two live runs
        // going in, never the Ready item the pause left alone.
        Assert.Equal(
            new[] { waiting.Id, done.Id }.OrderBy(x => x, StringComparer.Ordinal),
            heartbeats[0].OrderBy(x => x, StringComparer.Ordinal));
        // The Ready item was never claimed, but the WaitingForIld resume still fired.
        client.Verify(c => c.TransitionAsync(Opts, ready.Id, It.IsAny<RemoteTransitionRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Does_not_notify_when_claim_fails()
    {
        var ready = Item(Guid.NewGuid().ToString(), RemoteWorkItemStatus.Ready, "build");

        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemotePollResponse { ReadyItems = new[] { ready } });
        client.Setup(c => c.TransitionAsync(Opts, ready.Id, It.IsAny<RemoteTransitionRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemoteTransitionResponse { Success = false, ActualStatus = RemoteWorkItemStatus.Ready });

        var engine = new Mock<ILoopEngine>();
        var resolver = new Mock<ILoopTemplateResolver>();
        resolver.Setup(r => r.Resolve(It.IsAny<IReadOnlyList<string>>()))
                .Returns(new LoopTemplateResolution(LoopTemplateResolutionKind.Single, Guid.NewGuid(), Array.Empty<string>()));

        var notifier = new Mock<IWorkItemNotifier>();
        var sut = new RemoteWorkItemCoordinator(
            client.Object, resolver.Object, engine.Object, NoLiveRuns(), TestActors.Instance,
            workItemNotifier: notifier.Object);

        await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);

        notifier.Verify(n => n.WorkItemStateChangedAsync(
            It.IsAny<string>(), It.IsAny<RemoteWorkItemStatus>(), It.IsAny<RemoteWorkItemStatus>()), Times.Never);
    }

    // ---- WI-165: a slot must be released when the run behind it ends --------
    //
    // The active set is both the concurrency gate and the heartbeat list. The
    // only in-pass release path filters on Status == Done, but the server
    // echoes every heartbeated id back with its *real* status — so a run that
    // ends with its item in Backlog / Ready / WorkQueue keeps its slot for the
    // lifetime of the process. Five of those take effective concurrency to
    // zero, silently, with a restart as the only recovery.
    //
    // These tests drive whole poll passes (claim, then observe what the server
    // reports next pass) instead of poking the tracker, so they describe
    // observable behaviour and survive Add/Remove being retired in favour of
    // an active set derived from live LoopRuns.

    private static string NewId() => Guid.NewGuid().ToString();

    /// <summary>
    /// A client that serves <paramref name="passes"/> to successive PollAsync
    /// calls (the last one repeats), records the heartbeat list it was handed
    /// on each call, and accepts every transition.
    /// </summary>
    private static (Mock<IWorkItemServerClient> Client, List<IReadOnlyList<string>> Heartbeats) ScriptedClient(
        params RemotePollResponse[] passes)
    {
        var heartbeats = new List<IReadOnlyList<string>>();
        var queue = new Queue<RemotePollResponse>(passes);

        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .Callback<WorkItemServerOptions, IReadOnlyList<string>, WorkItemActor, CancellationToken>(
                  (_, ids, _, _) => heartbeats.Add(ids.ToList()))
              .ReturnsAsync(() => queue.Count > 1 ? queue.Dequeue() : queue.Peek());
        client.Setup(c => c.TransitionAsync(Opts, It.IsAny<string>(), It.IsAny<RemoteTransitionRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync((WorkItemServerOptions _, string _, RemoteTransitionRequest r, WorkItemActor _, CancellationToken _) =>
                  new RemoteTransitionResponse { Success = true, ActualStatus = r.TargetStatus });

        return (client, heartbeats);
    }

    private static Mock<ILoopTemplateResolver> SingleTemplateResolver()
    {
        var resolver = new Mock<ILoopTemplateResolver>();
        resolver.Setup(r => r.Resolve(It.IsAny<IReadOnlyList<string>>()))
                .Returns(new LoopTemplateResolution(LoopTemplateResolutionKind.Single, Guid.NewGuid(), Array.Empty<string>()));
        return resolver;
    }

    /// <summary>
    /// A run store whose Active Work Item Set is read live from
    /// <paramref name="active"/> on every call, so a test can move runs in and
    /// out between passes exactly as the engine would. Listed means "this item
    /// has a run the engine still considers alive"; anything not listed has
    /// terminated locally and must not hold a slot. Which run statuses count as
    /// alive is the store's business, and is pinned in
    /// <see cref="ILD.Tests.LoopRunStoreActiveWorkItemIdsTests"/>.
    /// </summary>
    private static Mock<ILoopRunStore> RunStoreWithActive(List<string> active)
    {
        var store = new Mock<ILoopRunStore>();
        store.Setup(s => s.GetActiveWorkItemIdsAsync()).ReturnsAsync(() => active.ToList());
        return store;
    }

    private static List<string> NoActiveRuns() => new();

    private static RemoteWorkItemCoordinator Coordinator(
        Mock<IWorkItemServerClient> client, Mock<ILoopRunStore> runStore, Mock<ILoopEngine>? engine = null) =>
        new(client.Object, SingleTemplateResolver().Object, (engine ?? new Mock<ILoopEngine>()).Object,
            runStore.Object, TestActors.Instance);

    [Fact]
    public async Task Claims_a_ready_item_after_earlier_claims_terminated_outside_done()
    {
        // Five items are claimed, filling maxConcurrent. Their runs then end
        // without the items reaching Done — the server reports them as
        // Backlog / Ready / WorkQueue. No local run survives, so all five
        // slots are free and the next Ready item must be claimed.
        var leakedIds = Enumerable.Range(0, 5).Select(_ => NewId()).ToArray();
        var leakedStatuses = new[]
        {
            RemoteWorkItemStatus.Backlog,
            RemoteWorkItemStatus.Ready,
            RemoteWorkItemStatus.WorkQueue,
            RemoteWorkItemStatus.Backlog,
            RemoteWorkItemStatus.WorkQueue,
        };
        var fresh = Item(NewId(), RemoteWorkItemStatus.Ready, "build");

        var (client, _) = ScriptedClient(
            new RemotePollResponse
            {
                ReadyItems = leakedIds.Select(id => Item(id, RemoteWorkItemStatus.Ready, "build")).ToArray(),
            },
            new RemotePollResponse
            {
                // WorkItemService.PollAsync echoes back every heartbeated id
                // with whatever status it actually holds.
                ActiveItems = leakedIds.Select((id, i) => Item(id, leakedStatuses[i])).ToArray(),
                ReadyItems = new[] { fresh },
            });

        // All five runs are created during the first pass and are terminal
        // again before the second, so the store never reports one as active.
        var sut = Coordinator(client, RunStoreWithActive(NoActiveRuns()));

        var first = await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);
        var second = await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);

        // The five claims land in one pass, so the cap has to count claims
        // made during the pass, not just the set it started with.
        Assert.Equal(5, first.Claimed.Count);
        Assert.Contains(fresh.Id, second.Claimed.Select(c => c.Id));
    }

    [Fact]
    public async Task Reclaims_an_item_whose_own_previous_run_ended_back_in_ready()
    {
        // The #159 self-block. The item is claimed, its run finishes without
        // the item reaching Done, and the server puts it back in Ready — so it
        // returns in ActiveItems (the heartbeat echo) *and* in ReadyItems. The
        // only thing between it and a fresh run is the slot its own dead run
        // still occupies.
        var id = NewId();

        var (client, _) = ScriptedClient(
            new RemotePollResponse { ReadyItems = new[] { Item(id, RemoteWorkItemStatus.Ready, "build") } },
            new RemotePollResponse
            {
                ActiveItems = new[] { Item(id, RemoteWorkItemStatus.Ready) },
                ReadyItems = new[] { Item(id, RemoteWorkItemStatus.Ready, "build") },
            });

        // The run created by the first pass is terminal before the second.
        var sut = Coordinator(client, RunStoreWithActive(NoActiveRuns()));

        var first = await sut.RunPollCycleAsync(Opts, maxConcurrent: 1, ct: TestContext.Current.CancellationToken);
        var second = await sut.RunPollCycleAsync(Opts, maxConcurrent: 1, ct: TestContext.Current.CancellationToken);

        Assert.Single(first.Claimed);
        Assert.Single(second.Claimed);
        Assert.Equal(id, second.Claimed[0].Id);
    }

    [Fact]
    public async Task Human_parked_items_keep_their_slots_and_keep_being_heartbeated()
    {
        // The other side of the fix: HumanFeedback / WaitingForIld items are
        // genuinely active — their runs are parked at a gate, not dead. They
        // must keep occupying a slot AND keep appearing in the heartbeat: the
        // heartbeat is what the server's ReclaimStaleAsync keys off, so
        // dropping them hands the item to a second concurrent run. Asserting
        // only the slot count would miss that half.
        var parked = NewId();
        var waiting = NewId();
        var fresh = Item(NewId(), RemoteWorkItemStatus.Ready, "build");

        var (client, heartbeats) = ScriptedClient(
            new RemotePollResponse
            {
                ReadyItems = new[]
                {
                    Item(parked, RemoteWorkItemStatus.Ready, "build"),
                    Item(waiting, RemoteWorkItemStatus.Ready, "build"),
                },
            },
            new RemotePollResponse
            {
                ActiveItems = new[]
                {
                    Item(parked, RemoteWorkItemStatus.HumanFeedback),
                    Item(waiting, RemoteWorkItemStatus.WaitingForIld),
                },
                ReadyItems = new[] { fresh },
            });

        var activeRuns = NoActiveRuns();
        var sut = Coordinator(client, RunStoreWithActive(activeRuns));

        var first = await sut.RunPollCycleAsync(Opts, maxConcurrent: 2, ct: TestContext.Current.CancellationToken);

        // Both claims produced a run, and both parked at their human gate.
        activeRuns.Add(parked);
        activeRuns.Add(waiting);

        var second = await sut.RunPollCycleAsync(Opts, maxConcurrent: 2, ct: TestContext.Current.CancellationToken);

        Assert.Equal(2, first.Claimed.Count);
        Assert.Empty(second.Claimed);
        Assert.Equal(
            new[] { parked, waiting }.OrderBy(x => x, StringComparer.Ordinal),
            heartbeats[1].OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Logs_the_ids_holding_the_slots_when_a_pass_is_blocked_by_the_cap()
    {
        // A pass that sees Ready work but has no room must report that, and name
        // the ids holding the slots. Without it a leaked slot looks exactly like
        // an idle board — the reason this bug took an hour to find. The pass
        // reports; CapStallReporter decides how often to say it out loud (see
        // CapStallReporterTests), so this asserts the reported facts rather
        // than a log string.
        var busy = NewId();
        var fresh = Item(NewId(), RemoteWorkItemStatus.Ready, "build");

        var (client, _) = ScriptedClient(
            new RemotePollResponse { ReadyItems = new[] { Item(busy, RemoteWorkItemStatus.Ready, "build") } },
            new RemotePollResponse
            {
                ActiveItems = new[] { Item(busy, RemoteWorkItemStatus.Running) },
                ReadyItems = new[] { fresh },
            });

        var activeRuns = NoActiveRuns();
        var sut = Coordinator(client, RunStoreWithActive(activeRuns));

        var first = await sut.RunPollCycleAsync(Opts, maxConcurrent: 1, ct: TestContext.Current.CancellationToken);
        // The claim started a run, and it is still going.
        activeRuns.Add(busy);

        var second = await sut.RunPollCycleAsync(Opts, maxConcurrent: 1, ct: TestContext.Current.CancellationToken);

        // The first pass had room, so it was not blocked by anything.
        Assert.False(first.BlockedByCap);
        // Legitimately at the cap — the run really is alive.
        Assert.Empty(second.Claimed);
        Assert.True(second.BlockedByCap);
        Assert.Contains(busy, second.SlotHolders);
    }

    [Fact]
    public async Task Frees_the_slot_of_an_item_the_server_reports_done_and_closes_its_run()
    {
        // A run parked at a human gate does not end when someone marks its item
        // Done — nothing local is watching for that. Left alive it would sit in
        // the derived set forever, heartbeated and holding a slot, which is the
        // leak this work item exists to remove, arriving through another door.
        var finished = NewId();
        var fresh = Item(NewId(), RemoteWorkItemStatus.Ready, "build");

        var (client, heartbeats) = ScriptedClient(new RemotePollResponse
        {
            ActiveItems = new[] { Item(finished, RemoteWorkItemStatus.Done) },
            ReadyItems = new[] { fresh },
        });

        var parkedRun = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = finished, Status = LoopRunStatus.WaitingHuman,
        };
        var runStore = RunStoreWithActive(new List<string> { finished });
        runStore.Setup(s => s.GetActiveByWorkItemAsync(finished)).ReturnsAsync(parkedRun);

        var engine = new Mock<ILoopEngine>();

        var result = await Coordinator(client, runStore, engine).RunPollCycleAsync(Opts, maxConcurrent: 1, ct: TestContext.Current.CancellationToken);

        // Its slot came back inside the same pass, so the Ready item got in.
        Assert.False(result.BlockedByCap);
        Assert.DoesNotContain(finished, result.SlotHolders);
        Assert.Contains(fresh.Id, result.Claimed.Select(c => c.Id));
        // And the run behind it is closed, so it is gone from the next pass's
        // set too rather than coming back as an immortal WaitingHuman row.
        engine.Verify(e => e.StopRunAsync(parkedRun.Id, It.IsAny<string>(), It.IsAny<Guid?>()), Times.Once);
        // It was still heartbeated on the way in — the pass reacts to what the
        // poll told it, it cannot know in advance.
        Assert.Equal(new[] { finished }, heartbeats[0]);
    }

    [Fact]
    public async Task Keeps_the_slot_when_closing_a_finished_item_s_run_fails()
    {
        // The run is only over once the write says so. Releasing the slot on
        // the strength of an attempt would let a failed write hand this pass a
        // slot whose run is still alive, and the pass would claim past the cap
        // — the same over-subscription from the other direction.
        var finished = NewId();
        var fresh = Item(NewId(), RemoteWorkItemStatus.Ready, "build");

        var (client, _) = ScriptedClient(new RemotePollResponse
        {
            ActiveItems = new[] { Item(finished, RemoteWorkItemStatus.Done) },
            ReadyItems = new[] { fresh },
        });

        var liveRun = new LoopRun { Id = Guid.NewGuid(), WorkItemId = finished, Status = LoopRunStatus.Running };
        var runStore = RunStoreWithActive(new List<string> { finished });
        runStore.Setup(s => s.GetActiveByWorkItemAsync(finished)).ReturnsAsync(liveRun);
        var engine = new Mock<ILoopEngine>();
        engine.Setup(e => e.StopRunAsync(liveRun.Id, It.IsAny<string>(), It.IsAny<Guid?>()))
              .ThrowsAsync(new InvalidOperationException("database unavailable"));

        var result = await Coordinator(client, runStore, engine).RunPollCycleAsync(Opts, maxConcurrent: 1, ct: TestContext.Current.CancellationToken);

        Assert.Contains(finished, result.SlotHolders);
        Assert.Empty(result.Claimed);
        Assert.True(result.BlockedByCap);
    }

    [Fact]
    public async Task Frees_the_slot_within_the_pass_when_a_claimed_item_fails_to_start()
    {
        // The unwind is the one path that hands a slot back mid-pass, and with
        // the ledger now local to the pass that release is what lets the next
        // Ready item in. maxConcurrent 1 makes the second claim impossible
        // unless the first item really did give its slot up.
        var doomed = Item(NewId(), RemoteWorkItemStatus.Ready, "build");
        var next = Item(NewId(), RemoteWorkItemStatus.Ready, "build");

        var (client, _) = ScriptedClient(new RemotePollResponse { ReadyItems = new[] { doomed, next } });

        var engine = new Mock<ILoopEngine>();
        engine.Setup(e => e.StartRunAsync(doomed.Id, It.IsAny<long?>(), It.IsAny<CancellationToken>()))
              .ThrowsAsync(new InvalidOperationException("no start node"));

        var runs = RunStoreWithActive(NoActiveRuns());
        var sut = Coordinator(client, runs, engine: engine);
        var result = await sut.RunPollCycleAsync(Opts, maxConcurrent: 1, ct: TestContext.Current.CancellationToken);

        Assert.Equal(doomed.Id, Assert.Single(result.EscalatedToHumanFeedback).Id);
        Assert.Contains(next.Id, result.Claimed.Select(c => c.Id));
        // Handed back for review rather than left Running with no driver.
        client.Verify(c => c.TransitionAsync(Opts, doomed.Id,
            It.Is<RemoteTransitionRequest>(r => r.TargetStatus == RemoteWorkItemStatus.HumanFeedback),
            It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()), Times.Once);
        runs.Verify(s => s.SetWorkItemStatusReasonAsync(doomed.Id, "Failed to start run: no start node"), Times.Once);
    }

    [Fact]
    public async Task Failed_start_escalation_releases_slot_but_does_not_report_a_transition()
    {
        var doomed = Item(NewId(), RemoteWorkItemStatus.Ready, "build");
        var next = Item(NewId(), RemoteWorkItemStatus.Ready, "build");
        var (client, _) = ScriptedClient(new RemotePollResponse { ReadyItems = new[] { doomed, next } });
        client.Setup(c => c.TransitionAsync(Opts, doomed.Id,
                It.Is<RemoteTransitionRequest>(r => r.TargetStatus == RemoteWorkItemStatus.HumanFeedback),
                It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemoteTransitionResponse { Success = false, ActualStatus = RemoteWorkItemStatus.Running });
        var engine = new Mock<ILoopEngine>();
        engine.Setup(e => e.StartRunAsync(doomed.Id, It.IsAny<long?>(), It.IsAny<CancellationToken>()))
              .ThrowsAsync(new InvalidOperationException("no start node"));
        var runs = RunStoreWithActive(NoActiveRuns());
        var notifier = new Mock<IWorkItemNotifier>();
        var sut = new RemoteWorkItemCoordinator(client.Object, SingleTemplateResolver().Object, engine.Object,
            runs.Object, TestActors.Instance, workItemNotifier: notifier.Object);

        var result = await sut.RunPollCycleAsync(Opts, maxConcurrent: 1, ct: TestContext.Current.CancellationToken);

        Assert.Empty(result.EscalatedToHumanFeedback);
        Assert.DoesNotContain(doomed.Id, result.SlotHolders);
        Assert.Contains(next.Id, result.Claimed.Select(c => c.Id));
        runs.Verify(s => s.SetWorkItemStatusReasonAsync(doomed.Id, It.IsAny<string>()), Times.Never);
        notifier.Verify(n => n.WorkItemStateChangedAsync(doomed.Id,
            RemoteWorkItemStatus.Running, RemoteWorkItemStatus.HumanFeedback), Times.Never);
    }

    [Fact]
    public async Task Full_slots_are_not_reported_as_blocked_when_there_is_no_ready_work()
    {
        // Slots can be full with nothing waiting on them. That is not a stall,
        // and reporting it as one would have the scheduler announce a healthy
        // board every pass — 5s apart in grace mode.
        var busy = NewId();

        var (client, _) = ScriptedClient(new RemotePollResponse
        {
            ActiveItems = new[] { Item(busy, RemoteWorkItemStatus.Running) },
        });

        var activeRuns = NoActiveRuns();
        activeRuns.Add(busy);

        var result = await Coordinator(client, RunStoreWithActive(activeRuns))
            .RunPollCycleAsync(Opts, maxConcurrent: 1, ct: TestContext.Current.CancellationToken);

        Assert.False(result.BlockedByCap);
        // The slot is still held, though — the ledger is reported either way.
        Assert.Equal(new[] { busy }, result.SlotHolders);
    }

    // ---- Resume gating vs. provider tags and the work item's override ------
    //
    // The resume gate must peek the capacity of the provider the AI node will
    // ACTUALLY run against — the tag's holder or the default, then the work
    // item's override — exactly as AINodeExecutor resolves it. Gating on any
    // other provider both strands items (their real provider is idle) and
    // pointlessly resumes them (their real provider is full, so the executor
    // immediately parks them again).

    /// <summary>
    /// A coordinator whose single WaitingForIld item has a run parked on an AI
    /// node with <paramref name="nodeConfig"/>; the item carries the override
    /// the server reported, and providers come from <paramref name="providerStore"/>.
    /// </summary>
    private static (RemoteWorkItemCoordinator Sut, RemoteWorkItem Waiting) BuildResumeGate(
        string? nodeConfig,
        RemoteAiProviderOverrideMode overrideMode,
        Guid? overrideId,
        IAiProviderConcurrencyTracker concurrency,
        IProviderStore providerStore)
    {
        var waiting = new RemoteWorkItem
        {
            Id = Guid.NewGuid().ToString(),
            Title = "w",
            Status = RemoteWorkItemStatus.WaitingForIld,
            AiProviderOverride = overrideMode,
            AiProviderOverrideId = overrideId,
        };

        var versionId = Guid.NewGuid();
        var node = new LoopNode
        {
            Id = Guid.NewGuid(), LoopTemplateVersionId = versionId,
            NodeType = NodeType.AI, Label = "ai", Config = nodeConfig,
        };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = waiting.Id,
            LoopTemplateVersionId = versionId, CurrentNodeId = node.Id,
        };

        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemotePollResponse { ActiveItems = new[] { waiting } });
        client.Setup(c => c.TransitionAsync(Opts, waiting.Id,
                It.Is<RemoteTransitionRequest>(r => r.TargetStatus == RemoteWorkItemStatus.Running),
                It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemoteTransitionResponse { Success = true, ActualStatus = RemoteWorkItemStatus.Running });

        var runStore = new Mock<ILoopRunStore>();
        runStore.Setup(s => s.GetActiveByWorkItemAsync(waiting.Id)).ReturnsAsync(run);
        runStore.Setup(s => s.GetNodesForVersionAsync(versionId))
                .ReturnsAsync(new[] { node });
        // Unstubbed, Moq hands back null here rather than an empty list, which
        // blows up any caller that reads the active set. These cases are about
        // the resume gate, not concurrency, so keep the set empty.
        runStore.Setup(s => s.GetActiveWorkItemIdsAsync()).ReturnsAsync(Array.Empty<string>());

        var sut = new RemoteWorkItemCoordinator(
            client.Object, new Mock<ILoopTemplateResolver>().Object, new Mock<ILoopEngine>().Object,
            runStore.Object, TestActors.Instance, providerStore: providerStore, aiTracker: concurrency);

        return (sut, waiting);
    }

    [Theory]
    [MemberData(nameof(AiNodeProviderResolutionScenarios.WiringCases), MemberType = typeof(AiNodeProviderResolutionScenarios))]
    public async Task Resume_gates_on_exactly_the_provider_the_executor_runs_on(
        string nodeConfig, RemoteAiProviderOverrideMode mode, bool overrideTargetSet, string expected)
    {
        using var db = new TestDb();
        var seeded = await AiNodeProviderResolutionScenarios.SeedAsync(db.Providers);
        var config = seeded.Expand(nodeConfig);
        var overrideId = overrideTargetSet ? seeded.Bravo.Id : (Guid?)null;
        var target = seeded.ByName(expected);

        // Only the provider the node runs on is full: the run must stay parked.
        var targetFull = new AiProviderConcurrencyTracker();
        Assert.True(targetFull.TryEnter(target.Slot()));
        var (blocked, _) = BuildResumeGate(config, mode, overrideId, targetFull, db.Providers);
        Assert.Empty((await blocked.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken)).Resumed);

        // Every other provider is full but that one is idle: the run resumes.
        var othersFull = new AiProviderConcurrencyTracker();
        foreach (var other in seeded.All.Where(p => p.Id != target.Id))
            Assert.True(othersFull.TryEnter(other.Slot()));
        var (free, _) = BuildResumeGate(config, mode, overrideId, othersFull, db.Providers);
        Assert.Single((await free.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken)).Resumed);
    }

    [Theory]
    [MemberData(nameof(AiNodeProviderResolutionScenarios.NoDefaultWiringCases), MemberType = typeof(AiNodeProviderResolutionScenarios))]
    public async Task With_no_default_provider_resume_gates_on_the_provider_the_executor_runs_on(
        string nodeConfig, RemoteAiProviderOverrideMode mode, bool overrideTargetSet, string expected)
    {
        using var db = new TestDb();
        var seeded = await AiNodeProviderResolutionScenarios.SeedAsync(db.Providers, withDefault: false);
        var overrideId = overrideTargetSet ? seeded.Bravo.Id : (Guid?)null;
        var target = seeded.ByName(expected);

        var targetFull = new AiProviderConcurrencyTracker();
        Assert.True(targetFull.TryEnter(target.Slot()));
        var (blocked, _) = BuildResumeGate(nodeConfig, mode, overrideId, targetFull, db.Providers);
        Assert.Empty((await blocked.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken)).Resumed);

        var othersFull = new AiProviderConcurrencyTracker();
        foreach (var other in seeded.All.Where(p => p.Id != target.Id))
            Assert.True(othersFull.TryEnter(other.Slot()));
        var (free, _) = BuildResumeGate(nodeConfig, mode, overrideId, othersFull, db.Providers);
        Assert.Single((await free.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken)).Resumed);
    }

    [Theory]
    [MemberData(nameof(AiNodeProviderResolutionScenarios.LimitCases), MemberType = typeof(AiNodeProviderResolutionScenarios))]
    public async Task Resume_waits_on_either_limit_exactly_when_the_executor_does(
        int providerLimit, int? agentLimit, int siblingRunning, int ownRunning, bool waits)
    {
        using var db = new TestDb();
        var tracker = await AiNodeProviderResolutionScenarios.SeedLimitsAsync(db.Providers, providerLimit, agentLimit, siblingRunning, ownRunning);
        var (sut, _) = BuildResumeGate("{}", RemoteAiProviderOverrideMode.None, null, tracker, db.Providers);

        var result = await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);

        Assert.Equal(waits ? 0 : 1, result.Resumed.Count());
    }

    [Fact]
    public async Task With_no_default_provider_and_nothing_resolvable_the_run_resumes_so_the_executor_reports_it()
    {
        using var db = new TestDb();
        var seeded = await AiNodeProviderResolutionScenarios.SeedAsync(db.Providers, withDefault: false);
        var allFull = new AiProviderConcurrencyTracker();
        foreach (var p in seeded.All)
            Assert.True(allFull.TryEnter(p.Slot()));

        var (sut, _) = BuildResumeGate(
            @"{""aiProviderTag"":""Nightly""}", RemoteAiProviderOverrideMode.None, null, allFull, db.Providers);

        Assert.Single((await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken)).Resumed);
    }

    [Fact]
    public async Task Resumes_when_the_override_target_has_unlimited_parallelism()
    {
        // Parallelism 0 means unlimited: the target never blocks, however many
        // runs are already on it. A fix must not treat 0 as "no slots".
        using var db = new TestDb();
        var tagged = new AiProvider { Id = Guid.NewGuid(), Name = "A", Type = "claude", Model = "m", Parallelism = 1 };
        var unlimited = new AiProvider { Id = Guid.NewGuid(), Name = "B", Type = "claude", Model = "m", Parallelism = 0 };
        await db.Providers.CreateWithAgentAsync(tagged, ["QA"]);
        await db.Providers.CreateWithAgentAsync(unlimited);
        var tracker = new AiProviderConcurrencyTracker();
        Assert.True(tracker.TryEnter(tagged.Slot()));
        for (var i = 0; i < 5; i++) tracker.TryEnter(unlimited.Slot());

        var (sut, _) = BuildResumeGate(
            @"{""aiProviderTag"":""QA""}",
            RemoteAiProviderOverrideMode.OverrideAll, unlimited.Id,
            tracker, db.Providers);

        var result = await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);

        Assert.Single(result.Resumed);
    }

    [Fact]
    public async Task An_item_another_instance_claimed_first_takes_its_repository_slot()
    {
        var repository = new Repository { Id = Guid.NewGuid(), Name = "repo", CloneUrl = "https://example.com/repo.git", Parallelism = 1 };
        var lost = Item("lost", RemoteWorkItemStatus.Ready, "build");
        var next = Item("next", RemoteWorkItemStatus.Ready, "build");
        lost.RepositoryId = next.RepositoryId = repository.Id;

        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemotePollResponse { ReadyItems = new[] { lost, next } });
        client.Setup(c => c.ListAsync(Opts, It.IsAny<RemoteWorkItemStatus?>(), null, It.IsAny<CancellationToken>()))
              .ReturnsAsync(Array.Empty<RemoteWorkItem>());
        client.Setup(c => c.TransitionAsync(Opts, lost.Id, It.IsAny<RemoteTransitionRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new RemoteTransitionResponse { Success = false, ActualStatus = RemoteWorkItemStatus.Running, Reason = "Already claimed" });
        var providers = new Mock<IProviderStore>();
        providers.Setup(p => p.GetRepositoryByIdAsync(repository.Id)).ReturnsAsync(repository);
        var resolver = new Mock<ILoopTemplateResolver>();
        resolver.Setup(r => r.Resolve(It.IsAny<IReadOnlyList<string>>()))
                .Returns(new LoopTemplateResolution(LoopTemplateResolutionKind.Single, Guid.NewGuid(), Array.Empty<string>()));

        var sut = new RemoteWorkItemCoordinator(client.Object, resolver.Object, new Mock<ILoopEngine>().Object, NoLiveRuns(),
            TestActors.Instance, providerStore: providers.Object);
        var result = await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);

        Assert.Empty(result.Claimed);
        Assert.Equal(new[] { next.Id }, result.HeldByRepositoryLimit.Select(w => w.Id));
        client.Verify(c => c.TransitionAsync(Opts, next.Id, It.IsAny<RemoteTransitionRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_held_item_that_left_ready_before_the_next_pass_is_not_announced_as_ready()
    {
        var repository = new Repository { Id = Guid.NewGuid(), Name = "repo", CloneUrl = "https://example.com/repo.git", Parallelism = 1 };
        var busy = Item("busy", RemoteWorkItemStatus.Running, "build");
        var held = Item("held", RemoteWorkItemStatus.Ready, "build");
        var other = Item("other", RemoteWorkItemStatus.Ready, "build");
        busy.RepositoryId = held.RepositoryId = other.RepositoryId = repository.Id;

        var ready = new[] { held, other };
        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.PollAsync(Opts, It.IsAny<IReadOnlyList<string>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(() => new RemotePollResponse { ReadyItems = ready });
        client.Setup(c => c.ListAsync(Opts, RemoteWorkItemStatus.Running, null, It.IsAny<CancellationToken>()))
              .ReturnsAsync(new[] { busy });
        client.Setup(c => c.ListAsync(Opts, It.Is<RemoteWorkItemStatus?>(s => s != RemoteWorkItemStatus.Running), null, It.IsAny<CancellationToken>()))
              .ReturnsAsync(Array.Empty<RemoteWorkItem>());
        var providers = new Mock<IProviderStore>();
        providers.Setup(p => p.GetRepositoryByIdAsync(repository.Id)).ReturnsAsync(repository);
        var notifier = new Mock<IWorkItemNotifier>();

        var sut = new RemoteWorkItemCoordinator(client.Object, new Mock<ILoopTemplateResolver>().Object, new Mock<ILoopEngine>().Object,
            NoLiveRuns(), TestActors.Instance, providerStore: providers.Object, workItemNotifier: notifier.Object,
            repositoryHolds: new RepositoryParallelismHolds());
        await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);
        notifier.Verify(n => n.WorkItemStateChangedAsync(held.Id, RemoteWorkItemStatus.Ready, RemoteWorkItemStatus.Ready), Times.Once);

        // Someone moved it out of Ready; that move announced itself.
        ready = new[] { other };
        await sut.RunPollCycleAsync(Opts, maxConcurrent: 5, ct: TestContext.Current.CancellationToken);

        notifier.Verify(n => n.WorkItemStateChangedAsync(held.Id, RemoteWorkItemStatus.Ready, RemoteWorkItemStatus.Ready), Times.Once);
    }
}
