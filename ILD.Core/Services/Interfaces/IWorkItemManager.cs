using ILD.Core.Services.Remote;
using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>An item's title and repository, without the rest of it.</summary>
public sealed record WorkItemBrief(string Title, Guid? RepositoryId, Guid? UnconfirmedRepositoryId = null, RemoteWorkItemStatus? Status = null);

public enum WorkItemDeletionOutcome { Deleted, NotFound, HasDependents, RunNotEnded }

/// <param name="Dependents">The titles of the items that depend on it, when that is why it was not deleted.</param>
public sealed record WorkItemDeletion(WorkItemDeletionOutcome Outcome, IReadOnlyList<string>? Dependents = null);

/// <summary>A delete reached the WorkItem Server and no answer came, so the item may have been deleted.</summary>
public sealed class WorkItemDeleteUnansweredException(Exception inner) : HttpRequestException(inner.Message, inner);

public interface IWorkItemManager
{
    Task<string> CreateWorkItemAsync(WorkItemActor actor, string title, string description, Guid? repositoryId);
    /// <param name="issueLinkChecked">
    /// <paramref name="issueUrl"/> is the address an earlier attempt of this keyed create checked and sent, as the provider names it,
    /// before its answer was lost: it goes as given, so a create
    /// the server already made is finished whether or not the issue's provider answers now.
    /// </param>
    Task<string> CreateWorkItemAsync(WorkItemActor actor, string title, string description, Guid? repositoryId, Guid? createdByLoopRunId, IEnumerable<string>? tags = null, Guid? createdByChatSessionId = null, string? branchNameOverride = null, string? baseBranchOverride = null, Guid? createdByExternalGrantId = null, string? issueUrl = null, RemoteWorkItemPermissions? permissions = null, string? idempotencyKey = null, bool issueLinkChecked = false, RemoteAiProviderOverrideMode? aiProviderOverride = null, Guid? aiProviderOverrideId = null, bool issueUrlByPerson = false);

    /// <summary>
    /// Edit the server-held fields of a work item; null leaves a field alone, and an edit that changes nothing writes nothing. Blank clears <paramref name="branchNameOverride"/>
    /// and <paramref name="baseBranchOverride"/> back to the default (generated per-run naming, and the repository's default
    /// branch respectively), and <see cref="Guid.Empty"/> takes the agent off the override. The branches and
    /// <paramref name="repositoryId"/> only affect the item's next run. New <paramref name="tags"/> also choose its loop
    /// again (ADR-0058). Throws <see cref="RepositoryAddressException"/> or
    /// <see cref="Implementations.AiAgentNameException"/> for a repository or agent the item cannot name. An empty
    /// <paramref name="issueUrl"/> unlinks the issue; a refused one throws <see cref="IssueLinkRefusedException"/>.
    /// False when there is no such work item.
    /// </summary>
    Task<bool> UpdateAsync(WorkItemActor actor, string workItemId, string? title = null, string? description = null, IEnumerable<string>? tags = null, RemoteAiProviderOverrideMode? aiProviderOverride = null, Guid? aiProviderOverrideId = null, string? branchNameOverride = null, string? baseBranchOverride = null, Guid? repositoryId = null, string? issueUrl = null, bool issueUrlByPerson = false);
    Task<WorkItemView?> GetWorkItemAsync(string workItemId);

    /// <summary>
    /// The title and repository of each given item, in one call to the WorkItem server however many there are. An item that
    /// does not exist is left out. Throws <see cref="HttpRequestException"/> when the server cannot be reached.
    /// </summary>
    Task<IReadOnlyDictionary<string, WorkItemBrief>> GetBriefsAsync(IReadOnlyCollection<string> ids);

    /// <summary>Whether the item's Merge permission is Allow, read without building the item's view; false when the item does not exist.</summary>
    Task<bool> IsMergeAllowedAsync(string workItemId);

    /// <summary>Sets the item's permissions as <paramref name="actor"/> (a human). Null when the item does not exist; throws <see cref="WorkItemIldConflictException"/> when the item's block changed meanwhile.</summary>
    Task<RemoteWorkItemPermissions?> SetPermissionsAsync(WorkItemActor actor, string workItemId, RemoteWorkItemPermissions permissions);

