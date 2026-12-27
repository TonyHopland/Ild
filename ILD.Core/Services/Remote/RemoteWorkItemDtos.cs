using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ILD.Core.Services.Remote;

/// <summary>
/// Mirrors the WorkItem status enum exposed by the WorkItem server's REST
/// surface. Kept as an independent type so ILD.Core does not have to take a
/// project reference on the server assembly.
/// </summary>
public enum RemoteWorkItemStatus
{
    Backlog = 0,
    WorkQueue = 1,
    Ready = 2,
    Running = 3,
    HumanFeedback = 4,
    WaitingForIld = 5,
    Done = 6,
}

/// <summary>
/// Mirrors the WorkItem server's AiProviderOverrideMode. Kept independent so
/// ILD.Core does not reference the server assembly (see <see cref="RemoteWorkItemStatus"/>).
/// <c>None</c> leaves each AI node's agent untouched; <c>OverrideDefault</c>
/// swaps only nodes that fell back to the configured default agent;
/// <c>OverrideAll</c> swaps every AI node regardless of what the loop pinned.
/// </summary>
public enum RemoteAiProviderOverrideMode
{
    None = 0,
    OverrideDefault = 1,
    OverrideAll = 2,
}

/// <summary>Mirrors the server's WorkItemPermissionState; serialized as <c>"ask"</c> or <c>"allow"</c>.</summary>
[JsonConverter(typeof(RemoteWorkItemPermissionStateConverter))]
public enum RemoteWorkItemPermissionState
{
    Ask = 0,
    Allow = 1,
}

public sealed class RemoteWorkItemPermissionStateConverter : JsonStringEnumConverter<RemoteWorkItemPermissionState>
{
    public RemoteWorkItemPermissionStateConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
}

/// <summary>Reads a permission written as null (a block stored before the permission existed) as the permission's default.</summary>
public abstract class RemoteNullAsDefaultPermissionConverter(RemoteWorkItemPermissionState fallback) : JsonConverter<RemoteWorkItemPermissionState>
{
    public override bool HandleNull => true;

    public override RemoteWorkItemPermissionState Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return fallback;
        if (reader.TokenType == JsonTokenType.String
            && Enum.TryParse<RemoteWorkItemPermissionState>(reader.GetString(), ignoreCase: true, out var state)
            && Enum.IsDefined(state))
            return state;
        throw new JsonException("A permission must be \"ask\" or \"allow\".");
    }

    public override void Write(Utf8JsonWriter writer, RemoteWorkItemPermissionState value, JsonSerializerOptions options)
        => writer.WriteStringValue(value == RemoteWorkItemPermissionState.Allow ? "allow" : "ask");
}

public sealed class RemoteNullAsAllowConverter() : RemoteNullAsDefaultPermissionConverter(RemoteWorkItemPermissionState.Allow);

public sealed class RemoteNullAsAskConverter() : RemoteNullAsDefaultPermissionConverter(RemoteWorkItemPermissionState.Ask);

/// <summary>Mirrors the server's IldBlockDto; keys this version does not know are kept in <see cref="Extra"/> and sent back.</summary>
public sealed class RemoteIldBlock
{
    /// <summary>
    /// The version this ILD writes: 2 added createWorkItems and dropped edit from the permissions (ADR-0051), 3 added the
    /// repository's address (ADR-0057), 4 the names of the loop and the AI agent (ADR-0058).
    /// </summary>
    public const int CurrentVersion = 4;

    public int Version { get; set; }

    /// <summary>Null when the block carries no permissions yet.</summary>
    public RemoteWorkItemPermissions? Permissions { get; set; }

    /// <summary>The address of the repository the item is about, such as <c>github.com/owner/repo</c>; null when it has none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RepositoryAddress { get; set; }

    /// <summary>The name of the loop the item runs, which alone says which one that is; null when it has none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LoopName { get; set; }

    /// <summary>The name of the AI agent the item's override targets; null when it targets none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentName { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>
    /// A block to change and write in place of <paramref name="stored"/>. It carries all the stored one has, the keys this
    /// version does not know included: the server takes a block as a whole (ADR-0049).
    /// </summary>
    public static RemoteIldBlock ToReplace(RemoteIldBlock? stored)
    {
        var next = stored is null ? new RemoteIldBlock() : (RemoteIldBlock)stored.MemberwiseClone();
        next.Version = Math.Max(next.Version, CurrentVersion);
        return next;
    }
}

