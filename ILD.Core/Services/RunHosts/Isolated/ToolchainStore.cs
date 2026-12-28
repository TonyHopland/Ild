using System.Collections.Concurrent;
using System.Text;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.RunHosts.Tools;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.RunHosts.Isolated;

/// <summary>How a host uses the toolchain store.</summary>
/// <param name="Enabled">Whether runs and chats mount it; where they do not, they have only what the runner image has.</param>
/// <param name="Refresh">How often the loose specs of the store are looked at again; null for never (<see cref="RunHostOptions.ToolchainsRefreshSetting"/>).</param>
/// <param name="MinReleaseAgeDays">Days a version must have been published before a refresh adopts it; 0 for no wait (<see cref="RunHostOptions.ToolchainsMinReleaseAgeSetting"/>).</param>
/// <param name="Unused">How long anything in the store may go unasked for before it is pruned; null when the store is never pruned (<see cref="RunHostOptions.ToolchainsUnusedSetting"/>).</param>
public sealed record ToolchainStoreSettings(bool Enabled, TimeSpan? Refresh, int MinReleaseAgeDays, TimeSpan? Unused);

/// <summary>What a toolchain installer mounts and runs with: one zone writable, the toolchains read-only when it needs them, and its environment.</summary>
public sealed record ToolInstaller(RunToolMount Writable, RunToolMount? ReadOnly, IReadOnlyList<string> Environment);

/// <summary>What the engine does for the toolchain store.</summary>
public interface IToolchainStoreEngine
{
    /// <summary>
    /// Make the installer's pod or container under <paramref name="name"/> and wait until it runs: only what
    /// <paramref name="installer"/> names mounted, and a network that reaches only ILD. It carries no run label, so the sweep never takes it for a run's.
    /// </summary>
    Task StartInstallerAsync(string name, Guid id, ToolInstaller installer, CancellationToken ct);

    /// <summary>Make the zone's storage exist before its installer mounts it (a volume on a container engine).</summary>
    Task PrepareZoneAsync(RunToolMount zone, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Where the zone is kept, for the log.</summary>
    string ZoneName(RunToolMount zone);

    /// <summary>The store paths in the environment of every run, chat, sign-in and installer of any ILD on this engine or namespace: what pruning must leave. Throws when the host cannot list them.</summary>
    Task<IReadOnlyList<string>> ActivePathsAsync(CancellationToken ct);

    /// <summary>Whether every repository's zone is a folder of one claim, which one installer can mount whole (Kubernetes), rather than a volume each.</summary>
    bool RepositoryZonesAreOneMount => false;

    /// <summary>The repositories that have a zone of their own, where each is a volume of its own.</summary>
    Task<IReadOnlyList<Guid>> ListRepositoryZonesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Guid>>([]);

    /// <summary>The repositories whose zone a container or pod mounts now, of any ILD: their zones are not removed, whatever this ILD's repositories are. Throws when the host cannot list them.</summary>
    Task<IReadOnlySet<Guid>> RepositoriesInUseAsync(CancellationToken ct) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());

