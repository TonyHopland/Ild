using Moq;
using Microsoft.EntityFrameworkCore;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests;

/// <summary>
/// Who refills the AI step budget (ADR-0018): only a person. A run that a chat or a grant answers at every stop reaches the
/// limit and parks on "Max AI Steps Reached"; an operator's answer, resume or retry refills it, and ILD's own recovery does not.
/// </summary>
public class LoopEngineStepLimitAnswerTests
{
    private const int Limit = 2;

    private static async Task<LoopEngineHarness> ConversationAsync()
    {
        var h = new LoopEngineHarness();
        await h.Db.Settings.UpsertAsync(AppSettingKeys.MaxAiTraversals, Limit.ToString());
        h.AddNode("a", NodeType.AI);
        h.AddNode("human", NodeType.Human);
        h.AddEdge("a", "human", EdgeType.OnSuccess);
        h.AddEdge("human", "a", EdgeType.Custom, "Respond");

        const int turns = 6;
        var ai = new ScriptedExecutor(NodeType.AI);
        for (var i = 0; i < turns; i++)
            ai.Then(new NodeOutcome.NodeStarting($"ai-{i}"), new NodeOutcome.Success(EdgeType.OnSuccess, $"out-{i}"));
        h.Registry.Register(ai);
        var human = new ScriptedExecutor(NodeType.Human);
        for (var i = 0; i < turns; i++)
        {
            human.Then(new NodeOutcome.NodeStarting($"ask-{i}"),
                new NodeOutcome.WaitingAction(HumanFeedbackReasons.HumanInputNeeded, "prompt"));
            human.Then(new NodeOutcome.Success(EdgeType.Custom, $"answer-{i}", "Respond"));
        }
        h.Registry.Register(human);
        h.SeedRun("a");
        await h.RunAsync();
        return h;
    }

    /// <summary>Answers the stop the run waits at, as <paramref name="by"/>, and lets the run carry on.</summary>
    private static async Task AnswerAsync(LoopEngineHarness h, WorkItemActor? by)
    {
        var waiting = h.ReloadRunNodes().Single(rn => rn.Status == LoopRunNodeStatus.WaitingHuman);
        await h.Engine.DeliverHumanFeedbackAsync(h.RunId, waiting.Id, NodeSignal.Custom("Respond", "go on"), "go on", "Respond", by);
        await h.WaitUntilIdleAsync();
    }

    private static void AssertParkedAtTheLimit(LoopEngineHarness h)
    {
        var run = h.ReloadRun();
        Assert.Equal(LoopRunStatus.WaitingHuman, run.Status);
        Assert.True(run.IsHalted);
        Assert.Equal(HaltReason.MaxAiTraversals, run.HaltReason);
        Assert.Equal(HumanFeedbackReasons.MaxAiTraversalsReached, run.HumanFeedbackReason);
        Assert.Equal(Limit, run.AiTraversalCount);
    }

    [Fact]
    public async Task A_run_answered_only_by_a_chat_parks_on_the_step_limit()
    {
        using var h = await ConversationAsync();
        var chat = WorkItemActor.Chat("alice", Guid.NewGuid());

        await AnswerAsync(h, chat);
        await AnswerAsync(h, chat);

        AssertParkedAtTheLimit(h);
        Assert.Equal(Limit, h.ReloadRunNodes().Count(rn => rn.NodeLabel == "a"));
    }

    [Fact]
    public async Task A_run_answered_only_by_a_grant_parks_on_the_step_limit()
    {
        using var h = await ConversationAsync();
        var grant = WorkItemActor.External("ild", "claude-session", Guid.NewGuid());

        await AnswerAsync(h, grant);
        await AnswerAsync(h, grant);

        AssertParkedAtTheLimit(h);
    }

    [Fact]
    public async Task An_answer_from_the_operator_refills_the_budget_every_time()
    {
        using var h = await ConversationAsync();

        for (var i = 0; i < 4; i++)
            await AnswerAsync(h, by: null);

        var run = h.ReloadRun();
        Assert.False(run.IsHalted);
        Assert.Equal(1, run.AiTraversalCount);
        Assert.Equal(5, h.ReloadRunNodes().Count(rn => rn.NodeLabel == "a"));
    }

    [Fact]
    public async Task A_chat_answer_leaves_the_automatic_resume_count_alone_and_a_persons_answer_clears_it()
    {
        using var h = await ConversationAsync();
        await h.Db.Context.LoopRuns.Where(r => r.Id == h.RunId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ThrottleAutoResumeCount, 2), TestContext.Current.CancellationToken);

