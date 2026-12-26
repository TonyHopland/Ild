using ILD.Core.Services.Implementations;
using ILD.Data;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Remote;

/// <summary>One pass of PR-heartbeat polling. Scoped (owns a DbContext via the stores).</summary>
public interface IPrStatusPollService
{
    Task PollOnceAsync(CancellationToken ct = default);
}

/// <summary>
/// Fetches a fresh PR snapshot for every run parked in <c>PrAwaitingMerge</c>,
/// persists it (driving the feedback UI), and — for the single highest-priority
/// state that newly became true this tick and whose custom edge is actually
/// connected on the PR node — emits a <see cref="NodeSignal.Custom"/> so the
/// engine routes the run away. Unconnected or already-true states only refresh
/// the snapshot. There is no fallback to OnSuccess/OnFailure. See
/// <see cref="PrNodeEdges"/> and the PR Node entry in CONTEXT.md.
///
/// <c>on_comment</c> joins them from a different evidence base: not a state of
/// the snapshot but the run's own delivery ledger, decided by
/// <see cref="PrCommentDelivery"/>. This is the one place every throttle on it
/// is applied, which is why the comment webhook only wakes this pass rather than
/// firing an edge of its own.
///
/// It is also the only place ILD merges a pull request whose Merge permission is Allow: once, on the first
/// tick the pull request may be merged, ahead of every edge. See <see cref="TryAutoMergeAsync"/>. And it
/// cancels, once, the provider's auto-merge an earlier version turned on (<see cref="CancelProviderAutoMergeAsync"/>).
/// </summary>
public sealed class PrStatusPollService : IPrStatusPollService
{
    private readonly ILoopRunStore _runs;
    private readonly IRemoteProvider _remote;
    private readonly ILoopEngine _engine;
    private readonly IRunNotifier _notifier;
    private readonly ILogger<PrStatusPollService> _log;
    private readonly IWorkItemManager? _workItems;
    private readonly IEventLogService? _eventLog;
    private readonly IWorkItemNotifier? _boardNotifier;
    private readonly IWorkItemChangeFeed? _changeFeed;
    private readonly IRequestEvents? _requestEvents;
    private readonly ProviderAutoMergeCancels _cancels;
    private readonly IProviderStore? _providers;
    private readonly IRepositoryManager? _repositories;
    private readonly IWorkItemClaims? _claims;

    private readonly AgentTerminalHolds _holds;

    public PrStatusPollService(
        ILoopRunStore runs,
        IRemoteProvider remote,
        ILoopEngine engine,
        IRunNotifier notifier,
        ILogger<PrStatusPollService> log,
        AgentTerminalHolds holds,
        IWorkItemManager? workItems = null,
        IEventLogService? eventLog = null,
        IWorkItemNotifier? boardNotifier = null,
        IWorkItemChangeFeed? changeFeed = null,
        IRequestEvents? requestEvents = null,
        ProviderAutoMergeCancels? cancels = null,
        IProviderStore? providers = null,
        IRepositoryManager? repositories = null,
        IWorkItemClaims? claims = null)
    {
        _claims = claims;
        _providers = providers;
        _repositories = repositories;
        _holds = holds;
        _runs = runs;
        _remote = remote;
        _engine = engine;
        _notifier = notifier;
        _log = log;
        _workItems = workItems;
        _eventLog = eventLog;
        _boardNotifier = boardNotifier;
        _changeFeed = changeFeed;
        _requestEvents = requestEvents;
        _cancels = cancels ?? new ProviderAutoMergeCancels();
    }

