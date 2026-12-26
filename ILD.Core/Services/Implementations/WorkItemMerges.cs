using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>Merging a work item's pull request, and continuing the run on what became of it.</summary>
internal sealed class WorkItemMerges
{
    internal const string HeadMovedRefusal = "New commits were pushed after this merge was asked for. Check them, then merge again.";

    internal const string MergedButNotContinued = "The pull request is merged, but the run could not go on from it.";

    private readonly IWorkItemServerClient _server;
    private readonly IWorkItemServerOptionsResolver _options;
    private readonly ILoopRunStore _loopRunStore;
    private readonly IProviderStore _providerStore;
    private readonly IRemoteProvider _remoteProvider;
    private readonly IEventLogService _eventLog;
    private readonly IRequestEvents _requestEvents;
    private readonly AgentTerminalHolds _terminals;
    private readonly ILogger _logger;
    private readonly WorkItemReader _reader;
    private readonly WorkItemAnswers _answers;
    private readonly BootstrapCredentials _instance;
    private readonly IWorkItemClaims? _claims;

    public WorkItemMerges(
        IWorkItemServerClient server,
        IWorkItemServerOptionsResolver options,
        ILoopRunStore loopRunStore,
        IProviderStore providerStore,
        IRemoteProvider remoteProvider,
        IEventLogService eventLog,
        IRequestEvents requestEvents,
        AgentTerminalHolds terminals,
        ILogger logger,
        WorkItemReader reader,
        WorkItemAnswers answers,
        BootstrapCredentials instance,
        IWorkItemClaims? claims)
    {
        _claims = claims;
        _instance = instance;
        _server = server;
        _options = options;
        _loopRunStore = loopRunStore;
        _providerStore = providerStore;
        _remoteProvider = remoteProvider;
        _eventLog = eventLog;
        _requestEvents = requestEvents;
        _terminals = terminals;
        _logger = logger;
        _reader = reader;
        _answers = answers;
    }

    public async Task<bool> RecordPullRequestAsync(WorkItemActor actor, string workItemId, string prUrl, Guid? loopRunId, bool merged = false, DateTime? createdAt = null)
    {
        if (string.IsNullOrWhiteSpace(prUrl)) return false;

        try
        {
            var opts = await _options.ResolveForWorkItemAsync(workItemId);
            return await _server.RecordPullRequestAsync(opts, workItemId, prUrl, loopRunId, merged, createdAt, actor);
        }
        catch (InvalidOperationException) { return false; /* No remote — local only. */ }
    }

    public async Task RecordMergeAsync(string workItemId, Guid runId, string prUrl, WorkItemActor? mergedBy = null, DateTime? createdAt = null)
    {
        var actor = mergedBy ?? WorkItemActor.System(_instance.Username, "pr merge");
        // The server first: once the run says merged, a read of the item may report it under a system actor.
        try
        {
            if (!await RecordPullRequestAsync(actor, workItemId, prUrl, runId, merged: true, createdAt))
                _logger.LogWarning("The WorkItem Server did not take the merge of {PrUrl} under {Actor} on work item {WorkItemId}", prUrl, actor.Username, workItemId);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Could not record the merge of {PrUrl} under {Actor} on work item {WorkItemId}", prUrl, actor.Username, workItemId);
        }
        await _loopRunStore.SetPrMergedAsync(runId);
    }

    public Task<MergePullRequestResult?> MergePullRequestAsync(WorkItemActor mergedBy, string workItemId, bool deleteBranch, string? pinnedHeadSha = null)
        => MergeAsync(mergedBy, workItemId, deleteBranch, requireParked: false, pinnedHeadSha);

    public Task<MergePullRequestResult?> MergeGreenPullRequestAsync(WorkItemActor mergedBy, string workItemId, bool deleteBranch)
        => MergeAsync(mergedBy, workItemId, deleteBranch, requireParked: true);

    public async Task<PullRequestHeadRead?> ReadPullRequestHeadAsync(string workItemId)
    {
        if (await _reader.GetWorkItemAsync(workItemId) is not { } wi) return null;
        if (string.IsNullOrEmpty(wi.PrUrl))
            return new PullRequestHeadRead(null, null, "Work item has no linked pull request.");
        if (wi.RunRepositoryId == null)
            return new PullRequestHeadRead(null, null, "The work item's pull request cannot be read: no remote provider or repository.");
        var repo = await _providerStore.GetRepositoryByIdAsync(wi.RunRepositoryId.Value);
        var prNumber = RemotePrUrl.ExtractPrNumber(wi.PrUrl);
        if (repo is null || prNumber is null)
            return new PullRequestHeadRead(null, null, $"Could not find the pull request '{wi.PrUrl}'.");
        var snapshot = await _remoteProvider.GetPullRequestSnapshotAsync(repo.CloneUrl, prNumber);
        return snapshot is null
            ? new PullRequestHeadRead(null, null, "The pull request's state could not be read. Try again.")
            : new PullRequestHeadRead(wi.PrUrl, snapshot.HeadSha, null);
    }

