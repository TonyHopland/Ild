using System.Text.Json.Serialization;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// Merged view of a WorkItem combining server-authoritative fields with
/// engine-only execution state. Replaces the local WorkItem entity.
/// </summary>
public sealed class WorkItemView
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public double Priority { get; set; }
    public RemoteWorkItemStatus Status { get; set; }
    public IReadOnlyList<string> Tags { get; set; } = Array.Empty<string>();
    public string? HumanFeedbackActions { get; set; }

    /// <summary>
    /// How this work item overrides the AI agent its AI nodes run against,
    /// and which agent the override targets. Read by the AI node executor.
    /// </summary>
    public RemoteAiProviderOverrideMode AiProviderOverride { get; set; }
    public Guid? AiProviderOverrideId { get; set; }

    /// <summary>The name of the agent the override targets, which is what says which one it is (ADR-0058): <see cref="AiProviderOverrideId"/> is null when this ILD lacks it.</summary>
    public string? AgentName { get; set; }

    /// <summary>The override targets an agent this ILD lacks or, on an item from before names, cannot name.</summary>
    public bool AgentIsMissing { get; set; }

    [JsonIgnore]
    public AiAgentOverride AgentOverride => new(AiProviderOverride, AiProviderOverrideId, AgentIsMissing);

    /// <summary>The name of the loop the item runs (ADR-0058); null until the item is queued or its tags change.</summary>
    public string? LoopName { get; set; }

    /// <summary>
    /// The branch every run of this item checks out, used verbatim with no
    /// per-run suffix. Null/blank means the generated <c>ild/wi-&lt;id&gt;-run-&lt;n&gt;</c>
    /// name. Distinct from <see cref="BranchName"/>, which is the branch the
    /// current run actually landed on. See ADR-0008.
    /// </summary>
    public string? BranchNameOverride { get; set; }

    /// <summary>
    /// The ref every run of this item branches from: fetched, reset to, and
    /// rebased onto by the Start node, and the branch the PR node targets.
    /// Null/blank means the repository's default branch. Pinned onto the
    /// <c>LoopRun</c> at creation, so editing it never redirects a run already
    /// under way. See ADR-0008.
    /// </summary>
    public string? BaseBranchOverride { get; set; }

    /// <summary>
    /// The issue this work item is linked to, or null. Stored with the work item on the WorkItem server
    /// (ADR-0046).
    /// </summary>
    public string? IssueUrl { get; set; }

    /// <summary>The item's permissions (ADR-0047), or its repository's defaults until they are written. Set on every view the manager returns; null only on a view built by hand.</summary>
    public RemoteWorkItemPermissions? Permissions { get; set; }

    /// <summary>
    /// The repository the item's next run is created on. Editable, and like the
    /// branch overrides never retroactive: see <see cref="RunRepositoryId"/>.
    /// </summary>
    public Guid? RepositoryId { get; set; }

    /// <summary>The repository an item from before addresses names by id, until a person confirms it; only filters go by it.</summary>
    public Guid? UnconfirmedRepositoryId { get; set; }

    /// <summary>The address of the item's repository, which is what says which one it is (ADR-0057); null when it has none.</summary>
    public string? RepositoryAddress { get; set; }

    /// <summary>Why this ILD cannot start the item, or null: it cannot tell the item's repository, which leaves <see cref="RepositoryId"/> null, or lacks its loop or AI agent.</summary>
    public WorkItemStartBlock? StartBlock { get; set; }

    // Engine-only fields (from LoopRun)

    /// <summary>
    /// The repository the current run was pinned to at creation, or
    /// <see cref="RepositoryId"/> when there is no current run or it pinned
    /// none. Whatever acts on this view's <see cref="WorktreePath"/>, branch,
    /// preview or PR reads this, so re-pointing the item never moves a run
    /// already under way. Code that holds a specific <c>LoopRun</c> reads that
    /// run's pinned repository directly instead.
    /// </summary>
    public Guid? RunRepositoryId
    {
        get => _runRepositoryId ?? RepositoryId;
        set => _runRepositoryId = value;
    }
    private Guid? _runRepositoryId;

    /// <summary>The repository whose providers the linked issue is matched against first: the item's, or its run's while this ILD cannot tell the item's.</summary>
    [JsonIgnore]
    public Guid? IssueRepositoryId => RepositoryId ?? RunRepositoryId;

    public Guid? CreatedByLoopRunId { get; set; }
    public Guid? CreatedByChatSessionId { get; set; }
    public Guid? CreatedByExternalGrantId { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? WorktreePath { get; set; }
    public string? BranchName { get; set; }

    /// <summary>
    /// The forge web page of <see cref="BranchName"/>. Set only by the single
    /// work item read, and null unless the worktree has the branch's
    /// remote-tracking ref and the repository's forge type gives an exact link.
    /// </summary>
    public string? BranchUrl { get; set; }

    /// <summary>Why the run's worktree cannot be read, when its pod is gone and could not be made again: the item still opens, and a retry of the run's node can make the pod again. Null otherwise.</summary>
    public string? WorktreeProblem { get; set; }
    public string? PrUrl { get; set; }
    public bool IsPrMerged { get; set; }
    public string? HumanFeedbackReason { get; set; }

    /// <summary>
    /// Why the item waits on a person when no run here says so: a start that failed
    /// before its run existed, a manual move to HumanFeedback with no live run, or what
    /// another ILD's run waits for. Null once a run starts here.
    /// </summary>
    public string? StatusReason { get; set; }

    /// <summary>When this ILD gave <see cref="StatusReason"/>; null when another did.</summary>
    public DateTime? StatusReasonAt { get; set; }

    /// <summary>
    /// Which ILD works on the item; null from a server without claims. While another one holds it, and after it stopped
    /// answering, everything this view takes from a run of this ILD is left out.
    /// </summary>
    public WorkItemClaimView? Claim { get; set; }

    public Guid? CurrentLoopRunId { get; set; }

    /// <summary>The item's newest run in any status, Completed included; null when it has none.</summary>
    public Guid? LatestLoopRunId { get; set; }

    /// <summary>
    /// Label of the node the current run is executing (resolved from the run's
    /// CurrentNodeId). Null when there is no active run or the run has not
    /// entered a node yet. Lets the taskboard show the step a running item is on
    /// without opening it.
    /// </summary>
    public string? CurrentNodeLabel { get; set; }
    public bool IsPreviewRunning { get; set; }

    /// <summary>Overall preview state: running, partial, failed, starting or stopped.</summary>
    public string PreviewState { get; set; } = "stopped";

    /// <summary>
    /// Badge-relevant PR status, projected from the current run's persisted PR
    /// snapshot. Lets the taskboard card surface the same CI/review/merge tags
    /// the detail dialog's PR view shows while the item is parked awaiting human
    /// feedback. Null when the current run has no PR snapshot yet.
    /// </summary>
    public WorkItemPrStatus? PrStatus { get; set; }

    /// <summary>
    /// Every pull request ever opened against this work item, newest first and
    /// deduplicated by URL. Unlike <see cref="PrUrl"/> — which only ever shows
    /// the <i>current</i> run's PR and therefore empties out the moment the run
    /// goes terminal — these belong to the work item and are held by the
    /// WorkItem server, so they survive the run completing, the item moving to
    /// Done, the retention sweeper deleting the run row, and this ILD instance
    /// being reset (WI-203).
    ///
    /// Added alongside <see cref="PrUrl"/> rather than replacing it: /api/v1 is
    /// add-only (ADR-0002), so <c>prUrl</c> keeps its "current run's PR"
    /// meaning for existing clients.
    /// </summary>
    public IReadOnlyList<WorkItemPullRequest> PullRequests { get; set; } = Array.Empty<WorkItemPullRequest>();

    /// <summary>
    /// The files attached to this work item, metadata only. The bytes live in
    /// the WorkItem server's database and are fetched one attachment at a time
    /// from the attachment routes, so no read of the item ever carries them.
    /// </summary>
    public IReadOnlyList<RemoteWorkItemAttachment> Attachments { get; set; } = Array.Empty<RemoteWorkItemAttachment>();

    /// <summary>The ids among <see cref="Attachments"/> a run agent uploaded (ADR-0044). Filled when one item is read, empty on lists.</summary>
    public IReadOnlyList<Guid> AgentUploadedAttachmentIds { get; set; } = Array.Empty<Guid>();

    /// <summary>How many requests of any kind (ADR-0048) on this item still wait for a person.</summary>
    public int PendingRequestCount { get; set; }

    /// <summary>
    /// Set on a Ready item the latest scheduler pass left in Ready because its
    /// repository had reached its parallelism limit; null for every other item.
    /// </summary>
    public RepositoryParallelismHold? RepositoryParallelismHold { get; set; }

    /// <summary>
    /// Set on a Ready item the latest scheduler pass left in Ready because this
    /// instance had no free slot; null for every other item.
    /// </summary>
    public ConcurrencyLimitHold? ConcurrencyLimitHold { get; set; }

    /// <summary>Set on a Ready item that could not be claimed because another claimed item works on its branch; null for every other item.</summary>
    public BranchHold? BranchHold { get; set; }

    /// <summary>
    /// True while the run host is making the run's container or pod, before the
    /// first command can run in it. A display state derived on this instance; it
    /// is not a work item status and never reaches the WorkItem Server.
    /// </summary>
    public bool PreparingContainer { get; set; }

    /// <summary>
    /// Where a person can move the item's card on the taskboard: one entry for every column but its own. Null, and so left
    /// out, in what an agent is answered with, as agents do not move cards.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<WorkItemMove>? Moves { get; set; } = [];
}

