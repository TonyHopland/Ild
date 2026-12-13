using System.ComponentModel.DataAnnotations;

namespace ILD.Data.Entities;

/// <summary>
/// Something an AI asks and a human decides (ADR-0048): one entity for every kind of ask. It names what is
/// asked (<see cref="Kind"/> and <see cref="Payload"/>), the work item it concerns, who asked and what became
/// of it. Whoever asked is only referenced, never owned.
/// </summary>
public class Request
{
    public const int MaxWorkItemRequests = 20;
    public const int MaxReasonLength = 2000;
    public const int MaxFailureLength = 2000;

    /// <summary>The reason of a request its own requester replaced by asking again.</summary>
    public const string SupersededReason = "Superseded by a newer request.";

    [Key]
    public Guid Id { get; set; }

    /// <summary>The action asked for: one of <see cref="RequestKinds"/>.</summary>
    [Required]
    [MaxLength(32)]
    public string Kind { get; set; } = string.Empty;

    [MaxLength(128)]
    public string? WorkItemId { get; set; }

    /// <summary>What a requester has at most one pending request for: the kind and the work item, or more where a kind needs it.</summary>
    [Required]
    [MaxLength(256)]
    public string TargetKey { get; set; } = string.Empty;

    /// <summary>What is to be done, as JSON, exactly as it will be done on approval.</summary>
    [Required]
    public string Payload { get; set; } = "{}";

    /// <summary>What the ask was made against, as the kind records it (a merge: the head commit), to tell whether it moved on before it was decided.</summary>
    public string? Snapshot { get; set; }

    /// <summary>One of <see cref="RequesterKinds"/>.</summary>
    [Required]
    [MaxLength(16)]
    public string RequesterKind { get; set; } = string.Empty;

    public Guid RequesterId { get; set; }

    /// <summary>What asked, in words: a run's step, a chat's title, a grant's name.</summary>
    [MaxLength(256)]
    public string? RequesterDetail { get; set; }

    /// <summary>One of <see cref="RequestStates"/>.</summary>
    [Required]
    [MaxLength(16)]
    public string State { get; set; } = RequestStates.Pending;

    [MaxLength(16)]
    public string? DecidedByKind { get; set; }

    [MaxLength(256)]
    public string? DecidedBy { get; set; }

    public DateTime? DecidedAt { get; set; }

    /// <summary>Why a person rejected it, or why it went stale.</summary>
    [MaxLength(MaxReasonLength)]
    public string? Reason { get; set; }

    /// <summary>What an approval came to, such as the posted comment's web address.</summary>
    [MaxLength(2048)]
    public string? Outcome { get; set; }

    /// <summary>Why an approval's action failed, kept on the request it gave back as stale.</summary>
    [MaxLength(MaxFailureLength)]
    public string? FailureMessage { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>When the requester was told the decision.</summary>
    public DateTime? DecisionDeliveredAt { get; set; }
}

/// <summary>The stable identifiers of what can be asked (ADR-0048).</summary>
public static class RequestKinds
{
    public const string OpenPr = "openPr";
    public const string Merge = "merge";
    public const string IssueComment = "issueComment";
}

public static class RequesterKinds
{
    public const string Run = "run";
    public const string Chat = "chat";
    public const string Grant = "grant";
}

public static class RequestStates
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";

    /// <summary>What it was made against moved on, a newer request replaced it, or its approval's action failed.</summary>
    public const string Stale = "stale";

    /// <summary>The requester took it back.</summary>
    public const string Withdrawn = "withdrawn";

    public static bool IsDecided(string state) => state is Approved or Rejected;
}

public static class DeciderKinds
{
    public const string Human = "human";
}