/// <summary>The five work item permissions (ADR-0047); a block holds all of them or none.</summary>
public sealed class RemoteWorkItemPermissions
{
    [JsonConverter(typeof(RemoteNullAsAllowConverter))]
    public RemoteWorkItemPermissionState OpenPr { get; set; }
    [JsonConverter(typeof(RemoteNullAsAskConverter))]
    public RemoteWorkItemPermissionState Merge { get; set; }
    [JsonConverter(typeof(RemoteNullAsAllowConverter))]
    public RemoteWorkItemPermissionState PrComments { get; set; }
    [JsonConverter(typeof(RemoteNullAsAskConverter))]
    public RemoteWorkItemPermissionState IssueComments { get; set; }
    [JsonConverter(typeof(RemoteNullAsAllowConverter))]
    public RemoteWorkItemPermissionState CreateWorkItems { get; set; } = RemoteWorkItemPermissionState.Allow;

    /// <summary>What an item with no permission block reads as (ADR-0047): the one table every reader of a missing block uses.</summary>
    public static RemoteWorkItemPermissions ReadAsDefaults() => new()
    {
        OpenPr = RemoteWorkItemPermissionState.Allow,
        Merge = RemoteWorkItemPermissionState.Ask,
        PrComments = RemoteWorkItemPermissionState.Allow,
        IssueComments = RemoteWorkItemPermissionState.Ask,
        CreateWorkItems = RemoteWorkItemPermissionState.Allow,
    };

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>
/// One PR the server holds against a work item (mirrors the server's
/// WorkItemPullRequest). The server is the source of truth for these: a PR
/// touches the repository and belongs to the work item, unlike the worktree,
/// branch and PR snapshot, which are throwaway ILD-local run state.
/// </summary>
public sealed record RemoteWorkItemPullRequest(string Url, Guid? LoopRunId, bool Merged, DateTime CreatedAt);

/// <summary>
/// One file the WorkItem server holds against a work item — metadata only. The
/// bytes are fetched one attachment at a time, so a work item read never carries
/// them.
/// </summary>
public sealed record RemoteWorkItemAttachment(Guid Id, string FileName, string ContentType, long SizeBytes, DateTime CreatedAt);

/// <summary>One file on its way to the WorkItem server.</summary>
public sealed record RemoteAttachmentUpload(string FileName, string? ContentType, byte[] Content);

/// <summary>
/// What the WorkItem server made of an upload. A refusal is <em>not</em> an
/// outage: the per-work-item total is only knowable there, so its 400 has to
/// reach the user with the server's own message instead of collapsing into the
/// "WorkItem Server unreachable" every other failure of this client maps to.
/// </summary>
public enum AttachmentUploadOutcome
{
    Created = 0,

    /// <summary>No such work item.</summary>
    NotFound = 1,

    /// <summary>A limit was broken; <c>Error</c> says which.</summary>
    Rejected = 2,
}

public sealed record AttachmentUploadResult(
    AttachmentUploadOutcome Outcome,
    string? Error,
    IReadOnlyList<RemoteWorkItemAttachment> Created);

public sealed class RemoteWorkItem
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    /// <summary>The item's place in the board order: lower comes first, see <see cref="WorkItemOrder"/>.</summary>
    public double Priority { get; set; }
    public RemoteWorkItemStatus Status { get; set; }
    public IReadOnlyList<string> Tags { get; set; } = Array.Empty<string>();
    public IReadOnlyList<string> Dependencies { get; set; } = Array.Empty<string>();

    /// <summary>Every PR opened against this item, newest first.</summary>
    public IReadOnlyList<RemoteWorkItemPullRequest> PullRequests { get; set; } = Array.Empty<RemoteWorkItemPullRequest>();

    /// <summary>The item's attachments, metadata only — never the bytes.</summary>
    public IReadOnlyList<RemoteWorkItemAttachment> Attachments { get; set; } = Array.Empty<RemoteWorkItemAttachment>();
    public string? HumanFeedbackActions { get; set; }
    public Guid? CreatedByLoopRunId { get; set; }
    public Guid? CreatedByChatSessionId { get; set; }
    public Guid? CreatedByExternalGrantId { get; set; }