    private async Task<MergePullRequestResult?> MergeAsync(WorkItemActor mergedBy, string workItemId, bool deleteBranch, bool requireParked, string? pinnedHeadSha = null)
    {
        var wi = await _reader.GetWorkItemAsync(workItemId);
        if (wi == null) return null;
        // The operator's merge has nothing to say about an item with no run; a grant is told why nothing was merged.
        if (wi.CurrentLoopRunId == null)
            return !requireParked ? null : new MergePullRequestResult(false, "The run is not parked on its pull request node (the work item has no run), so there is nothing to merge.", false, null);

        if (string.IsNullOrEmpty(wi.PrUrl))
            return new MergePullRequestResult(false, "Work item has no linked pull request.", false, null);
        if (wi.RunRepositoryId == null)
            return new MergePullRequestResult(false, "Work item has no repository.", false, null);

        var repo = await _providerStore.GetRepositoryByIdAsync(wi.RunRepositoryId.Value);
        if (repo == null)
            return new MergePullRequestResult(false, "Repository not found.", false, null);

        var prNumber = RemotePrUrl.ExtractPrNumber(wi.PrUrl);
        if (prNumber == null)
            return new MergePullRequestResult(false, $"Could not derive a PR number from '{wi.PrUrl}'.", false, null);

        var runId = wi.CurrentLoopRunId.Value;
        // Held from before anything reaches the forge until the edge has fired: a merge made while the run cannot
        // go on would leave it parked for good.
        using var advancing = _terminals.AdvanceOrRefuse(runId);
        // Every merge, the operator's and a grant's, goes through the one gate on a fresh read of the pull request,
        // and names the commit that was read. A grant must also find the run parked on its pull request node.
        if (requireParked)
        {
            var run = await _loopRunStore.GetByIdAsync(runId);
            if (run is not { Status: LoopRunStatus.WaitingHuman, IsHalted: false }
                || !string.Equals(run.HumanFeedbackReason, HumanFeedbackReasons.PrAwaitingMerge, StringComparison.Ordinal))
                return new MergePullRequestResult(false, "The run is not parked on its pull request node, so there is nothing to merge.", false, null);
        }

        var current = await _remoteProvider.GetPullRequestSnapshotAsync(repo.CloneUrl, prNumber);
        // Merged elsewhere, so not under the caller's name.
        if (current is { Merged: true })
            await RecordMergeAsync(wi.Id, runId, wi.PrUrl);
        var headMoved = pinnedHeadSha is not null && current is not null && current.HeadSha != pinnedHeadSha;
        var refusal = current is null ? "The pull request's state could not be read. Try again."
            : headMoved ? HeadMovedRefusal
            : PrMergeGate.Refusal(current);
        if (refusal is not null)
        {
            // What the gate refused on may still be a state the template has an edge for, which the person is offered.
            var suggested = current is null ? null : SuggestedEdge(PrNodeEdges.ActiveStates(current), await LoadWiredPrEdgesAsync(runId));
            var gone = headMoved || current is { Merged: true } || current is not null && !string.Equals(current.State, "open", StringComparison.OrdinalIgnoreCase);
            return new MergePullRequestResult(false, refusal, false, null) { SuggestedEdge = suggested, NoLongerHolds = gone };
        }
        var expectedHeadSha = current!.HeadSha;

        if (_claims is not null) await _claims.RequireAsync(wi.Id, runId);
        bool merged;
        string? providerRefusal = null;
        try { merged = await _remoteProvider.MergePullRequestAsync(repo.CloneUrl, prNumber, expectedHeadSha); }
        catch (RemoteMergeRefusedException refused)
        {
            merged = false;
            providerRefusal = refused.Reason;
        }
        catch (RemoteHeadMovedException)
        {
            return new MergePullRequestResult(false, "The pull request's head moved on before the merge, so CI must pass again on the new head.", false, null);
        }
        catch (RemoteMergeQueueRequiredException)
        {
            await _eventLog.TryAppendAsync(runId, EventType.PrMergeFailed, $"Merge of {wi.PrUrl} refused: {RemoteMergeQueueRequiredException.ForPerson}", _logger);
            return new MergePullRequestResult(false, $"{RemoteMergeQueueRequiredException.ForPerson} Please merge it yourself.", false, null);
        }

        // The history entry goes in first, ahead of the snapshot read, the branch and the edge: the WorkItem Server keeps
        // whoever reports a merge first, and the forge's merge webhook (recorded as "pr webhook") races this call. What is
        // left is the instant between the forge's answer and this write, which is accepted: it is a single call, where the
        // work after it takes seconds.
        if (merged)
            await RecordMergeAsync(wi.Id, runId, wi.PrUrl, mergedBy);

        // Never the run's stored snapshot: it is as old as the last poll, and the
        // answer to "what happened to the pull request" is whatever it is now.
        var fresh = await _remoteProvider.GetPullRequestSnapshotAsync(repo.CloneUrl, prNumber);

        var wired = await LoadWiredPrEdgesAsync(runId);
        if (!merged)
        {
            if (fresh is { Merged: true })
                await RecordMergeAsync(wi.Id, runId, wi.PrUrl);
            // A pull request merged elsewhere is not a failed merge.
            if (fresh is null || !PrNodeEdges.ActiveStates(fresh).Contains(LoopOutputs.OnMerged))
                await _eventLog.TryAppendAsync(runId, EventType.PrMergeFailed,
                    providerRefusal is null ? $"Merge of {wi.PrUrl} failed" : $"Merge of {wi.PrUrl} refused: {providerRefusal}", _logger);
            return await HandleRefusedMergeAsync(wi.Id, runId, fresh, wired, mergedBy, providerRefusal);
        }

        await _requestEvents.StaleAsync(RequestKinds.Merge, wi.Id, _ => true, "The pull request was merged.");

        await _eventLog.TryAppendAsync(runId, EventType.PrMerged,
            $"PR {wi.PrUrl} merged by {mergedBy.Detail ?? mergedBy.Username}", _logger);

        // Branch deletion is best effort: a failure after a successful merge is
        // reported but never blocks loop continuation.
        var branchDeleted = false;
        string? branchWarning = null;
        if (deleteBranch)
        {
            var branch = wi.BranchName ?? RunWorktreeNaming.BranchFor(wi.Id, runId);
            branchWarning = await MergedBranch.TryDeleteAsync(_remoteProvider, _claims, _eventLog, _logger, wi.Id, runId, repo.CloneUrl, branch);
            branchDeleted = branchWarning is null;
        }

        if (await GoOnFromMergeAsync(wi.Id, runId, fresh, wired, mergedBy) is null)
            branchWarning = branchWarning is null ? MergedButNotContinued : $"{branchWarning} {MergedButNotContinued}";

        return new MergePullRequestResult(true, null, branchDeleted, branchWarning);
    }

