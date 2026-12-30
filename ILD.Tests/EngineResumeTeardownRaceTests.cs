using ILD.Core.Services.Interfaces;
using ILD.Data.Enums;

namespace ILD.Tests;

/// <summary>
/// <see cref="ILoopEngine.SignalNodeResultAsync"/> resumes the run on a fire-and-forget drive whose
/// database work continues after the next park is observable. Tests, and the harness's teardown,
/// rely on <see cref="LoopEngineHarness.WaitUntilIdleAsync"/> waiting for that drive. This holds the
/// drive in its post-park window and checks that the drain is still waiting on it.
/// </summary>
public class EngineResumeTeardownRaceTests
{
    [Fact]
    public async Task Signal_resume_drive_is_drained_before_the_database_is_read_or_disposed()
    {
        var gate = new ReparkGate();
        using var h = new LoopEngineHarness(gate);

        h.AddNode("h1", NodeType.Human);
        h.AddNode("h2", NodeType.Human);
        h.AddEdge("h1", "h2", EdgeType.Custom, "Respond");

        var humanExec = new ScriptedExecutor(NodeType.Human,
            new NodeOutcome.NodeStarting("ask-1"),
            new NodeOutcome.WaitingAction("First question", "prompt"));
        humanExec.Then(
            new NodeOutcome.NodeStarting("re-entry"),
            new NodeOutcome.Success(EdgeType.Custom, "answered", "Respond"));
        humanExec.Then(
            new NodeOutcome.NodeStarting("ask-2"),
            new NodeOutcome.WaitingAction("Second question", "prompt"));
        h.Registry.Register(humanExec);

        h.SeedRun("h1");
        await h.RunAsync(); // parks at h1 (first WaitingHuman transition passes the gate)

        var firstWaiting = h.ReloadRunNodes().Single(rn => rn.Status == LoopRunNodeStatus.WaitingHuman);

        try
        {
            // Fire-and-forget resume: returns immediately; the drive runs on the thread pool and,
            // on re-parking, is held by the gate.
            await h.Engine.SignalNodeResultAsync(h.RunId, firstWaiting.Id,
                NodeSignal.Custom("Respond", "user-text"));
            await gate.DriveHeld.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

            // The re-park is observable and the drive is still live: the drain must not be done.
            var idle = h.WaitUntilIdleAsync();
            await h.Engine.GetActiveRunIdsAsync();
            Assert.False(idle.IsCompleted, "the drain finished while the resume drive was still live");

            gate.Release.TrySetResult();
            await idle.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        }
        finally
        {
            // Released on every path, so the harness's own drain at dispose cannot hang.
            gate.Release.TrySetResult();
        }

        Assert.DoesNotContain(h.RunId, await h.Engine.GetActiveRunIdsAsync());

        var run = h.ReloadRun();
        Assert.Equal(LoopRunStatus.WaitingHuman, run.Status);
        Assert.Equal("Second question", run.HumanFeedbackReason);
    }

    /// <summary>
    /// Lets the initial inline park through, then holds the drive on the signal-driven re-park until
    /// the test releases it — a stand-in for its post-park database work. It runs inline on the drive
    /// task (<c>RunUntilParkAsync</c> awaits this notifier), so draining the drive waits for it.
    /// </summary>
    private sealed class ReparkGate : IRunNotifier
    {
        public readonly TaskCompletionSource DriveHeld =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _waitingHumanTransitions;

        public async Task RunStateChangedAsync(Guid runId, LoopRunStatus oldStatus, LoopRunStatus newStatus)
        {
            if (newStatus != LoopRunStatus.WaitingHuman)
                return;

            // 1st WaitingHuman = the initial park driven inline by RunAsync — let it pass or
            // RunAsync would deadlock. 2nd = the signal-driven re-park we want to catch.
            if (System.Threading.Interlocked.Increment(ref _waitingHumanTransitions) < 2)
                return;

            DriveHeld.TrySetResult();
            await Release.Task;
        }

        public Task NodeStateChangedAsync(Guid runId, Guid nodeId, LoopRunNodeStatus oldStatus, LoopRunNodeStatus newStatus) => Task.CompletedTask;
        public Task EventLoggedAsync(Guid runId, long eventId, string eventType, Guid? nodeId, Guid? runNodeId, DateTime timestamp) => Task.CompletedTask;
        public Task PausedAsync(Guid runId) => Task.CompletedTask;
        public Task ResumedAsync(Guid runId) => Task.CompletedTask;
        public Task HaltedAsync(Guid runId) => Task.CompletedTask;
        public Task NodeProgressAsync(Guid runId, Guid nodeId, string line, long seq) => Task.CompletedTask;
        public Task BackgroundTasksChangedAsync(Guid runId, Guid nodeId, IReadOnlyList<ILD.Data.DTOs.RunBackgroundTask> tasks) => Task.CompletedTask;
        public Task PrSnapshotChangedAsync(Guid runId) => Task.CompletedTask;
        public Task PrQueueChangedAsync(Guid runId) => Task.CompletedTask;
    }
}