/// <summary>
/// One pull request in a work item's history. ADR-0008 gives each run at most
/// one PR, so an item accumulates one entry per run that opened one — but the
/// entry must outlive the run it was observed on, so it carries everything a
/// client needs to render the link without one.
/// </summary>
/// <param name="Url">The PR's URL — the identity a history entry is deduplicated on.</param>
/// <param name="RunId">
/// The most recent run that reported this PR and still exists on this ILD
/// instance — the run that opened it, unless a later run pointed back at the
/// same PR. Null when no such run is left to link to, which is the normal state
/// for an entry whose runs have been reclaimed.
/// </param>
/// <param name="Merged">Whether the PR was observed merged.</param>
/// <param name="Status">
/// Last known badge-relevant status, projected from the run's PR snapshot.
/// That snapshot is throwaway ILD-local state, so this is null once the run
/// that held it is gone — unlike the link itself.
/// </param>
/// <param name="CreatedAt">When the PR was first recorded against this work item.</param>
public sealed record WorkItemPullRequest(
    string Url,
    Guid? RunId,
    bool Merged,
    WorkItemPrStatus? Status,
    DateTime? CreatedAt);

/// <summary>
/// What a list needs of a <see cref="RemotePrSnapshot"/>, projected onto a work item without
/// the full snapshot (body, conversation): the CI verdict, review decision and mergeability a
/// badge shows, and why <see cref="PrMergeGate"/> would refuse a merge, which Needs you labels by.
/// </summary>
public sealed record WorkItemPrStatus(
    string State,
    bool Merged,
    bool? Mergeable,
    string? MergeableState,
    RemotePrCiStatus Ci,
    bool Approved,
    bool ChangesRequested,
    string? MergeRefusal)
{
    /// <summary>The status of <paramref name="snapshot"/>; null when there is no snapshot.</summary>
    public static WorkItemPrStatus? From(RemotePrSnapshot? snapshot)
        => snapshot is null
            ? null
            : new WorkItemPrStatus(
                snapshot.State,
                snapshot.Merged,
                snapshot.Mergeable,
                snapshot.MergeableState,
                snapshot.Ci,
                snapshot.Approved,
                snapshot.ChangesRequested,
                PrMergeGate.Refusal(snapshot));
}
