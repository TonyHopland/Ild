using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq.Expressions;
using ILD.Data.Enums;

namespace ILD.Data.Entities;

public class LoopRun : IHasUpdatedAt, IOfWorkItemServer
{
    [Key]
    public Guid Id { get; set; }

    [Required]
    public string WorkItemId { get; set; } = string.Empty;

    [Required]
    [ForeignKey("LoopTemplateVersion")]
    public Guid LoopTemplateVersionId { get; set; }

    public LoopRunStatus Status { get; set; }

    [Required]
    [MaxLength(128)]
    public RecoveryPolicy RecoveryPolicy { get; set; }

    public bool IsPaused { get; set; }

    /// <summary>
    /// When true the run was halted by a human watching the live view: the
    /// in-flight AI node was interrupted and the run parked at
    /// <see cref="LoopRunStatus.WaitingHuman"/> awaiting a steer/resume. Cleared
    /// when the run resumes. Distinguishes a halted run from a node-driven
    /// WaitingHuman park (Human/PR node) so the UI can show the steer window.
    /// </summary>
    public bool IsHalted { get; set; }

    /// <summary>
    /// Who caused the halt, when <see cref="IsHalted"/> is set. Null means a
    /// human pressed Halt — which is what every row written before shutdown
    /// draining existed says, and what a run resumed by any path says again
    /// (every path that clears <see cref="IsHalted"/> nulls this too, or a
    /// later human halt would be auto-resumed out from under the person who
    /// asked for it).
    /// </summary>
    public HaltReason? HaltReason { get; set; }

    /// <summary>
    /// The run was parked by the shutdown drain, not by a person: the halt this
    /// process inflicted on itself on the way out, and the one it resumes on the
    /// next start.
    /// </summary>
    public static readonly Expression<Func<LoopRun, bool>> ShutdownHalted =
        r => r.Status == LoopRunStatus.WaitingHuman
            && r.IsHalted
            && r.HaltReason == Enums.HaltReason.Shutdown;

    /// <summary>
    /// The run needs a driver again and nobody else is coming for it: either a
    /// crash left it <see cref="LoopRunStatus.Running"/> with its driving loop
    /// gone, or the shutdown drain parked it on the way out. The two arrive at
    /// startup in different row shapes but want the same answer to the only
    /// question startup asks — is this ours to pick up?
    ///
    /// Written out rather than composed from <see cref="ShutdownHalted"/>
    /// because EF has to translate this one whole; the two say the same thing
    /// about a drained run and change together.
    /// </summary>
    public static readonly Expression<Func<LoopRun, bool>> Recoverable =
        r => r.Status == LoopRunStatus.Running
            || (r.Status == LoopRunStatus.WaitingHuman
                && r.IsHalted
                && r.HaltReason == Enums.HaltReason.Shutdown);

    /// <summary>
    /// A run parked by a Provider Interruption and eligible for the opt-in
    /// automatic retry: throttled, and not paused by a person on top of that.
    /// Deliberately narrower than "halted" — every other halt reason belongs to
    /// somebody else (a human, startup, the traversal cap).
    /// </summary>
    public static readonly Expression<Func<LoopRun, bool>> ThrottleParked =
        r => r.Status == LoopRunStatus.WaitingHuman
            && r.IsHalted
            && r.HaltReason == Enums.HaltReason.Throttled
            && !r.IsPaused;

    private static readonly Func<LoopRun, bool> ShutdownHaltedHere = ShutdownHalted.Compile();
    private static readonly Func<LoopRun, bool> RecoverableHere = Recoverable.Compile();

    /// <summary>
    /// <see cref="ShutdownHalted"/> asked of this run. The readers that decide
    /// whether to auto-resume — recovery, the startup reconciler, the stuck-run
    /// watchdog and the drain's own tests — go through the one expression, in
    /// memory here and in SQL where a store queries for them, so the two cannot
    /// drift apart.
    /// </summary>
    [NotMapped]
    public bool IsShutdownHalted => ShutdownHaltedHere(this);

    /// <summary><see cref="Recoverable"/> asked of this run.</summary>
    [NotMapped]
    public bool IsRecoverable => RecoverableHere(this);

    /// <summary>
    /// Parked on a failure rather than at a question or by a halt: a node failed
    /// with nowhere to go, out of memory or otherwise, or the run loop crashed. Only a person's retry moves
    /// it on.
    /// </summary>
    [NotMapped]
    public bool IsParkedOnFailure => Status == LoopRunStatus.WaitingHuman && !IsHalted
        && HumanFeedbackReason is HumanFeedbackReasons.NodeFailed or HumanFeedbackReasons.RunCrashed or HumanFeedbackReasons.OutOfMemory;

    /// <summary>
    /// The live AI session id captured mid-stream by the active adapter, so a
    /// halted run can be resumed against the SAME agent session. Written by the
    /// AI node executor in its own DI scope as the session id arrives.
    /// </summary>
    [MaxLength(256)]
    public string? CurrentAiSessionId { get; set; }

