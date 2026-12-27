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

    /// <summary>What a person or agent reads, on every screen and in every refusal.</summary>
    public string Reason => Kind switch
    {
        WorkItemStartBlockKind.MissingRepository =>
            $"This ILD has no repository with the address {Name}. A person can choose a repository on the item's Action tab, or add it or correct its URL under Settings → Repositories.",
        WorkItemStartBlockKind.NoRepositoryAddress =>
            "The work item has no repository address. A person must confirm its repository on the item's Action tab.",
        WorkItemStartBlockKind.SeveralRepositoriesMatch =>
            $"Several repositories of this ILD have the address {Name}, and the work item does not say which is meant. Edit it and choose one, or leave the address on only one of them.",
        WorkItemStartBlockKind.NoRepositorySet => "The work item has no repository. Edit it and choose one.",
        WorkItemStartBlockKind.MissingLoop =>
            $"This ILD has no loop named \"{Name}\". Create, rename or unarchive a loop, or edit the work item and choose another one.",
        WorkItemStartBlockKind.NoLoopSet =>
            "The work item has no loop set. Edit it and choose a loop.",
        WorkItemStartBlockKind.SeveralLoopsMatch => Name is null
            ? "Several loops match the work item's tags. Edit it and choose one loop."
            : $"Several loops of this ILD are named \"{Name}\". Rename or archive all but one of them.",
        WorkItemStartBlockKind.MissingAgent => Name is null
            ? "The work item is pinned to an AI agent but does not name it. Edit it and choose the agent again."
            : $"This ILD has no AI agent named \"{Name}\". Add or rename an agent, or edit the work item and choose another one.",
        _ => $"Several AI agents of this ILD are named \"{Name}\". Rename all but one of them.",
    };
}
