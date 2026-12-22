namespace ILD.Data.Enums;

/// <summary>
/// Canonical values written to <c>WorkItem.HumanFeedbackReason</c>. The
/// frontend keys labels and the failed, dead-end and pull request views off
/// these exact strings, so the backend MUST emit them verbatim. Whether a wait
/// takes an answer is not read off the name: in a run that waits for one, the
/// latest execution of the node it is at is waiting (<c>waitingRunNodeId</c> on
/// its detail), as a node's <c>WaitingAction</c> leaves it.
/// </summary>
public static class HumanFeedbackReasons
{
    /// <summary>Run is parked at a Human node awaiting free-form input.</summary>
    public const string HumanInputNeeded = "Human Input Needed";

    /// <summary>Run is parked at a PR node awaiting an external merge / reject signal.</summary>
    public const string PrAwaitingMerge = "PR Awaiting Merge";

    /// <summary>Run is parked before a pull request exists, asking a person whether to open it (Open PR = Ask).</summary>
    public const string OpenPrAwaitingApproval = "PR Awaiting Approval";

    /// <summary>A Check node failed with the same checks at the same tree as at its last visit, so following on_failure again would only repeat the round.</summary>
    public const string ChecksFailingUnchanged = "Checks Failing Unchanged";

    /// <summary>A Check node could not get a result at the current tree for every check: the tree kept moving under them.</summary>
    public const string ChecksWithoutResult = "Checks Without Result";

    /// <summary>A node failed and there is no on_failure edge to follow.</summary>
    public const string NodeFailed = "Node Failed";

    /// <summary>A node finished with a result no edge leads on from, and it is not a Cleanup node.</summary>
    public const string DeadEnd = "Dead End";

    /// <summary>Recovery on startup left the run in a state that needs review.</summary>
    public const string RecoveryRequiresReview = "Recovery requires review";

    /// <summary>Run was cancelled and parked for cleanup.</summary>
    public const string RunCancelled = "Run Cancelled";

    /// <summary>Default for manual transitions / unspecified callers.</summary>
    public const string Manual = "manual";

    /// <summary>Run is parked because the current node's agent, or its provider, is at its parallel limit.</summary>
    public const string AiProviderThrottled = "AI Provider Throttled";

    /// <summary>The run loop threw an unhandled exception and was parked for review.</summary>
    public const string RunCrashed = "Run Crashed";

    /// <summary>A human halted an in-flight AI node and the run is parked awaiting a steer/resume.</summary>
    public const string RunHalted = "Run Halted";

    /// <summary>The run hit the cap on AI nodes executed between human interactions.</summary>
    public const string MaxAiTraversalsReached = "Max AI Steps Reached";

    /// <summary>The next node uses a global variable that does not exist or is empty.</summary>
    public const string GlobalVariableMissing = "Global Variable Missing";

    /// <summary>A node failed because the run's container was killed for exceeding its memory limit.</summary>
    public const string OutOfMemory = "Out of Memory";
}