    /// <summary>
    /// One-shot guidance the human supplied when resuming a halted AI node. The
    /// AI node executor consumes it as the next message to the resumed session
    /// and clears it so a later visit doesn't re-apply it.
    /// </summary>
    public string? SteeringNote { get; set; }

    /// <summary>
    /// When true the run is pinned: its worktree, branch and session snapshots
    /// are not removed when it ends, and the worktree retention sweeper never
    /// reclaims them nor deletes the run. Stays pinned until a human clears the
    /// mark. See ADR-0008.
    /// </summary>
    public bool Retain { get; set; }

    /// <summary>
    /// True when the run was ended because it lost its work item, or cancelled while its item is on another server.
    /// Nobody decided about its work, which may exist nowhere
    /// else, so its worktree, branch and sessions stay for as long as finished runs are kept, or until a person cleans up.
    /// </summary>
    public bool WorkKept { get; set; }

    /// <summary>The app setting that holds the id of the WorkItem server this ILD uses.</summary>
    public const string ServerIdSetting = "workItemServer.serverId";

    /// <summary>
    /// The WorkItem server the run's item is on. Item numbers are each server's own, so on another server the run is left
    /// alone. Null until a server has said which it is.
    /// </summary>
    public Guid? ServerId { get; set; }

    /// <summary>
    /// The run was cancelled and its item is still to be moved to Needs you: the server did not answer then. The item's
    /// claim is kept until the move is made.
    /// </summary>
    public bool ItemToMove { get; set; }

    /// <summary>Why the run waits for the WorkItem server, for a person to read; null when it does not.</summary>
    [MaxLength(512)]
    public string? ServerWait { get; set; }

    public int NodeExecutionCount { get; set; }

    /// <summary>
    /// AI nodes this run has executed since a human last touched it. Bounded by
    /// the <c>ai.maxTraversals</c> app setting; reaching it parks the run for a
    /// person instead of failing it. Reset to zero whenever the run passes
    /// through human interaction — a Human node, a PR node awaiting merge, or
    /// any resume a person triggers. Persisted rather than counted in memory so
    /// a restart mid-loop cannot hand the graph a fresh budget.
    /// </summary>
    public int AiTraversalCount { get; set; }

    /// <summary>
    /// Automatic resumes of a Provider Interruption park this run has taken
    /// since a human last touched it — the opt-in <c>throttle.autoResume</c>
    /// retry, bounded so a provider that stays throttled for hours parks the
    /// run for a person instead of being retried forever. Refilled by exactly
    /// what refills <see cref="AiTraversalCount"/>, and deliberately by nothing
    /// else: an automatic resume is not a human touch, so it must not hand
    /// itself a fresh budget of either kind.
    /// </summary>
    public int ThrottleAutoResumeCount { get; set; }

    /// <summary>
    /// When the provider said the limit behind a Provider Interruption park
    /// lifts, in UTC, as read off its own notice ("resets 9:40am (UTC)"). Null
    /// when the notice named no time, or named one that could not be trusted —
    /// most providers state a zone only sometimes. Written with every such park
    /// and cleared with the halt, so it never describes an older interruption
    /// than the one the run is sitting in. It is a floor on the automatic retry,
    /// never a schedule of its own: nothing fires because this time arrived,
    /// only later than it.
    /// </summary>
    public DateTime? ThrottleResetAt { get; set; }

    public DateTime? StartedAt { get; set; }

    public DateTime? CompletedAt { get; set; }

    public Guid? CurrentNodeId { get; set; }

    // Transient bridge: the LoopNodeEdge the engine just traversed to reach
    // CurrentNodeId. Set by the engine when it follows an outgoing edge, then
    // consumed and cleared when the destination node's first LoopRunNode row
    // is created. Persisted so that a crash between edge-resolution and
    // run-node creation doesn't lose the edge attribution.
    public Guid? IncomingEdgeId { get; set; }

    [MaxLength(1024)]
    public string? WorktreePath { get; set; }

    [MaxLength(256)]
    public string? BranchName { get; set; }

    // A rename of BranchName a person asked for that the engine has not applied
    // yet: git is never changed under a running agent, so it waits for the next
    // node boundary (or is applied at once on a parked run). Written only by the
    // targeted store writers; a full-row save never carries it. See ADR-0008.
    [MaxLength(256)]
    public string? PendingBranchName { get; set; }

    // How the last rename request ended: "Branch renamed `a` → `b`" or "Dropped: why".
    // Kept so the run can show the outcome after the pending name is cleared.
    [MaxLength(1024)]
    public string? BranchRenameNote { get; set; }

    // The work item's base-branch override as it stood when this run was
    // created. Null means "the repository's default branch" — the base every
    // run had before overrides existed — so old rows need no backfill. Pinned
    // rather than re-read so that editing the work item mid-run cannot move the
    // ref the Start node built from out from under the PR node. See ADR-0008.
    [MaxLength(256)]
    public string? BaseBranchOverride { get; set; }

