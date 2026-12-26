using System.ComponentModel.DataAnnotations;

namespace ILD.WorkItemServer.Domain;

/// <summary>
/// Server-side work item entity. RepositoryId is stored so clients can
/// retrieve it after the round-trip and attach it to LoopRun records.
/// </summary>
public class WorkItem
{
    [Key]
    public int InternalId { get; set; }

    [Required]
    [MaxLength(64)]
    public string Id { get; set; } = string.Empty;

    [Required]
    [MaxLength(512)]
    public string Title { get; set; } = string.Empty;

    public string? Description { get; set; }

    [MaxLength(256)]
    public string? CreatedBy { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public double Priority { get; set; }

    public WorkItemStatus Status { get; set; } = WorkItemStatus.Backlog;

    /// <summary>JSON-serialized string[] of tags.</summary>
    public string TagsJson { get; set; } = "[]";

    /// <summary>JSON-serialized string[] of dependency work item IDs.</summary>
    public string DependenciesJson { get; set; } = "[]";

    /// <summary>
    /// JSON-serialized array of <see cref="WorkItemPullRequest"/> — every PR
    /// ever opened against this item, deduplicated by URL. Lives here rather
    /// than on the ILD instance's loop runs so it survives the run being
    /// reclaimed and the ILD instance being reset (WI-203).
    /// </summary>
    public string PullRequestsJson { get; set; } = "[]";

    [MaxLength(2048)]
    public string? HumanFeedbackActions { get; set; }

    /// <summary>The ILD that holds the item, or null when it is unclaimed. Set only through <c>WorkItemClaims</c>.</summary>
    public Guid? ClaimInstanceId { get; set; }

    /// <summary>
    /// Goes up with every new claim and every move of the unclaimed item, so a run whose number is still the item's knows
    /// that nobody touched it. 0 on an item no ILD with an identity has claimed or moved yet.
    /// </summary>
    public long ClaimNumber { get; set; }

    /// <summary>The ILD whose claim ended last, which may take the item back while the number is unchanged. Null once someone else moved or claimed it.</summary>
    public Guid? LastInstanceId { get; set; }

    /// <summary>When the last claim timed out. Null when it ended in any other way.</summary>
    public DateTime? LapsedAt { get; set; }

    /// <summary>
    /// The custom branch the holder's run works on, null when it has none or the item is unclaimed. Not
    /// <see cref="BranchNameOverride"/>, which may be edited for the next run while this one goes on.
    /// </summary>
    public string? ClaimedBranch { get; set; }

    /// <summary>Why the item waits for a person: the reason of its last move to HumanFeedback. Null in every other status.</summary>
    [MaxLength(WorkItemHistoryFields.MaxReasonLength)]
    public string? StatusReason { get; set; }

    /// <summary>
    /// When the holder was last heard from about this item; the claim times out from here. An ILD without an identity
    /// holds nothing, and its poll sets this on the unclaimed items it works on. Null is never timed out on those.
    /// </summary>
    public DateTime? LastHeartbeatAt { get; set; }

    /// <summary>
    /// The LoopRun that created this work item (e.g. agent-created items).
    /// Stored on the server entity so it's available before any LoopRun exists
    /// for the work item itself.
    /// </summary>
    public Guid? CreatedByLoopRunId { get; set; }

    /// <summary>
    /// The Chat Session that created this work item (see ADR-0010). Mutually
    /// exclusive with <see cref="CreatedByLoopRunId"/>. Persists with a now-orphaned
    /// stamp after the chat is ended, exactly as run-created items keep
    /// <see cref="CreatedByLoopRunId"/> after their run is reclaimed.
    /// </summary>
    public Guid? CreatedByChatSessionId { get; set; }
    public Guid? CreatedByExternalGrantId { get; set; }

    /// <summary>
    /// The repository this work item is associated with. Stored on the server
    /// so it round-trips and can be attached to LoopRun records on the client.
    /// </summary>
    public Guid? RepositoryId { get; set; }

    /// <summary>
    /// How this work item overrides the AI provider its AI nodes run against.
    /// Defaults to <see cref="AiProviderOverrideMode.None"/> (no override).
    /// </summary>
    public AiProviderOverrideMode AiProviderOverride { get; set; } = AiProviderOverrideMode.None;

    /// <summary>
    /// The AI agent (a client-side <c>AiAgent</c> id) an override targets.
    /// Only meaningful when <see cref="AiProviderOverride"/> is not
    /// <see cref="AiProviderOverrideMode.None"/>; stored opaquely like
    /// <see cref="RepositoryId"/> so it round-trips to the ILD instance.
    /// </summary>
    public Guid? AiProviderOverrideId { get; set; }

    /// <summary>
    /// The branch every run of this work item checks out, replacing the
    /// generated per-run name. Null or blank means the ILD instance generates
    /// <c>ild/wi-&lt;id&gt;-run-&lt;run&gt;</c> as before. Stored verbatim — no run
    /// suffix is appended — and capped at the length of the ILD instance's
    /// <c>LoopRun.BranchName</c> column so a name that round-trips here can
    /// always be persisted on the run. See ADR-0008.
    /// </summary>
    [MaxLength(256)]
    public string? BranchNameOverride { get; set; }

    /// <summary>
    /// The ref every run of this work item branches from — fetched, reset to,
    /// and rebased onto. Null or blank means the repository's default branch,
    /// which is the only base runs had before. Lets an item continue, review or
    /// hotfix a branch instead of always starting from the default. See
    /// ADR-0008; the clean-base invariant of ADR-0006 is unchanged, only which
    /// clean ref is used. Capped to match <see cref="BranchNameOverride"/>.
    /// </summary>
    [MaxLength(256)]
    public string? BaseBranchOverride { get; set; }

    /// <summary>
    /// The issue this work item is linked to, on the provider of its repository, or null. The first Ild-specific fact
    /// the server keeps with the work item (ADR-0046); it never checks the address against a provider, which is the
    /// client's to do wherever it sets one.
    /// </summary>
    [MaxLength(2048)]
    public string? LinkedIssueUrl { get; set; }

    /// <summary>
    /// The item's Ild block as stored JSON (ADR-0049): a version, the work item permissions and the repository's address. Null means the item
    /// has no block, so no permissions yet, which is distinct from every permission value. Always written through
    /// <c>WorkItemMapper.WriteIld</c> so one block has one stored form and history records no change that is not one.
    /// </summary>
    public string? IldJson { get; set; }

    /// <summary>
    /// The <c>Idempotency-Key</c> the item was created with, or null. A create that sends a key the server already holds
    /// answers with this item instead of making another, so a client can retry a create whose answer it never received.
    /// </summary>
    [MaxLength(IdempotencyKeyMaxLength)]
    public string? IdempotencyKey { get; set; }

    public const int IdempotencyKeyMaxLength = 256;
}
