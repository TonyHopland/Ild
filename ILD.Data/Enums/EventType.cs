namespace ILD.Data.Enums;

public enum EventType
{
    NodeStarted = 0,
    NodeCompleted = 1,
    NodeFailed = 2,
    EdgeTraversed = 3,
    LoopRunStarted = 4,
    LoopRunCompleted = 5,
    LoopRunFailed = 6,
    LoopRunCancelled = 7,
    HumanFeedbackRequested = 8,
    HumanFeedbackReceived = 9,
    RecoveryTriggered = 10,
    Error = 11,
    CleanupStarted = 12,
    CleanupCompleted = 13,
    PrMerged = 14,
    PrMergeFailed = 15,
    BranchDeleteFailed = 16,

    /// <summary>
    /// A round read a review item, decided it needed no answer, and said so.
    /// The only durable trace of a judgement that produces no writing — without
    /// it, "considered and dismissed" is indistinguishable from "never read".
    /// </summary>
    PrReviewItemClosed = 17,

    /// <summary>
    /// The PR node took the round's queued writes and is about to send them.
    /// Recorded because the claim is irreversible: a crash between it and the
    /// forge loses those answers, and this is what keeps them visible to a
    /// person instead of vanishing while the round looks finished.
    /// </summary>
    PrQueuedWritesClaimed = 18,

    /// <summary>
    /// An agent answered a review item again, and the new answer took the place
    /// of the one it had queued. Records what the write said before and after,
    /// so a person who read the old answer can see what changed under its id.
    /// </summary>
    PrQueuedWriteReplaced = 19,

    /// <summary>
    /// An agent took back a write it had queued, before the PR node sent it.
    /// Records what it would have said.
    /// </summary>
    PrQueuedWriteWithdrawn = 20,

    /// <summary>An execution cut off before it finished: a halt, or the AI provider stopping it.</summary>
    NodeInterrupted = 21,

    /// <summary>
    /// The run stopped for a person without a node asking them anything: a halt,
    /// a provider interruption, the AI step cap, or a manual move to
    /// HumanFeedback. Carries the full reason; a Human or PR node asking is
    /// <see cref="HumanFeedbackRequested"/> instead.
    /// </summary>
    RunParked = 22,

    /// <summary>
    /// A run that had ended on a failed node was opened again to retry that
    /// node. Ending events before it no longer close the run's conversation.
    /// </summary>
    RunReopened = 23,

    /// <summary>
    /// A Set Variable node wrote a loop variable. Names the variable and whether
    /// the write made it new, changed it or left it unchanged; never the value.
    /// </summary>
    VariableSet = 24,

    /// <summary>
    /// A node hit a temporary failure and is waiting to try again within the
    /// same run. Names the attempt, the error and the delay before the next one.
    /// </summary>
    NodeRetrying = 25,

    /// <summary>
    /// A Resume of a failed AI node could not continue the agent session and ran
    /// the node from the beginning instead. Carries the reason.
    /// </summary>
    ResumeFellBackToRetry = 26,

    /// <summary>
    /// A person chose Restart or Resume for a node that was Waiting for ILD (who, which, and whether they gave input). No longer
    /// written, since ILD no longer waits for the processes an agent leaves running; old timelines keep showing it.
    /// </summary>
    WaitingNodeActionTaken = 27,

    /// <summary>The run's container was killed for exceeding its memory limit, or ended another way its host could name; carries what the host said.</summary>
    RunContainerEnded = 28,

    /// <summary>A person chose Retry or Resume for a node that failed because the run's container ended (who, which, and whether they gave input).</summary>
    FailedNodeActionTaken = 29,

    /// <summary>The run's pod or container was gone and was made again; says what of the run's work came back and what did not.</summary>
    RunRecovered = 30,

    /// <summary>The run's worktree could not be checkpointed outside its pod, so a lost pod would take what the run did since the last checkpoint.</summary>
    CheckpointFailed = 31,

    /// <summary>The run was paused by an external-agent grant or a chat; says which.</summary>
    RunPaused = 32,

    /// <summary>A paused run was resumed by an external-agent grant or a chat; says which.</summary>
    RunResumed = 33,

    /// <summary>
    /// A Check node or an agent's <c>run_checks</c> started checks. Its data is the request as JSON: where it came from
    /// and, per check, the tree, whether a stored result answered it, and the executions that did.
    /// </summary>
    ChecksRequested = 34,

    /// <summary>The run's branch was renamed (<c>Branch renamed `old` → `new`</c>) while the run was live and the branch not yet pushed.</summary>
    BranchRenamed = 35,

    /// <summary>A requested rename of the run's branch was dropped instead of applied, and the message says why (the branch was pushed meanwhile, the name was taken, git or the host refused).</summary>
    BranchRenameDropped = 36,

    /// <summary>A report with images the run published (<c>publish_pr_artifact</c>) reached the pull request with something missing or fell back to a comment; the data names the report and says what.</summary>
    PrArtifactWarning = 37,
}
