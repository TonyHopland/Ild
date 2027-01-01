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

    /// <summary>Why the item waits for a person. Null in every status but HumanFeedback, and when no reason was given.</summary>
    public string? StatusReason { get; set; }

    /// <summary>Which ILD holds the item, as the ILD that asks may know it.</summary>
    public WorkItemClaimDto Claim { get; set; } = WorkItemClaimDto.None;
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

    /// <summary>The issue the item is linked to, or null.</summary>
    public string? LinkedIssueUrl { get; set; }

    /// <summary>The item's Ild block (ADR-0049). Null when it has none, which is not the same as any permission value.</summary>
    public IldBlockDto? Ild { get; set; }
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

    public const int RepositoryAddressMaxLength = 512;

    /// <summary>
    /// The repository the item belongs to, as an address such as <c>github.com/owner/repo</c>. The client normalises it;
    /// the server keeps the text as it is given. Left out of the JSON when there is none, so a block from before
    /// addresses keeps its stored form.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RepositoryAddress { get; set; }

    public const int NameMaxLength = 256;

    /// <summary>The name of the loop the item runs. Trimmed by the client and stored as given; null when none is chosen.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LoopName { get; set; }

    /// <summary>The name of the AI agent <c>AiProviderOverrideId</c> stands for, whose id means something only to the ILD that set it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentName { get; set; }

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
    public WorkItemPermissionState? CreateWorkItems { get; set; }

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

    /// <summary>Replaces the issue the item is linked to under the same null-means-unchanged / blank-means-clear convention as <see cref="BranchNameOverride"/>.</summary>
    public string? LinkedIssueUrl { get; set; }

    /// <summary>
    /// Replaces the item's whole Ild block. Null leaves it untouched, apart from what a new <see cref="RepositoryId"/>
    /// clears, new <see cref="Tags"/> (the loop name) and a new AI provider override (the agent name): an ILD that knows
    /// those names sends the block with them. A block cannot be removed once set.
    /// </summary>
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
    /// Compare-and-set on the item's editable fields (ADR-0048): when given, the whole update is made only if the item
    /// still has these values, otherwise it answers 409 and changes nothing, history included. May be combined with
    /// <see cref="ExpectedIld"/>; every condition must hold.
    /// </summary>
    public ExpectedWorkItemDto? Expected { get; set; }

    /// <summary>Why the item is changed, recorded on each history row the update writes.</summary>
    public string? Reason { get; set; }

    /// <summary>Ids to add to the item's dependencies. One it already has is left as it is.</summary>
    public IReadOnlyList<string>? AddDependencies { get; set; }

    /// <summary>Ids to remove from the item's dependencies. One it does not have is left as it is.</summary>
    public IReadOnlyList<string>? RemoveDependencies { get; set; }

    /// <summary>
    /// Replaces the repository the item's runs work in. Null leaves it
    /// untouched. Only the item's next run sees the change: a run already
    /// started keeps the repository it was created with. A new value sent without
    /// an address in <see cref="Ild"/> clears the stored address, which named
    /// the old repository.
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

    /// <summary>With HumanFeedback, ends the holder's claim: no live run is behind the item any more. No other move needs it.</summary>
    public bool Release { get; set; }

    /// <summary>
    /// Given when the run that has this claim makes the move. It is refused once the item was moved or claimed since; after a
    /// timeout nobody followed up on, the caller takes the claim back with the move. Not for a new claim.
    /// </summary>
    public long? ClaimNumber { get; set; }

    /// <summary>For the move of a run, as <see cref="HeldItemDto.ServerId"/>.</summary>
    public Guid? ServerId { get; set; }

    /// <summary>With <see cref="ClaimNumber"/>, as <see cref="ResumeClaimRequest.Branch"/>.</summary>
    public string? Branch { get; set; }
}

public sealed class TransitionResponse
{
    public bool Success { get; set; }
    public WorkItemStatus ActualStatus { get; set; }
    public string? Reason { get; set; }