    /// <summary>
    /// Move a card to a drop spot in its column, given the cards directly above
    /// and below it. With a card above, the item lands directly after it in the
    /// whole board's order (every status), the card below only being checked to
    /// exist; otherwise directly before the card below. The WorkItem server
    /// places it in one transaction, renumbering the whole board in the same
    /// order when no number is left between the neighbours. The item is announced
    /// once; a renumber is announced once for the whole board.
    /// </summary>
    Task<ReorderOutcome> ReorderAsync(WorkItemActor actor, string workItemId, string? aboveId, string? belowId);

    /// <summary>
    /// Server-authoritative listing. Queries the WorkItemServer and merges
    /// engine-only fields from LoopRun rows.
    /// </summary>
    Task<IReadOnlyList<WorkItemView>> ListAsync(
        RemoteWorkItemStatus? status,
        Guid? createdByLoopRunId,
        Guid? repositoryId,
        int skip,
        int take);

    /// <summary>
    /// Lightweight, relationship-aware listing for agent triage. Returns
    /// bodiless <see cref="WorkItemSummary"/> rows carrying dependency ids,
    /// reverse-edge counts, and an actionable flag, filtered/sorted/paged per
    /// <paramref name="query"/>. The whole graph is loaded once to resolve
    /// reverse edges and dependency status, so a single call lets the agent
    /// reconstruct the dependency graph without per-item lookups.
    /// </summary>
    Task<IReadOnlyList<WorkItemSummary>> ListSummariesAsync(WorkItemListQuery query);

    /// <summary>
    /// One page of full work items filtered, ordered and paged per
    /// <paramref name="query"/>, with the total matching the filter across
    /// every page. Engine-only fields are merged for the returned page only, and a
    /// creator filter matches the creator the view shows: its current run's,
    /// else the item's own.
    /// </summary>
    Task<WorkItemPage> ListPageAsync(WorkItemListQuery query);

    /// <summary>
    /// The number of items in every status, and of those that cannot start here, under the
    /// repository, search and tag filters of <paramref name="query"/>. Its
    /// status, ordering and paging are ignored.
    /// </summary>
    Task<WorkItemCounts> CountAsync(WorkItemListQuery query);

    /// <summary>The items another ILD holds, whose requests here nobody can decide now.</summary>
    Task<IReadOnlySet<string>> ListHeldElsewhereAsync();

    /// <summary>Every distinct tag carried by any work item, sorted case-insensitively.</summary>
    Task<IReadOnlyList<string>> ListTagsAsync();

    /// <summary>The tags of all items, most recently used first, without any loop's name.</summary>
    Task<IReadOnlyList<string>> SuggestTagsAsync();

    /// <summary>
    /// Aggregate the backlog (optionally scoped to <paramref name="repositoryId"/>)
    /// into status/priority counts and blocked-vs-actionable totals, with no
    /// bodies. Lets an agent orient before drilling into individual items.
    /// </summary>
    Task<BacklogSummary> GetBacklogSummaryAsync(Guid? repositoryId);
    /// <summary>
    /// Move the item to a status by that status's own rule; false when the rule refuses the move. A person's move on the
    /// taskboard goes through <see cref="IBoardMoves"/>; agents queue with this. Backlog refuses an item with a live run,
    /// which is <see cref="CleanupToBacklogAsync"/>'s job, nothing here moves an item to Running or Human Feedback, and
    /// a Done item goes back to Backlog or the Work queue only by <see cref="MoveCardAsync"/>.
    /// </summary>
    Task<bool> MoveAsync(WorkItemActor actor, string workItemId, RemoteWorkItemStatus targetStatus);

    /// <summary>
    /// A person's move of a card, already allowed by the taskboard's rules. With <paramref name="abandonRunId"/> the item
    /// is cleaned up to Backlog or Done; without one no run is ended. <see cref="ReorderOutcome.RunChanged"/>, with nothing
    /// done, when the item's run is not the one that says. A drop spot places the card as <see cref="ReorderAsync"/> does, with
    /// the server's write that changes the column, so it lands in place or does not move.
    /// </summary>
    Task<ReorderOutcome> MoveCardAsync(
        WorkItemActor actor, string workItemId, RemoteWorkItemStatus column, Guid? abandonRunId, string? aboveId, string? belowId);

