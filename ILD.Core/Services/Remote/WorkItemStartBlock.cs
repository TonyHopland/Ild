using System.Text.Json;
using System.Text.Json.Serialization;

namespace ILD.Core.Services.Remote;

public enum WorkItemStartBlockKind
{
    MissingRepository,
    NoRepositoryAddress,
    SeveralRepositoriesMatch,
}

public sealed class WorkItemStartBlockKindConverter() : JsonStringEnumConverter<WorkItemStartBlockKind>(JsonNamingPolicy.CamelCase, allowIntegerValues: false);

/// <summary>Why this ILD cannot start a work item: it does not know which of its repositories the item is about (ADR-0057).</summary>
public sealed record WorkItemStartBlock([property: JsonConverter(typeof(WorkItemStartBlockKindConverter))] WorkItemStartBlockKind Kind)
{
    [JsonIgnore]
    public string Reason => Kind switch
    {
        WorkItemStartBlockKind.MissingRepository =>
            "This ILD has no repository with the work item's repository address. Add the repository, or add that address to the repository's other addresses.",
        WorkItemStartBlockKind.NoRepositoryAddress =>
            "The work item has no repository address. Fill in the addresses under Settings → Repositories, or choose the item's repository again.",
        _ => "Several repositories of this ILD have the work item's repository address. Leave it on one of them under Settings → Repositories.",
    };
}
