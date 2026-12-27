namespace ILD.Core.Services;

/// <summary>Which of this instance's repositories an address names. An address several of them have names all of them.</summary>
public sealed class RepositoryAddresses
{
    private readonly Dictionary<Guid, string?> _own = new();
    private readonly ILookup<string, Guid> _byAddress;

    public RepositoryAddresses(IEnumerable<(Guid Id, string CloneUrl)> repositories)
    {
        foreach (var (id, cloneUrl) in repositories)
            _own[id] = RepositoryAddress.Normalize(cloneUrl);
        _byAddress = _own.Where(o => o.Value is not null).ToLookup(o => o.Value!, o => o.Key, StringComparer.Ordinal);
    }

    public IReadOnlyList<Guid> Matches(string? address)
        => RepositoryAddress.Normalize(address) is { } normalized ? _byAddress[normalized].ToList() : [];

    public string? AddressOf(Guid repositoryId) => _own.GetValueOrDefault(repositoryId);
}
