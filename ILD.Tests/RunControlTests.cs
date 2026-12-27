using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Core.Services.RunHosts;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>What a chat or a grant with control of work may do to a work item's run, and what it is refused (ADR-0050, ADR-0018).</summary>
public class RunControlTests
{
    private const string ItemId = "item-1";
    private static readonly WorkItemActor Grant = WorkItemActor.External("instance-user", "release grant", Guid.NewGuid());

    private sealed class World
    {
        public Mock<IWorkItemManager> WorkItems { get; } = new();
        public Mock<ILoopRunStore> Runs { get; } = new();
        public Mock<ILoopEngine> Engine { get; } = new();
        public Mock<IEventLogService> Events { get; } = new();
        public Mock<IRunHolders> Holders { get; } = new();
        public Mock<IRemoteWorkItemCoordinator> Coordinator { get; } = new();
        public Mock<IWorkItemScheduler> Scheduler { get; } = new();
        public RunControl Control { get; }

        public World(LoopRun? latest, bool itemExists = true)
        {
            WorkItems.Setup(w => w.GetWorkItemAsync(ItemId)).ReturnsAsync(itemExists ? new WorkItemView { Id = ItemId } : null);
            Runs.Setup(r => r.GetLatestByWorkItemAsync(ItemId)).ReturnsAsync(latest);
            var settings = new Mock<ISchedulerSettingsService>();
            settings.Setup(s => s.GetMaxConcurrentAsync(It.IsAny<CancellationToken>())).ReturnsAsync(3);
            var options = new Mock<IWorkItemServerOptionsResolver>();
            options.Setup(o => o.ResolveForWorkItemAsync(ItemId, It.IsAny<CancellationToken>())).ReturnsAsync(new WorkItemServerOptions());
            Control = new RunControl(WorkItems.Object, Runs.Object, Engine.Object, Events.Object, Holders.Object, Coordinator.Object,
                settings.Object, options.Object, Scheduler.Object, new BranchHolds(), NullLogger<RunControl>.Instance);
        }

        public void StartAnswers(HandStart result)
            => Coordinator.Setup(c => c.StartIgnoringRepositoryLimitAsync(It.IsAny<WorkItemServerOptions>(), ItemId, 3, It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(result);

        public void AssertNothingChanged()
        {
            Engine.VerifyNoOtherCalls();
            Events.VerifyNoOtherCalls();
            WorkItems.Verify(w => w.CleanupToBacklogAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>()), Times.Never);
        }
    }

    private static LoopRun Run(LoopRunStatus status = LoopRunStatus.Running, bool paused = false, bool halted = false, HaltReason? haltReason = null)
        => new()
        {
            Id = Guid.NewGuid(), WorkItemId = ItemId, Status = status, IsPaused = paused, IsHalted = halted, HaltReason = haltReason,
            AiTraversalCount = 25,
        };

    private static void AssertRefused(RunControlOutcome outcome, string error)
    {
        Assert.Equal(RunControlResult.Refused, outcome.Result);
        Assert.Equal(error, outcome.Error);
    }

    public static TheoryData<string> Acts => ["pause", "resume", "stop"];

    private static Task<RunControlOutcome> ActAsync(World world, string act, Guid runId) => act switch
    {
        "pause" => world.Control.PauseAsync(Grant, ItemId, runId),
        "resume" => world.Control.ResumeAsync(Grant, ItemId, runId),
        _ => world.Control.StopAsync(Grant, ItemId, runId),
    };

    [Theory, MemberData(nameof(Acts))]
    public async Task An_unknown_work_item_is_not_found(string act)
    {
        var world = new World(Run(), itemExists: false);

        Assert.Equal(RunControlResult.WorkItemNotFound, (await ActAsync(world, act, Guid.NewGuid())).Result);
        world.AssertNothingChanged();
    }

    [Theory, MemberData(nameof(Acts))]
    public async Task A_run_that_is_not_the_items_latest_is_refused(string act)
    {
        var world = new World(Run(paused: act == "resume"));

        AssertRefused(await ActAsync(world, act, Guid.NewGuid()), "That is not the item's current run.");
        world.AssertNothingChanged();
    }

