using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Remote;

namespace ILD.Core.Services.Implementations;

public class PrSyncService : IPrSyncService
{
    private readonly ILoopRunStore _loopRunStore;
    private readonly IProviderStore _providers;
    private readonly IEventLogService _eventLog;
    private readonly IWorkItemManager _workItems;
    private readonly ILoopEngine _loopEngine;
    private readonly IPrStatusPoller _poller;
    private readonly BootstrapCredentials _instance;
    private readonly ILogger<PrSyncService> _logger;

    private readonly AgentTerminalHolds _holds;
    private readonly IServiceScopeFactory _scopes;
    private readonly IWorkItemClaims? _claims;

    public PrSyncService(
        ILoopRunStore loopRunStore,
        IProviderStore providers,
        IEventLogService eventLog,
        IWorkItemManager workItems,
        ILoopEngine loopEngine,
        IPrStatusPoller poller,
        BootstrapCredentials instance,
        AgentTerminalHolds holds,
        IServiceScopeFactory scopes,
        ILogger<PrSyncService>? logger = null,
        IWorkItemClaims? claims = null)
    {
        _claims = claims;
        _holds = holds;
        _scopes = scopes;
        _loopRunStore = loopRunStore;
        _providers = providers;
        _eventLog = eventLog;
        _workItems = workItems;
        _loopEngine = loopEngine;
        _poller = poller;
        _instance = instance;
        _logger = logger ?? NullLogger<PrSyncService>.Instance;
    }

    public async Task HandleWebhookAsync(WebhookPayload payload, IReadOnlyCollection<Guid> providerIds)
    {
        if (payload == null || string.IsNullOrEmpty(payload.PullRequestUrl)) return;
        var run = await FindRunAsync(payload.PullRequestUrl, providerIds);
        if (run == null) return;

        using var advancing = _holds.TryAdvance(run.Id);
        if (advancing is null)
        {
            _holds.WhenClosed(run.Id, () => _ = HandleLaterAsync(payload, providerIds));
            return;
        }

        if (!string.IsNullOrEmpty(payload.Comment))
            await RecordCommentAsync(run, payload.Comment);

        var edgeName = MapWebhookToEdge(payload, out var merged);

        if (merged)
        {
            // Per-run PRs (ADR-0008) mean a webhook can arrive for an *old*
            // run's still-open PR. Merge bookkeeping must stay on the run that
            // owns the PR — tagging whatever run is "current" instead could
            // mark the wrong run merged and flip the item to Done while another
            // run is mid-flight.
            var webhook = WorkItemActor.System(_instance.Username, "pr webhook");
            await _workItems.RecordMergeAsync(run.WorkItemId, run.Id, run.PrUrl!, webhook, run.StartedAt ?? run.CreatedAt);

            // An active run completes through its own graph (PR node signal →
            // ... → Cleanup → Done). Only when the merged PR belongs to the
            // work item's current run and that run has no engine path left to
            // resume — it is terminal, or parked on a failure that only a
            // person's retry moves on — does the merge finish the item here. A
            // parked run is ended first, so it gives up its concurrency slot.
            if (run.Status is LoopRunStatus.Failed or LoopRunStatus.Cancelled || run.IsParkedOnFailure)
            {
                var latest = await _loopRunStore.GetLatestByWorkItemAsync(run.WorkItemId);
                if (latest?.Id == run.Id && await MayFinishAsync(run))
                {
                    var reason = $"PR {run.PrUrl} merged";
                    if (run.IsParkedOnFailure)
                        await _loopEngine.StopRunAsync(run.Id, reason);
                    await _workItems.TransitionAsync(webhook, run.WorkItemId, RemoteWorkItemStatus.Done,
                        reason: reason, currentLoopRunId: run.Id);
                }
            }
        }

        if (edgeName != null && await TryResumeAsync(run, edgeName, payload))
            // This webhook has resumed the run itself. Waking the heartbeat as
            // well would race a second resume against it for the same node: a
            // changes-requested review carries its prose as the comment, so
            // before this it did both — signalled on_rejected here and pulsed
            // the pass that would have signalled on_rejected too.
            return;

        // Nothing was resumed, so prose on the payload is something no edge has
        // accounted for — an approving review's body, a plain comment, a
        // rejection on a node that does not wire on_rejected. Make the heartbeat
        // early and let it decide: firing on_comment here would bypass every
        // throttle it has — the delivered ledger, ILD's own marker, the
        // cut-short-review check — since all of them live in the poll pass and
        // none of them here.
        if (!string.IsNullOrEmpty(payload.Comment))
            _poller.Pulse();
    }

