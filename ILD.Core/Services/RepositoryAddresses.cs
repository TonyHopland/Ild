namespace ILD.Core.Services;

/// <summary>Which of this instance's repositories an address names. An address several of them have names all of them.</summary>
public sealed class RepositoryAddresses
{
    private readonly Dictionary<Guid, string?> _own = new();
    private readonly ILookup<string, Guid> _byAddress;

    public RepositoryAddresses(IEnumerable<(Guid Id, string CloneUrl, IReadOnlyList<string> OtherAddresses)> repositories)
    {
        var named = new HashSet<(string Address, Guid Id)>();
        foreach (var (id, cloneUrl, others) in repositories)
        {
            var own = RepositoryAddress.Normalize(cloneUrl);
            _own[id] = own;
            if (own is not null) named.Add((own, id));
            named.UnionWith(others.Select(other => (other, id)));
        }
        _byAddress = named.ToLookup(n => n.Address, n => n.Id, StringComparer.Ordinal);
    }

    public IReadOnlyList<Guid> Matches(string? address)
        => RepositoryAddress.Normalize(address) is { } normalized ? _byAddress[normalized].ToList() : [];

    public string? AddressOf(Guid repositoryId) => _own.GetValueOrDefault(repositoryId);

    /// <summary>The addresses several repositories have, with those repositories.</summary>
    public IEnumerable<IGrouping<string, Guid>> Shared => _byAddress.Where(holders => holders.Count() > 1);
}