    /// <summary>
    /// Generic transition entry point. Mirrors the remote server transition contract.
    /// </summary>
    /// <param name="reason">Why the item needs a person, for the needs-attention notification.</param>
    /// <param name="humanFeedbackReason">
    /// Short label stored on the run for frontend UI routing; falls back to
    /// <paramref name="reason"/> when null. Written only onto the run
    /// <paramref name="currentLoopRunId"/> names: a run inferred from the work
    /// item may have its label cleared, but is never given one.
    /// </param>
    Task<bool> TransitionAsync(
        WorkItemActor actor,
        string workItemId,
        RemoteWorkItemStatus targetStatus,
        string? reason = null,
        string? actions = null,
        Guid? currentLoopRunId = null,
        string? humanFeedbackReason = null);

    /// <summary>
    /// Move the item to HumanFeedback for a reason no run carries — a start that
    /// failed before its run existed — recording <paramref name="reason"/> as the
    /// item's own status reason. No run is touched.
    /// </summary>
    Task<bool> ParkWithoutRunAsync(WorkItemActor actor, string workItemId, string reason);

    Task<bool> AddDependencyAsync(WorkItemActor actor, string workItemId, string dependsOnWorkItemId);

    /// <summary>
    /// Why <paramref name="workItemId"/> may not depend on
    /// <paramref name="dependsOnWorkItemId"/>: it is the item itself, no such
    /// item exists, or the edge would close a cycle. Null when it may. The
    /// check <see cref="AddDependencyAsync"/> makes before it adds an edge.
    /// </summary>
    Task<string?> CheckNewDependencyAsync(string workItemId, string dependsOnWorkItemId);
    Task<bool> RemoveDependencyAsync(WorkItemActor actor, string workItemId, string dependsOnWorkItemId);
    Task<IReadOnlyList<WorkItemView>> GetDependenciesAsync(string workItemId);
    Task<IReadOnlyList<WorkItemView>> GetDependentsAsync(string workItemId);

    /// <summary>Only the ids and titles of the items that depend on this one, without reading every item.</summary>
    Task<IReadOnlyList<RemoteWorkItemDependent>> GetDependentBriefsAsync(string workItemId);

    /// <summary>
    /// The work item's history from the WorkItem server, newest first, each entry
    /// paired with the value it replaced. A Baseline save that names no loop run's
    /// work item gets the one of the run that created the item, when that run is
    /// one of this instance's. Null when there is no such work item.
    /// </summary>
    Task<IReadOnlyList<RemoteWorkItemHistoryEntry>?> GetHistoryAsync(string workItemId, CancellationToken ct = default);
    /// <summary>
    /// Link a PR to a work item by hand: records it against the item and, when
    /// the item still has a current run, points that run at it too.
    /// </summary>
    Task<bool> LinkPullRequestAsync(WorkItemActor actor, string workItemId, string prUrl);

    /// <summary>
    /// Record a PR against the work item on the WorkItem server, which is where
    /// a work item's PRs live: a run's worktree, branch and PR snapshot are
    /// throwaway ILD-local state, but the PR touches the repository and belongs
    /// to the item, so it has to outlive both the run and this ILD instance
    /// (WI-203). Idempotent on the URL — every path that learns something about
    /// a PR (the PR node opening one, the heartbeat reporting a merge, a human
    /// linking one) reports it here, and reporting the same PR again updates it
    /// in place. Returns false when there is no remote configured or the server
    /// rejected the write; callers treat it as best-effort, since the next read
    /// of the item re-reports anything its runs still carry.
    /// </summary>
    Task<bool> RecordPullRequestAsync(WorkItemActor actor, string workItemId, string prUrl, Guid? loopRunId, bool merged = false, DateTime? createdAt = null);

    /// <summary>
    /// Record that the pull request of run <paramref name="runId"/> is merged: on the work item's own record under
    /// <paramref name="mergedBy"/> (ILD itself when null) and on the run. Every way of making or noticing a merge goes
    /// through here. The WorkItem Server not taking it is logged, never thrown: the merge is made either way, and the
    /// next read of the item re-reports it from the run.
    /// </summary>
    Task RecordMergeAsync(string workItemId, Guid runId, string prUrl, WorkItemActor? mergedBy = null, DateTime? createdAt = null);
    Task<bool> CleanupToDoneAsync(WorkItemActor actor, string workItemId);
    Task<bool> CleanupToBacklogAsync(WorkItemActor actor, string workItemId);

    /// <summary>
    /// Commit any uncommitted changes in the work item's current run worktree
    /// and push its branch to origin, using the same built-in repository
    /// functionality the PR node uses. Lets a human keep work produced by a
    /// loop that has no PR node. Returns the pushed branch name on success, or
    /// an error message describing why the push could not happen.
    /// </summary>
    Task<(bool Success, string? Branch, string? Error)> CommitAndPushBranchAsync(string workItemId);