    public async Task PollOnceAsync(CancellationToken ct = default)
    {
        foreach (var armed in await _runs.GetWithPrAutoMergeAsync(ProviderAutoMerge.MayBeArmed))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await CancelProviderAutoMergeAsync(armed);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Cancelling the provider's auto-merge failed for run {RunId}", armed.Id);
            }
        }

        var runs = await _runs.GetPrAwaitingMergeRunsAsync();
        foreach (var run in runs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await PollRunAsync(run, ct);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "PR heartbeat failed for run {RunId}", run.Id);
            }
        }
    }

    private async Task PollRunAsync(LoopRun run, CancellationToken ct)
    {
        // Left as it is until the agent terminal closes: with nothing stored, what happened meanwhile is still new then.
        if (_holds.IsHeld(run.Id))
            return;

        var repoUrl = RemotePrUrl.ExtractRepoUrl(run.PrUrl);
        var prNumber = RemotePrUrl.ExtractPrNumber(run.PrUrl);
        if (repoUrl is null || prNumber is null)
            return;

        var snapshot = await _remote.GetPullRequestSnapshotAsync(repoUrl, prNumber);
        if (snapshot is null)
            return;

        // A push by the PR node cleared the stored result and recorded the commit it
        // pushed. Until the forge reports that commit, or one that moved past it, as the
        // head, this read may still describe the previous one, so the whole tick waits:
        // nothing stored, no edge, no merge, no event. A merged or closed pull request
        // does not wait, but is read without its CI result. There is no timeout; a head
        // forced back to an older commit waits until the pull request is merged or closed.
        if (run.PrPushedCommit is { } pushed)
        {
            if (string.Equals(snapshot.HeadSha, pushed, StringComparison.OrdinalIgnoreCase)
                || await HasMovedPastAsync(run, snapshot.HeadSha, pushed, ct))
            {
                await _runs.ClearPrPushedCommitAsync(run.Id, pushed);
                run.PrPushedCommit = null;
            }
            else if (snapshot.Merged || !string.Equals(snapshot.State, "open", StringComparison.OrdinalIgnoreCase))
                snapshot = snapshot with { Ci = RemotePrCiStatus.None, FailedChecks = [] };
            else
                return;
        }

        if (snapshot.Merged && !run.IsPrMerged)
            await RecordMergeAsync(run);
        await StaleMergeRequestsAsync(run.WorkItemId, snapshot);

        var runNode = await ResolveRunNodeAsync(run);
        if (runNode is null)
            return;

        var newStates = PrNodeEdges.ActiveStates(snapshot);
        var baseline = PrNodeEdges.ParseStates(run.PrPolledEdgeStates);
        var newlyTrue = new HashSet<string>(newStates, StringComparer.Ordinal);
        newlyTrue.ExceptWith(baseline);

        // Connected-only: emit nothing for a newly-true state whose named edge
        // isn't wired, otherwise the engine would park the run ("missing edge
        // connection"). Read before the review ledger, so an unwired on_comment
        // costs no forge call and writes no ledger at all.
        var edges = await _runs.GetEdgesForNodeIdsAsync(new[] { runNode.LoopNodeId });
        var connected = edges
            .Where(e => e.SourceNodeId == runNode.LoopNodeId && e.EdgeType == EdgeType.Custom && !string.IsNullOrEmpty(e.Name))
            .Select(e => e.Name!)
            .ToHashSet(StringComparer.Ordinal);

        var review = connected.Contains(LoopOutputs.OnComment)
            ? await ReadReviewAsync(run, repoUrl, prNumber)
            : null;

        // Persist snapshot + new baseline and push the GUI update regardless of
        // whether any edge fires. This instance was loaded before the forge fetch above,
        // which takes seconds, and a person may have answered the parked node in that
        // window. So the write is targeted: the three columns this pass owns, and only
        // while the run is still parked at this PR node. The instance is never saved as
        // a whole row, here or later in the pass; that would put its stale position back
        // over the engine's and leave the run waiting on a node nobody can answer. If
        // nothing was written the run has moved on, and the pass ends without touching it.
        var badgesBefore = WorkItemPrStatus.From(PrSnapshotJson.TryParse(run.PrSnapshot));
        var baselineBefore = run.PrPolledEdgeStates;
        var storedSnapshot = PrSnapshotJson.Serialize(snapshot);
        // What a following chat was last told about CI rides in the baseline column, so a poll that sees mergeability
        // unknown in between does not make the same standing look new again. A re-park clears it with the rest.
        var announced = AnnouncedChecks(baselineBefore);
        var standing = ChecksStanding(snapshot);
        var announce = standing is not (null or "unknown") && !string.IsNullOrEmpty(snapshot.HeadSha)
            && announced != ChecksMarker(snapshot.HeadSha, standing);
        if (announce)
            announced = ChecksMarker(snapshot.HeadSha!, standing!);
        string Baseline(IEnumerable<string> states) => string.Join(",", announced is null ? states : states.Append(announced));
        // A newly true state with an edge counts as seen only once the run was told: the run leaves the node on it, and
        // parking there again resets the baseline, so an interruption before that tells it again and nothing else does.
        var storedStates = Baseline(newStates.Where(s => !(newlyTrue.Contains(s) && connected.Contains(s))));
        // Claimed before the baseline moves, so no terminal opens between recording a state and acting on it.
        using var advancing = _holds.TryAdvance(run.Id);
        if (advancing is null)
            return;
        if (!await _runs.TryRecordPrPollAsync(run.Id, runNode.LoopNodeId, storedSnapshot, storedStates))
            return;
        // Later code in this pass reads these; the store has already written them.
        run.PrSnapshot = storedSnapshot;
        run.PrPolledEdgeStates = storedStates;
        await _notifier.PrSnapshotChangedAsync(run.Id);
        if (_boardNotifier is not null && badgesBefore != WorkItemPrStatus.From(snapshot))
            await _boardNotifier.PrStatusChangedAsync(run.WorkItemId);

        // A run with no ledger yet records what is already on the pull request
        // and fires nothing this tick, whichever edge wins below.
        if (review is { Seeding: true })
            await RecordHandoverAsync(_runs, run.Id, review);

        // Ahead of the edges, so on the tick the pull request may be merged one
        // that went true alongside (a green CI, an approval) cannot take the
        // run off the PR node before ILD has merged. This snapshot still shows
        // the PR open, so a merge fires nothing now: the next tick reads it
        // merged and fires on_merged like any other merge.
        switch (await TryAutoMergeAsync(run, snapshot, repoUrl, prNumber))
        {
            case AutoMergeOutcome.Merged:
                // All of it seen: a read lagging behind the merge must not fire on what was true before it.
                await _runs.TryRecordPrPollAsync(run.Id, runNode.LoopNodeId, storedSnapshot, Baseline(newStates));
                return;
            case AutoMergeOutcome.HeadMoved:
                // This snapshot, and the edge states worked out from it, belong to a commit that is
                // no longer the head. Take them back out: the stored result is cleared rather than
                // restored (what it replaces described an older commit too, and the card shows
                // nothing rather than a guess), and the baseline is put back so the new head's
                // first poll still sees its states as newly true. No edge fires on this tick.
                if (!await _runs.TryRecordPrPollAsync(run.Id, runNode.LoopNodeId, null, baselineBefore))
                    return;
                run.PrSnapshot = null;
                run.PrPolledEdgeStates = baselineBefore;
                await _notifier.PrSnapshotChangedAsync(run.Id);
                if (_boardNotifier is not null)
                    await _boardNotifier.PrStatusChangedAsync(run.WorkItemId);
                return;
        }

        var candidates = newlyTrue.Where(connected.Contains).ToHashSet(StringComparer.Ordinal);
        if (review is { Seeding: false } && review.Decision.Items.Count > 0)
            candidates.Add(LoopOutputs.OnComment);

        var edge = PrNodeEdges.HighestPriority(candidates);
        if (edge is LoopOutputs.OnRejected or LoopOutputs.OnComment)
        {
            // These two hand the run something that counts once, a comment or a person's review, so it is written
            // with the signal: an interruption or a refusal leaves it to be handed over again.
            await _engine.SignalNodeResultAsync(run.Id, runNode.Id, async (row, runs) =>
            {
                // Only the round that is actually being handed the items consumes them:
                // a higher-priority state winning this tick leaves them outstanding.
                IReadOnlyList<RemotePrReviewItem> handed = Array.Empty<RemotePrReviewItem>();
                if (edge == LoopOutputs.OnComment)
                {
                    // Describe what the WRITE handed over, not what this pass decided
                    // before the forge fetch. The write re-decides against the ledger as
                    // it stands, so the two disagree whenever the row moved inside that
                    // window — a drop putting a finding back, another writer taking one.
                    // Announcing the older batch records items as delivered that the
                    // agent was never told about, and on this head they never fire again.
                    // A write that never landed recorded nothing, so it consumed
                    // nothing, and this tick behaves exactly as it did before there was
                    // an effective batch to ask about.
                    handed = await RecordHandoverAsync(runs, run.Id, review!) ?? review!.Decision.Items;
                    if (handed.Count == 0)
                    {
                        // The batch was gone by the time the write ran — another writer
                        // took it inside the window. Firing on_comment now would start a
                        // round on a reason naming findings it will never be handed, so
                        // it drops out of the running; but sending nothing outright would
                        // strand whatever else went true this tick.
                        candidates.Remove(LoopOutputs.OnComment);
                        edge = PrNodeEdges.HighestPriority(candidates);
                    }
                }

                return edge is null ? null : SignalFor(edge, row, snapshot, handed);
            });
        }
        else if (edge is not null)
        {
            var (signal, byPerson) = SignalFor(edge, run, snapshot, Array.Empty<RemotePrReviewItem>());
            await _engine.SignalNodeResultAsync(run.Id, runNode.Id, signal, byPerson);
        }

        // No edge takes the run off the node, so nothing else tells a following chat that CI is done or that the PR became mergeable.
        if (edge is null && announce)
            await PublishChecksFinishedAsync(run, snapshot);
    }

    /// <summary>
    /// The signal for <paramref name="edge"/> and whether a person caused it. A person acting on the pull request is an
    /// answer in the sense of ADR-0018 and refills the AI traversal budget as the run leaves the node; a bot's review, a
    /// failing check or a conflict is not. A review that does is counted on <paramref name="row"/>, so it refills once.
    /// </summary>
    private static (NodeSignal Signal, bool ByPerson) SignalFor(
        string edge, LoopRun row, RemotePrSnapshot snapshot, IReadOnlyList<RemotePrReviewItem> handed)
    {
        // Carry why: the signal's output becomes the resumed node's output, so a
        // node wired to on_ci_failed reads the failing checks out of
        // {{Node.Input}} instead of guessing at red CI.
        var detail = handed.Count > 0 ? PrCommentDelivery.Describe(handed) : null;
        var signal = NodeSignal.Custom(edge, PrNodeEdges.Describe(edge, snapshot, detail, row.WorkItemId));
        var counted = edge == LoopOutputs.OnRejected ? PrAuthor.NewChangesRequestedByPerson(snapshot, row.PrReviewCountedAt) : null;
        row.PrReviewCountedAt = counted ?? row.PrReviewCountedAt;
        return (signal, counted is not null || handed.Any(PrAuthor.IsPerson));
    }

    private async Task<bool> HasMovedPastAsync(LoopRun run, string? head, string pushed, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(head) || run.RepositoryId is not { } repositoryId || _providers is null || _repositories is null)
            return false;
        var repository = await _providers.GetRepositoryByIdAsync(repositoryId);
        // ILD's push is never forced, so every older head is an ancestor of what it pushed.
        return repository is not null && await _repositories.IsAncestorAsync(repository.CloneUrl, head, pushed, ct) == false;
    }

    private async Task RecordMergeAsync(LoopRun run)
    {
        if (_workItems is not null)
            await _workItems.RecordMergeAsync(run.WorkItemId, run.Id, run.PrUrl!, createdAt: WorkItemReader.RunPrCreatedAt(run));
    }

    /// <summary>A merge request is only for the pull request as it was asked about: it goes stale once that is closed or merged, or its head moves on.</summary>
    private async Task StaleMergeRequestsAsync(string workItemId, RemotePrSnapshot snapshot)
    {
        if (_requestEvents is null) return;
        if (snapshot.Merged || !string.Equals(snapshot.State, "open", StringComparison.OrdinalIgnoreCase))
            await _requestEvents.StaleAsync(RequestKinds.Merge, workItemId, _ => true, "The pull request was closed or merged.");
        // A snapshot that does not name its head says nothing about whether the head moved.
        else if (!string.IsNullOrEmpty(snapshot.HeadSha))
            await _requestEvents.StaleAsync(
                RequestKinds.Merge, workItemId,
                r => !string.Equals(RequestPayloads.MergeSnapshot.HeadOf(r.Snapshot), snapshot.HeadSha, StringComparison.OrdinalIgnoreCase),
                WorkItemMerges.HeadMovedRefusal);
    }

    /// <summary>
    /// Where a pull request stands for a following chat, announced once per head commit and standing: CI failed, CI passed and a grant may merge, CI passed and something
    /// still refuses the merge, or CI passed with mergeability not yet known (a state that is never announced, so the chat is
    /// not woken only to be told to wait). Null while CI has no final result.
    /// </summary>
    private static string? ChecksStanding(RemotePrSnapshot snapshot)
    {
        if (snapshot.Ci == RemotePrCiStatus.Failed) return "failed";
        if (snapshot.Ci != RemotePrCiStatus.Passed || snapshot.Unreadable is not null) return null;
        return PrMergeGate.Refusal(snapshot) switch
        {
            null => "mergeable",
            PrMergeGate.MergeabilityUnknown => "unknown",
            _ => "refused",
        };
    }

    private const string ChecksMarkerPrefix = "checks:";

    private static string ChecksMarker(string head, string standing) => $"{ChecksMarkerPrefix}{head.ToLowerInvariant()}:{standing}";

    private static string? AnnouncedChecks(string? baseline)
        => PrNodeEdges.ParseStates(baseline).FirstOrDefault(s => s.StartsWith(ChecksMarkerPrefix, StringComparison.Ordinal));

    private async Task PublishChecksFinishedAsync(LoopRun run, RemotePrSnapshot snapshot)
    {
        if (_changeFeed is null) return;
        var passed = snapshot.Ci == RemotePrCiStatus.Passed;
        await _changeFeed.PublishAsync(new WorkItemChange(
                run.WorkItemId, run.Id, WorkItemChangeKind.PrChecksFinished,
                PrUrl: run.PrUrl,
                HeadSha: snapshot.HeadSha,
                Ci: snapshot.Ci,
                FailedChecks: passed ? null : PrNodeEdges.DescribeFailedChecks(snapshot, run.WorkItemId),
                MergeRefusal: passed ? PrMergeGate.Refusal(snapshot) : null));
    }

    /// <summary>Asked directly before each write to the pull request. When it is false this pass leaves the write out.</summary>
    private async Task<bool> MayActAsync(LoopRun run)
        => _claims is null || await _claims.ConfirmAsync(run.WorkItemId, run.Id) is ClaimCheck.Held;

    /// <summary>What <see cref="TryAutoMergeAsync"/> did: merged, found the head moved on, or did not merge.</summary>
    private enum AutoMergeOutcome { NotMerged, Merged, HeadMoved }

    /// <summary>
    /// ILD's one merge attempt on a pull request whose work item's Merge permission is Allow, made once the pull request
    /// may be merged (<see cref="PrMergeGate"/>). Reports whether it merged, or that the head moved on before it could.
    ///
    /// The attempt is claimed on the row, with the head it is for, before the provider is called, so it happens at most
    /// once per head whatever else runs or restarts, and the permission is read again after the claim, right before the
    /// merge: a switch to Ask saved before that read is honoured and puts the claim back. A failed attempt is never
    /// repeated on its head: the run stays parked where it is and a human is asked to merge by hand, which the heartbeat
    /// then sees as it sees any merge, while a new head commit gets one attempt of its own. A pull request whose provider
    /// may still hold the auto-merge an earlier version turned on is never merged here.
    /// </summary>
    private async Task<AutoMergeOutcome> TryAutoMergeAsync(LoopRun run, RemotePrSnapshot snapshot, string repoUrl, string prNumber)
    {
        if (run.PrAutoMerge == PrAutoMerge.IldMerging)
        {
            await SettleInterruptedMergeAsync(run, snapshot);
            return AutoMergeOutcome.NotMerged;
        }

        if (run.PrAutoMerge is not (null or PrAutoMerge.IldPending or PrAutoMerge.Disarmed or PrAutoMerge.IldFailed)
            || !PrMergeGate.MayMerge(snapshot) || _workItems is null)
            return AutoMergeOutcome.NotMerged;

        // The merge names the commit whose CI this snapshot read, so a forge that did not say which
        // commit that was leaves nothing to name: wait for a snapshot that does.
        if (snapshot.HeadSha is not { Length: > 0 } checkedHead)
            return AutoMergeOutcome.NotMerged;

        if (run.PrAutoMerge == PrAutoMerge.IldFailed)
        {
            if (run.PrMergeAttemptHead is null)
            {
                // Failed before ILD recorded the head of an attempt: taken to be this head, so only a later one is tried.
                await _runs.TrySetPrAutoMergeAsync(run.Id, PrAutoMerge.IldFailed, PrAutoMerge.IldFailed, run.PrAutoMergeError, checkedHead);
                return AutoMergeOutcome.NotMerged;
            }
            if (string.Equals(run.PrMergeAttemptHead, checkedHead, StringComparison.OrdinalIgnoreCase))
                return AutoMergeOutcome.NotMerged;
        }

        // Most parked runs wait on Merge set to Ask, so the permission is read alone first and the whole item (runs and all)
        // only for one that may merge, whose branch name it gives.
        WorkItemView? workItem;
        try
        {
            if (!await _workItems.IsMergeAllowedAsync(run.WorkItemId))
                return AutoMergeOutcome.NotMerged;
            workItem = await _workItems.GetWorkItemAsync(run.WorkItemId);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Merge permission: could not read work item {WorkItemId} for run {RunId}; trying again next tick",
                run.WorkItemId, run.Id);
            return AutoMergeOutcome.NotMerged;
        }
        if (workItem is null)
            return AutoMergeOutcome.NotMerged;

        var before = run.PrAutoMerge;
        if (!await _runs.TrySetPrAutoMergeAsync(run.Id, before, PrAutoMerge.IldMerging, attemptHead: checkedHead))
            return AutoMergeOutcome.NotMerged;
        // Handing the claim back un-tries this head; a failure on an earlier head is not this head's.
        var untried = before == PrAutoMerge.IldFailed ? null : before;

        bool allowed;
        try
        {
            allowed = await _workItems.IsMergeAllowedAsync(run.WorkItemId) && await MayActAsync(run);
        }
        // The WorkItem server failing or timing out; anything else is a fault in ILD and surfaces, with the claim given back.
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _log.LogWarning(ex, "Merge permission: could not read it again for run {RunId}; trying again next tick", run.Id);
            allowed = false;
        }
        catch
        {
            await TrySetAutoMergeAsync(run.Id, untried, null);
            throw;
        }
        if (!allowed)
        {
            await TrySetAutoMergeAsync(run.Id, untried, null);
            return AutoMergeOutcome.NotMerged;
        }

        string? failure = null;
        try
        {
            if (!await _remote.MergePullRequestAsync(repoUrl, prNumber, checkedHead))
                failure = "the provider refused or could not complete the merge";
        }
        catch (RemoteHeadMovedException moved)
        {
            // Nothing was merged and the commit that was checked is no longer the head: not a failed
            // attempt. Hand it back so a later tick checks the new head's CI.
            _log.LogInformation(
                "Merge permission: head of {PrUrl} moved from {Expected} to {Current} before the merge; waiting for CI on the new head",
                run.PrUrl, moved.Expected, moved.Current ?? "an unknown commit");
            await TrySetAutoMergeAsync(run.Id, untried, null);
            return AutoMergeOutcome.HeadMoved;
        }
        catch (RemoteMergeQueueRequiredException)
        {
            failure = RemoteMergeQueueRequiredException.ForPerson;
        }
        catch (RemoteMergeRefusedException refused)
        {
            failure = $"the provider refused the merge: {refused.Reason}";
        }
        catch (Exception ex)
        {
            failure = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
        }

        if (failure is not null)
        {
            await FailAutoMergeAsync(run, failure);
            return AutoMergeOutcome.NotMerged;
        }

        await TrySetAutoMergeAsync(run.Id, PrAutoMerge.IldMerged, null);
        await RecordMergeAsync(run);
        await _eventLog.TryAppendAsync(run.Id, EventType.PrMerged, $"PR {run.PrUrl} merged by ILD (Merge permission)", _log);
        await _notifier.PrSnapshotChangedAsync(run.Id);

        var branch = run.BranchName ?? workItem.BranchName ?? RunWorktreeNaming.BranchFor(workItem.Id, run.Id);
        await MergedBranch.TryDeleteAsync(_remote, _claims, _eventLog, _log, run.WorkItemId, run.Id, repoUrl, branch);
        return AutoMergeOutcome.Merged;
    }

    /// <summary>
    /// A claim found at the start of a pass: the poller runs one pass at a time, so the pass that took it ended without
    /// settling it, as when ILD stopped between the claim and the merge's answer. Whether the merge was sent is not known,
    /// so it is not sent again: a merged pull request is recorded as ILD's merge, an open one is left to a person.
    /// </summary>
    private async Task SettleInterruptedMergeAsync(LoopRun run, RemotePrSnapshot snapshot)
    {
        if (snapshot.Merged)
            await TrySetAutoMergeAsync(run.Id, PrAutoMerge.IldMerged, null);
        else if (string.Equals(snapshot.State, "open", StringComparison.OrdinalIgnoreCase))
            await FailAutoMergeAsync(run, "ILD stopped during its merge, and the merge is not repeated");
        else
            await TrySetAutoMergeAsync(run.Id, null, null);
        await _notifier.PrSnapshotChangedAsync(run.Id);
    }

    private async Task FailAutoMergeAsync(LoopRun run, string failure)
    {
        await TrySetAutoMergeAsync(run.Id, PrAutoMerge.IldFailed, failure);
        await _eventLog.TryAppendAsync(run.Id, EventType.PrMergeFailed,
            $"Merge permission: ILD could not merge this PR ({failure}). Please merge it manually.", _log);
        await _notifier.PrSnapshotChangedAsync(run.Id);
    }

    /// <summary>
    /// Settle the attempt this pass holds the claim on. Nothing else moves the
    /// state off <see cref="PrAutoMerge.IldMerging"/>, so a write that does not
    /// land leaves it there for the next pass to settle, without merging again.
    /// </summary>
    private async Task TrySetAutoMergeAsync(Guid runId, PrAutoMerge? outcome, string? error)
    {
        try
        {
            await _runs.TrySetPrAutoMergeAsync(runId, PrAutoMerge.IldMerging, outcome, error);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Merge permission: could not record {Outcome} on run {RunId}", outcome, runId);
        }
    }

    /// <summary>Recorded beside the state while the provider keeps refusing to cancel; a person has been told once it is there.</summary>
    internal const string ProviderAutoMergeCancelFailed = "ILD could not cancel the provider's auto-merge, which an earlier version turned on.";

    /// <summary>
    /// Cancels the provider's auto-merge an earlier version of ILD turned on, so that only ILD merges, and only on Allow.
    /// A pull request that is merged or closed needs nothing and is not mentioned. A cancel that fails is tried again on
    /// every pass; once it has failed <see cref="ProviderAutoMergeCancels.FailuresBeforeAsking"/> times in a row, a
    /// person is asked, once, to cancel it at the provider.
    /// </summary>
    private async Task CancelProviderAutoMergeAsync(LoopRun run)
    {
        var state = run.PrAutoMerge!.Value;
        var repoUrl = RemotePrUrl.ExtractRepoUrl(run.PrUrl);
        var prNumber = RemotePrUrl.ExtractPrNumber(run.PrUrl);
        // A pull request URL that names no pull request was never armed: the arming needed its number.
        RemotePrStatus? status = repoUrl is null || prNumber is null
            ? null
            : await _remote.GetPullRequestStatusAsync(repoUrl, prNumber);
        if (status == RemotePrStatus.Merged && !run.IsPrMerged)
            await RecordMergeAsync(run);
        var cancelled = repoUrl is null || prNumber is null
            || status is RemotePrStatus.Merged or RemotePrStatus.Closed;
        if (!cancelled)
        {
            if (!await MayActAsync(run)) return;
            cancelled = await _remote.DisablePullRequestAutoMergeAsync(repoUrl!, prNumber!);
        }
        if (cancelled)
        {
            _cancels.Forget(run.Id);
            if (await _runs.TrySetPrAutoMergeAsync(run.Id, state, PrAutoMerge.Disarmed))
                await _notifier.PrSnapshotChangedAsync(run.Id);
            return;
        }

        if (_cancels.Failed(run.Id) < ProviderAutoMergeCancels.FailuresBeforeAsking || run.PrAutoMergeError == ProviderAutoMergeCancelFailed)
            return;
        if (!await _runs.TrySetPrAutoMergeAsync(run.Id, state, state, ProviderAutoMergeCancelFailed))
            return;
        await _eventLog.TryAppendAsync(run.Id, EventType.PrMergeFailed,
            $"ILD could not cancel the provider's auto-merge on {run.PrUrl}, which an earlier version turned on, so the provider "
            + "may still merge it whatever Merge is set to. Please cancel it at the provider. ILD keeps trying.", _log);
        await _notifier.PrSnapshotChangedAsync(run.Id);
    }

    /// <summary>Whether this tick is the run's first look at the pull request, and what it found.</summary>
    private sealed record ReviewPass(RemotePrReviewLedger Fetched, PrCommentDecision Decision, bool Seeding);

    private async Task<ReviewPass?> ReadReviewAsync(LoopRun run, string repoUrl, string prNumber)
    {
        var fetched = await _remote.GetPullRequestReviewLedgerAsync(repoUrl, prNumber);
        if (!string.IsNullOrEmpty(fetched.Message))
        {
            // Nothing was read, so there is nothing to record. Seeding from a
            // failed fetch would claim the run had seen an empty pull request.
            _log.LogDebug("PR review ledger unavailable for run {RunId}: {Message}", run.Id, fetched.Message);
            return null;
        }

        var state = PrCommentLedgerJson.TryParse(run.PrCommentLedger);
        return new ReviewPass(fetched, PrCommentDelivery.Decide(fetched, fetched.HeadSha, state), state is null);
    }

    /// <summary>
    /// Record what this tick hands over, against the ledger as it stands now
    /// rather than the copy this pass loaded before it went to the forge.
    ///
    /// That fetch costs seconds, and a person dropping a queued answer inside
    /// it puts a finding back. Writing the pre-computed ledger would revert
    /// that and leave the finding suppressed, so the decision is re-made
    /// against whatever the row says now — safe because it is a pure function
    /// of (what the forge said, the ledger).
    ///
    /// Which is exactly why the caller needs what came back: the re-decision is
    /// the one that happened, so it is the only honest answer to "what was this
    /// round handed". Reports the items the winning write recorded, or null when
    /// no write landed at all.
    /// </summary>
    private static async Task<IReadOnlyList<RemotePrReviewItem>?> RecordHandoverAsync(ILoopRunStore runs, Guid runId, ReviewPass review)
    {
        IReadOnlyList<RemotePrReviewItem> handed = Array.Empty<RemotePrReviewItem>();
        var recorded = await PrCommentLedgerWriter.MutateAsync(runs, runId, state =>
        {
            var decision = PrCommentDelivery.Decide(review.Fetched, review.Fetched.HeadSha, state);
            handed = decision.Items;
            return decision.Ledger;
        });
        return recorded ? handed : null;
    }

    private async Task<LoopRunNode?> ResolveRunNodeAsync(LoopRun run)
    {
        if (run.CurrentNodeId.HasValue)
        {
            var current = await _runs.GetRunNodeAsync(run.Id, run.CurrentNodeId.Value);
            if (current is { Status: LoopRunNodeStatus.WaitingHuman })
                return current;
        }

        var runNodes = await _runs.GetRunNodesAsync(run.Id);
        return runNodes
            .Where(node => node.Status == LoopRunNodeStatus.WaitingHuman)
            .OrderByDescending(node => node.StartedAt ?? node.CreatedAt)
            .FirstOrDefault();
    }
}
