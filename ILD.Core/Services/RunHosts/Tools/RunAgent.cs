using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using Microsoft.Extensions.Logging;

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
    /// <summary>The agents ILD has selected a version of, each at that version; one whose record cannot be read is left out.</summary>
    public static IReadOnlyList<RunAgent> Installed(string dataRoot, ILogger? logger = null)
    {
        var agents = new List<RunAgent>();
        foreach (var agent in ManagedAgentCatalog.All)
        {
            try
            {
                if (Of(dataRoot, agent) is { } installed) agents.Add(installed);
            }
            // One agent's unreadable record does not keep the others from runs.
            catch (InvalidOperationException ex) { logger?.LogWarning(ex, "Leaving {Agent} out: its record cannot be read", agent.DisplayName); }
        }
        return agents;
    }

    /// <summary><paramref name="agent"/> at the version ILD has selected; null when there is none, or one older than ILD can launch.</summary>
    /// <exception cref="InvalidOperationException">Its record cannot be read.</exception>
    public static RunAgent? Of(string dataRoot, ManagedAgent agent)
    {
        var record = ManagedAgentVersions.Read(dataRoot, agent);
        if (record.Launchable(agent) is not { } version) return null;
        if (agent.NpmPackage is not null) return new RunAgent(agent, version);
        return record.ManifestUrl is { } url && url.StartsWith("https://", StringComparison.Ordinal) ? new RunAgent(agent, version, url) : null;
    }

    /// <summary>
    /// Why <paramref name="agent"/> cannot be used: its record cannot be read, or else <paramref name="notInstalled"/> when there
    /// is no version of it to use. Null when there is one.
    /// </summary>
    public static string? WhyNot(string dataRoot, ManagedAgent agent, string notInstalled)
    {
        try { return Of(dataRoot, agent) is null ? notInstalled : null; }
        catch (InvalidOperationException ex) { return ex.Message; }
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