    /// <summary>
    /// The inverse of <see cref="CommitAndPushBranchAsync"/>: pick up commits that
    /// landed on the run branch's own remote counterpart after the run started — a
    /// human fix, a review commit, another ILD instance — by fetching origin and
    /// rebasing the worktree's branch onto <c>origin/&lt;branch&gt;</c>. Syncing onto
    /// the repository's default branch is the Start node's job (ADR-0006) and is
    /// deliberately not done here.
    ///
    /// <para>
    /// Runs with the orchestrator's repository credentials, which is the whole point:
    /// the agent can reach neither the token nor the askpass
    /// helper, so an agent that needs the latest remote commits asks for this rather
    /// than running <c>git pull</c> itself.
    /// </para>
    /// </summary>
    Task<PullBranchResult> PullBranchAsync(string workItemId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The forge web page of <paramref name="workItem"/>'s run branch, or null
    /// when the branch has not been pushed (its worktree has no remote-tracking
    /// ref for it), the repository or its provider is gone, or the forge type or
    /// clone URL cannot give an exact link. Local git only: no fetch and no
    /// credentials, so the answer reflects the worktree's last fetch or push.
    /// A failing check yields null rather than an exception.
    /// </summary>
    Task<string?> GetBranchUrlAsync(WorkItemView workItem);
    /// <summary>
    /// Answer the parked node of run <paramref name="runId"/> along its success
    /// edge. Like every answer below, it is delivered only when that run is the
    /// work item's active run and waits on a person; otherwise it throws
    /// <c>HumanFeedbackRefusedException</c> (or
    /// <see cref="ILD.Data.Stores.RunClosedException"/> for a run that has
    /// ended) and nothing is written. False when there is no such work item.
    /// With <paramref name="expectedRunNodeId"/>, it is also refused once
    /// another execution of a node is the one waiting.
    /// </summary>
    Task<bool> SubmitHumanFeedbackInputAsync(string workItemId, Guid runId, string input, WorkItemActor? answeredBy = null, Guid? expectedRunNodeId = null);
    Task<bool> SubmitHumanFeedbackRespondAsync(string workItemId, Guid runId, string input, WorkItemActor? answeredBy = null, Guid? expectedRunNodeId = null);

    /// <summary>
    /// Route the parked node to its named output <paramref name="edgeName"/>
    /// (a Human node button), passing <paramref name="input"/> as the node's
    /// output for downstream <c>{{Node.Input}}</c>.
    /// </summary>
    Task<bool> SubmitHumanFeedbackEdgeAsync(string workItemId, Guid runId, string edgeName, string input, WorkItemActor? answeredBy = null, Guid? expectedRunNodeId = null);
    Task<bool> RejectHumanFeedbackAsync(string workItemId, Guid runId, string? input = null, WorkItemActor? answeredBy = null, Guid? expectedRunNodeId = null);

    /// <summary>
    /// Answer the execution <paramref name="runNodeId"/> of the parked node with
    /// the output a button of that name sends: OnSuccess as approve, OnFailure as
    /// reject, any other name as that custom edge, each with
    /// <paramref name="input"/>. Refused like the answers above, and also when
    /// the waiting execution is a different one.
    /// </summary>
    Task<bool> SubmitHumanFeedbackAnswerAsync(string workItemId, Guid runId, Guid runNodeId, string output, string input, WorkItemActor? answeredBy = null, bool decidesOpenPrRequest = false);

    /// <summary>
    /// Merge the pull request linked to the work item's current run on the
    /// remote provider as <paramref name="mergedBy"/>, through the same gate as every merge
    /// (<see cref="Remote.PrMergeGate"/>), pinned to the head commit that was read; a refusal is returned with its
    /// reason and nothing is merged. When <paramref name="deleteBranch"/> is set, delete the source branch afterwards
    /// (best effort). On a successful merge the loop is advanced along the <c>OnMerged</c> edge and the merge is
    /// recorded under <paramref name="mergedBy"/>. A merge the forge refuses after the gate passed may move the run along
    /// the edge for why. Returns <c>null</c> when the work item or its current run cannot be found.
    /// </summary>
    Task<MergePullRequestResult?> MergePullRequestAsync(WorkItemActor mergedBy, string workItemId, bool deleteBranch, string? pinnedHeadSha = null);

    /// <summary>The work item's pull request and the head commit the provider reports for it now. Null when the work item does not exist.</summary>
    Task<PullRequestHeadRead?> ReadPullRequestHeadAsync(string workItemId);

    /// <summary>
    /// Merge on behalf of a grant with control of work. Unlike the operator's merge, the run must also be parked on its PR node;
    /// otherwise it is the same gate and the same handling of a forge refusal (<see cref="MergePullRequestResult.FiredEdge"/>).
    /// Null when the work item does not exist.
    /// </summary>
    Task<MergePullRequestResult?> MergeGreenPullRequestAsync(WorkItemActor mergedBy, string workItemId, bool deleteBranch);
    Task<bool> DeleteAsync(WorkItemActor actor, string workItemId);

    /// <summary>
    /// A deletion a person decides: <see cref="DeleteAsync"/>, unless other items depend on this one, or, with
    /// <paramref name="unlessRunning"/>, it has a run that has not ended. With <paramref name="earlierDeleteUnanswered"/> an item
    /// that is gone was deleted by that attempt, and what this ILD keeps about it is cleared now.
    /// </summary>
    Task<WorkItemDeletion> DeleteUnlessNeededAsync(
        WorkItemActor actor, string workItemId, bool unlessRunning = false, bool earlierDeleteUnanswered = false);

    /// <summary>
    /// The files attached to a work item, metadata only. Null when there is no
    /// such work item. The bytes live in the WorkItem server's database and come
    /// back one at a time from <see cref="GetAttachmentAsync"/>.
    /// </summary>
    Task<IReadOnlyList<RemoteWorkItemAttachment>?> ListAttachmentsAsync(string workItemId, CancellationToken ct = default);

    /// <summary>
    /// Store files against a work item. The WorkItem server has the last word on
    /// every limit — it is reachable without an ILD instance — so its refusal
    /// travels back as an outcome carrying the reason rather than as an
    /// exception a caller would report as an outage.
    /// </summary>
    Task<AttachmentUploadResult> AddAttachmentsAsync(WorkItemActor actor, string workItemId, IReadOnlyList<RemoteAttachmentUpload> files, CancellationToken ct = default);

    /// <summary>One attachment's bytes, with the content type to serve them as. Null when either id is unknown.</summary>
    Task<(byte[] Content, string ContentType, string FileName)?> GetAttachmentAsync(string workItemId, Guid attachmentId, CancellationToken ct = default);

    Task<bool> DeleteAttachmentAsync(WorkItemActor actor, string workItemId, Guid attachmentId, CancellationToken ct = default);

    /// <summary>
    /// Applies a work item edit request exactly as asked if the item's fields (and, for an edit that changes them, its
    /// dependencies) still equal <paramref name="expected"/>, atomically on the WorkItem server; otherwise nothing changes and
    /// the outcome is <see cref="WorkItemEditOutcome.Conflict"/>. An edit whose item still matches but whose additions
    /// would now close a cycle, name a missing item or link an issue the provider refuses is
    /// <see cref="WorkItemEditOutcome.Refused"/>: nothing changes. History records the change as <paramref name="actor"/>'s.
    /// A write sent without an answer is <see cref="WorkItemEditOutcome.Unanswered"/>.
    /// </summary>
    /// <param name="earlierWriteUnanswered">
    /// An earlier attempt sent this edit and got no answer: an item that no longer equals <paramref name="expected"/> but holds
    /// what the edit asks for, as the server stores it, is then that attempt's write and the edit counts as applied.
    /// </param>
    Task<WorkItemEditResult> ApplyEditAsync(
        WorkItemActor actor, string workItemId, RequestPayloads.WorkItemEdit edit, RequestPayloads.WorkItemEditSnapshot expected,
        bool earlierWriteUnanswered = false, CancellationToken ct = default);
}

public enum WorkItemEditOutcome
{
    Applied,

