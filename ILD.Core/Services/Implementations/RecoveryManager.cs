using ILD.Core.Services.RunHosts;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Core.Services.Implementations;

public class RecoveryManager : IRecoveryManager
{
    private readonly IWorkItemManager _workItems;
    private readonly ILoopRunStore _loopRunStore;
    private readonly IRepositoryManager _repo;
    private readonly ILoopEngine _engine;
    private readonly IEventLogService _eventLog;
    private readonly ILogger<RecoveryManager> _logger;
    private readonly IRunLifecycle? _host;
    private readonly WorkItemActor _actor;

    public RecoveryManager(IWorkItemManager workItems, ILoopRunStore loopRunStore, IProviderStore providerStore, IRepositoryManager repo, ILoopEngine engine, IEventLogService eventLog, BootstrapCredentials instance, ILogger<RecoveryManager>? logger = null, IRunLifecycle? host = null)
    {
        _actor = WorkItemActor.System(instance.Username, "recovery");
        _eventLog = eventLog;
        _logger = logger ?? NullLogger<RecoveryManager>.Instance;
        _workItems = workItems;
        _loopRunStore = loopRunStore;
        _repo = repo;
        _engine = engine;
        _host = host;
    }

    public async Task<IEnumerable<Guid>> GetRecoverableRunIdsAsync()
    {
        // Two shapes, one query: a run left Running by a crash, and a run the
        // shutdown drain parked at WaitingHuman. The latter is invisible to a
        // Running-only read, and nothing else would ever come back for it.
        // Which shapes those are is LoopRun.IsRecoverable's to say.
        var runs = await _loopRunStore.GetActiveRunsAsync();
        return runs.Where(r => r.IsRecoverable).Select(r => r.Id);
    }

    public async Task<bool> RecoverRunAsync(Guid runId)
    {
        var run = await _loopRunStore.GetByIdAsync(runId);
        if (run == null || !run.IsRecoverable) return false;
        // Which of the two recoverable shapes this is decides how it resumes.
        var shutdownHalted = run.IsShutdownHalted;

        var policy = run.RecoveryPolicy;
        if (policy == RecoveryPolicy.Cancel)
        {
            await _engine.CancelRunAsync(runId);
            return true;
        }
        if (policy == RecoveryPolicy.NeedsReview)
        {
            await ParkForReviewAsync(run, HumanFeedbackReasons.RecoveryRequiresReview);
            return true;
        }

        var unprepared = false;
        try
        {
            await LostRunEnvironment.RestoreAsync(_host, _eventLog, _logger, run, run.CurrentNodeId, CancellationToken.None);
        }
        catch (RunEnvironmentUnpreparedException ex)
        {
            _logger.LogWarning(ex, "Run {RunId}: its environment could not be prepared", run.Id);
            // A halted run waits on a person as it is, and takes a resume. A Running one parked for review would take no retry:
            // it is resumed instead, where the node tries again and, failing, is parked as Node Failed.
            if (shutdownHalted)
            {
                await ParkForReviewAsync(run, $"{HumanFeedbackReasons.RecoveryRequiresReview}: {ex.Message}");
                return true;
            }
            unprepared = true;
        }
        // An unprepared environment may hold no checkout yet, which says nothing of the run.
        if (!unprepared && !string.IsNullOrWhiteSpace(run.WorktreePath)
            && !await _repo.ValidateWorktreeHealthAsync(run.WorktreePath))
        {
            await ParkForReviewAsync(run,
                $"{HumanFeedbackReasons.RecoveryRequiresReview}: worktree is missing or unhealthy at '{run.WorktreePath}'. Clean up the run and start the work item again.");
            return true;
        }

        // A run left Running at a waiting execution is resumed. With its answer
        // stored the node takes it; without one the park never finished, so the
        // node runs again, asks and parks. A shutdown-halted run is not Running.
        if (await ParkedNode.UnfinishedWaitAsync(_loopRunStore, run) is { } waiting)
        {
            if (run.ExternalActionResult is null)
            {
                waiting.Status = LoopRunNodeStatus.Interrupted;
                waiting.CompletedAt = DateTime.UtcNow;
                await _loopRunStore.UpdateRunNodeAsync(waiting);
            }
            else
                await MoveToRunningAsync(run);
        }

        // A shutdown-halted run resumes through the halt path, against the agent
        // session it was parked on: ResumeRecoveredRunAsync would re-drive the AI
        // node cold and throw away the session — the very cost this park exists
        // to avoid. A null note is what makes the executor continue that session
        // with "Continue where you left off."
        if (shutdownHalted)
            await _engine.ResumeFromHaltAsync(runId, null, ResumeTrigger.Recovery);
        else
            await _engine.ResumeRecoveredRunAsync(runId);
        return true;
    }

    private async Task MoveToRunningAsync(LoopRun run)
    {
        // Best-effort: the answer is used either way, and the item catches up on the run's next transition.
        try
        {
            if ((await _workItems.GetWorkItemAsync(run.WorkItemId))?.Status != RemoteWorkItemStatus.Running
                && !await _workItems.TransitionAsync(_actor, run.WorkItemId, RemoteWorkItemStatus.Running,
                    reason: "Run resumed", currentLoopRunId: run.Id))
                _logger.LogWarning("Run {RunId} resumed on a stored answer, but work item {WorkItemId} could not be moved to Running",
                    run.Id, run.WorkItemId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Run {RunId} resumed on a stored answer, but work item {WorkItemId} could not be moved to Running",
                run.Id, run.WorkItemId);
        }
    }

    private async Task ParkForReviewAsync(LoopRun run, string reason)
    {
        // Best-effort: a lost record must not keep the run from being parked for review.
        try { await _eventLog.AppendAsync(run.Id, EventType.RecoveryTriggered, reason); }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not record recovery of run {RunId}", run.Id); }
        await _workItems.TransitionAsync(_actor, run.WorkItemId, RemoteWorkItemStatus.HumanFeedback,
            reason: reason, humanFeedbackReason: HumanFeedbackReasons.RecoveryRequiresReview, currentLoopRunId: run.Id);
    }
}
