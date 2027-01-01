using ILD.Data.Enums;

namespace ILD.Core.Services.Remote;

/// <summary>
/// Between ILD's own status and the WorkItem server's, by name: the two number <c>Done</c> and <c>WaitingForIld</c> the other
/// way round, so a cast through the number swaps them.
/// </summary>
public static class WorkItemStatusMapping
{
    /// <summary>A number without a name is <c>Backlog</c>.</summary>
    public static WorkItemStatus ToLocal(this RemoteWorkItemStatus status)
        => Enum.GetName(status) is { } name ? Enum.Parse<WorkItemStatus>(name) : default;
}