    /// <summary>The item changed since the request was made, or no longer exists; nothing was applied.</summary>
    Conflict,

    /// <summary>The item matches but a part of the edit cannot be done now; nothing was applied and the request may be tried again.</summary>
    Refused,

    /// <summary>The write was sent and no answer came, so it may have been made.</summary>
    Unanswered,
}

/// <param name="Error">Why nothing was applied.</param>
public sealed record WorkItemEditResult(WorkItemEditOutcome Outcome, string? Error = null);

/// <summary>
/// Outcome of a <see cref="IWorkItemManager.MergePullRequestAsync"/> call.
/// <paramref name="Merged"/> reports whether the remote merge succeeded;
/// <paramref name="Error"/> carries the reason when it did not. When branch
/// deletion was requested, <paramref name="BranchDeleted"/> says whether it
/// succeeded and <paramref name="BranchWarning"/> describes a best-effort
/// delete failure that did not block the merge.
/// </summary>
public sealed record MergePullRequestResult(
    bool Merged,
    string? Error,
    bool BranchDeleted,
    string? BranchWarning)
{
    /// <summary>The pull request is closed or merged, or its head moved past the pinned commit: what was asked to be merged is gone.</summary>
    public bool NoLongerHolds { get; init; }

    /// <summary>The reserved PR edge the click fired when the merge was refused but the pull request's state still decided the run's next step.</summary>
    public string? FiredEdge { get; init; }

    /// <summary>The output that carried the run on: <see cref="FiredEdge"/>, or OnSuccess / OnFailure when the template does not wire that edge.</summary>
    public string? FiredOutput { get; init; }

    /// <summary>An edge the person may choose instead (nothing was fired), when one clearly fits the refusal.</summary>
    public string? SuggestedEdge { get; init; }
}

/// <summary>
/// What <see cref="IWorkItemManager.PullBranchAsync"/> did, or why it could not.
/// An outcome rather than a bool because the caller — most often an AI node — has
/// a different next move for each: commit first, resolve the listed conflicts,
/// push before pulling, or simply carry on.
/// </summary>
public enum PullBranchOutcome
{
    /// <summary>The branch was rebased onto its remote counterpart.</summary>
    Updated,

