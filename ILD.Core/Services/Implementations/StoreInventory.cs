using System.Text.RegularExpressions;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Tools;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// A version ILD installed into the store by itself.
/// <see cref="Repository"/> names the repository that asked for a repository tool, null for one this ILD does not have.
/// </summary>
/// <param name="AskedAt">When it was last used; null when that is not known, as of a version no manifest names any more.</param>
/// <param name="Replaced">Whether runs have moved on from it.</param>
/// <param name="RemovedAt">From when the daily clean-up removes it, if nothing uses it again; null when there is no daily clean-up or no date to count from.</param>
/// <param name="CleanUpFrom">From when a clean-up started by hand removes it; null with no date to count from.</param>
public sealed record InventoryItem(
    string Name, string Version, string? Repository, long? Bytes, DateTimeOffset? AskedAt, bool Replaced,
    DateTimeOffset? RemovedAt = null, DateTimeOffset? CleanUpFrom = null);

/// <summary>What the toolchain store held when last read, as Settings → Tools shows it.</summary>
/// <param name="ReadAt">The oldest reading the three lists show; null when nothing was read yet.</param>
/// <param name="TotalIncomplete">Whether something was never measured, so the total leaves it out.</param>
public sealed partial record StoreInventory(
    IReadOnlyList<InventoryItem> Languages, IReadOnlyList<InventoryItem> RepositoryTools, IReadOnlyList<InventoryItem> Agents,
    DateTimeOffset? ReadAt, long TotalBytes, bool TotalIncomplete)
{
    // Every ILD asks for the agent versions it installs once a day.
    private static readonly TimeSpan AgentAskedWithin = TimeSpan.FromHours(25);

    // A repository may use several sets of specs side by side; one left behind by a day has been replaced.
    private static readonly TimeSpan FolderLeftBehind = TimeSpan.FromDays(1);

    /// <param name="repositories">The names of this ILD's repositories.</param>
    /// <param name="installs">The listed tools' installs the store holds, installed and replaced, each of which the total should know the size of.</param>
    /// <param name="unused">The unused period of the daily clean-up; null when there is none.</param>
    public static StoreInventory From(IReadOnlyList<HeldStore> stores, IReadOnlyDictionary<Guid, string> repositories, IReadOnlyList<Guid> installs, DateTimeOffset now, TimeSpan? unused)
    {
        // The rules of the prune script (RunToolStore): what a manifest names goes after the unused period; what none names,
        // and an agent version, go once two days old, whatever that period is.
        InventoryItem Dated(InventoryItem row, DateTimeOffset? since, bool afterGrace) => row with
        {
            CleanUpFrom = since + StoreCleanUp.Unused,
            RemovedAt = unused is { } period ? since + (afterGrace ? StoreCleanUp.Unused : period) : null,
        };
        InventoryItem Item(HeldItem item, bool replaced) => Dated(
            new InventoryItem(item.Name, item.Version, null, item.Bytes, item.Named ? item.Asked : null, replaced), item.Asked, !item.Named);

        var languages = new List<(Guid Repository, InventoryItem Item)>();
        var repositoryTools = new List<(Guid Repository, InventoryItem Item)>();
        var agents = new List<(Guid Repository, InventoryItem Item)>();

        foreach (var store in stores)
        {
            if (store.Key == "toolchains")
                languages.AddRange(store.Items.Select(i => (Guid.Empty, Item(i, !i.Named))));
            else if (store.Key == "agents")
                agents.AddRange(store.Items.Select(i => (Guid.Empty, i.Type == "agent"
                    ? Dated(new InventoryItem(AgentName(i.Name), Platform().Replace(i.Version, ""), null, i.Bytes, i.Asked,
                        i.Asked is { } asked && now - asked > AgentAskedWithin), i.Asked, afterGrace: true)
                    : Item(i.Name == "node" ? i with { Name = AgentNode } : i, !i.Named))));
        }

        var folders = stores.Select(s => (Store: s, Parts: s.Key.Split('/')))
            .Where(f => f.Parts is ["repo", _, _] && Guid.TryParseExact(f.Parts[1], "N", out _))
            .Select(f => (f.Store, Repository: Guid.ParseExact(f.Parts[1], "N"), Asked: f.Store.Items.Max(i => i.Asked)));
        foreach (var repository in folders.GroupBy(f => f.Repository))
        {
            var newest = repository.Max(f => f.Asked);
            var name = repositories.GetValueOrDefault(repository.Key);
            foreach (var folder in repository)
                repositoryTools.AddRange(folder.Store.Items.Select(i =>
                {
                    var row = Item(i, !i.Named || newest - folder.Asked > FolderLeftBehind);
                    // The zone of a repository this ILD lacks goes whole, once nothing in it has been asked for.
                    if (name is null) row = Dated(row, newest, afterGrace: false);
                    return (repository.Key, row with { Repository = name });
                }));
        }

        // A listed tool's zone is read when it is installed and may never be again, so it does not date the lists.
        var shown = stores.Where(s => !s.Key.StartsWith("user/", StringComparison.Ordinal)).ToList();
        var read = stores.SelectMany(s => s.Items).ToList();
        var measured = stores.Where(s => s.Key.StartsWith("user/", StringComparison.Ordinal)).Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        return new StoreInventory(
            Merged(languages), Merged(repositoryTools), Merged(agents),
            shown.Count == 0 ? null : shown.Min(s => s.ReadAt),
            read.Sum(i => i.Bytes ?? 0) + stores.Sum(s => s.OtherBytes ?? 0),
            read.Any(i => i.Bytes is null) || stores.Any(s => s.Cut || s.OtherBytes is null) || installs.Any(i => !measured.Contains($"user/{i:N}")));
    }

    private const string AgentNode = "Node (runs the agents)";

    private static string AgentName(string key) => ManagedAgentCatalog.Find(key)?.DisplayName ?? key;

    /// <summary>
    /// What a prune removed at <paramref name="path"/> inside a zone, as the lists name it, or in plain words for what they
    /// do not show; never a path or id. A manifest has no name of its own: it goes with what it names.
    /// </summary>
    /// <param name="held">What the store was last listed as holding, by path.</param>
    public static IEnumerable<string> RemovedNames(string path, IReadOnlyDictionary<string, HeldItem> held)
    {
        string Named(string name, string version)
            => $"{(name == "node" && path.StartsWith(RunToolStore.Root + "/", StringComparison.Ordinal) ? AgentNode : name)} {version}";

        if (held.TryGetValue(path, out var item))
            return [item.Type == "agent" ? $"{AgentName(item.Name)} {Platform().Replace(item.Version, "")}" : Named(item.Name, item.Version)];
        if (path.Contains("/manifests/", StringComparison.Ordinal)) return [];
        if (path.Contains("/cache/", StringComparison.Ordinal)) return ["download caches"];
        if (path.Contains("/nuget-credprovider/", StringComparison.Ordinal)) return ["NuGet credential provider"];

        var parts = path.Split('/');
        if (parts is [.., "agents", var key, var agentVersion]) return [$"{AgentName(key)} {Platform().Replace(agentVersion, "")}"];
        if (parts is [.., "mise", "installs", var tool, var version]) return [Named(tool, version)];

        // A repository's folder for a set of specs, removed whole.
        var within = held.Keys.Where(k => k.StartsWith(path + "/", StringComparison.Ordinal))
            .SelectMany(k => RemovedNames(k, held)).ToList();
        return within.Count > 0 ? within : ["unused repository tools"];
    }

    // The same version in several folders of a repository is one row, with the space they take together.
    private static List<InventoryItem> Merged(IEnumerable<(Guid Repository, InventoryItem Item)> items)
        => [.. items.GroupBy(i => (i.Repository, i.Item.Name, i.Item.Version))
            .Select(g => g.First().Item with
            {
                Bytes = g.Any(i => i.Item.Bytes is null) ? null : g.Sum(i => i.Item.Bytes),
                AskedAt = g.Max(i => i.Item.AskedAt),
                Replaced = g.All(i => i.Item.Replaced),
                RemovedAt = g.Max(i => i.Item.RemovedAt),
                CleanUpFrom = g.Max(i => i.Item.CleanUpFrom),
            })
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ThenByDescending(i => i.AskedAt).ThenBy(i => i.Version, StringComparer.Ordinal).ThenBy(i => i.Repository, StringComparer.Ordinal)];

    [GeneratedRegex("-(linux|darwin)_(amd64|arm64)(_musl)?$")]
    private static partial Regex Platform();
}
