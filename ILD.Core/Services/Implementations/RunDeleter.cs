using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

/// <inheritdoc cref="IRunDeleter"/>
public sealed class RunDeleter : IRunDeleter
{
    private readonly IRunReclaimer _reclaimer;
    private readonly ILoopRunStore _runs;
    private readonly IRequestStore _requests;
    private readonly IRequestEvents _requestEvents;
    private readonly IRunChecks _checks;

    public RunDeleter(
        IRunReclaimer reclaimer, ILoopRunStore runs, IRequestStore requests, IRequestEvents requestEvents, IRunChecks checks)
    {
        _reclaimer = reclaimer;
        _runs = runs;
        _requests = requests;
        _requestEvents = requestEvents;
        _checks = checks;
    }

    public async Task<RunDeletion> DeleteAsync(LoopRun run, CancellationToken ct = default)
    {
        // A deleted row would leave a worktree and branch that nothing points at.
        if (!await _reclaimer.ReclaimLocalStateAsync(run))
            return RunDeletion.FilesLeft;

        await WithdrawPendingRequestsAsync(run.Id, ct);
        return await DeleteRowAsync(run.Id) ? RunDeletion.Deleted : RunDeletion.NotFound;
    }

    // Nothing would ever decide a deleted run's edit and deletion requests. One decided in the meantime is left as it is.
    private async Task WithdrawPendingRequestsAsync(Guid runId, CancellationToken ct)
    {
        var pending = await _requests.ListAsync(
            new RequestQuery(null, RequesterKinds.Run, runId, RequestStates.Pending, OfEveryServer: true), ct);
        foreach (var request in pending.Where(r => r.Kind is RequestKinds.WorkItemEdit or RequestKinds.WorkItemDelete))
        {
            if (await _requests.WithdrawAsync(request.Id, RequesterKinds.Run, runId, ct) > 0)
                await _requestEvents.DecidedAsync((await _requests.GetAsync(request.Id, ct))!);
        }
    }

    private async Task<bool> DeleteRowAsync(Guid runId)
    {
        var run = await _runs.GetByIdAsync(runId);
        var workItemId = run?.WorkItemId;
        // A check still running belongs to the run being deleted; it ends before its rows and logs go. A run that is still running is not deleted, so its checks stay.
        if (run is { Status: not LoopRunStatus.Running })
            await _checks.CancelRunAsync(runId);
        if (workItemId is null || !await _runs.DeleteAsync(runId)) return false;
        CheckLogFiles.DeleteForRun(runId);
        _checks.ReleaseRun(runId);
        await _requestEvents.StaleAsync(RequestKinds.AnswerRun, workItemId, r => RequestPayloads.AnswerRun.Read(r.Payload).RunId == runId,
            "The run was deleted.", CancellationToken.None);
        return true;
    }
}