    [Theory, MemberData(nameof(Acts))]
    public async Task An_item_without_a_run_is_refused(string act)
    {
        var world = new World(latest: null);

        AssertRefused(await ActAsync(world, act, Guid.NewGuid()), "That is not the item's current run.");
        world.AssertNothingChanged();
    }

    [Theory]
    [InlineData("pause", LoopRunStatus.Completed)]
    [InlineData("resume", LoopRunStatus.Failed)]
    [InlineData("stop", LoopRunStatus.Cancelled)]
    public async Task A_run_that_has_ended_is_refused(string act, LoopRunStatus ended)
    {
        var run = Run(ended, paused: true);
        var world = new World(run);

        AssertRefused(await ActAsync(world, act, run.Id), "The run has already ended.");
        world.AssertNothingChanged();
    }

    [Fact]
    public async Task Pausing_pauses_the_run_and_its_events_say_who()
    {
        var run = Run();
        var world = new World(run);

        Assert.Equal(RunControlOutcome.Done, await world.Control.PauseAsync(Grant, ItemId, run.Id));

        world.Engine.Verify(e => e.PauseRunAsync(run.Id), Times.Once);
        world.Events.Verify(e => e.AppendAsync(run.Id, EventType.RunPaused, $"Run paused by {Grant.Detail}", null, null, null), Times.Once);
    }

    [Fact]
    public async Task Pausing_a_paused_run_is_refused()
    {
        var run = Run(paused: true);
        var world = new World(run);

        AssertRefused(await world.Control.PauseAsync(Grant, ItemId, run.Id), "The run is already paused.");
        world.AssertNothingChanged();
    }

    [Theory]
    [InlineData(LoopRunStatus.Running)]
    [InlineData(LoopRunStatus.WaitingHuman)]
    public async Task Resuming_a_paused_run_resumes_it_and_its_events_say_who(LoopRunStatus status)
    {
        var run = Run(status, paused: true);
        var world = new World(run);

        Assert.Equal(RunControlOutcome.Done, await world.Control.ResumeAsync(Grant, ItemId, run.Id));

        world.Engine.Verify(e => e.ResumeRunAsync(run.Id), Times.Once);
        world.Events.Verify(e => e.AppendAsync(run.Id, EventType.RunResumed, $"Run resumed by {Grant.Detail}", null, null, null), Times.Once);
    }

    [Fact]
    public async Task A_chats_act_is_recorded_under_the_chats_name()
    {
        var run = Run();
        var world = new World(run);
        var chat = WorkItemActor.ChatControl("tester", "Release chat", Guid.NewGuid());

        await world.Control.PauseAsync(chat, ItemId, run.Id);

        world.Events.Verify(e => e.AppendAsync(run.Id, EventType.RunPaused, $"Run paused by {chat.Detail ?? chat.Username}", null, null, null), Times.Once);
    }

    [Fact]
    public async Task Resuming_a_run_that_is_not_paused_is_refused()
    {
        var run = Run();
        var world = new World(run);

        AssertRefused(await world.Control.ResumeAsync(Grant, ItemId, run.Id), "The run is not paused.");
        world.AssertNothingChanged();
    }

    [Fact]
    public async Task Resuming_a_run_that_waits_for_an_answer_is_refused()
    {
        var run = Run(LoopRunStatus.WaitingHuman);
        var world = new World(run);

        AssertRefused(await world.Control.ResumeAsync(Grant, ItemId, run.Id), "The run is waiting for a human answer; answer it instead.");
        world.AssertNothingChanged();
    }

    [Theory]
    [InlineData(HaltReason.Throttled)]
    [InlineData(HaltReason.Shutdown)]
    [InlineData(null)]
    public async Task Resuming_a_halted_run_is_the_operators(HaltReason? reason)
    {
        var run = Run(LoopRunStatus.WaitingHuman, paused: true, halted: true, haltReason: reason);
        var world = new World(run);

        AssertRefused(await world.Control.ResumeAsync(Grant, ItemId, run.Id), "The run is halted while it waits for a person; only the operator can resume it.");
        world.AssertNothingChanged();
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("stop")]
    public async Task A_run_parked_on_the_AI_step_limit_is_the_operators(string act)
    {
        var run = Run(LoopRunStatus.WaitingHuman, paused: true, halted: true, haltReason: HaltReason.MaxAiTraversals);
        var world = new World(run);

        AssertRefused(await ActAsync(world, act, run.Id), WorkItemManager.StepLimitReason(run));
        world.AssertNothingChanged();
    }