    // Decided when this run was created: BranchName was already on origin, so
    // the run checks it out and pushes to it instead of creating it.
    public bool UseExistingBranch { get; set; }

    [MaxLength(2048)]
    public string? PrUrl { get; set; }

    public bool IsPrMerged { get; set; }

    public Guid? RepositoryId { get; set; }

    /// <summary>
    /// The number of the claim on the work item this run was started under. The run may go on only while that is still
    /// the item's number. Null on a run from before claims, which the server knows as 0.
    /// </summary>
    public long? ClaimNumber { get; set; }

    public Guid? CreatedByLoopRunId { get; set; }

    [MaxLength(512)]
    public string? HumanFeedbackReason { get; set; }

    // Output of the node on the most recently traversed incoming edge.
    // Source of truth for {{Node.Input}} in prompt rendering.
    public string? PreviousNodeOutput { get; set; }

    // Payload supplied by an external actor (human response, webhook signal)
    // while the run was parked at a waiting node.
    public string? ExternalActionResult { get; set; }

    // Discriminates which action the external actor took.
    public ExternalActionResultType ExternalActionResultType { get; set; }

    // Name of the custom edge an external actor selected (e.g. a Human node's
    // named button). Null means the actor took the default success / fallback
    // outlet. Consumed alongside ExternalActionResult when a waiting node
    // re-enters and routes.
    [MaxLength(256)]
    public string? ExternalActionEdgeName { get; set; }

    /// <summary>When the newest pull request review by a person that refilled the AI step budget was written; an older or equal review never refills it again (ADR-0018).</summary>
    public DateTime? PrReviewCountedAt { get; set; }

    // Last full PR snapshot (JSON-serialised RemotePrSnapshot) fetched by the
    // PR heartbeat poller while parked at a PR node. Drives the feedback UI's
    // full PR view. Null until the first poll.
    public string? PrSnapshot { get; set; }

    // Comma-separated set of PR edge-state names (on_*) that were true at the
    // previous poll, used to fire custom edges only on state transitions. Reset
    // to null when the run (re)parks at a PR node so an already-true state
    // counts as a transition on the first poll after parking. A newly true state
    // with a wired edge is left out, so it is signalled again until the run has
    // left the node on it. It also carries one
    // "checks:<head>:<standing>" entry: the last CI standing announced to the chats
    // following the item, so the same standing of a head is announced once. It is
    // cleared with the edge states on a re-park.
    [MaxLength(512)]
    public string? PrPolledEdgeStates { get; set; }

    // What this run has already been handed — or written itself — on its PR's
    // review (JSON-serialised PrCommentLedger). Unlike PrPolledEdgeStates this
    // is NOT reset when the run re-parks at the PR node: resetting it would
    // re-deliver every comment after every round. Null until the run first
    // watches the pull request.
    public string? PrCommentLedger { get; set; }

    // Replies and resolutions this run intends to write on its PR, recorded by
    // the agent tools and drained by the PR node at the end of the round
    // (JSON-serialised PrQueuedWrite list). Agents never post directly; this is
    // where a human can see what is about to be said and drop any of it.
    public string? PrCommentQueue { get; set; }

    // Where ILD's merge of this run's pull request stands when its work item's
    // Merge permission is Allow (see PrAutoMerge). Null until ILD claims its attempt. Like the
    // two columns above it changes only through a compare-and-set, so it
    // survives restarts and is never reverted by a full-row write.
    public PrAutoMerge? PrAutoMerge { get; set; }

    // The commit the PR node last pushed to a pull request that already existed,
    // while the heartbeat has yet to read the pull request with that commit as its
    // head. Set together with clearing PrSnapshot, cleared by the heartbeat once the
    // forge reports this head or one past it. Targeted-only like the columns above.
    [MaxLength(64)]
    public string? PrPushedCommit { get; set; }

    // Why ILD's one merge attempt failed, or that the provider keeps refusing to cancel
    // the auto-merge an earlier version turned on; shown to the human asked to act.
    [MaxLength(1024)]
    public string? PrAutoMergeError { get; set; }

    // The pull request head ILD last claimed a merge attempt for. A failed attempt is not
    // repeated on that head; a new head gets one attempt of its own. Targeted-only like the columns above.
    [MaxLength(64)]
    public string? PrMergeAttemptHead { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }

    [ForeignKey(nameof(LoopTemplateVersionId))]
    public LoopTemplateVersion LoopTemplateVersion { get; set; } = null!;

    [InverseProperty("LoopRun")]
    public ICollection<LoopRunNode> RunNodes { get; set; } = new List<LoopRunNode>();

    public ICollection<AgentTerminalUsage> TerminalUsage { get; set; } = new List<AgentTerminalUsage>();

    [InverseProperty("LoopRun")]
    public ICollection<EventLog> EventLogs { get; set; } = new List<EventLog>();

    [InverseProperty("LoopRun")]
    public ICollection<LoopRunVariable> Variables { get; set; } = new List<LoopRunVariable>();
}