    /// <summary>The number of the claim the caller holds on the item after the move, or null when it holds none.</summary>
    public long? ClaimNumber { get; set; }

    /// <summary>The name of the other ILD that holds the item, when that is why the move was refused.</summary>
    public string? ClaimedBy { get; set; }

    /// <summary>The kind of refusal, for those a caller tells from the rest; else null. <see cref="Reason"/> is for people.</summary>
    public string? Refusal { get; set; }

    /// <summary>Another claimed item works on the item's branch.</summary>
    public const string BranchInUse = "branchInUse";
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

    /// <summary>As on a transition: the feedback actions, why the item moves, that no run is behind it any more, and the claim of the run that moves it and when that began.</summary>
    public string? Actions { get; set; }
    public string? Reason { get; set; }
    public bool Release { get; set; }
    public long? ClaimNumber { get; set; }
    /// <summary>As <see cref="TransitionRequest.ServerId"/>.</summary>
    public Guid? ServerId { get; set; }

    /// <summary>As <see cref="TransitionRequest.Branch"/>.</summary>
    public string? Branch { get; set; }
}

public enum ReorderWorkItemOutcome
{
    Moved = 0,

    /// <summary>The item to move does not exist.</summary>
    NotFound = 1,

    /// <summary>No neighbour was given, or one is the item itself or does not exist.</summary>
    InvalidNeighbour = 2,

    /// <summary>The move was refused, or another ILD holds the item; <see cref="ReorderWorkItemResponse.Reason"/> says why.</summary>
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

    /// <summary>The name of the other ILD that holds the item, when that is why it did not move.</summary>
    public string? ClaimedBy { get; set; }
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

/// <summary>The little of an item a list of requests needs to name it and place it: its title and repository, by id and by the address its Ild block holds.</summary>
public sealed record WorkItemBriefDto(string Id, string Title, Guid? RepositoryId, string? RepositoryAddress, WorkItemStatus Status);

public sealed record WorkItemDependentDto(string Id, string Title);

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
/// What an update expects the item to hold (<see cref="UpdateWorkItemRequest.Expected"/>), as a read shows it:
/// a missing string is compared as null, the dependencies as a set and only when given.
/// </summary>
public sealed class ExpectedWorkItemDto
{
    public string? Title { get; set; }
    public string? Description { get; set; }
    public IReadOnlyList<string>? Tags { get; set; }
    public string? BranchNameOverride { get; set; }
    public string? BaseBranchOverride { get; set; }
    public string? LinkedIssueUrl { get; set; }

    /// <summary>Null leaves the dependencies out of the comparison.</summary>
    public IReadOnlyList<string>? Dependencies { get; set; }
}

/// <summary>The block one item takes what it lacks from (see <c>POST /workitems/ild/defaults</c>).</summary>
public sealed class IldDefaultDto
{
    public string Id { get; set; } = "";
    public IldBlockDto? Ild { get; set; }

    /// <summary>When given, it becomes the item's <c>RepositoryId</c> together with the address of <see cref="Ild"/>.</summary>
    public Guid? RepositoryId { get; set; }

    /// <summary>When given, the address of <see cref="Ild"/> is filled in only while this is the item's <c>RepositoryId</c>.</summary>
    public Guid? ExpectedRepositoryId { get; set; }

    /// <summary>When given, the loop name of <see cref="Ild"/> is filled in only while these are the item's tags.</summary>
    public IReadOnlyList<string>? ExpectedTags { get; set; }

    /// <summary>When given, the agent name of <see cref="Ild"/> is filled in only while this is the item's <c>AiProviderOverrideId</c>.</summary>
    public Guid? ExpectedAiProviderOverrideId { get; set; }

    /// <summary>
    /// When given, nothing is filled in: the address of <see cref="Ild"/> takes the place of this one, while the item still has it and
    /// no other ILD holds the item.
    /// </summary>
    public string? ReplacedRepositoryAddress { get; set; }
}

public sealed class IldDefaultsResponse
{
    public int Written { get; set; }
}
