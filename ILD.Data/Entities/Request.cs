using System.ComponentModel.DataAnnotations;

namespace ILD.Data.Entities;

/// <summary>
/// Something an AI asks and a human decides (ADR-0048): one entity for every kind of ask. It names what is
/// asked (<see cref="Kind"/> and <see cref="Payload"/>), the work item it concerns, who asked and what became
/// of it. Whoever asked is only referenced, never owned.
/// </summary>
public class Request : IWorkItemRecord
{
    public const int MaxWorkItemRequests = 20;
    public const int MaxReasonLength = 2000;
    public const int MaxFailureLength = 2000;

    /// <summary>Most a requester may say of why it asks.</summary>
    public const int MaxRationaleLength = 2000;

    /// <summary>Most text kept of what an approved request came to.</summary>
    public const int MaxOutcomeLength = 2048;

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

    /// <summary>
    /// What the person approved instead of <see cref="Payload"/>, as JSON of the same shape, when they edited it before saying
    /// yes (an <see cref="RequestKinds.OpenPr"/> request's title and description); null when it was approved as asked.
    /// </summary>
    public string? ApprovedPayload { get; set; }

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
    [MaxLength(MaxOutcomeLength)]
    public string? Outcome { get; set; }

    /// <summary>Why an approval's action failed, kept on the request it gave back as stale.</summary>
    [MaxLength(MaxFailureLength)]
    public string? FailureMessage { get; set; }

    /// <summary>
    /// When an approval sent this request's write and no answer came, so the write may have been made. Only then may a
    /// later approval take an item that already holds what was asked for as this request's own write.
    /// </summary>
    public DateTime? WriteUnansweredAt { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>The step of the requesting run that was running when it asked; places the request's card in the work item's Action tab.</summary>
    public Guid? RunNodeId { get; set; }

    /// <summary>The sequence of the reply, in the requesting chat, that the request follows; places its card in the chat.</summary>
    public int? ChatReplySequence { get; set; }

    public Guid? ServerId { get; set; }

    bool IWorkItemRecord.IsAboutAnItem => WorkItemId is not null || Kind == RequestKinds.CreateWorkItem;

    Guid? IWorkItemRecord.MadeForRun => RequesterKind == RequesterKinds.Run ? RequesterId : null;

    /// <summary>The text cut to <paramref name="max"/> characters, ending in an ellipsis when it was cut, so it fits the column it is written to.</summary>
    public static string? Fit(string? text, int max)
    {
        if (text is null || text.Length <= max) return text;
        // PostgreSQL refuses half a surrogate pair.
        var end = char.IsHighSurrogate(text[max - 2]) ? max - 2 : max - 1;
        return text[..end] + "…";
    }

    /// <summary>The reason a decider gave for a no, whole; null when they gave none.</summary>
    public static string? GivenReason(string? reason)
        => reason is null ? null : AppDbContext.WithoutNul(reason).Trim() is { Length: > 0 } given ? given : null;
}

/// <summary>The stable identifiers of what can be asked (ADR-0048).</summary>
public static class RequestKinds
{
    public const string OpenPr = "openPr";
    public const string Merge = "merge";
    public const string IssueComment = "issueComment";

    /// <summary>A person's answer to the question a run is parked on (human input), pinned to one visit of the node.</summary>
    public const string AnswerRun = "answerRun";

    public const string GlobalVariable = "globalVariable";

    /// <summary>A change to a saved loop template; approved only by saving it in the Loop Editor.</summary>
    public const string LoopTemplate = "loopTemplate";

    public const string WorkItemEdit = "workItemEdit";

    /// <summary>The deletion of a work item; never made without a person unless the asking session created the item.</summary>
    public const string WorkItemDelete = "workItemDelete";

    /// <summary>A work item an actor with <c>createWorkItems = ask</c> wants made; approving creates it, stamped as the actor's own.</summary>
    public const string CreateWorkItem = "createWorkItem";

    /// <summary>One act on a run (start, queue, reorder, pause, resume or stop) that an actor with <c>manageRuns = ask</c>, or outside its scope, wants done.</summary>
    public const string ControlRun = "controlRun";

    /// <summary>One queued pull-request write (reply, resolve or comment) under <c>prComments = ask</c>; approving releases it to the PR node's next drain.</summary>
    public const string PrComment = "prComment";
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
}

public static class DeciderKinds
{
    public const string Human = "human";

    /// <summary>A chat with Manage runs, deciding a request to open a pull request (ADR-0048, amended).</summary>
    public const string Chat = "chat";

    /// <summary>An external-agent grant, deciding a request to open a pull request.</summary>
    public const string ExternalAgent = "externalAgent";
}

/// <summary>What a requester has at most one pending request for, per kind (<see cref="Request.TargetKey"/>).</summary>
public static class RequestTargets
{
    public static string AnswerRun(string workItemId) => $"{RequestKinds.AnswerRun}:{workItemId}";

    public static string GlobalVariable(string normalizedName) => $"{RequestKinds.GlobalVariable}:{normalizedName}";

    public static string LoopTemplate(Guid templateId) => $"{RequestKinds.LoopTemplate}:{templateId}";

    public static string WorkItemEdit(string workItemId) => $"{RequestKinds.WorkItemEdit}:{workItemId}";

    public static string WorkItemDelete(string workItemId) => $"{RequestKinds.WorkItemDelete}:{workItemId}";

    /// <summary>One per call, so the work items one actor asks to create do not replace each other.</summary>
    public static string CreateWorkItem(Guid requestKey) => $"{RequestKinds.CreateWorkItem}:{requestKey}";

    /// <summary>One per act on one item, so asking again for the same act replaces the earlier ask.</summary>
    public static string ControlRun(string workItemId, string action) => $"{RequestKinds.ControlRun}:{workItemId}:{action}";

    /// <summary>One per queued write, so the writes of a run do not replace each other's requests.</summary>
    public static string PrComment(Guid runId, string writeId) => $"{RequestKinds.PrComment}:{runId}:{writeId}";
}