    /// <summary>Delete the emptied zone of a repository ILD no longer has; one a container still mounts is left.</summary>
    Task DeleteRepositoryZoneAsync(Guid repository, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// The toolchain store (docs/adr/0035-run-toolchains.md): installs into a zone what it lacks, remembers what a zone gave, and prunes.
/// </summary>
/// <param name="runInInstaller">Runs a command, with its stdin, in an installer made for it and removed afterwards.</param>
/// <param name="installerNetwork">The environment that gives the installer of a scope its way out; throws when there is none.</param>
internal sealed class ToolchainStore(
    IToolchainStoreEngine engine,
    ToolchainStoreSettings settings,
    Func<ToolInstaller, IReadOnlyList<string>, Stream, CancellationToken, Task<RunHostOutput>> runInInstaller,
    Func<string, IEnumerable<string>> installerNetwork,
    TimeProvider time,
    InstallerRefusals? refusals,
    ILogger? logger)
{
    // Reads a script from stdin into a file, then runs it with the arguments, so what the script runs does not read
    // the rest of the script as its own input.
    private static readonly string[] ScriptFromStdin =
        ["/bin/bash", "-c", "f=$(mktemp) && cat > \"$f\" && exec bash \"$f\" \"$@\"", "bash"];

    private readonly ConcurrentDictionary<string, (RunToolEnvironment Environment, DateTimeOffset At)> _toolZones = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _toolsGate = new(1, 1);
    private string? _agentsNotWarmed;

    // What a zone gave is asked for again after this long, so a refresh and a new credential provider reach runs started later, and the
    // stamps pruning reads stay fresh: a day at most, however long the refresh interval is.
    private TimeSpan ZoneLife => settings.Refresh is { } refresh && refresh < TimeSpan.FromDays(1) ? refresh : TimeSpan.FromDays(1);

    private bool Known(string key, out RunToolEnvironment environment)
    {
        environment = null!;
        if (!_toolZones.TryGetValue(key, out var entry) || time.GetUtcNow() - entry.At >= ZoneLife) return false;
        environment = entry.Environment;
        return true;
    }

    /// <summary>
    /// What a run or chat gets from the store, each zone installed first when it lacks what is asked; null when there is no
    /// store. The agents and their Node are in the agents' zone, the plan's core tools in the shared toolchain zone, and every
    /// other tool of the plan in the zone of <paramref name="repositoryId"/> alone. With no repository (a chat), those other
    /// tools are not installed. With <paramref name="agentsZoneAlways"/> the agents' zone is there even with no agent, so that
    /// one installed later can be added to what mounts it.
    /// </summary>
    public async Task<RunToolEnvironment?> EnvironmentAsync(
        string label, RunToolPlan plan, IReadOnlyList<RunAgent> agents, Guid? repositoryId, bool agentsZoneAlways, CancellationToken ct)
    {
        if (!settings.Enabled) return null;

        RunToolEnvironment? agentZone = null, toolchainZone = null, repositoryZone = null;
        if (agents.Count > 0)
            agentZone = await AgentsZoneAsync(label, RunToolStore.Arguments([], agents), ct);
        else if (agentsZoneAlways)
        {
            try
            {
                agentZone = await AgentsZoneAsync(label, [RunToolStore.AgentNodeArgument], ct);
            }
            // A run that needs no agent must still start.
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                logger?.LogWarning(ex, "{Owner} is made without the agents' zone of the toolchain store, so an agent installed later cannot be added to it", label);
            }
        }

        var core = plan.Toolchains;
        if (core.Count > 0)
            toolchainZone = await ZoneAsync(label, new RunToolMount(RunToolZone.Toolchains), RunToolStore.ToolchainsRoot, RunToolStore.Arguments(core, []), true, null, ct);

        var others = plan.RepositoryTools;
        if (others.Count > 0)
        {
            if (repositoryId is not { } repository)
                logger?.LogInformation("{Owner} names {Tools}, which only a run's repository holds; it does not get them", label, string.Join(", ", others));
            else
                repositoryZone = await ZoneAsync(label, new RunToolMount(RunToolZone.Repository, repository), RunToolStore.RepositoryFolder(others, plan.IgnoreScripts, toolchainZone?.Installed),
                    RunToolStore.Arguments(others, []), plan.IgnoreScripts, toolchainZone, ct);
        }

        return RunToolEnvironment.Merge(agentZone, toolchainZone, repositoryZone);
    }

    /// <summary>What the agents' zone gives for <paramref name="agent"/>, installed into it first when it lacks it.</summary>
    public Task<RunToolEnvironment> AddAgentAsync(string label, RunAgent agent, CancellationToken ct)
        => AgentsZoneAsync(label, RunToolStore.Arguments([], [agent]), ct);

    /// <summary>
    /// Installs the agents ILD has into the agents' zone ahead of the first run or chat that needs them, which otherwise waits
    /// for it. Cheap when the zone already holds them. A set that failed is not tried again until it changes: the run that
    /// needs it reports the failure. Never throws.
    /// </summary>
    public async Task WarmAsync(Func<IReadOnlyList<RunAgent>> installed, CancellationToken ct)
    {
        try
        {
            IReadOnlyList<RunAgent> agents = settings.Enabled ? installed() : [];
            if (agents.Count == 0) return;
            var arguments = RunToolStore.Arguments([], agents);
            var wanted = string.Join('\n', arguments);
            if (wanted == _agentsNotWarmed) return;
            try
            {
                await AgentsZoneAsync("ILD", arguments, ct);
                _agentsNotWarmed = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                _agentsNotWarmed = wanted;
                logger?.LogWarning(ex, "Could not install the agents into the toolchain store ahead of time; the first run or chat that needs them tries again");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "Could not read which agents ILD has installed");
        }
    }

    private Task<RunToolEnvironment> AgentsZoneAsync(string label, IReadOnlyList<string> arguments, CancellationToken ct)
        => ZoneAsync(label, new RunToolMount(RunToolZone.Agents), RunToolStore.Root, arguments, true, null, ct);

    private async Task<RunToolEnvironment> ZoneAsync(
        string label, RunToolMount zone, string root, IReadOnlyList<string> arguments, bool ignoreScripts, RunToolEnvironment? toolchains, CancellationToken ct)
    {
        var key = string.Join('\n', [zone.Zone.ToString(), zone.RepositoryId.ToString("N"), root, .. arguments]);
        if (Known(key, out var known)) return known;

        await _toolsGate.WaitAsync(ct);
        try
        {
            if (Known(key, out known)) return known;
            await engine.PrepareZoneAsync(zone, ct);
            if (toolchains is not null) await engine.PrepareZoneAsync(new RunToolMount(RunToolZone.Toolchains), ct);

            logger?.LogInformation("{Owner} gets {Arguments} from the {Zone} zone of the toolchain store, {Name}",
                label, string.Join(", ", arguments), zone.Zone, engine.ZoneName(zone));
            var scope = InstallerScope(zone);
            var installer = new ToolInstaller(
                zone,
                toolchains is null ? null : new RunToolMount(RunToolZone.Toolchains),
                [.. RunToolStore.InstallerEnvironment(root, ignoreScripts, settings.Refresh, settings.MinReleaseAgeDays), .. toolchains?.ForInstaller() ?? [], .. installerNetwork(scope)]);
            refusals?.Begin(scope);
            RunToolEnvironment environment;
            try
            {
                environment = await InstallAsync(installer, arguments, root, scope, ct);
            }
            finally
            {
                refusals?.End(scope);
            }
            environment = environment with { Mounts = [zone] };
            logger?.LogInformation("{Owner} has {Installed}", label, string.Join(", ", environment.Installed));
            _toolZones[key] = (environment, time.GetUtcNow());
            return environment;
        }
        finally
        {
            _toolsGate.Release();
        }
    }

    /// <summary>The name an installer is known by to the egress proxy and the Network Log: its zone, which a repository's is followed by its id.</summary>
    private static string InstallerScope(RunToolMount zone) => zone.Zone switch
    {
        RunToolZone.Agents => "agents",
        RunToolZone.Toolchains => "toolchains",
        _ => $"repo-{zone.RepositoryId:N}",
    };

    /// <summary>Run the store's install script in <paramref name="installer"/> over <paramref name="arguments"/> and return what its output names under <paramref name="root"/>.</summary>
    private async Task<RunToolEnvironment> InstallAsync(ToolInstaller installer, IReadOnlyList<string> arguments, string root, string scope, CancellationToken ct)
    {
        // The script goes in on stdin, read whole before it runs: as an argument it would be part of the exec's URL on
        // Kubernetes, which a long script makes too long for the API server (414).
        using var script = new MemoryStream(Encoding.UTF8.GetBytes(RunToolStore.InstallScript));
        var result = await runInInstaller(installer, [.. ScriptFromStdin, .. arguments], script, ct);
        if (!result.Success)
        {
            var tail = string.Join('\n', result.StdErr.Trim().Split('\n').TakeLast(15));
            var refused = refusals?.Refused(scope) ?? [];
            throw new InvalidOperationException($"could not install the run's toolchains ({string.Join(", ", arguments)}) in the toolchain store: {tail}"
                + (refused.Count == 0 ? "" : $"\nthe egress proxy refused {string.Join(", ", refused)}; allow these hosts in the Installers scope of Settings → Network"));
        }
        LogInstallerNotes(result.StdErr);
        foreach (var (spec, from, to) in RunToolStore.ParseRefreshed(result.StdOut))
            logger?.LogInformation("The toolchain store moved {Spec} from {From} to {To}; runs already started keep {From}", spec, from, to, from);
        return RunToolStore.Parse(result.StdOut, root);
    }

    // What the script says on stderr about itself ("ild: …": a check that could not be made, a prune that waits) is for the log.
    private void LogInstallerNotes(string stderr)
    {
        foreach (var line in stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (line.StartsWith("ild: ", StringComparison.Ordinal))
                logger?.LogWarning("Toolchain store: {Note}", line[5..]);
    }

    // -- Pruning -----------------------------------------------------------------

    /// <summary>Whether the store is pruned: runs use it and pruning is not switched off.</summary>
    public bool Prunes => settings.Enabled && settings.Unused is not null;

    /// <summary>
    /// Removes from the store what no manifest and no active run names any more, what nothing has asked for in the unused period,
    /// the install caches, and the zones of repositories not in <paramref name="repositories"/>. Each zone is pruned by an installer
    /// that mounts only it. Nothing is pruned when the paths in use cannot be listed: the engine's, or those
    /// <paramref name="hostPaths"/> knows of, which no environment of the engine's need name. Never throws.
    /// </summary>
    public async Task PruneAsync(IReadOnlySet<Guid> repositories, Func<IEnumerable<string>> hostPaths, CancellationToken ct)
    {
        if (!Prunes) return;
        IReadOnlyList<string> keep;
        try
        {
            keep = [.. await engine.ActivePathsAsync(ct), .. hostPaths()];
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            logger?.LogWarning(ex, "Could not list what runs use of the toolchain store, so it is not pruned now");
            return;
        }

        var days = (int)Math.Ceiling(settings.Unused!.Value.TotalDays);
        var removed = new List<RunToolStore.Pruned>();
        async Task<RunToolStore.PruneOutput?> TryPruneAsync(RunToolMount zone, string root, IReadOnlyList<string> arguments)
        {
            try
            {
                var output = await PruneZoneAsync(zone, root, arguments, keep, ct);
                removed.AddRange(output.Removed);
                return output;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                logger?.LogWarning(ex, "Could not prune the {Zone} zone of the toolchain store, {Name}; the next pass tries again", zone.Zone, engine.ZoneName(zone));
                return null;
            }
        }

        await TryPruneAsync(new RunToolMount(RunToolZone.Agents), RunToolStore.Root, RunToolStore.PruneArguments("", days));
        await TryPruneAsync(new RunToolMount(RunToolZone.Toolchains), RunToolStore.ToolchainsRoot, RunToolStore.PruneArguments("", days));

        // A repository ILD has, or whose zone a container or pod mounts, is never an orphan; where that cannot be told, no zone is removed.
        IReadOnlySet<Guid> live;
        try
        {
            live = new HashSet<Guid>(repositories.Concat(await engine.RepositoriesInUseAsync(ct)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            logger?.LogWarning(ex, "Could not list the repositories' zones that runs mount; the repositories' zones of the toolchain store are not pruned now");
            return;
        }

        IReadOnlyList<Guid> zones;
        if (engine.RepositoryZonesAreOneMount)
        {
            // One installer over every zone removes the orphans and says which remain; each of those is pruned through a mount of its own, as a run has it.
            var all = await TryPruneAsync(new RunToolMount(RunToolZone.Repositories), RunToolStore.RepositoryToolsRoot, RunToolStore.PruneArguments("zones", days, live));
            zones = all?.Present ?? [];
        }
        else
        {
            try
            {
                zones = await engine.ListRepositoryZonesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                logger?.LogWarning(ex, "Could not list the repositories' zones of the toolchain store; they are not pruned now");
                zones = [];
            }
        }

        foreach (var repository in zones)
        {
            var zone = new RunToolMount(RunToolZone.Repository, repository);
            if (live.Contains(repository))
                await TryPruneAsync(zone, RunToolStore.RepositoryToolsRoot, RunToolStore.PruneArguments("folders", days));
            else if (!engine.RepositoryZonesAreOneMount && await TryPruneAsync(zone, RunToolStore.RepositoryToolsRoot, RunToolStore.PruneArguments("orphan", days)) is { } orphan
                && orphan.Removed.Any(p => p.EmptiedZone))
            {
                try
                {
                    await engine.DeleteRepositoryZoneAsync(repository, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    logger?.LogWarning(ex, "Could not delete the emptied toolchain store zone of repository {Repository}; the next pass tries again", repository);
                }
            }
        }

        if (removed.Count > 0)
            logger?.LogInformation("Pruned the toolchain store: removed {Count} items, {Size}", removed.Count, RunTermination.FormatBytes(removed.Sum(r => r.Bytes)));
    }

    private async Task<RunToolStore.PruneOutput> PruneZoneAsync(
        RunToolMount zone, string root, IReadOnlyList<string> arguments, IReadOnlyList<string> keep, CancellationToken ct)
    {
        await engine.PrepareZoneAsync(zone, ct);
        // Nothing to download, so no egress proxy: the installer's network reaches only ILD.
        var installer = new ToolInstaller(zone, null, RunToolStore.InstallerEnvironment(root, true));
        using var script = new MemoryStream(Encoding.UTF8.GetBytes(RunToolStore.PruneScript(keep)));
        var result = await runInInstaller(installer, [.. ScriptFromStdin, .. arguments], script, ct);
        if (!result.Success)
            throw new InvalidOperationException($"the prune of the toolchain store failed: {string.Join('\n', result.StdErr.Trim().Split('\n').TakeLast(15))}");
        LogInstallerNotes(result.StdErr);
        var pruned = RunToolStore.ParsePruned(result.StdOut);
        foreach (var item in pruned)
            logger?.LogInformation("Removed {Path} from the toolchain store ({Size})", item.Path, RunTermination.FormatBytes(item.Bytes));
        return new RunToolStore.PruneOutput(pruned, RunToolStore.ParsePresent(result.StdOut));
    }
}
