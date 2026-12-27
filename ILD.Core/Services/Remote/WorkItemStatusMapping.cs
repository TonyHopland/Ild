using ILD.Data.Enums;

namespace ILD.Core.Services.Remote;

/// <summary>
/// Between ILD's own status and the WorkItem server's, by name: the two number <c>Done</c> and <c>WaitingForIld</c> the other
/// way round, so a cast through the number swaps them.
/// </summary>
public static class WorkItemStatusMapping
{
    public static RemoteWorkItemStatus ToRemote(this WorkItemStatus status) => ByName<WorkItemStatus, RemoteWorkItemStatus>(status);

    public static WorkItemStatus ToLocal(this RemoteWorkItemStatus status) => ByName<RemoteWorkItemStatus, WorkItemStatus>(status);

    /// <summary>A number without a name is <c>Backlog</c>.</summary>
    private static TTo ByName<TFrom, TTo>(TFrom status) where TFrom : struct, Enum where TTo : struct, Enum
        => Enum.GetName(status) is { } name ? Enum.Parse<TTo>(name) : default;
}
