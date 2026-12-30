using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Remote;

/// <summary>
/// Edits a run's queue of pull-request writes (<c>LoopRun.PrCommentQueue</c>) one compare-and-set at a time. It is the
/// one place the queue is changed, shared by the agent-facing <see cref="PrReviewService"/> and by the request service
/// that decides a queued write under <c>prComments = ask</c>, so neither has to depend on the other.
/// </summary>
public sealed class PrWriteQueueEditor
{
    /// <summary>Attempts before a contended queue gives up; each one re-reads the row it lost to.</summary>
    private const int QueueWriteAttempts = 5;

    private readonly ILoopRunStore _runs;
    private readonly IRunNotifier? _notifier;

    public PrWriteQueueEditor(ILoopRunStore runs, IRunNotifier? notifier = null)
    {
        _runs = runs;
        _notifier = notifier;
    }

    /// <summary>
    /// Read the queue, apply <paramref name="change"/>, and write it back only
    /// if nothing else moved it meanwhile — retrying on the row it lost to.
    /// Plain read-modify-write loses one of two simultaneous edits, and for a
    /// DROP that is not a lost edit but a public comment a human had stopped
    /// going out anyway. <paramref name="change"/> returns null for "nothing to
    /// do", which is the answer when the item has already gone.
    /// </summary>
    public async Task<bool> MutateAsync(Guid runId, Func<IReadOnlyList<PrQueuedWrite>, List<PrQueuedWrite>?> change)
    {
        for (var attempt = 0; attempt < QueueWriteAttempts; attempt++)
        {
            var current = await _runs.GetPrCommentQueueAsync(runId);
            var changed = change(PrCommentQueueJson.TryParse(current));
            if (changed is null)
                return false;

            var json = changed.Count == 0 ? null : PrCommentQueueJson.Serialize(changed);
            if (await _runs.TrySetPrCommentQueueAsync(runId, current, json))
            {
                // Every change to the queue goes through here, so this is the one
                // place that has to tell the UI. The round is mid-flight when an
                // agent queues, and nothing else refreshes the run until it parks
                // — by which time the PR node has already sent it.
                await ChangedAsync(runId);
                return true;
            }
        }

        return false;
    }

    /// <summary>For a change that leaves the stored queue as it was but not what is shown of it: a write's request was approved.</summary>
    public Task ChangedAsync(Guid runId) => _notifier?.PrQueueChangedAsync(runId) ?? Task.CompletedTask;

    /// <summary>
    /// A request for a pull-request write that will not be approved or whose run ended takes its write out of the queue and puts its
    /// finding back, as dropping it does. Only a write that still waits on that request goes; any other kind of request is left alone.
    /// </summary>
    public Task<bool> RemoveHeldByAsync(Request request)
    {
        if (request.Kind != RequestKinds.PrComment) return Task.FromResult(false);
        var payload = RequestPayloads.PrComment.Read(request.Payload);
        return RemoveAsync(payload.RunId, payload.WriteId, onlyHeldBy: request.Id);
    }

    /// <summary>
    /// Take one write out of the queue because it is not going out, and put the
    /// finding it answered back within reach. Nothing is lost by it: the thread
    /// stays open and the finding stays undelivered, so a later review raises it
    /// again rather than it vanishing. False when no such write is waiting.
    /// <paramref name="onlyHeldBy"/> restricts it to a write that still waits on that request, so a decision about a
    /// request that was replaced since cannot remove the write that replaced it.
    /// </summary>
    public async Task<bool> RemoveAsync(Guid runId, string writeId, Guid? onlyHeldBy = null)
    {
        string? dropped = null;
        var changed = await MutateAsync(runId, queued =>
        {
            var write = queued.FirstOrDefault(q => string.Equals(q.Id, writeId, StringComparison.Ordinal));
            if (write is null || (onlyHeldBy is not null && write.RequestId != onlyHeldBy))
                return null;
            dropped = write.SourceHash;
            return queued.Where(q => !ReferenceEquals(q, write)).ToList();
        });

        // The poll path marked the finding delivered when it handed it over, so
        // without this a dropped answer leaves it suppressed and "dropping loses
        // nothing" is false: a later review restating it would be swallowed.
        if (changed)
            await PutFindingBackAsync(runId, dropped);
        return changed;
    }

    /// <summary>
    /// Put the finding an intent answered back within reach, because that answer
    /// is not going to arrive. Compare-and-set against the heartbeat, which
    /// writes this same column at the end of every tick and would otherwise
    /// silently undo this.
    ///
    /// Only while no write still waiting in the queue answers the same finding:
    /// that answer IS going to arrive, and nothing marks the finding delivered
    /// again when it does, so forgetting it would let a later review restating
    /// it start a round that answers it twice. The queue and the ledger are two
    /// columns with a compare-and-set each, so an answer queued between reading
    /// the queue and forgetting would slip past a plain check. Hence the fence:
    /// the queue is read again after forgetting, and if it moved, the finding
    /// is remembered again and the decision retaken against the queue as it now
    /// stands. An answer queued after the fence arrives at a finding already put
    /// back, exactly as an answer to one never handed over does.
    /// </summary>
    public async Task PutFindingBackAsync(Guid runId, string? sourceHash)
    {
        if (string.IsNullOrEmpty(sourceHash))
            return;

        for (var attempt = 0; attempt < QueueWriteAttempts; attempt++)
        {
            var queue = await _runs.GetPrCommentQueueAsync(runId);
            if (PrCommentQueueJson.TryParse(queue).Any(q => string.Equals(q.SourceHash, sourceHash, StringComparison.Ordinal)))
                return;

            string? head = null;
            var forgot = await PrCommentLedgerWriter.MutateAsync(_runs, runId, state =>
            {
                head = state?.Head;
                return state is not null && state.DeliveredHashes.Contains(sourceHash, StringComparer.Ordinal)
                    ? state.ForgetDeliveredContent(sourceHash)
                    : null;
            });
            if (!forgot || string.Equals(await _runs.GetPrCommentQueueAsync(runId), queue, StringComparison.Ordinal))
                return;

            // Remembered only on the head it was forgotten on: hashes are per-head,
            // and one carried onto a head the heartbeat has since moved to would
            // suppress the same finding restated against new code.
            await PrCommentLedgerWriter.MutateAsync(_runs, runId, state =>
                state is null || !string.Equals(state.Head, head, StringComparison.Ordinal)
                    ? null
                    : state with { DeliveredHashes = PrCommentLedger.Remember(state.DeliveredHashes, sourceHash) });
        }
    }

    /// <summary>
    /// Records on the write that <paramref name="requestId"/> decides it, but only while it still waits on
    /// <paramref name="expected"/> (null for a write queued with no request). False when the write has gone or moved on.
    /// </summary>
    public Task<bool> HoldAsync(Guid runId, string writeId, Guid? expected, Guid requestId)
        => MutateAsync(runId, queued =>
        {
            var write = queued.FirstOrDefault(q => string.Equals(q.Id, writeId, StringComparison.Ordinal));
            if (write is null || write.RequestId != expected)
                return null;
            return queued.Select(q => ReferenceEquals(q, write) ? write with { RequestId = requestId } : q).ToList();
        });
}