    [Fact]
    public async Task A_run_parked_on_the_AI_step_limit_can_still_be_paused()
    {
        var run = Run(LoopRunStatus.WaitingHuman, halted: true, haltReason: HaltReason.MaxAiTraversals);
        var world = new World(run);

        Assert.Equal(RunControlOutcome.Done, await world.Control.PauseAsync(Grant, ItemId, run.Id));
    }

    [Fact]
    public async Task Resuming_a_run_made_before_containers_can_never_work()
    {
        var run = Run(paused: true);
        run.WorktreePath = "/old/worktree";
        var world = new World(run);
        world.Holders.Setup(h => h.PredatesContainers("/old/worktree")).Returns(true);

        var outcome = await world.Control.ResumeAsync(Grant, ItemId, run.Id);

        Assert.Equal(RunControlResult.Invalid, outcome.Result);
        Assert.Equal(PredatesContainersException.Text, outcome.Error);
        world.AssertNothingChanged();
    }

    [Theory]
    [InlineData(LoopRunStatus.Running)]
    [InlineData(LoopRunStatus.WaitingHuman)]
    public async Task Stopping_abandons_the_item_under_the_actor(LoopRunStatus status)
    {
        var run = Run(status);
        var world = new World(run);
        world.WorkItems.Setup(w => w.CleanupToBacklogAsync(Grant, ItemId)).ReturnsAsync(true);

        Assert.Equal(RunControlOutcome.Done, await world.Control.StopAsync(Grant, ItemId, run.Id));

        world.WorkItems.Verify(w => w.CleanupToBacklogAsync(Grant, ItemId), Times.Once);
    }

    [Fact]
    public async Task Starting_starts_the_item_as_the_actor_and_wakes_the_scheduler()
    {
        var world = new World(latest: null);
        world.StartAnswers(HandStartResult.Started);

        Assert.Equal(RunControlOutcome.Done, await world.Control.StartAsync(Grant, ItemId, TestContext.Current.CancellationToken));

        world.Coordinator.Verify(c => c.StartIgnoringRepositoryLimitAsync(It.IsAny<WorkItemServerOptions>(), ItemId, 3, Grant, It.IsAny<CancellationToken>()), Times.Once);
        world.Scheduler.Verify(s => s.Pulse(), Times.Once);
    }

    [Theory]
    [InlineData(HandStartResult.NotReady, "Only a Ready item can be started.")]
    [InlineData(HandStartResult.AtConcurrencyLimit,
        "No free slot: 3 of 3 are in use. Wait for one, or change \"Max concurrent running work items\" in Settings → General.")]
    [InlineData(HandStartResult.ShuttingDown, "ILD is shutting down.")]
    public async Task A_start_that_cannot_happen_is_refused_with_the_reason(HandStartResult result, string error)
    {
        var world = new World(latest: null);
        world.StartAnswers(new HandStart(result, SlotsInUse: 3, SlotLimit: 3));

        AssertRefused(await world.Control.StartAsync(TestActors.Human, ItemId, TestContext.Current.CancellationToken), error);
        world.Scheduler.Verify(s => s.Pulse(), Times.Never);
    }

    [Fact]
    public async Task A_start_this_ILD_cannot_make_is_refused_with_what_the_item_lacks()
    {
        var world = new World(latest: null);
        world.StartAnswers(new HandStart(HandStartResult.Blocked, new WorkItemStartBlock(WorkItemStartBlockKind.MissingAgent, "Reviewer")));

        AssertRefused(await world.Control.StartAsync(TestActors.Human, ItemId, TestContext.Current.CancellationToken),
            "This ILD has no AI agent named \"Reviewer\". Add or rename an agent, or edit the work item and choose another one.");
    }

    [Fact]
    public async Task Starting_an_unknown_item_is_not_found()
    {
        var world = new World(latest: null);
        world.StartAnswers(HandStartResult.NotFound);

        Assert.Equal(RunControlResult.WorkItemNotFound, (await world.Control.StartAsync(TestActors.Human, ItemId, TestContext.Current.CancellationToken)).Result);
        world.Scheduler.Verify(s => s.Pulse(), Times.Never);
    }
}
