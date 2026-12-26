using System.Text.Json;
using System.Text.Json.Serialization;

namespace ILD.Core.Services.Remote;

/// <summary>In the order they are looked for: an item has the first that applies.</summary>
public enum WorkItemStartBlockKind
{
    MissingRepository,
    NoRepositoryAddress,
    SeveralRepositoriesMatch,
    NoRepositorySet,
    MissingLoop,
    NoLoopSet,
    SeveralLoopsMatch,
    MissingAgent,
    SeveralAgentsMatch,
}

public sealed class WorkItemStartBlockKindConverter() : JsonStringEnumConverter<WorkItemStartBlockKind>(JsonNamingPolicy.CamelCase, allowIntegerValues: false);

/// <summary>
/// Why this ILD cannot start a work item: it does not know which of its repositories the item is about (ADR-0057), or which of its
/// loops or AI agents the item runs on (ADR-0058).
/// </summary>
/// <param name="Name">The address, loop or agent it is about, as the item stores it; null when the item stores none.</param>
public sealed record WorkItemStartBlock(
    [property: JsonConverter(typeof(WorkItemStartBlockKindConverter))] WorkItemStartBlockKind Kind, string? Name = null)
{
    /// <summary>This ILD cannot tell the item's repository, so nothing it knows of a repository holds for the item.</summary>
    [JsonIgnore]
    public bool HidesRepository => Kind is WorkItemStartBlockKind.MissingRepository or WorkItemStartBlockKind.NoRepositoryAddress
        or WorkItemStartBlockKind.SeveralRepositoriesMatch;

    [JsonIgnore]
    public string Reason => Kind switch
    {
        WorkItemStartBlockKind.MissingRepository =>
            "This ILD has no repository with the work item's repository address. Add the repository, or add that address to the repository's other addresses.",
        WorkItemStartBlockKind.NoRepositoryAddress =>
            "The work item has no repository address. Use Fill in missing details under Settings → Repositories, or choose the item's repository again.",
        WorkItemStartBlockKind.SeveralRepositoriesMatch =>
            "Several repositories of this ILD have the work item's repository address. Leave it on one of them under Settings → Repositories.",
        WorkItemStartBlockKind.NoRepositorySet => "The work item has no repository. Edit it and choose one.",
        WorkItemStartBlockKind.MissingLoop =>
            $"This ILD has no loop named \"{Name}\". Add or rename a loop, or edit the work item and choose another loop.",
        WorkItemStartBlockKind.NoLoopSet =>
            "The work item has no loop set. Edit it and choose a loop. For items queued before ILD stored their loop, use Fill in missing details under Settings → Repositories.",
        WorkItemStartBlockKind.SeveralLoopsMatch => Name is null
            ? "Several loops match the work item's tags. Edit it and choose one loop."
            : $"Several loops of this ILD are named \"{Name}\". Rename all but one of them.",
        WorkItemStartBlockKind.MissingAgent => Name is null
            ? "The work item is pinned to an AI agent but does not name it. Use Fill in missing details under Settings → Repositories, or edit it and choose the agent again."
            : $"This ILD has no AI agent named \"{Name}\". Add or rename an agent, or edit the work item and choose another one.",
        _ => $"Several AI agents of this ILD are named \"{Name}\". Rename all but one of them.",
    };
}
