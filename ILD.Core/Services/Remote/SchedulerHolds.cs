namespace ILD.Core.Services.Remote;

/// <summary>
/// The Ready work items the latest scheduler pass held back for one reason,
/// keyed by work item id. Written only at the end of a pass by
/// <see cref="RemoteWorkItemCoordinator"/> (passes run one at a time), read by
/// the board through an immutable snapshot, so readers never see a half-written
/// pass.
/// </summary>
public abstract class SchedulerHolds<THold> where THold : class
{
    private static readonly IReadOnlyDictionary<string, THold> Empty =
        new Dictionary<string, THold>(StringComparer.Ordinal);

    private volatile IReadOnlyDictionary<string, THold> _holds = Empty;

    public THold? Get(string workItemId)
        => _holds.TryGetValue(workItemId, out var hold) ? hold : null;

    /// <summary>
    /// Swap in a pass's holds and return the ids whose hold appeared,
    /// disappeared or changed counts since the previous pass.
    /// </summary>
    public IReadOnlyList<string> Replace(IReadOnlyDictionary<string, THold> next)
    {
        var previous = _holds;
        _holds = next;
        return previous.Keys.Union(next.Keys, StringComparer.Ordinal)
            .Where(id => !Equals(previous.GetValueOrDefault(id), next.GetValueOrDefault(id)))
            .ToList();
    }

    public void Clear() => _holds = Empty;
}
