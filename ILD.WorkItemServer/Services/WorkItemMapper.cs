using System.Text.Json;
using ILD.WorkItemServer.Domain;
using ILD.WorkItemServer.Dtos;

namespace ILD.WorkItemServer.Services;

/// <summary>
/// Pure-function helpers that move WorkItem state between persisted JSON
/// strings and typed DTO shapes. Centralised so controllers and the service
/// layer never read/write the JSON columns directly.
/// </summary>
internal static class WorkItemMapper
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static IReadOnlyList<string> ReadTags(WorkItem w) => DeserializeTags(w.TagsJson);

    public static IReadOnlyList<string> DeserializeTags(string json)
        => WithoutBlank(JsonSerializer.Deserialize<List<string>>(json, JsonOpts) ?? new());

    private static List<string> WithoutBlank(IEnumerable<string> tags)
        => tags.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();

    public static IReadOnlyList<string> ReadDependencies(WorkItem w) => DeserializeDependencies(w.DependenciesJson);

    public static IReadOnlyList<string> DeserializeDependencies(string json)
        => JsonSerializer.Deserialize<List<string>>(json, JsonOpts) ?? new();

    /// <summary>
    /// The item's PRs, sorted newest first on the way out — the order clients
    /// render, and the reason nothing else has to sort them. The stored order is
    /// whatever order they were reported in and is not meaningful; sorting here
    /// rather than on write keeps a list assembled by several reporters
    /// consistently ordered.
    ///
    /// An item with nothing stored — one predating this column — reads as empty,
    /// and so does one whose value cannot be parsed: an unreadable blob must not
    /// take the whole work item down with it, since every read of the item goes
    /// through here, and a reporter with a live run puts its PRs back on the
    /// next pass anyway.
    /// </summary>
    public static List<WorkItemPullRequest> ReadPullRequests(WorkItem w)
    {
        List<WorkItemPullRequest>? prs = null;
        if (!string.IsNullOrEmpty(w.PullRequestsJson))
        {
            try
            {
                prs = JsonSerializer.Deserialize<List<WorkItemPullRequest>>(w.PullRequestsJson, JsonOpts);
            }
            catch (JsonException)
            {
                prs = null;
            }
        }
        prs ??= new();
        prs.Sort((a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
        return prs;
    }

    public static void WriteTags(WorkItem w, IReadOnlyList<string> tags)
        => w.TagsJson = SerializeTags(tags);

    /// <summary>
    /// The serialized column value for a tag list.
    /// </summary>
    public static string SerializeTags(IReadOnlyList<string> tags)
        => JsonSerializer.Serialize(WithoutBlank(tags), JsonOpts);

    public static void WriteDependencies(WorkItem w, IReadOnlyList<string> deps)
        => w.DependenciesJson = SerializeDependencies(deps);

    /// <summary>
    /// A list of work item ids in the form <see cref="WorkItem.DependenciesJson"/>
    /// stores.
    /// </summary>
    public static string SerializeDependencies(IReadOnlyList<string> deps)
        => JsonSerializer.Serialize(deps, JsonOpts);

    public static void WritePullRequests(WorkItem w, IReadOnlyList<WorkItemPullRequest> prs)
        => w.PullRequestsJson = SerializePullRequests(prs);

    /// <summary>
    /// The serialized column value, for the compare-and-swap write in
    /// <c>RecordPullRequestAsync</c> — which sets the column directly rather
    /// than through a tracked entity.
    /// </summary>
    public static string SerializePullRequests(IReadOnlyList<WorkItemPullRequest> prs)
        => JsonSerializer.Serialize(prs, JsonOpts);

    /// <summary>
    /// The item's Ild block, or null when it has none. A value that cannot be read is corrupt data and throws:
    /// reading it as null would report "no permissions yet", the state in which ILD writes the repository defaults
    /// over whatever the item had. The column is only written from a validated block.
    /// </summary>
    public static IldBlockDto? ReadIld(string? ildJson)
        => string.IsNullOrEmpty(ildJson) ? null : ReadingDefaults(JsonSerializer.Deserialize<IldBlockDto>(ildJson, JsonOpts));

    public static IldBlockDto? ReadIld(WorkItem w) => ReadIld(w.IldJson);

    /// <summary>The address in the block. Null as well for a block that cannot be read, so that one item does not take a read of several with it.</summary>
    public static string? ReadRepositoryAddress(string? ildJson)
    {
        try
        {
            return ReadIld(ildJson)?.RepositoryAddress;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The block with its missing permissions filled with their defaults and the retired "edit" key dropped; the same block it is given.</summary>
    public static IldBlockDto? ReadingDefaults(IldBlockDto? ild)
    {
        if (ild?.Permissions is { } p)
        {
            // A block written before a permission existed lacks it (or holds it as null): it reads as that
            // permission's default. The retired "edit" key (ADR-0051) is dropped, never answered or written back.
            p.OpenPr ??= WorkItemPermissionState.Allow;
            p.Merge ??= WorkItemPermissionState.Ask;
            p.PrComments ??= WorkItemPermissionState.Allow;
            p.IssueComments ??= WorkItemPermissionState.Ask;
            p.CreateWorkItems ??= WorkItemPermissionState.Allow;
            p.Extra?.Remove("edit");
            if (p.Extra is { Count: 0 }) p.Extra = null;
        }
        return ild;
    }

    /// <summary>Whether two blocks mean the same: the version, the five permissions after defaults, the repository address, the loop and agent names and the extra members, whatever their text.</summary>
    public static bool SameIld(IldBlockDto? a, IldBlockDto? b)
    {
        if (a == null || b == null) return a == null && b == null;
        return a.Version == b.Version
            && SamePermissions(a.Permissions, b.Permissions)
            && a.RepositoryAddress == b.RepositoryAddress
            && a.LoopName == b.LoopName && a.AgentName == b.AgentName
            && SameMembers(a.Extra, b.Extra);
    }

    private static bool SamePermissions(WorkItemPermissionsDto? a, WorkItemPermissionsDto? b)
    {
        if (a == null || b == null) return a == null && b == null;
        return a.OpenPr == b.OpenPr && a.Merge == b.Merge && a.PrComments == b.PrComments
            && a.IssueComments == b.IssueComments && a.CreateWorkItems == b.CreateWorkItems
            && SameMembers(a.Extra, b.Extra);
    }

    private static bool SameMembers(Dictionary<string, JsonElement>? a, Dictionary<string, JsonElement>? b)
    {
        a ??= new(); b ??= new();
        return a.Count == b.Count
            && a.All(kv => b.TryGetValue(kv.Key, out var other) && JsonElement.DeepEquals(kv.Value, other));
    }

    /// <summary>The column value for a block, always in the form the typed DTO serializes to.</summary>
    public static string? SerializeIld(IldBlockDto? ild)
        => ild == null ? null : JsonSerializer.Serialize(ild, JsonOpts);

    public static void WriteIld(WorkItem w, IldBlockDto? ild) => w.IldJson = SerializeIld(ild);

    /// <summary>
    /// Why a block cannot be stored, or null: its version is at least 1, its permissions, when present, give
    /// all five values (ADR-0049), and its repository address and names, when present, are not blank or too long.
    /// </summary>
    public static string? ValidateIld(IldBlockDto? ild)
    {
        if (ild == null) return null;
        if (ild.Version < 1) return "The ILD block's version must be at least 1.";
        if (ild.Permissions is { } p
            && (p.OpenPr == null || p.Merge == null || p.PrComments == null || p.IssueComments == null || p.CreateWorkItems == null))
            return "Permissions must give all of openPr, merge, prComments, issueComments and createWorkItems as \"ask\" or \"allow\".";
        if (ild.RepositoryAddress is { } address
            && (string.IsNullOrWhiteSpace(address) || address.Length > IldBlockDto.RepositoryAddressMaxLength))
            return $"The repository address must be 1 to {IldBlockDto.RepositoryAddressMaxLength} characters.";
        foreach (var (what, name) in new[] { ("loop", ild.LoopName), ("AI agent", ild.AgentName) })
            if (name != null && (string.IsNullOrWhiteSpace(name) || name.Length > IldBlockDto.NameMaxLength))
                return $"The {what} name must be 1 to {IldBlockDto.NameMaxLength} characters.";
        return null;
    }

    /// <summary>Why <paramref name="next"/> cannot take the place of the stored block, or null: it keeps the permissions and the repository address the stored one has, and its version is not lower (ADR-0049).</summary>
    public static string? ValidateIldReplacement(IldBlockDto? stored, IldBlockDto next)
    {
        if (stored == null) return null;
        if (next.Version < stored.Version) return $"The ILD block's version cannot go down from {stored.Version} to {next.Version}.";
        if (stored.Permissions != null && next.Permissions == null) return "The ILD block cannot drop its permissions.";
        if (stored.RepositoryAddress != null && next.RepositoryAddress == null) return "The ILD block cannot drop its repository address.";
        return null;
    }

    /// <summary>
    /// The column value of the stored block with what it lacks taken from <paramref name="defaults"/>: the permissions, the
    /// address and the loop and agent names. Null when there is nothing to take.
    /// </summary>
    public static string? FillIld(string? storedJson, IldBlockDto defaults)
    {
        if (ReadIld(storedJson) is not { } stored)
            return defaults is { Permissions: null, RepositoryAddress: null, LoopName: null, AgentName: null } ? null : SerializeIld(defaults);
        var before = (stored.Permissions, stored.RepositoryAddress, stored.LoopName, stored.AgentName);
        stored.Permissions ??= defaults.Permissions;
        stored.RepositoryAddress ??= defaults.RepositoryAddress;
        stored.LoopName ??= defaults.LoopName;
        stored.AgentName ??= defaults.AgentName;
        if (before == (stored.Permissions, stored.RepositoryAddress, stored.LoopName, stored.AgentName)) return null;
        stored.Version = Math.Max(stored.Version, defaults.Version);
        return SerializeIld(stored);
    }

    public static WorkItemDto ToDto(WorkItem w, WorkItemClaimDto claim) => new()
    {
        Id = w.Id,
        Title = w.Title,
        Description = w.Description,
        CreatedBy = w.CreatedBy,
        CreatedAt = w.CreatedAt,
        UpdatedAt = w.UpdatedAt,
        Priority = w.Priority,
        Status = w.Status,
        Tags = ReadTags(w),
        Dependencies = ReadDependencies(w),
        PullRequests = ReadPullRequests(w),
        HumanFeedbackActions = w.HumanFeedbackActions,
        StatusReason = w.StatusReason,
        Claim = claim,
        CreatedByLoopRunId = w.CreatedByLoopRunId,
        CreatedByChatSessionId = w.CreatedByChatSessionId,
        CreatedByExternalGrantId = w.CreatedByExternalGrantId,
        RepositoryId = w.RepositoryId,
        AiProviderOverride = w.AiProviderOverride,
        AiProviderOverrideId = w.AiProviderOverrideId,
        BranchNameOverride = w.BranchNameOverride,
        BaseBranchOverride = w.BaseBranchOverride,
        LinkedIssueUrl = w.LinkedIssueUrl,
        Ild = ReadIld(w),
    };

    /// <summary>
    /// The item with its attachment metadata, for the reads a human or an agent
    /// asks for. An overload rather than a parameter on <see cref="ToDto(WorkItem, WorkItemClaimDto)"/>
    /// so the poll heartbeat keeps answering without a second query per item.
    /// </summary>
    public static WorkItemDto ToDto(WorkItem w, WorkItemClaimDto claim, IReadOnlyList<WorkItemAttachmentDto> attachments)
    {
        var dto = ToDto(w, claim);
        dto.Attachments = attachments;
        return dto;
    }

    /// <summary>
    /// A branch ref as it is stored: trimmed, with blank collapsed to null so
    /// "no override" has exactly one representation and readers never have to
    /// ask whether an empty string means "use the empty branch name". Shared by
    /// <see cref="Domain.WorkItem.BranchNameOverride"/> and
    /// <see cref="Domain.WorkItem.BaseBranchOverride"/> so the two cannot drift.
    /// </summary>
    public static string? NormalizeBranchRef(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();

    /// <summary>A linked issue address as it is stored: trimmed, blank is none.</summary>
    public static string? NormalizeIssueUrl(string? raw) => NormalizeBranchRef(raw);
}