    /// <summary>The remote counterpart held nothing the branch did not already have.</summary>
    AlreadyUpToDate,

    /// <summary>The branch has never been pushed, so there is nothing to pull. A no-op, not an error.</summary>
    NoRemoteBranch,

    /// <summary>Uncommitted changes would be rewritten by the rebase. Commit (or discard) them first.</summary>
    DirtyWorktree,

    /// <summary>The rebase hit merge conflicts; it was aborted, so the branch is exactly as it was.</summary>
    Conflict,

    /// <summary>
    /// Git declined the rebase outright — untracked files in the way, a hook
    /// refusing it, an unusable upstream — so nothing was applied and there are no
    /// conflicted files to resolve. Distinct from <see cref="Conflict"/> because a
    /// caller told "conflict" with an empty file list goes looking for conflict
    /// markers that do not exist; the reason is in the message.
    /// </summary>
    RebaseRefused,

    /// <summary>Everything else: no worktree, no repository, unresolvable branch, failed fetch.</summary>
    Failed,
}

public enum ReorderOutcome
{
    Moved,

    /// <summary>The item to move does not exist.</summary>
    NotFound,

    /// <summary>No neighbour was given, or one is the item itself or does not exist.</summary>
    InvalidNeighbour,

    /// <summary>The move to the target status was refused by its rule.</summary>
    TransitionRefused,

    /// <summary>The item's run is not the one the board move was agreed for; nothing changed.</summary>
    RunChanged,

    /// <summary>The run was ended for the move, which was then refused.</summary>
    RunEndedNotMoved,
}

/// <summary>
/// Outcome of a <see cref="IWorkItemManager.PullBranchAsync"/> call.
/// <paramref name="Message"/> is human- and agent-readable and always set.
/// <paramref name="Files"/> holds the paths standing in the way — the conflicted
/// ones for <see cref="PullBranchOutcome.Conflict"/>, the uncommitted ones for
/// <see cref="PullBranchOutcome.DirtyWorktree"/> — and is empty otherwise.
/// </summary>
public sealed record PullBranchResult(
    PullBranchOutcome Outcome,
    string? Branch,
    string Message,
    IReadOnlyList<string> Files)
{
    /// <summary>
    /// True when the branch is in sync with its remote counterpart afterwards.
    /// <see cref="PullBranchOutcome.NoRemoteBranch"/> counts: there is nothing to
    /// be out of sync with until the branch is pushed.
    /// </summary>
    public bool Success => Outcome
        is PullBranchOutcome.Updated
        or PullBranchOutcome.AlreadyUpToDate
        or PullBranchOutcome.NoRemoteBranch;
}

/// <param name="Error">Why the pull request could not be read; null when <paramref name="PrUrl"/> and <paramref name="HeadSha"/> are its.</param>
public sealed record PullRequestHeadRead(string? PrUrl, string? HeadSha, string? Error);