    private async Task<LoopRun?> FindRunAsync(string prUrl, IReadOnlyCollection<Guid> providerIds)
    {
        foreach (var run in await _loopRunStore.GetAllByPrUrlAsync(prUrl))
        {
            if (await RunRepository.IdOfAsync(run, _workItems) is { } repositoryId
                && await _providers.GetRepositoryByIdAsync(repositoryId) is { } repository
                && providerIds.Contains(repository.RemoteProviderId))
                return run;
        }

        return null;
    }

    /// <summary>False when the item is another ILD's to finish. Throws when the server does not answer, so that the sender of the webhook sees it failed.</summary>
    private async Task<bool> MayFinishAsync(LoopRun run)
    {
        if (_claims is null) return true;
        var check = await _claims.ConfirmAsync(run.WorkItemId, run.Id);
        return check is ClaimCheck.NoAnswer ? throw new WorkItemServerNoAnswerException() : check is ClaimCheck.Held;
    }

    /// <summary>A webhook that arrived while the run's agent terminal was open, handled now that it has closed. Lost if ILD stops first.</summary>
    private async Task HandleLaterAsync(WebhookPayload payload, IReadOnlyCollection<Guid> providerIds)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IPrSyncService>().HandleWebhookAsync(payload, providerIds);
            _poller.Pulse();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not handle the webhook of {PullRequest} after its run's agent terminal closed", payload.PullRequestUrl);
        }
    }

    /// <summary>
    /// Record a PR comment as a human answer on the PR's run — but only while
    /// that run is its work item's active run. The PR outlives its run: a
    /// comment arriving after the run ended, or once another run has taken over
    /// the item, is part of neither run's conversation and is not recorded.
    /// </summary>
    private async Task RecordCommentAsync(LoopRun run, string comment)
    {
        if ((await _loopRunStore.GetActiveByWorkItemAsync(run.WorkItemId))?.Id != run.Id)
        {
            _logger.LogInformation("PR comment for run {RunId}, which is not its work item's active run, not recorded", run.Id);
            return;
        }

        try
        {
            await _eventLog.AppendAsync(run.Id, EventType.HumanFeedbackReceived, comment);
        }
        catch (RunClosedException ex)
        {
            // The run ended between the check above and the write.
            _logger.LogInformation(ex, "PR comment for ended run {RunId} not recorded", run.Id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record the PR comment on run {RunId}", run.Id);
        }
    }

    /// <summary>
    /// Resume the run on <paramref name="edgeName"/>, and report whether it
    /// happened. Connected-only (mirrors the PR heartbeat poller): a named
    /// custom edge with no wired connection parks the run ("missing edge
    /// connection"), so emit only when the PR node actually wires that edge.
    /// No fallback to OnSuccess/OnFailure for any state.
    /// </summary>
    private async Task<bool> TryResumeAsync(LoopRun run, string edgeName, WebhookPayload payload)
    {
        var runNode = await ResolveRunNodeAsync(run);
        if (runNode == null)
            return false;

        var edges = await _loopRunStore.GetEdgesForNodeIdsAsync(new[] { runNode.LoopNodeId });
        var connected = edges.Any(e => e.SourceNodeId == runNode.LoopNodeId
            && e.EdgeType == EdgeType.Custom
            && string.Equals(e.Name, edgeName, StringComparison.Ordinal));
        if (!connected)
            return false;

        // Same reason text as the heartbeat path, so a node behaves identically
        // whichever resume path reached it first. The webhook's own comment is
        // the better rejection detail when it has one; the persisted snapshot
        // (last heartbeat tick) supplies the rest.
        var snapshot = PrSnapshotJson.TryParse(run.PrSnapshot);
        var reason = PrNodeEdges.Describe(edgeName, snapshot, payload.Comment, run.WorkItemId);
        // Whether a person wrote the review is decided as the heartbeat decides it, from the pull request's own
        // reviews (ADR-0018): the webhook payload names no author. A review the stored result does not show yet is left
        // to the heartbeat, which reads the pull request itself, so the answer does not depend on which path is first.
        var signal = NodeSignal.Custom(edgeName, reason);
        if (edgeName == LoopOutputs.OnRejected)
        {
            var counted = snapshot is null ? null : PrAuthor.NewChangesRequestedByPerson(snapshot, run.PrReviewCountedAt);
            if (snapshot is null || (counted is null && !PrAuthor.HasChangesRequestedAfter(snapshot, run.PrReviewCountedAt)))
            {
                _poller.Pulse();
                return true;
            }
            // Counted only with the signal, so a review the run was never told of still refills the budget.
            await _loopEngine.SignalNodeResultAsync(run.Id, runNode.Id, (row, _) =>
            {
                var at = PrAuthor.NewChangesRequestedByPerson(snapshot, row.PrReviewCountedAt);
                row.PrReviewCountedAt = at ?? row.PrReviewCountedAt;
                return Task.FromResult<(NodeSignal, bool)?>((signal, at is not null));
            });
            return true;
        }
        await _loopEngine.SignalNodeResultAsync(run.Id, runNode.Id, signal, byPerson: false);
        return true;
    }

    public Task<bool> IsPullRequestMergedAsync(string prUrl) => Task.FromResult(false);

    public Task SyncPullRequestCommentsAsync(string workItemId, string prUrl) => Task.CompletedTask;

    public async Task RegisterWorkItemPrLinkAsync(string workItemId, string prUrl)
        => await _workItems.LinkPullRequestAsync(WorkItemActor.System(_instance.Username, "pr link"), workItemId, prUrl);

    public async Task<string?> GetPrUrlForWorkItemAsync(string workItemId)
    {
        var run = await _loopRunStore.GetLatestByWorkItemAsync(workItemId);
        return run?.PrUrl;
    }

    /// <summary>
    /// Map a webhook payload to the PR-node custom edge it should fire, and
    /// report whether it represents a merge (for IsPrMerged bookkeeping).
    /// Mirrors the heartbeat poller's edge vocabulary so both resume paths stay
    /// consistent: changes-requested → <c>on_rejected</c>, closed-without-merge
    /// → <c>on_abandoned</c>, merged → <c>on_merged</c>.
    /// </summary>
    private static string? MapWebhookToEdge(WebhookPayload payload, out bool merged)
    {
        merged = string.Equals(payload.MergeStatus, "merged", StringComparison.OrdinalIgnoreCase)
            || string.Equals(payload.EventType, "pull_request.merged", StringComparison.OrdinalIgnoreCase);
        if (merged)
            return LoopOutputs.OnMerged;

        if (string.Equals(payload.MergeStatus, "changes_requested", StringComparison.OrdinalIgnoreCase)
            || string.Equals(payload.MergeStatus, "rejected", StringComparison.OrdinalIgnoreCase))
            return LoopOutputs.OnRejected;

        if (string.Equals(payload.MergeStatus, "closed", StringComparison.OrdinalIgnoreCase))
            return LoopOutputs.OnAbandoned;

        return null;
    }

    private async Task<LoopRunNode?> ResolveRunNodeAsync(LoopRun run)
    {
        if (run.CurrentNodeId.HasValue)
        {
            var current = await _loopRunStore.GetRunNodeAsync(run.Id, run.CurrentNodeId.Value);
            if (current != null && (current.Status == LoopRunNodeStatus.WaitingHuman || current.Status == LoopRunNodeStatus.Failed))
                return current;
        }

        var runNodes = await _loopRunStore.GetRunNodesAsync(run.Id);
        return runNodes
            .Where(node => node.Status == LoopRunNodeStatus.WaitingHuman || node.Status == LoopRunNodeStatus.Failed)
            .OrderByDescending(node => node.StartedAt ?? node.CreatedAt)
            .FirstOrDefault();
    }
}