        await AnswerAsync(h, WorkItemActor.Chat("alice", Guid.NewGuid()));
        Assert.Equal(2, h.ReloadRun().ThrottleAutoResumeCount);

        await AnswerAsync(h, by: null);
        Assert.Equal(0, h.ReloadRun().ThrottleAutoResumeCount);
    }

    [Fact]
    public async Task An_operator_answer_after_the_chat_answers_refills_what_the_chat_spent()
    {
        using var h = await ConversationAsync();
        await AnswerAsync(h, WorkItemActor.Chat("alice", Guid.NewGuid()));
        Assert.Equal(Limit, h.ReloadRun().AiTraversalCount);

        await AnswerAsync(h, by: null);

        Assert.Equal(1, h.ReloadRun().AiTraversalCount);
    }

    [Fact]
    public async Task The_operator_resuming_the_step_limit_stop_refills_it_and_a_recovery_resume_does_not()
    {
        using var h = await ConversationAsync();
        await AnswerAsync(h, WorkItemActor.Chat("alice", Guid.NewGuid()));
        await AnswerAsync(h, WorkItemActor.Chat("alice", Guid.NewGuid()));
        AssertParkedAtTheLimit(h);

        // ILD's own recovery is nobody's decision: the run meets the limit again at once.
        await h.Engine.ResumeFromHaltAsync(h.RunId, null, ResumeTrigger.Recovery);
        await h.WaitUntilIdleAsync();
        AssertParkedAtTheLimit(h);
        Assert.Equal(Limit, h.ReloadRunNodes().Count(rn => rn.NodeLabel == "a"));

        await h.Engine.ResumeFromHaltAsync(h.RunId, "carry on");
        await h.WaitUntilIdleAsync();
        Assert.True(h.ReloadRunNodes().Count(rn => rn.NodeLabel == "a") > Limit);
    }

    [Fact]
    public async Task A_signal_not_caused_by_a_person_leaves_the_count_and_one_a_person_caused_refills_it()
    {
        using var h = await ConversationAsync();
        var waiting = h.ReloadRunNodes().Single(rn => rn.Status == LoopRunNodeStatus.WaitingHuman);

        await h.Engine.SignalNodeResultAsync(h.RunId, waiting.Id, NodeSignal.Custom("Respond", "ci failed"));
        await h.WaitUntilIdleAsync();
        Assert.Equal(2, h.ReloadRun().AiTraversalCount);

        waiting = h.ReloadRunNodes().Single(rn => rn.Status == LoopRunNodeStatus.WaitingHuman);
        await h.Engine.SignalNodeResultAsync(h.RunId, waiting.Id, NodeSignal.Custom("Respond", "a person reviewed"), byPerson: true);
        await h.WaitUntilIdleAsync();
        Assert.Equal(1, h.ReloadRun().AiTraversalCount);
    }

    [Fact]
    public async Task A_human_stop_and_the_step_limit_halt_after_the_chat_answers_it_are_each_told_to_the_change_feed_as_a_park()
    {
        var feed = new ILD.Core.Services.Implementations.WorkItemChangeFeed();
        var seen = new List<WorkItemChange>();
        feed.Subscribe(change => { seen.Add(change); return Task.CompletedTask; });
        using var h = new LoopEngineHarness(configure: s => s.AddSingleton<IWorkItemChangeFeed>(feed));
        await h.Db.Settings.UpsertAsync(AppSettingKeys.MaxAiTraversals, "1", TestContext.Current.CancellationToken);
        h.AddNode("a", NodeType.AI);
        h.AddNode("review", NodeType.Human, "Review the plan");
        h.AddEdge("a", "review", EdgeType.OnSuccess);
        h.AddEdge("review", "a", EdgeType.Custom, "Rework");
        h.Registry.Register(new ScriptedExecutor(NodeType.AI,
            new NodeOutcome.NodeStarting("ai"), new NodeOutcome.Success(EdgeType.OnSuccess, "plan")));
        h.Registry.Register(new ScriptedExecutor(NodeType.Human,
            new NodeOutcome.NodeStarting("ask"), new NodeOutcome.WaitingAction(HumanFeedbackReasons.HumanInputNeeded, "Is the plan right?"))
            .Then(new NodeOutcome.Success(EdgeType.Custom, "again", "Rework")));
        h.SeedRun("a");

        await h.RunAsync();

        await ((ILD.Core.Services.Implementations.LoopEngine)h.Engine).FlushPublishedChangesAsync();
        var stop = Assert.Single(seen);
        Assert.Equal(WorkItemChangeKind.Parked, stop.Kind);
        Assert.Equal(h.WorkItemId, stop.WorkItemId);
        Assert.Equal(h.RunId, stop.RunId);
        Assert.Equal("Review the plan", stop.NodeLabel);
        Assert.Equal("Human", stop.NodeType);
        Assert.Equal("Is the plan right?", stop.Prompt);
        Assert.Contains("Rework → a", stop.Outputs!);

        // The chat answers the stop; the limit of one step then halts the run, which is told as a park too.
        var waiting = h.ReloadRunNodes().Single(rn => rn.Status == LoopRunNodeStatus.WaitingHuman);
        await h.Engine.DeliverHumanFeedbackAsync(h.RunId, waiting.Id, NodeSignal.Custom("Rework", "again"), "again", "Rework", WorkItemActor.Chat("alice", Guid.NewGuid()));
        await h.WaitUntilIdleAsync();

        await ((ILD.Core.Services.Implementations.LoopEngine)h.Engine).FlushPublishedChangesAsync();
        Assert.Equal(2, seen.Count);
        Assert.Equal(WorkItemChangeKind.Parked, seen[1].Kind);
        Assert.Equal(nameof(HaltReason.MaxAiTraversals), seen[1].HaltReason);
    }

    [Fact]
    public async Task A_completion_reaches_the_change_feed_before_the_item_moves_to_Done()
    {
        var feed = new ILD.Core.Services.Implementations.WorkItemChangeFeed();
        var order = new List<string>();
        feed.Subscribe(async change =>
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
            order.Add(change.Kind.ToString());
        });
        using var h = new LoopEngineHarness(configure: s => s.AddSingleton<IWorkItemChangeFeed>(feed));
        h.WorkItemsMock.Setup(m => m.TransitionAsync(
                It.IsAny<WorkItemActor>(), It.IsAny<string>(), RemoteWorkItemStatus.Done,
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .Callback(() => order.Add("Done"))
            .ReturnsAsync(true);
        h.AddNode("c", NodeType.Cleanup);
        h.Registry.Register(new ScriptedExecutor(NodeType.Cleanup, new NodeOutcome.NodeStarting("cleanup"), new NodeOutcome.Terminal("done")));
        h.SeedRun("c");

        await h.RunAsync();

        Assert.Equal(["Completed", "Done"], order);
    }

    [Fact]
    public async Task A_completed_run_and_a_failed_node_are_told_to_the_change_feed()
    {
        var feed = new ILD.Core.Services.Implementations.WorkItemChangeFeed();
        var seen = new List<WorkItemChange>();
        feed.Subscribe(change => { seen.Add(change); return Task.CompletedTask; });

        using (var done = new LoopEngineHarness(configure: s => s.AddSingleton<IWorkItemChangeFeed>(feed)))
        {
            done.AddNode("c", NodeType.Cleanup);
            done.Registry.Register(new ScriptedExecutor(NodeType.Cleanup, new NodeOutcome.NodeStarting("cleanup"), new NodeOutcome.Terminal("done")));
            done.SeedRun("c");
            await done.RunAsync();
            await ((ILD.Core.Services.Implementations.LoopEngine)done.Engine).FlushPublishedChangesAsync();
            Assert.Equal(WorkItemChangeKind.Completed, Assert.Single(seen).Kind);
        }

        seen.Clear();
        using var failed = new LoopEngineHarness(configure: s => s.AddSingleton<IWorkItemChangeFeed>(feed));
        failed.AddNode("a", NodeType.AI, "Build it");
        failed.Registry.Register(new ScriptedExecutor(NodeType.AI, new NodeOutcome.NodeStarting("ai"), new NodeOutcome.Fail(EdgeType.OnFailure, "compile error")));
        failed.SeedRun("a");
        await failed.RunAsync();

        await ((ILD.Core.Services.Implementations.LoopEngine)failed.Engine).FlushPublishedChangesAsync();
        var change = Assert.Single(seen);
        Assert.Equal(WorkItemChangeKind.Failed, change.Kind);
        Assert.Equal("Build it", change.NodeLabel);
    }
}
