using System.Text.Json;
using System.Text.Json.Serialization;
using ILD.Core.Services.Remote;

namespace ILD.Core.Services.Interfaces;

/// <summary>What a person has to agree to before a card is moved.</summary>
public enum WorkItemMoveConfirmation
{
    /// <summary>The move abandons the item's live run.</summary>
    EndsRun,
    /// <summary>The move starts the item although its repository has reached its parallelism limit.</summary>
    PastRepositoryLimit,
}

public sealed class WorkItemMoveConfirmationConverter()
    : JsonStringEnumConverter<WorkItemMoveConfirmation>(JsonNamingPolicy.CamelCase, allowIntegerValues: false);

/// <summary>What moving a card from its column to <paramref name="Column"/> on the taskboard does.</summary>
/// <param name="Column">The column, named by its status.</param>
/// <param name="Reason">Why the move is not allowed, or what the confirmation is about.</param>
/// <param name="RunId">The run the move abandons, set with <see cref="WorkItemMoveConfirmation.EndsRun"/>.</param>
public sealed record WorkItemMove(
    RemoteWorkItemStatus Column, bool Allowed, string? Reason = null,
    // On the property: a converter on the enum type loses to the API's own for enums.
    [property: JsonConverter(typeof(WorkItemMoveConfirmationConverter))] WorkItemMoveConfirmation? Confirm = null,
    Guid? RunId = null);
