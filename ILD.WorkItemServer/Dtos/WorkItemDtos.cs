using System.Text.Json;
using System.Text.Json.Serialization;
using ILD.WorkItemServer.Domain;

namespace ILD.WorkItemServer.Dtos;

public sealed class WorkItemDto
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    /// <summary>The item's place in the board order: lower comes first, equal values in id order.</summary>
    public double Priority { get; set; }
    public WorkItemStatus Status { get; set; }
    public IReadOnlyList<string> Tags { get; set; } = Array.Empty<string>();
    public IReadOnlyList<string> Dependencies { get; set; } = Array.Empty<string>();

    /// <summary>Every PR opened against this item, newest first.</summary>
    public IReadOnlyList<WorkItemPullRequest> PullRequests { get; set; } = Array.Empty<WorkItemPullRequest>();

    /// <summary>
    /// The item's attachments, metadata only — never the bytes, which are served
    /// one file at a time from the attachment routes. Empty on the poll
    /// response, which stays bodiless.
    /// </summary>
    public IReadOnlyList<WorkItemAttachmentDto> Attachments { get; set; } = Array.Empty<WorkItemAttachmentDto>();
    public string? HumanFeedbackActions { get; set; }
    public Guid? CreatedByLoopRunId { get; set; }
    public Guid? CreatedByChatSessionId { get; set; }
    public Guid? CreatedByExternalGrantId { get; set; }
    public Guid? RepositoryId { get; set; }
    public AiProviderOverrideMode AiProviderOverride { get; set; }
    public Guid? AiProviderOverrideId { get; set; }

    /// <summary>The branch every run of this item uses, verbatim. Null = generated per-run name.</summary>
    public string? BranchNameOverride { get; set; }

    /// <summary>The ref every run of this item branches from. Null = the repository's default branch.</summary>
    public string? BaseBranchOverride { get; set; }

    /// <summary>The item's runs continue the existing origin branch named by <see cref="BranchNameOverride"/>.</summary>
    public bool UseExistingBranch { get; set; }

    /// <summary>The issue the item is linked to, or null.</summary>
    public string? LinkedIssueUrl { get; set; }

    /// <summary>The item's Ild block (ADR-0049). Null when it has none, which is not the same as any permission value.</summary>
    public IldBlockDto? Ild { get; set; }

    /// <summary>
    /// How many edit proposals on this item still wait for a human. Zero on the
    /// poll response, which stays bodiless.
    /// </summary>
    public int PendingEditProposalCount { get; set; }
}

/// <summary>
/// The Ild block of a work item (ADR-0049). A reader ignores keys it does not know and a writer keeps them, so
/// <see cref="Extra"/> carries the ones this version does not define through a read and a write unchanged.
/// </summary>
public sealed class IldBlockDto
{
    public int Version { get; set; }

