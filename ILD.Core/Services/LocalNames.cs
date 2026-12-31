using ILD.Core.Services.Remote;

namespace ILD.Core.Services;

/// <summary>A loop or an AI agent of this ILD.</summary>
public sealed record LocalName(Guid Id, string Name);

/// <summary>
/// The loops and AI agents of this ILD by their names, which are what a work item stores of them: ids differ per ILD (ADR-0058).
/// Names are compared trimmed and case-insensitively. Several can have one name.
/// </summary>
public class LocalNames(IEnumerable<LocalName> loops, IEnumerable<LocalName> agents)
{
    private readonly ILookup<string, LocalName> _loops = loops.ToLookup(l => Key(l.Name), StringComparer.Ordinal);
    private readonly IReadOnlyList<LocalName> _agents = agents.ToList();

    private static string Key(string name) => name.Trim().ToUpperInvariant();

    public static bool Same(string? a, string? b) => a is null || b is null ? a is null && b is null : Key(a) == Key(b);

    /// <summary>The loops with this name, archived ones left out.</summary>
    public IReadOnlyList<LocalName> LoopsNamed(string name) => _loops[Key(name)].ToList();

    /// <summary>The loops a tag names: what an item with these tags is meant to run.</summary>
    public virtual IReadOnlyList<LocalName> LoopsTagged(IReadOnlyList<string> tags)
        => tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(Key).Distinct(StringComparer.Ordinal).SelectMany(key => _loops[key]).ToList();

    public IReadOnlyList<LocalName> AgentsNamed(string name) => _agents.Where(a => Same(a.Name, name)).ToList();

    public LocalName? Agent(Guid id) => _agents.FirstOrDefault(a => a.Id == id);
}