    /// <summary>
    /// Continue the run after a merge, or answer null when its item is not this ILD's any more or the WorkItem server cannot
    /// be reached: the pull request is merged all the same, so this must not read as a merge to try again.
    /// </summary>
    private async Task<string?> GoOnFromMergeAsync(string workItemId, Guid runId, RemotePrSnapshot? fresh, PrNodeWiring wired, WorkItemActor? mergedBy)
    {
        try
        {
            return await FireMergeEdgeAsync(workItemId, runId, LoopOutputs.OnMerged, fresh, wired, mergedBy);
        }
        catch (Exception ex) when (ex is WorkItemClaimedException or WorkItemServerNoAnswerException or HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "The pull request of work item {WorkItemId} is merged, but run {RunId} could not go on from it", workItemId, runId);
            return null;
        }
    }

    /// <summary>
    /// A merge the forge refused. The fresh snapshot says why: a pull request merged
    /// elsewhere, a conflict or failed checks continue the run along the edge for that
    /// (or the node's standard output when the template does not wire it); anything else
    /// leaves the node waiting with an error, and <c>on_rejected</c> / <c>on_abandoned</c>
    /// are only proposed, because they send the run somewhere the person did not ask to go.
    /// </summary>
    private async Task<MergePullRequestResult> HandleRefusedMergeAsync(
        string workItemId, Guid runId, RemotePrSnapshot? fresh, PrNodeWiring wired, WorkItemActor? mergedBy, string? providerRefusal)
    {
        var refusedWith = providerRefusal is null ? null : $"The provider refused the merge: {providerRefusal}";
        if (fresh is null)
            return new MergePullRequestResult(false,
                refusedWith ?? "The pull request was not merged and its state could not be read. Try again.", false, null);

        var states = PrNodeEdges.ActiveStates(fresh);
        var edge = states.Contains(LoopOutputs.OnMerged) ? LoopOutputs.OnMerged
            : PrNodeEdges.HighestPriority(states.Where(x => x is LoopOutputs.OnMergeConflict or LoopOutputs.OnCiFailed));
        if (edge is not null)
        {
            var output = edge == LoopOutputs.OnMerged
                ? await GoOnFromMergeAsync(workItemId, runId, fresh, wired, mergedBy)
                : await FireMergeEdgeAsync(workItemId, runId, edge, fresh, wired, mergedBy);
            if (output is null)
                return new MergePullRequestResult(false, MergedButNotContinued, false, null) { NoLongerHolds = true };
            return new MergePullRequestResult(false, null, false, null) { FiredEdge = edge, FiredOutput = output };
        }

        var reason = states.Contains(LoopOutputs.OnAbandoned) ? "The pull request is closed without being merged."
            : refusedWith is not null ? refusedWith
            : fresh.ChangesRequested ? "A reviewer requested changes, so the pull request cannot be merged yet."
            : fresh.Ci == RemotePrCiStatus.Pending ? "Required checks are still running, so the pull request cannot be merged yet."
            : !fresh.Approved ? "The pull request is not approved, or branch protection blocks the merge."
            : "The forge refused the merge (branch protection or permissions).";
        return new MergePullRequestResult(false, reason, false, null) { SuggestedEdge = SuggestedEdge(states, wired) };
    }

    /// <summary>The edge a refused merge proposes, never fires: <c>on_rejected</c> or <c>on_abandoned</c>, when the template wires it.</summary>
    private static string? SuggestedEdge(IReadOnlyCollection<string> states, PrNodeWiring wired)
    {
        var suggested = states.Contains(LoopOutputs.OnRejected) ? LoopOutputs.OnRejected
            : states.Contains(LoopOutputs.OnAbandoned) ? LoopOutputs.OnAbandoned
            : null;
        return suggested is not null && wired.Names.Contains(suggested) ? suggested : null;
    }

    /// <summary>The run's PR node and the custom edges wired from it, read once per click.</summary>
    private readonly record struct PrNodeWiring(Guid? NodeId, HashSet<string> Names);

    private async Task<PrNodeWiring> LoadWiredPrEdgesAsync(Guid runId)
    {
        var run = await _loopRunStore.GetByIdAsync(runId);
        if (run?.CurrentNodeId is not { } nodeId) return new PrNodeWiring(null, new HashSet<string>(StringComparer.Ordinal));
        var edges = await _loopRunStore.GetEdgesForNodeIdsAsync(new[] { nodeId });
        var names = edges
            .Where(e => e.SourceNodeId == nodeId && e.EdgeType == EdgeType.Custom && !string.IsNullOrEmpty(e.Name))
            .Select(e => e.Name!)
            .ToHashSet(StringComparer.Ordinal);
        return new PrNodeWiring(nodeId, names);
    }

    /// <summary>
    /// Continue the run along <paramref name="edge"/>, once, and return the output that
    /// carried it. An edge the template does not wire would park the run as a failed
    /// node, so the node's standard output stands in: OnSuccess for a merge, OnFailure
    /// for a conflict or failed checks, with the edge's own description as the input.
    /// The event records both, so the run shows what the state chose and what fired.
    /// The other states are first written into the poller's baseline, so a later poll
    /// does not act on them; the edge being delivered is left out, so when it is wired
    /// a poll delivers it if this does not. The engine's WaitingHuman check lets only one of this and
    /// a concurrent poll complete the node. A run that has ended, or is not waiting at
    /// its PR node, has nothing to continue.
    /// </summary>
    private async Task<string> FireMergeEdgeAsync(
        string workItemId, Guid runId, string edge, RemotePrSnapshot? fresh, PrNodeWiring wired, WorkItemActor? mergedBy)
    {
        if (wired.NodeId is { } prNodeId && fresh is not null)
        {
            var states = PrNodeEdges.ActiveStates(fresh);
            states.Remove(edge);
            await _loopRunStore.TryRecordPrPollAsync(runId, prNodeId, PrSnapshotJson.Serialize(fresh), string.Join(",", states));
        }

        var reason = PrNodeEdges.Describe(edge, fresh, null, workItemId);
        string output;
        WorkItemAnswers.HumanAnswer answer;
        if (wired.Names.Contains(edge))
        {
            output = edge;
            answer = WorkItemAnswers.HumanAnswer.Edge(edge, reason);
        }
        else
        {
            var success = edge == LoopOutputs.OnMerged;
            output = success ? nameof(EdgeType.OnSuccess) : nameof(EdgeType.OnFailure);
            answer = (success ? WorkItemAnswers.HumanAnswer.Approval(reason) : WorkItemAnswers.HumanAnswer.Rejection(reason))
                with { EdgeName = $"{edge} (not wired) → {output}" };
        }

        try { await _answers.DeliverHumanFeedbackAsync(workItemId, runId, answer, answeredBy: mergedBy); }
        catch (RunClosedException) { }
        catch (HumanFeedbackRefusedException) { }
        catch (RunBeingRemovedException) { }
        return output;
    }
}