    /// <summary>
    /// The repository of this ILD that has the item's repository address, or null. Set by <see cref="WorkItemServerClient"/>,
    /// never read from the answer: only the address decides (ADR-0057).
    /// </summary>
    [JsonIgnore]
    public Guid? RepositoryId { get; set; }

    /// <summary>
    /// The repository id the server holds, which is an id in the ILD that wrote it. Never look a repository up by it;
    /// only filling in missing addresses reads it, on a person's word that it is this ILD's own.
    /// </summary>
    [JsonPropertyName("repositoryId")]
    public Guid? StoredRepositoryId { get; set; }

    /// <summary>The stored repository of an item from before addresses that nobody has confirmed, which lists and filters go by.</summary>
    [JsonIgnore]
    public Guid? UnconfirmedRepositoryId => RepositoryId is null && Ild?.RepositoryAddress is null ? StoredRepositoryId : null;

    /// <summary>Why this ILD must not start the item; null when nothing it stores stops that. A loop or an agent stops only an item in Work queue or Ready.</summary>
    [JsonIgnore]
    public WorkItemStartBlock? StartBlock { get; set; }
    public RemoteAiProviderOverrideMode AiProviderOverride { get; set; }

    /// <summary>The AI agent of this ILD that has the item's agent name, or null. Set by <see cref="WorkItemServerClient"/>, as <see cref="RepositoryId"/> is (ADR-0058).</summary>
    [JsonIgnore]
    public Guid? AiProviderOverrideId { get; set; }

    /// <summary>The agent id the server holds, which is an id in the ILD that wrote it.</summary>
    [JsonPropertyName("aiProviderOverrideId")]
    public Guid? StoredAiProviderOverrideId { get; set; }

    /// <summary>The override as this ILD applies it to the item's AI nodes.</summary>
    [JsonIgnore]
    public AiAgentOverride AgentOverride => new(AiProviderOverride, AiProviderOverrideId,
        IsMissing: AiProviderOverrideId is null && (Ild?.AgentName is not null || StoredAiProviderOverrideId is not null));

    /// <summary>
    /// The branch every run of this work item checks out, used verbatim with no
    /// <c>-run-&lt;n&gt;</c> suffix. Null/blank means the generated per-run name.
    /// See ADR-0008.
    /// </summary>
    public string? BranchNameOverride { get; set; }

    /// <summary>
    /// The ref every run of this work item branches from — the base it is reset
    /// to and rebased onto, and the branch its PR targets. Null/blank means the
    /// repository's default branch. See ADR-0008.
    /// </summary>
    public string? BaseBranchOverride { get; set; }

    /// <summary>The issue this work item is linked to, on the provider of its repository, or null (ADR-0046).</summary>
    public string? LinkedIssueUrl { get; set; }

    /// <summary>The item's Ild block (ADR-0049); null when it has none, so no permissions yet.</summary>
    public RemoteIldBlock? Ild { get; set; }

    /// <summary>Why the item waits in HumanFeedback, as the server holds it for every ILD; null in any other status.</summary>
    public string? StatusReason { get; set; }

    /// <summary>Null from a server that does not know claims.</summary>
    public RemoteWorkItemClaim? Claim { get; set; }
}

public sealed class RemoteCreateWorkItemRequest
{
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? CreatedBy { get; set; }
    public IReadOnlyList<string>? Tags { get; set; }
    public IReadOnlyList<string>? Dependencies { get; set; }
    public RemoteWorkItemStatus? ForceStatus { get; set; }
    public Guid? CreatedByLoopRunId { get; set; }
    public Guid? CreatedByChatSessionId { get; set; }
    public Guid? CreatedByExternalGrantId { get; set; }
    public Guid? RepositoryId { get; set; }

    /// <summary>Custom branch name for every run of the new item; blank/null = generated.</summary>
    public string? BranchNameOverride { get; set; }

    /// <summary>Ref the new item's runs branch from; blank/null = the repository's default branch.</summary>
    public string? BaseBranchOverride { get; set; }

    /// <summary>The issue the new item is linked to, already validated against its repository's provider; blank/null = none.</summary>
    public string? LinkedIssueUrl { get; set; }

    /// <summary>The new item's Ild block; null leaves it without one.</summary>
    public RemoteIldBlock? Ild { get; set; }

    /// <summary>
    /// Sent as the <c>Idempotency-Key</c> header, not in the body: a create with a key the server has seen answers the item
    /// that create made instead of making another. Null makes a new item every time.
    /// </summary>
    [JsonIgnore]
    public string? IdempotencyKey { get; set; }
}