    /// <summary>Null when the block carries no permissions yet.</summary>
    public WorkItemPermissionsDto? Permissions { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>
/// The five work item permissions (ADR-0047). A block holds all of them or none, so each is nullable here
/// only to let a request that leaves one out be told apart and refused.
/// </summary>
public sealed class WorkItemPermissionsDto
{
    public WorkItemPermissionState? OpenPr { get; set; }
    public WorkItemPermissionState? Merge { get; set; }
    public WorkItemPermissionState? PrComments { get; set; }
    public WorkItemPermissionState? IssueComments { get; set; }
    public WorkItemPermissionState? Edit { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class WorkItemAttachmentDto
{
    public Guid Id { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class CreateWorkItemRequest
{
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? CreatedBy { get; set; }
    public IReadOnlyList<string>? Tags { get; set; }
    public IReadOnlyList<string>? Dependencies { get; set; }
    public WorkItemStatus? ForceStatus { get; set; }
    public Guid? CreatedByLoopRunId { get; set; }
    public Guid? CreatedByChatSessionId { get; set; }
    public Guid? CreatedByExternalGrantId { get; set; }
    public Guid? RepositoryId { get; set; }

    /// <summary>
    /// Custom branch name for every run of the new item. Blank/null leaves the
    /// item on the generated per-run naming.
    /// </summary>
    public string? BranchNameOverride { get; set; }

    /// <summary>
    /// Ref the new item's runs branch from. Blank/null leaves them branching
    /// from the repository's default branch.
    /// </summary>
    public string? BaseBranchOverride { get; set; }

    /// <summary>Runs continue the existing origin branch named by <see cref="BranchNameOverride"/>.</summary>
    public bool UseExistingBranch { get; set; }

    /// <summary>The issue the new item is linked to. Blank/null leaves it unlinked.</summary>
    public string? LinkedIssueUrl { get; set; }

    /// <summary>The new item's Ild block. Null leaves it without one.</summary>
    public IldBlockDto? Ild { get; set; }
}

public sealed class UpdateWorkItemRequest
{
    public string? Title { get; set; }
    public string? Description { get; set; }
    public IReadOnlyList<string>? Tags { get; set; }

    /// <summary>Moves the item in the board order. Null leaves it where it is.</summary>
    public double? Priority { get; set; }

    /// <summary>
    /// Replaces the item's custom branch name. Null leaves it untouched; an
    /// empty/blank string clears it back to generated per-run naming — the same
    /// null-means-unchanged convention <see cref="Title"/> follows. Only the
    /// item's <em>next</em> run sees the change: a run already started keeps the
    /// branch it was created with, and nothing renames an existing branch or
    /// worktree.
    /// </summary>
    public string? BranchNameOverride { get; set; }

    /// <summary>
    /// Replaces the ref the item's runs branch from, under the same
    /// null-means-unchanged / blank-means-clear convention as
    /// <see cref="BranchNameOverride"/>, and likewise only from the item's next
    /// run: a run already under way keeps the base it was created with.
    /// </summary>
    public string? BaseBranchOverride { get; set; }

    /// <summary>Null leaves the flag unchanged; like the branch name it only affects the item's next run.</summary>
    public bool? UseExistingBranch { get; set; }

    /// <summary>Replaces the issue the item is linked to under the same null-means-unchanged / blank-means-clear convention as <see cref="BranchNameOverride"/>.</summary>
    public string? LinkedIssueUrl { get; set; }

    /// <summary>Replaces the item's whole Ild block. Null leaves it untouched; a block cannot be removed once set.</summary>
    public IldBlockDto? Ild { get; set; }

    /// <summary>
    /// Compare-and-set (ADR-0049): when given, the update is made only if the item's stored block is this one,
    /// compared in its canonical form; otherwise it answers 409 and changes nothing, history included.
    /// Omitted, the update is unconditional.
    /// </summary>
    public IldBlockDto? ExpectedIld { get; set; }

    /// <summary>Compare-and-set as <see cref="ExpectedIld"/>, expecting the item to have no block. Not with <see cref="ExpectedIld"/>.</summary>
    public bool ExpectNoIld { get; set; }

    /// <summary>
    /// Replaces the repository the item's runs work in. Null leaves it
    /// untouched. Only the item's next run sees the change: a run already
    /// started keeps the repository it was created with.
    /// </summary>
    public Guid? RepositoryId { get; set; }

    /// <summary>
    /// When supplied, replaces the work item's AI provider override. The mode
    /// and target id travel as a unit — supplying the mode also authoritatively
    /// sets <see cref="AiProviderOverrideId"/> (null clears the target).
    /// </summary>
    public AiProviderOverrideMode? AiProviderOverride { get; set; }
    public Guid? AiProviderOverrideId { get; set; }
}

public sealed class TransitionRequest
{
    public WorkItemStatus TargetStatus { get; set; }
    public string? Actions { get; set; }

    /// <summary>
    /// Why the item moves, recorded on its history. Optional: a blank one is
    /// none, and a long one is cut to fit rather than refused.
    /// </summary>
    public string? Reason { get; set; }
}

public sealed class TransitionResponse
{
    public bool Success { get; set; }
    public WorkItemStatus ActualStatus { get; set; }
    public string? Reason { get; set; }
}

/// <summary>
/// A card dropped on the board, named by the cards directly above and below the
/// drop spot in its column: with <see cref="AboveId"/> the item lands directly
/// after that item in the whole board's order, otherwise directly before
/// <see cref="BelowId"/>. A <see cref="TargetStatus"/> other than the item's
/// own moves it there too, by the rules of a transition and in the same
/// transaction, so the item either lands in place in its new column or does not
/// move at all.
/// </summary>
public sealed class ReorderWorkItemRequest
{
    public string? AboveId { get; set; }
    public string? BelowId { get; set; }
    public WorkItemStatus? TargetStatus { get; set; }

    /// <summary>As on a transition: the feedback actions, and why the item moves.</summary>
    public string? Actions { get; set; }
    public string? Reason { get; set; }
}

public enum ReorderWorkItemOutcome
{
    Moved = 0,

    /// <summary>The item to move does not exist.</summary>
    NotFound = 1,

    /// <summary>No neighbour was given, or one is the item itself or does not exist.</summary>
    InvalidNeighbour = 2,

    /// <summary>The move to the target status was refused; <see cref="ReorderWorkItemResponse.Reason"/> says why.</summary>
    TransitionRefused = 3,
}

public sealed class ReorderWorkItemResponse
{
    public ReorderWorkItemOutcome Outcome { get; set; }

    /// <summary>The item as it now is, when it moved.</summary>
    public WorkItemDto? Item { get; set; }

    /// <summary>
    /// No number was left between the neighbours, so every item of the board was
    /// given a new one, in the same order. Readers holding order values re-read them.
    /// </summary>
    public bool Renumbered { get; set; }

    public string? Reason { get; set; }
}

/// <summary>
/// What came of recording a PR against a work item. Distinguished rather than
/// collapsed into a bool because they mean different things to a caller: only
/// <see cref="NotFound"/> says the request will never succeed, while
/// <see cref="Conflict"/> is worth retrying and must not be reported to a
/// client as "no such work item".
/// </summary>
public enum RecordPullRequestOutcome
{
    /// <summary>Recorded, or already known exactly as reported.</summary>
    Recorded = 0,

    /// <summary>The report carried no URL, so there was nothing to record.</summary>
    InvalidRequest = 1,

    /// <summary>No work item with that id.</summary>
    NotFound = 2,

    /// <summary>
    /// Other writers kept winning the race for the item's PR list. Nothing was
    /// recorded and nothing was lost; the same report will go through on a
    /// later attempt.
    /// </summary>
    Conflict = 3,
}

public sealed class RecordPullRequestRequest
{
    public string Url { get; set; } = string.Empty;

    /// <summary>The ILD loop run that opened the PR, when it came from one.</summary>
    public Guid? LoopRunId { get; set; }

    /// <summary>Whether the caller has observed the PR merged. Never un-merges an entry.</summary>
    public bool Merged { get; set; }

    /// <summary>
    /// When the PR entered the item's history — the start of the run that
    /// opened it, so history keeps the runs' order however late the client gets
    /// around to reporting it. Defaults to the server clock.
    /// </summary>
    public DateTime? CreatedAt { get; set; }
}

public sealed class AddDependencyRequest
{
    public string DependencyId { get; set; } = string.Empty;
}

public sealed class PollResponse
{
    public IReadOnlyList<WorkItemDto> ActiveItems { get; set; } = Array.Empty<WorkItemDto>();
    public IReadOnlyList<WorkItemDto> ReadyItems { get; set; } = Array.Empty<WorkItemDto>();
}

/// <summary>
/// One field of one save in a work item's history, with the value it replaced:
/// the previous entry's value for the same field, null for the field's first
/// entry and for an event such as <c>pullRequest.linked</c>.
/// </summary>
public sealed class WorkItemHistoryEntryDto
{
    public string SaveId { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter<WorkItemHistoryKind>))]
    public WorkItemHistoryKind Kind { get; set; }

    public string? Username { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter<WorkItemActorKind>))]
    public WorkItemActorKind? ActorKind { get; set; }

    public string? ActorDetail { get; set; }
    public string? ActorWorkItemId { get; set; }
    public string Field { get; set; } = string.Empty;
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
    public string? Reason { get; set; }
}

/// <summary>
/// The five editable fields of a work item, and its dependencies. On a
/// proposal's <c>Proposed</c> side a null field was not proposed and a blank
/// branch override clears it, and the dependencies are the ones to add and to
/// remove; on its <c>Snapshot</c> side they are the item's values when it was
/// proposed, the dependency set only when the proposal changes it.
/// </summary>
public sealed class EditProposalFieldsDto
{
    public string? Title { get; set; }
    public string? Description { get; set; }
    public IReadOnlyList<string>? Tags { get; set; }
    public string? BranchNameOverride { get; set; }
    public string? BaseBranchOverride { get; set; }

    /// <summary>Proposed side: null = not proposed, blank = remove the link.</summary>
    public string? LinkedIssueUrl { get; set; }

    /// <summary>Proposed side: null = not proposed.</summary>
    public bool? UseExistingBranch { get; set; }

    /// <summary>Proposed side only.</summary>
    public IReadOnlyList<EditProposalDependencyDto>? AddDependencies { get; set; }

    /// <summary>Proposed side only.</summary>
    public IReadOnlyList<EditProposalDependencyDto>? RemoveDependencies { get; set; }

    /// <summary>Snapshot side only.</summary>
    public IReadOnlyList<string>? Dependencies { get; set; }
}

/// <summary>A work item a proposal names as a dependency. Title is null once that item no longer exists.</summary>
public sealed class EditProposalDependencyDto
{
    public string Id { get; set; } = string.Empty;
    public string? Title { get; set; }
}

public sealed class WorkItemEditProposalDto
{
    public Guid Id { get; set; }
    public string WorkItemId { get; set; } = string.Empty;
    public WorkItemEditProposalStatus Status { get; set; }
    public EditProposalFieldsDto Proposed { get; set; } = new();
    public EditProposalFieldsDto Snapshot { get; set; } = new();
    public string? Rationale { get; set; }
    public Guid? CreatedByLoopRunId { get; set; }
    public Guid? CreatedByChatSessionId { get; set; }
    public Guid? CreatedByExternalGrantId { get; set; }
    public Guid? CreatedByRunNodeId { get; set; }
    public int? ChatReplySequence { get; set; }
    public string? RejectionReason { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DecidedAt { get; set; }
}

public sealed class CreateEditProposalRequest
{
    /// <summary>Null = not proposed. Blank is refused: a work item always has a title.</summary>
    public string? Title { get; set; }
    public string? Description { get; set; }
    public IReadOnlyList<string>? Tags { get; set; }

    /// <summary>Null = not proposed; blank = a proposal to clear it.</summary>
    public string? BranchNameOverride { get; set; }

    /// <summary>Null = not proposed; blank = a proposal to clear it.</summary>
    public string? BaseBranchOverride { get; set; }

    /// <summary>Null = not proposed; blank = a proposal to remove the link.</summary>
    public string? LinkedIssueUrl { get; set; }

    /// <summary>Null = not proposed.</summary>
    public bool? UseExistingBranch { get; set; }

    /// <summary>Ids of items to add as dependencies. Null = none.</summary>
    public IReadOnlyList<string>? AddDependencies { get; set; }

    /// <summary>Ids of current dependencies to remove. Null = none.</summary>
    public IReadOnlyList<string>? RemoveDependencies { get; set; }

    public string? Rationale { get; set; }
    public Guid? CreatedByLoopRunId { get; set; }
    public Guid? CreatedByChatSessionId { get; set; }
    public Guid? CreatedByExternalGrantId { get; set; }

    /// <summary>Only with <see cref="CreatedByLoopRunId"/>.</summary>
    public Guid? CreatedByRunNodeId { get; set; }

    /// <summary>Only with <see cref="CreatedByChatSessionId"/>, and never negative.</summary>
    public int? ChatReplySequence { get; set; }
}

public sealed class RejectEditProposalRequest
{
    public string? Reason { get; set; }
}

public sealed class MarkEditProposalsDeliveredRequest
{
    public IReadOnlyList<Guid> Ids { get; set; } = Array.Empty<Guid>();
}

/// <summary>
/// The answer to an approve or reject: what came of it, the proposal as it now
/// stands, and — for an applied approve — the updated work item.
/// </summary>
public sealed class EditProposalDecisionResponse
{
    public EditProposalDecisionOutcome Outcome { get; set; }
    public string? Error { get; set; }
    public WorkItemEditProposalDto? Proposal { get; set; }
    public WorkItemDto? WorkItem { get; set; }
}

public enum EditProposalCreateOutcome
{
    Created = 0,
    NotFound = 1,

    /// <summary>The request broke a rule; the result's error says which.</summary>
    Invalid = 2,

    TooManyPending = 3,
}

/// <summary>
/// What came of deciding a proposal. Stale and NotPending are both refusals,
/// but only Stale means the human's edit is why nothing was applied.
/// </summary>
public enum EditProposalDecisionOutcome
{
    Applied = 0,
    Rejected = 1,
    Stale = 2,
    NotPending = 3,
    NotFound = 4,
}
