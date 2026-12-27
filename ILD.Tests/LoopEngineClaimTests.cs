using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.EntityFrameworkCore;
using ILD.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace ILD.Tests;

/// <summary>What the engine does to a run whose work item this ILD does not hold, or is not told whether it does.</summary>
public sealed class LoopEngineClaimTests : IDisposable
{
    private readonly FakeClaims _claims = new();
    private readonly Mock<IRequestEvents> _requests = new();
    private readonly LoopEngineHarness _h;

    public LoopEngineClaimTests()
        => _h = new LoopEngineHarness(configure: services => services
            .AddSingleton<IWorkItemClaims>(_claims)
            .AddSingleton<IRemoteRetryDelay>(_claims)
            .AddSingleton(_requests.Object));

    public void Dispose() => _h.Dispose();

    private Moq.Language.Flow.ISetup<IWorkItemManager, Task<bool>> OnMoveTo(RemoteWorkItemStatus status)
        => _h.WorkItemsMock.Setup(m => m.TransitionAsync(It.IsAny<WorkItemActor>(), _h.WorkItemId, status,
            It.IsAny<string?>(), It.IsAny<string?>(), _h.RunId, It.IsAny<string?>()));

    private void VerifyMoves(RemoteWorkItemStatus status, Times times)
        => _h.WorkItemsMock.Verify(m => m.TransitionAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), status,
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string?>()), times);

    private Guid SeedVisit(LoopRunNodeStatus status)
    {
        var visit = new LoopRunNode { Id = Guid.NewGuid(), LoopRunId = _h.RunId, LoopNodeId = _h.NodesById["ai"].Id, Status = status, StartedAt = DateTime.UtcNow };
        _h.Db.Context.LoopRunNodes.Add(visit);
        _h.Db.Context.SaveChanges();
        return visit.Id;
    }

    public static TheoryData<string, LoopRunStatus, bool, LoopRunNodeStatus> PersonsActions => new()
    {
        { "resume", LoopRunStatus.Running, false, LoopRunNodeStatus.Running },
        { "resume halted", LoopRunStatus.WaitingHuman, true, LoopRunNodeStatus.Interrupted },
        { "retry", LoopRunStatus.WaitingHuman, false, LoopRunNodeStatus.Failed },
        { "answer", LoopRunStatus.WaitingHuman, false, LoopRunNodeStatus.WaitingHuman },
    };

    [Theory]
    [MemberData(nameof(PersonsActions))]
    public async Task What_a_person_asks_of_a_run_is_refused_and_changes_nothing(string action, LoopRunStatus status, bool halted, LoopRunNodeStatus visitStatus)
    {
        _h.AddNode("ai", NodeType.AI);
        var runId = _h.SeedRun("ai", status, halted).Id;
        var visit = SeedVisit(visitStatus);
        Task ActAsync() => action switch
        {
            "resume" => _h.Engine.ResumeRunAsync(runId),
            "resume halted" => _h.Engine.ResumeFromHaltAsync(runId, "go on"),
            "retry" => _h.Engine.RetryFromNodeAsync(runId, visit),
            _ => _h.Engine.DeliverHumanFeedbackAsync(runId, visit, NodeSignal.Success("yes"), "yes", null, TestActors.Human),
        };

        foreach (var refused in new[] { true, false })
        {
            _claims.Answer = FakeClaims.Not(refused);
            await Assert.ThrowsAsync(FakeClaims.ThrownFor(refused), ActAsync);
        }

        var run = _h.ReloadRun();
        Assert.Equal((status, halted, false, null), (run.Status, run.IsHalted, run.IsPaused, run.ExternalActionResult));
        Assert.Equal(visitStatus, Assert.Single(_h.ReloadRunNodes()).Status);
        Assert.Empty(_h.ReloadEvents());
        Assert.Empty(_requests.Invocations);
        Assert.Empty(_h.WorkItemsMock.Invocations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_ILD_would_do_to_a_run_of_its_own_accord_is_left_for_a_later_pass(bool refused)
    {
        _h.AddNode("ai", NodeType.AI);
        var run = _h.SeedRun("ai", LoopRunStatus.WaitingHuman, isHalted: true, HaltReason.Throttled);
        var visit = SeedVisit(LoopRunNodeStatus.WaitingHuman);
        _claims.Answer = FakeClaims.Not(refused);
        var taken = false;

        await _h.Engine.ResumeFromHaltAsync(run.Id, null, ResumeTrigger.ThrottleAuto);
        await _h.Engine.SignalNodeResultAsync(run.Id, visit, (_, _) =>
        {
            taken = true;
            return Task.FromResult<(NodeSignal, bool)?>((NodeSignal.Success("merged"), false));
        });

        Assert.False(taken);
        var after = _h.ReloadRun();
        Assert.Equal((LoopRunStatus.WaitingHuman, true, 0), (after.Status, after.IsHalted, after.ThrottleAutoResumeCount));
        Assert.Empty(_h.WorkItemsMock.Invocations);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("halt")]
    [InlineData("cancel")]
    public async Task Stopping_work_goes_through_while_the_server_does_not_answer(string action)
    {
        _h.AddNode("ai", NodeType.AI);
        var runId = _h.SeedRun("ai", LoopRunStatus.Running).Id;
        SeedVisit(LoopRunNodeStatus.Running);
        using (var waiting = _h.Db.Fresh())
            waiting.LoopRuns.Where(r => r.Id == runId).ExecuteUpdate(s => s.SetProperty(r => r.ServerWait, "The WorkItem Server does not answer."));
        _claims.Answer = FakeClaims.NoAnswer;
        OnMoveTo(RemoteWorkItemStatus.HumanFeedback).Returns(() => throw new HttpRequestException("away"));

        await (action switch
        {
            "pause" => _h.Engine.PauseRunAsync(runId),
            "halt" => _h.Engine.HaltRunAsync(runId),
            _ => _h.Engine.CancelRunAsync(runId),
        });

        var run = _h.ReloadRun();
        Assert.Equal((action == "pause", action == "halt", action == "cancel"), (run.IsPaused, run.IsHalted, run.ItemToMove));
        Assert.Null(run.ServerWait);
    }

    [Fact]
    public async Task Cancelling_a_run_of_another_server_keeps_its_work_and_leaves_the_item_here_alone()
    {
        _h.AddNode("ai", NodeType.AI);
        var runId = _h.SeedRun("ai", LoopRunStatus.Running).Id;
        using (var seeding = _h.Db.Fresh())
            seeding.LoopRuns.Where(r => r.Id == runId).ExecuteUpdate(s => s.SetProperty(r => r.WorktreePath, "/worktrees/theirs"));
        _claims.OfAnotherServer = true;

        await _h.Engine.CancelRunAsync(runId);

        var run = _h.ReloadRun();
        Assert.Equal((LoopRunStatus.Cancelled, true, false), (run.Status, run.WorkKept, run.ItemToMove));
        VerifyMoves(RemoteWorkItemStatus.HumanFeedback, Times.Never());
    }

    [Fact]
    public async Task A_cancel_whose_move_did_not_go_through_is_remembered()
    {
        _h.AddNode("ai", NodeType.AI);
        var runId = _h.SeedRun("ai", LoopRunStatus.Running).Id;
        OnMoveTo(RemoteWorkItemStatus.HumanFeedback).ReturnsAsync(false);

        await _h.Engine.CancelRunAsync(runId);

        Assert.True(_h.ReloadRun().ItemToMove);
    }

    [Fact]
    public async Task A_run_driven_again_no_longer_says_it_waits()
    {
        _h.AddNode("ask", NodeType.Human);
        _h.Registry.Register(new HumanNodeExecutor());
        var runId = _h.SeedRun("ask").Id;
        using (var waiting = _h.Db.Fresh())
            waiting.LoopRuns.Where(r => r.Id == runId).ExecuteUpdate(s => s.SetProperty(r => r.ServerWait, "The WorkItem Server does not answer."));

        await _h.LaunchAsync();
        await _h.WaitUntilIdleAsync();

        Assert.Null(_h.ReloadRun().ServerWait);
    }

    [Fact]
    public async Task A_run_of_another_server_is_driven_no_further()
    {
        _h.AddNode("ask", NodeType.Human);
        _h.Registry.Register(new HumanNodeExecutor());
        _h.SeedRun("ask");
        _claims.OfAnotherServer = true;

        await _h.LaunchAsync();
        await _h.WaitUntilIdleAsync();

        Assert.Equal(LoopRunStatus.Running, _h.ReloadRun().Status);
        Assert.Empty(_h.ReloadRunNodes());
    }

    [Fact]
    public async Task A_run_that_lost_its_item_does_not_complete()
    {
        SeedAtCleanup();
        _claims.Answer = FakeClaims.Refused;

        await Assert.ThrowsAsync<RunLostItemException>(_h.RunAsync);

        Assert.NotEqual(LoopRunStatus.Completed, _h.ReloadRun().Status);
        VerifyMoves(RemoteWorkItemStatus.Done, Times.Never());
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task A_run_that_finishes_while_the_server_is_away_ends_once_its_item_is_Done(bool onlyTheAnswerWasLost, int moves)
    {
        SeedAtCleanup();
        var away = true;
        OnMoveTo(RemoteWorkItemStatus.Done).Returns(() =>
        {
            if (!away) return Task.FromResult(true);
            _claims.Answer = FakeClaims.NoAnswer;
            throw new HttpRequestException("away");
        });
        LoopRunStatus? whileAway = null;
        string? saidWhileAway = null;
        _claims.DuringWait = () =>
        {
            (whileAway, saidWhileAway) = (_h.ReloadRun().Status, _h.ReloadRun().ServerWait);
            (away, _claims.Answer) = (false, FakeClaims.Held);
            if (!onlyTheAnswerWasLost) return;
            _h.WorkItemsMock.Setup(m => m.GetWorkItemAsync(_h.WorkItemId)).ReturnsAsync(new WorkItemView { Id = _h.WorkItemId, Status = RemoteWorkItemStatus.Done });
            // What a claims pass makes of the item meanwhile.
            _h.Engine.EndLostRunAsync(_h.RunId, WorkItemClaims.MovedOn, RemoteWorkItemStatus.Done).GetAwaiter().GetResult();
        };

        await _h.RunAsync();

        Assert.Equal((LoopRunStatus.Running, LoopRunStatus.Completed), (whileAway, _h.ReloadRun().Status));
        Assert.NotNull(saidWhileAway);
        Assert.Null(_h.ReloadRun().ServerWait);
        VerifyMoves(RemoteWorkItemStatus.Done, Times.Exactly(moves));
        Assert.Single(_h.ReloadEvents(), e => e.EventType == EventType.LoopRunCompleted);
    }

    [Fact]
    public async Task A_pass_that_finds_the_item_Done_before_the_run_has_ended_does_not_cancel_the_run()
    {
        SeedAtCleanup();
        OnMoveTo(RemoteWorkItemStatus.Done).Returns(async () =>
        {
            await _h.Engine.StopRunAsync(_h.RunId, "Work item marked Done on server");
            return true;
        });

        await _h.RunAsync();

        Assert.Equal(LoopRunStatus.Completed, _h.ReloadRun().Status);
    }

    [Theory]
    [InlineData("cleanup", RemoteWorkItemStatus.Done, LoopRunStatus.Completed)]
    [InlineData("cleanup", RemoteWorkItemStatus.Backlog, LoopRunStatus.Cancelled)]
    [InlineData("ai", RemoteWorkItemStatus.Done, LoopRunStatus.Cancelled)]
    public async Task A_run_found_at_a_start_has_completed_when_it_was_at_its_end_and_its_item_is_Done(string at, RemoteWorkItemStatus item, LoopRunStatus end)
    {
        _h.AddNode("ai", NodeType.AI);
        _h.AddNode("cleanup", NodeType.Cleanup);
        _h.SeedRun(at);

        await _h.Engine.EndLostRunAsync(_h.RunId, "Work item already Done on server", item);

        Assert.Equal(end, _h.ReloadRun().Status);
        Assert.Single(_h.ReloadEvents(), e => e.EventType == (end == LoopRunStatus.Completed ? EventType.LoopRunCompleted : EventType.LoopRunCancelled));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_node_that_cannot_read_its_item_waits_for_the_server_instead_of_failing(int failures)
    {
        _h.AddNode("ask", NodeType.Human);
        _h.Registry.Register(new HumanNodeExecutor());
        _h.SeedRun("ask");
        var saidWhileItWentOn = "never read";
        var reads = 0;
        _h.WorkItemsMock.Setup(m => m.GetWorkItemAsync(_h.WorkItemId)).Returns(() =>
        {
            if (++reads <= failures) throw new HttpRequestException("away");
            if (reads == failures + 1) saidWhileItWentOn = _h.ReloadRun().ServerWait;
            return Task.FromResult<WorkItemView?>(new WorkItemView { Id = _h.WorkItemId });
        });
        _claims.Answer = FakeClaims.NoAnswer;

        await _h.LaunchAsync();
        await _h.WaitUntilIdleAsync();

        Assert.Equal((1, HumanFeedbackReasons.HumanInputNeeded), (_claims.Waits, _h.ReloadRun().HumanFeedbackReason));
        Assert.Null(saidWhileItWentOn);
    }

    [Fact]
    public async Task A_question_asked_while_the_server_is_away_is_kept()
    {
        _h.AddNode("ask", NodeType.Human);
        _h.Registry.Register(new HumanNodeExecutor());
        _h.SeedRun("ask");
        OnMoveTo(RemoteWorkItemStatus.HumanFeedback).ThrowsAsync(new HttpRequestException("away"));

        await _h.LaunchAsync();
        await _h.WaitUntilIdleAsync();

        var run = _h.ReloadRun();
        Assert.Equal((LoopRunStatus.WaitingHuman, HumanFeedbackReasons.HumanInputNeeded), (run.Status, run.HumanFeedbackReason));
        Assert.Equal(LoopRunNodeStatus.WaitingHuman, Assert.Single(_h.ReloadRunNodes()).Status);
    }

    private void SeedAtCleanup()
    {
        _h.AddNode("cleanup", NodeType.Cleanup);
        _h.Registry.Register(new CleanupNodeExecutor());
        _h.SeedRun("cleanup");
    }
}