public sealed class RemoteUpdateWorkItemRequest
{
    public string? Title { get; set; }
    public string? Description { get; set; }
    public IReadOnlyList<string>? Tags { get; set; }

    /// <summary>Moves the item in the board order; null leaves it where it is.</summary>
    public double? Priority { get; set; }

    /// <summary>
    /// Replaces the item's custom branch name. Null leaves it untouched; blank
    /// clears it — see the server's UpdateWorkItemRequest.
    /// </summary>
    public string? BranchNameOverride { get; set; }

    /// <summary>
    /// Replaces the ref the item's runs branch from, under the same
    /// null-unchanged / blank-clears convention as <see cref="BranchNameOverride"/>.
    /// </summary>
    public string? BaseBranchOverride { get; set; }

    /// <summary>Replaces the linked issue, already validated; null leaves it untouched, blank removes it.</summary>
    public string? LinkedIssueUrl { get; set; }

    /// <summary>Replaces the item's whole Ild block; null leaves it untouched.</summary>
    public RemoteIldBlock? Ild { get; set; }

    /// <summary>
    /// Compare-and-set: the update is made only if the item's stored block is this one. When it is not, the client
    /// throws <see cref="WorkItemIldConflictException"/> and nothing changed. Null makes the update unconditional.
    /// </summary>
    public RemoteIldBlock? ExpectedIld { get; set; }

    /// <summary>Compare-and-set expecting the item to have no block yet. Not with <see cref="ExpectedIld"/>.</summary>
    public bool ExpectNoIld { get; set; }

    /// <summary>
    /// Compare-and-set on the item's fields: the update, with the dependency changes below, is made only if the item still holds
    /// these. When it does not, the client throws <see cref="WorkItemEditConflictException"/> and nothing changed.
    /// </summary>
    public RemoteExpectedWorkItem? Expected { get; set; }

    /// <summary>Why the item changes, kept as the reason of its history entries.</summary>
    public string? Reason { get; set; }

    /// <summary>Work items to add to the item's dependencies; ones it has already are left.</summary>
    public IReadOnlyList<string>? AddDependencies { get; set; }

    /// <summary>Work items to remove from the item's dependencies; ones it does not have are left.</summary>
    public IReadOnlyList<string>? RemoveDependencies { get; set; }

    /// <summary>Replaces the repository the item's next run works in; null leaves it untouched.</summary>
    public Guid? RepositoryId { get; set; }

    /// <summary>
    /// When supplied, replaces the work item's AI provider override. Mode and
    /// target travel as a unit — see the server's UpdateWorkItemRequest.
    /// </summary>
    public RemoteAiProviderOverrideMode? AiProviderOverride { get; set; }
    public Guid? AiProviderOverrideId { get; set; }

    [JsonIgnore]
    public bool ChangesNothing => this is
    {
        Title: null, Description: null, Tags: null, Priority: null, BranchNameOverride: null, BaseBranchOverride: null, LinkedIssueUrl: null,
        Ild: null, AddDependencies: null, RemoveDependencies: null, RepositoryId: null, AiProviderOverride: null,
    };
}

public sealed class RemoteTransitionRequest
{
    public RemoteWorkItemStatus TargetStatus { get; set; }
    public string? Actions { get; set; }

    /// <summary>Why the item moves, for its history. Optional; never a reason to refuse the move.</summary>
    public string? Reason { get; set; }

    /// <summary>With HumanFeedback: no live run is behind the item, so this ILD gives its claim up.</summary>
    public bool Release { get; set; }

    /// <summary>
    /// The move is made by the run started under this claim. The server takes the claim back with the move when it timed
    /// out, and refuses the move when the item was claimed or moved on since.
    /// </summary>
    public long? ClaimNumber { get; set; }

    /// <summary>For the move of a run, as <see cref="RemoteHeldItem.ServerId"/>.</summary>
    public Guid? ServerId { get; set; }

    /// <summary>With <see cref="ClaimNumber"/>, as <see cref="RemoteResumeClaimRequest.Branch"/>.</summary>
    public string? Branch { get; set; }
}

public sealed class RemoteTransitionResponse
{
    public bool Success { get; set; }
    public RemoteWorkItemStatus ActualStatus { get; set; }
    public string? Reason { get; set; }

