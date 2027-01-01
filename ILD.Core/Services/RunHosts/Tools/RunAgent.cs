using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;

namespace ILD.Core.Services.RunHosts.Tools;

/// <summary>
/// A coding agent CLI a run gets. An npm agent is installed at the exact version ILD has selected for it (its
/// update cooldown and any rollback included), so a run uses what Settings shows rather than whatever was newest when an image was built.
/// <paramref name="ReleaseManifest"/> is set for an agent that is a downloaded release, not an npm package, and the guarantee is
/// weaker: a release manifest names only the newest build, so the run host uses the version ILD holds when it already has it or the
/// manifest still names it, and otherwise the version the manifest names (which ILD then records). A rollback or hold on such an agent
/// therefore reaches a run only while that version is still installed on the run host or still offered. The manifest URL is the one the
/// run host reads for its own platform.
/// </summary>
public sealed record RunAgent(ManagedAgent Agent, string Version, string? ReleaseManifest = null)
{
    /// <summary>The agents ILD has selected a version of, each at that version; one older than ILD can launch is none.</summary>
    public static IReadOnlyList<RunAgent> Installed(string dataRoot)
    {
        var agents = new List<RunAgent>();
        foreach (var agent in ManagedAgentCatalog.All)
        {
            ManagedAgentVersions record;
            // One agent's unreadable record does not keep the others from runs; Settings → Tools shows why.
            try { record = ManagedAgentVersions.Read(dataRoot, agent); }
            catch (InvalidOperationException) { continue; }
            if (record.Launchable(agent) is not { } version) continue;
            if (agent.NpmPackage is not null)
                agents.Add(new RunAgent(agent, version));
            else if (record.ManifestUrl is { } url && url.StartsWith("https://", StringComparison.Ordinal))
                agents.Add(new RunAgent(agent, version, url));
        }
        return agents;
    }

    /// <summary>The versions the store must keep: each agent's selected one and the one a rollback returns to.</summary>
    public static IReadOnlyList<(string Key, string Version)> Kept(string dataRoot)
        =>
        [
            .. ManagedAgentCatalog.All.SelectMany(agent =>
            {
                var record = ManagedAgentVersions.Read(dataRoot, agent);
                return new[] { record.Selected, record.Previous }.OfType<string>().Select(version => (agent.Key, version));
            }),
        ];

    /// <summary>
    /// Records that <paramref name="version"/>, a newer release, was installed where <paramref name="agent"/>'s was asked for,
    /// unless another version has been selected since.
    /// </summary>
    public static void Moved(string dataRoot, RunAgent agent, string version)
    {
        if (!ManagedAgentVersions.IsVersion(version) || !ManagedAgentService.IsNewer(version, agent.Version)) return;
        try
        {
            ManagedAgentVersions.Change(dataRoot, agent.Agent, record => record.Selected == agent.Version ? record with { Selected = version } : record);
        }
        // The run has its agent; the next install reports the version again.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }
}