    /// <summary>The number of the claim a move to Running made. The run it is made for keeps it.</summary>
    public long? ClaimNumber { get; set; }

    /// <summary>The ILD that holds the item, when that is why the move was refused.</summary>
    public string? ClaimedBy { get; set; }

    /// <summary>The kind of refusal, such as <see cref="BranchInUse"/>, or null when the server names none.</summary>
    public string? Refusal { get; set; }

    /// <summary>Another claimed item works on the item's branch.</summary>
    public const string BranchInUse = "branchInUse";
}

/// <summary>Mirrors the WorkItem server's ReorderWorkItemRequest: a drop spot, and the status to move to with it.</summary>
public sealed class RemoteReorderWorkItemRequest
{
    public string? AboveId { get; set; }
    public string? BelowId { get; set; }
    public RemoteWorkItemStatus? TargetStatus { get; set; }
    public string? Actions { get; set; }
    public string? Reason { get; set; }

    /// <summary>As <see cref="RemoteTransitionRequest.Release"/>, for the move made with the drop.</summary>
    public bool Release { get; set; }

    /// <summary>As <see cref="RemoteTransitionRequest.ClaimNumber"/>.</summary>
    public long? ClaimNumber { get; set; }

    /// <summary>As <see cref="RemoteTransitionRequest.ServerId"/>.</summary>
    public Guid? ServerId { get; set; }

    /// <summary>As <see cref="RemoteTransitionRequest.Branch"/>.</summary>
    public string? Branch { get; set; }
}

/// <summary>Mirrors the WorkItem server's ReorderWorkItemOutcome.</summary>
public enum RemoteReorderOutcome
{
    Moved = 0,
    NotFound = 1,
    InvalidNeighbour = 2,
    TransitionRefused = 3,
}

public sealed class RemoteReorderWorkItemResponse
{
    public RemoteReorderOutcome Outcome { get; set; }
    public RemoteWorkItem? Item { get; set; }

    /// <summary>The whole board was renumbered, in the same order.</summary>
    public bool Renumbered { get; set; }

    public string? Reason { get; set; }

    /// <summary>The ILD that holds the item, when that is why it was refused.</summary>
    public string? ClaimedBy { get; set; }
}

/// <summary>
/// The title and repository of a work item, as the WorkItem server gives them without the rest of the item.
/// <paramref name="RepositoryId"/> is this ILD's own, found by the address, as on <see cref="RemoteWorkItem"/>.
/// </summary>
public sealed record RemoteWorkItemBrief(string Id, string Title, Guid? RepositoryId, string? RepositoryAddress = null, Guid? UnconfirmedRepositoryId = null);

public sealed record RemoteWorkItemDependent(string Id, string Title);

public sealed class RemotePollResponse
{
    public IReadOnlyList<RemoteWorkItem> ActiveItems { get; set; } = Array.Empty<RemoteWorkItem>();
    public IReadOnlyList<RemoteWorkItem> ReadyItems { get; set; } = Array.Empty<RemoteWorkItem>();
}

/// <summary>Mirrors the WorkItem server's WorkItemHistoryKind.</summary>
public enum RemoteWorkItemHistoryKind
{
    Created = 0,
    Baseline = 1,
    Changed = 2,
    Deleted = 3,
}

/// <summary>
/// One field of one save in a work item's history, paired with the value it
/// replaced. Every save's rows share <see cref="SaveId"/>. The actor's kind,
/// detail and work item are optional attribution and absent when unknown.
/// </summary>
public sealed class RemoteWorkItemHistoryEntry
{
    public string SaveId { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter<RemoteWorkItemHistoryKind>))]
    public RemoteWorkItemHistoryKind Kind { get; set; }

    public string? Username { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter<RemoteWorkItemActorKind>))]
    public RemoteWorkItemActorKind? ActorKind { get; set; }

    public string? ActorDetail { get; set; }
    public string? ActorWorkItemId { get; set; }
    public string Field { get; set; } = string.Empty;
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
    public string? Reason { get; set; }
}

/// <summary>
/// What an edit expects the item to still hold (the WorkItem server's ExpectedWorkItemDto): its five fields and link, and its
/// dependency set when the edit changes it. Compared as the item shows them; the dependency set as a set.
/// </summary>
public sealed class RemoteExpectedWorkItem
{
    public string? Title { get; set; }
    public string? Description { get; set; }
    public IReadOnlyList<string> Tags { get; set; } = Array.Empty<string>();
    public string? BranchNameOverride { get; set; }
    public string? BaseBranchOverride { get; set; }
    public string? LinkedIssueUrl { get; set; }

    /// <summary>Null leaves the dependency set out of the comparison.</summary>
    public IReadOnlyList<string>? Dependencies { get; set; }
}

/// <summary>One edit request the WorkItem server held as a proposal, handed over to be a request on Ild (HTTP <c>/handover/edit-requests</c>).</summary>
public sealed class RemoteEditRequestHandover
{
    public Guid Id { get; set; }

    /// <summary>The work item's public id.</summary>
    public string WorkItemId { get; set; } = string.Empty;

    /// <summary>One of <see cref="ILD.Data.Entities.RequestStates"/>.</summary>
    public string State { get; set; } = string.Empty;

    public JsonElement Payload { get; set; }
    public JsonElement Snapshot { get; set; }
    public string RequesterKind { get; set; } = string.Empty;
    public Guid RequesterId { get; set; }
    public Guid? RunNodeId { get; set; }
    public int? ChatReplySequence { get; set; }
    public string? Reason { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DecidedAt { get; set; }
    public DateTime? DecisionDeliveredAt { get; set; }
}

/// <summary>An update expected other values than the item holds (HTTP 409); nothing was written.</summary>
public sealed class WorkItemEditConflictException(string workItemId)
    : Exception($"Work item {workItemId} no longer holds the values the edit expected.")
{
    public string WorkItemId { get; } = workItemId;
}

/// <summary>An update expected a different Ild block than the item holds (HTTP 409); nothing was written.</summary>
public sealed class WorkItemIldConflictException(string workItemId)
    : Exception($"Work item {workItemId} no longer has the ILD block the update expected.")
{
    public string WorkItemId { get; } = workItemId;
}

/// <summary>The block one item takes what it lacks from, in a batch sent to <see cref="IWorkItemServerClient.WriteIldDefaultsAsync"/>.</summary>
/// <param name="ReplacedRepositoryAddress">
/// When given, nothing is filled in: the block's address takes the place of this one, while the item still has it and no other ILD holds it.
/// </param>
/// <param name="ExpectedRepositoryId">When given, the address is filled in only while the server still holds this repository id for the item.</param>
/// <param name="ExpectedTags">When given, the loop's name is filled in only while the item still has these tags.</param>
/// <param name="ExpectedAiProviderOverrideId">When given, the agent's name is filled in only while the server still holds this agent id for the item.</param>
public sealed record RemoteIldDefault(
    string Id, RemoteIldBlock Ild, Guid? ExpectedRepositoryId = null, IReadOnlyList<string>? ExpectedTags = null, Guid? ExpectedAiProviderOverrideId = null,
    Guid? RepositoryId = null, string? ReplacedRepositoryAddress = null);

public sealed class RemoteIldDefaultsResponse
{
    public int Written { get; set; }
}

/// <summary>A create failed before it reached the WorkItem server, so no work item was made.</summary>
public sealed class WorkItemCreateNotSentException(HttpRequestException inner)
    : HttpRequestException(inner.HttpRequestError, inner.Message, inner, inner.StatusCode);

/// <summary>
/// The WorkItem server answered a create with a refusal (a 4xx other than a timeout or a rate limit, such as 400 or 401):
/// it was answered, so this create made nothing. Not an <see cref="HttpRequestException"/>, so it is not taken for an outage.
/// </summary>
public sealed class WorkItemCreateRefusedException(HttpRequestException inner) : Exception(inner.Message, inner)
{
    public HttpStatusCode? StatusCode { get; } = inner.StatusCode;

    public static bool IsRefusal(HttpRequestException ex)
        => ex.StatusCode is { } code && (int)code is >= 400 and < 500
            && code is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);
}

/// <summary>
/// A keyed create that may have reached the WorkItem server but got no answer, so the work item may exist. Carries the issue
/// address the create sent, as the provider names it, so a retry of the same key sends the same one without checking it again.
/// </summary>
public sealed class WorkItemCreateUnansweredException(string? issueLink, Exception inner)
    : HttpRequestException(inner.Message, inner, (inner as HttpRequestException)?.StatusCode)
{
    public string? IssueLink { get; } = issueLink;
}
