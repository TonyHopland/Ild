using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using ILD.Data.Enums;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.RunHosts.Tools;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.RunHosts.Isolated;

/// <summary>How a host uses the toolchain store.</summary>
/// <param name="Enabled">Whether runs and chats mount it; where they do not, they have only what the runner image has.</param>
/// <param name="Refresh">How often the loose specs of the store are looked at again; null for never (<see cref="RunHostOptions.ToolchainsRefreshSetting"/>).</param>
/// <param name="MinReleaseAgeDays">Days a version must have been published before a refresh adopts it; 0 for no wait (<see cref="RunHostOptions.ToolchainsMinReleaseAgeSetting"/>).</param>
/// <param name="Unused">How long anything in the store may go unasked for before it is pruned; null when nothing is pruned for going unused; listed tools' retired installs still are (<see cref="RunHostOptions.ToolchainsUnusedSetting"/>).</param>
public sealed record ToolchainStoreSettings(bool Enabled, TimeSpan? Refresh, int MinReleaseAgeDays, TimeSpan? Unused)
{
    // These give what holds once Settings → Tools is taken into account; the properties are the environment's values.

    /// <summary>How often a listed tool is looked at for a newer version; null for never.</summary>
    public TimeSpan? ListedToolsRefresh(SavedToolSettings saved) => saved.ToolsAutoUpdate switch
    {
        true => Refresh ?? TimeSpan.FromDays(1),
        false => null,
        null => Refresh,
    };

    public int ListedToolsWait(SavedToolSettings saved) => saved.ToolsWaitDays ?? MinReleaseAgeDays;

    public int LanguagesWait(SavedToolSettings saved) => saved.LanguagesWaitDays ?? MinReleaseAgeDays;

    public TimeSpan? UnusedWith(SavedToolSettings saved) => saved.UnusedDays switch
    {
        null => Unused,
        0 => null,
        { } days => TimeSpan.FromDays(days),
    };
}

/// <summary>What a toolchain installer mounts and runs with: one zone writable, the toolchains read-only when it needs them, and its environment.</summary>
public sealed record ToolInstaller(RunToolMount Writable, RunToolMount? ReadOnly, IReadOnlyList<string> Environment)
{
    /// <summary>Whether a log too long to keep whole keeps its end, where a failed install says why.</summary>
    public bool KeepsEndOfLog { get; init; }
}

/// <summary>
/// The listed tools a run or chat made now mounts. <paramref name="Certain"/> is false when the list, or one of its tools,
/// could not be read, so what is mounted already is not judged by them.
/// </summary>
public sealed record ListedTools(IReadOnlyList<RunUserTool> Present, bool Certain);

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

    /// <summary>Whether the zones of a kind are folders of one claim, which one installer can mount whole (Kubernetes), rather than a volume each.</summary>
    bool ZonesAreOneMount => false;

    /// <summary>The repositories or listed tools' installs (<paramref name="zone"/>) that have a zone of their own, where each is a volume of its own.</summary>
    Task<IReadOnlyList<Guid>> ListZonesAsync(RunToolZone zone, CancellationToken ct) => Task.FromResult<IReadOnlyList<Guid>>([]);

    /// <summary>The zones of that kind a container or pod mounts now, of any ILD: they are not removed, whatever this ILD has. Throws when the host cannot list them.</summary>
    Task<IReadOnlySet<Guid>> ZonesInUseAsync(RunToolZone zone, CancellationToken ct) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());

    /// <summary>Delete a zone that holds nothing anybody wants; one a container still mounts is left.</summary>
    Task DeleteZoneAsync(RunToolMount zone, CancellationToken ct) => Task.CompletedTask;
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
    ILogger? logger,
    Func<CancellationToken, Task<IReadOnlyList<RunUserTool>>>? userTools = null,
    IRetiredInstalls? retired = null,
    IStoreHoldings? holdings = null,
    Func<CancellationToken, Task<SavedToolSettings>>? savedSettings = null)
{
    /// <summary>The agent versions a prune and a warm-up keep in the store, installed or not.</summary>
    public Func<IReadOnlyList<(string Key, string Version)>> KeptAgents { get; init; } = () => [];

    /// <summary>Told when the store installed another version of a release agent than was asked for.</summary>
    public Action<RunAgent, string> AgentMoved { get; init; } = (_, _) => { };

    private static readonly TimeSpan HoldingsSaveLimit = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _holdingsGate = new(1, 1);

    // A run or chat being made reads the list just before it mounts, so it may still be on its way to the old version.
    private static readonly TimeSpan RetiredGrace = TimeSpan.FromHours(1);

    // A measurement that gave no size is not repeated at every look at the list.
    private static readonly TimeSpan MeasureRetry = TimeSpan.FromHours(1);

    // Reads a script from stdin into a file, then runs it with the arguments, so what the script runs does not read
    // the rest of the script as its own input.
    private static readonly string[] ScriptFromStdin =
        ["/bin/bash", "-c", "f=$(mktemp) && cat > \"$f\" && exec bash \"$f\" \"$@\"", "bash"];

    private readonly ConcurrentDictionary<string, (RunToolEnvironment Environment, DateTimeOffset Until)> _toolZones = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _toolsGate = new(1, 1);
    private string? _agentsNotWarmed;
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _checkedTools = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _failedChecks = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _measured = new();
    private readonly SemaphoreSlim _pruneGate = new(1, 1);

    // A check that could not be made can take the whole ready timeout, so not every run start and launch repeats it.
    private static readonly TimeSpan FailedCheckLife = TimeSpan.FromMinutes(5);

    /// <summary>The longest one install of a listed tool may take.</summary>
    private static readonly TimeSpan UserToolInstallLimit = TimeSpan.FromHours(1);

    // Read at each use, so that a value saved in Settings holds without a restart.
    public async Task<SavedToolSettings> SavedSettingsAsync(CancellationToken ct)
        => savedSettings is null ? new SavedToolSettings() : await savedSettings(ct);

    // What a zone gave is asked for again after this long, so a refresh and a new credential provider reach runs started later, and the
    // stamps pruning reads stay fresh: a day at most, however long the refresh interval is.
    private TimeSpan ZoneLife => settings.Refresh is { } refresh && refresh < TimeSpan.FromDays(1) ? refresh : TimeSpan.FromDays(1);

    private bool Known(string key, out RunToolEnvironment environment)
    {
        environment = null!;
        if (!_toolZones.TryGetValue(key, out var entry) || time.GetUtcNow() >= entry.Until) return false;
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
        string label, RunToolPlan plan, IReadOnlyList<RunAgent> agents, Guid? repositoryId, bool agentsZoneAlways, CancellationToken ct, bool listedTools = true)
    {
        if (!settings.Enabled) return null;

        RunToolEnvironment? agentZone = null, toolchainZone = null, repositoryZone = null;
        if (agents.Count > 0)
            agentZone = Reported(agents, await AgentsZoneAsync(label, RunToolStore.Arguments([], agents), ct));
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

        return RunToolEnvironment.Merge(agentZone, toolchainZone, repositoryZone, listedTools ? (await UserToolsAsync(ct)).Present : null);
    }

    // -- Tools listed in Settings --------------------------------------------------

    /// <summary>
    /// The listed tools a run or chat made now mounts: those installed whose zone holds them. Never throws unless
    /// <paramref name="ct"/> is cancelled: a tool that is missing never stops a run or chat.
    /// </summary>
    public async Task<ListedTools> UserToolsAsync(CancellationToken ct)
    {
        if (!settings.Enabled || userTools is null) return new ListedTools([], true);
        IReadOnlyList<RunUserTool> installed;
        try
        {
            installed = await userTools(ct);
        }
        // An engine's own timeout is a cancellation too: only the caller's stops the run or chat.
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            logger?.LogWarning(ex, "Could not read the tools listed in Settings; nothing gets them until they can be read");
            return new ListedTools([], false);
        }

        var present = new List<RunUserTool>();
        var certain = true;
        foreach (var tool in installed.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            try
            {
                if (await CheckUserToolAsync(tool, ct)) present.Add(tool);
                else logger?.LogWarning("The toolchain store no longer holds the tool {Tool}; it is installed again", tool.Name);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                certain = false;
                logger?.LogWarning(ex, "Could not check the tool {Tool} in the toolchain store, so it is left out", tool.Name);
            }
        }
        return new ListedTools(present, certain);
    }

    /// <inheritdoc cref="IUserToolHost.CheckAsync"/>
    public async Task<bool> CheckUserToolAsync(RunUserTool tool, CancellationToken ct, bool measure = false)
    {
        // Only the worker asks to measure: a run or chat does not wait for it.
        measure = measure
            && !(_measured.TryGetValue(tool.Install, out var tried) && time.GetUtcNow() - tried < MeasureRetry)
            && await LacksSizeAsync(tool.Install, ct);
        if (!measure && _checkedTools.TryGetValue(tool.Install, out var at) && time.GetUtcNow() - at < TimeSpan.FromDays(1)) return true;
        if (_failedChecks.TryGetValue(tool.Install, out var failed) && time.GetUtcNow() - failed < FailedCheckLife)
            throw new InvalidOperationException($"could not check the tool {tool.Name} a moment ago");
        try
        {
            // Looked at before it is mounted: a pod whose subPath is not there never starts.
            await engine.PrepareZoneAsync(tool.Mount, ct);
            var installer = new ToolInstaller(tool.Mount, null, [.. RunToolStore.InstallerEnvironment(tool.Mount.MountPath, true), .. measure ? Listing : []]);
            if (measure) _measured[tool.Install] = time.GetUtcNow();
            using var script = new MemoryStream(Encoding.UTF8.GetBytes(RunToolStore.InstallScript));
            var result = await runInInstaller(installer, [.. ScriptFromStdin, "usertool", "check"], script, ct);
            if (result.ExitCode == RunToolStore.ZoneEmpty) return false;
            if (!result.Success)
                throw new InvalidOperationException($"could not check the tool {tool.Name}: {LogTail(result.StdErr)}");
            if (measure) await RecordHeldAsync(tool.Mount, result.StdOut, replaces: true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            _failedChecks[tool.Install] = time.GetUtcNow();
            throw;
        }
        _failedChecks.TryRemove(tool.Install, out _);
        _checkedTools[tool.Install] = time.GetUtcNow();
        return true;
    }

    /// <inheritdoc cref="IUserToolHost.InstallAsync"/>
    public async Task<UserToolResult> InstallUserToolAsync(UserToolRequest request, CancellationToken ct)
    {
        // Not under _toolsGate: a large download of a listed tool must not hold up a run that waits for its toolchains.
        var zone = new RunToolMount(RunToolZone.UserTool, Guid.NewGuid(), request.Name);
        var scope = $"tool-{request.ToolId:N}";
        var installed = false;
        var log = "";
        IReadOnlyList<string> refused = [];
        try
        {
            using var limit = new CancellationTokenSource(UserToolInstallLimit, time);
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
            try
            {
                var byName = request.Kind == UserToolKind.ByName;
                var spec = byName ? RunTool.Parse(request.Spec)?.ToString() ?? throw new InvalidOperationException($"{request.Spec} is not a tool mise takes") : null;
                var (shared, path) = byName ? await AgentNodeAsync(both.Token) : (null, null);
                await engine.PrepareZoneAsync(zone, both.Token);
                var wait = request.ByHand ? 0 : settings.ListedToolsWait(await SavedSettingsAsync(both.Token));
                string[] environment =
                [
                    .. RunToolStore.InstallerEnvironment(zone.MountPath, false, minReleaseAgeDays: wait)
                        .Where(e => !e.StartsWith("MISE_CACHE_DIR=", StringComparison.Ordinal) && !e.StartsWith("npm_config_cache=", StringComparison.Ordinal)),
                    // Downloads stay out of the zone: every version has one of its own.
                    "MISE_CACHE_DIR=/tmp/mise-cache",
                    "npm_config_cache=/tmp/npm-cache",
                    .. path is null ? [] : new[] { $"PATH={path}" },
                    $"ILD_TOOL_BIN={request.BinFolder}",
                    .. request.Installed ? new[] { "ILD_TOOL_INSTALLED=1", $"ILD_TOOL_INSTALLED_VERSION={request.InstalledVersion}" } : [],
                    .. request.LacksCredentialProvider ? new[] { "ILD_TOOL_LACKS_PROVIDER=1" } : [],
                    .. installerNetwork(scope),
                    .. Listing,
                ];
                using var script = new MemoryStream(Encoding.UTF8.GetBytes(RunToolStore.UserToolScript(byName ? null : request.Script)));
                logger?.LogInformation("Installing the tool {Tool} into the toolchain store, {Zone}", request.Name, engine.ZoneName(zone));

                refusals?.Begin(scope);
                RunHostOutput result;
                try
                {
                    result = await runInInstaller(new ToolInstaller(zone, shared, environment) { KeepsEndOfLog = true },
                        [.. ScriptFromStdin, "usertool", .. byName ? new[] { "mise", spec! } : ["script"]], script, both.Token);
                }
                finally
                {
                    refused = refusals?.Refused(scope) ?? [];
                    refusals?.End(scope);
                }

                log = LogTail(result.StdErr);
                LogInstallerNotes(result.StdErr);
                if (result.ExitCode == RunToolStore.NothingNewer && request.Installed)
                    return new UserToolResult(UserToolOutcome.NothingNewer, Log: log);
                if (!result.Success || RunToolStore.ParseUserTool(result.StdOut, zone.MountPath) is not { } made)
                {
                    return Failed(Reason(result.StdErr) ?? $"the installer ended with exit code {result.ExitCode}");
                }

                installed = true;
                _checkedTools[zone.Id] = time.GetUtcNow();
                await RecordHeldAsync(zone, result.StdOut, replaces: true);
                return new UserToolResult(UserToolOutcome.Installed, new RunUserTool(request.Name, zone.Id, made.Version, made.Path, made.Variables), Log: log);
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                return Failed($"the install did not finish within {UserToolInstallLimit.TotalMinutes:0} minutes");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                logger?.LogWarning(ex, "The install of the tool {Tool} could not be run", request.Name);
                return Failed(Redact(ex.Message));
            }
        }
        finally
        {
            if (!installed) await TryDeleteZoneAsync(zone, CancellationToken.None);
        }

        UserToolResult Failed(string why)
            => new(UserToolOutcome.Failed, Error: refused.Count == 0 ? why
                : $"{why}\nThe egress proxy refused {string.Join(", ", refused)}; allow these hosts in the Installers scope of Settings → Network.", Log: log);
    }

    // npm's packages need a Node: the agents', read-only. A tool that needs none installs without it.
    private async Task<(RunToolMount? Zone, string? Path)> AgentNodeAsync(CancellationToken ct)
    {
        try
        {
            var agents = await AgentsZoneAsync("A listed tool", [RunToolStore.AgentNodeArgument], ct);
            return (new RunToolMount(RunToolZone.Agents), string.Join(':', (agents.Fallback ?? []).Append(RunToolEnvironment.ImagePath)));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            logger?.LogWarning(ex, "A listed tool is installed without the agents' Node, which an npm package needs");
            return (null, null);
        }
    }

    // The end of an installer's log, without the egress proxy's credential, which a failed download prints in its URL.
    // Redacted before it is cut: a cut inside the URL would leave a credential the pattern no longer knows.
    private static string LogTail(string stderr)
    {
        var tail = Redact(string.Join('\n', stderr.Trim().Split('\n').TakeLast(40)));
        if (tail.Length <= 4000) return tail;
        var from = tail.Length - 4000;
        return tail[(char.IsLowSurrogate(tail[from]) ? from + 1 : from)..];
    }

    // The line of a failed install's log that says why: not what mise and the script add after it.
    private static string? Reason(string stderr)
    {
        var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l != "…truncated"
                && !l.StartsWith("mise ERROR Run with ", StringComparison.Ordinal)
                && !l.StartsWith("mise ERROR Version:", StringComparison.Ordinal))
            .ToList();
        if (lines.Count == 0) return null;
        var why = lines[^1];
        if (lines.Count > 1 && why.StartsWith("the install script failed ", StringComparison.Ordinal))
            why = $"{why}: {lines[^2]}";
        return Redact(why);
    }

    private static string Redact(string text) => Regex.Replace(text, @"(?<=://)[^/\s@'""]+@", "***@");

    private async Task TryDeleteZoneAsync(RunToolMount zone, CancellationToken ct)
    {
        try
        {
            await engine.DeleteZoneAsync(zone, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            logger?.LogWarning(ex, "Could not delete the toolchain store zone {Zone}; the next pass tries again", engine.ZoneName(zone));
        }
    }

    /// <summary>What the agents' zone gives for <paramref name="agent"/>, installed into it first when it lacks it.</summary>
    public async Task<RunToolEnvironment> AddAgentAsync(string label, RunAgent agent, CancellationToken ct)
        => Reported([agent], await AgentsZoneAsync(label, RunToolStore.Arguments([], [agent]), ct));

    /// <inheritdoc cref="IAgentStoreHost.InstallAgentAsync"/>
    public async Task<string> InstallAgentAsync(RunAgent agent, bool exact, CancellationToken ct)
    {
        if (!settings.Enabled) throw new InvalidOperationException("there is no toolchain store to install agents into");

        // Not under _toolsGate: a download must not hold up a run that waits for its toolchains.
        var zone = new RunToolMount(RunToolZone.Agents);
        // A scope of its own, so that installs running side by side each name the hosts refused to them.
        var scope = $"agent-{agent.Agent.Key}";
        await engine.PrepareZoneAsync(zone, ct);
        var arguments = RunToolStore.Arguments([], [agent]);
        var installer = new ToolInstaller(zone, null,
        [
            .. RunToolStore.InstallerEnvironment(RunToolStore.Root, true),
            $"ILD_AGENT_INSTALL={(exact ? "exact" : "update")}",
            .. installerNetwork(scope),
            .. Listing,
        ]) { KeepsEndOfLog = true };
        var sized = await SizedAsync(zone, RunToolStore.Root, ct);
        logger?.LogInformation("Installing {Agent} {Version} into the toolchain store, {Name}", agent.Agent.Key, agent.Version, engine.ZoneName(zone));
        refusals?.Begin(scope);
        try
        {
            var (environment, _) = await InstallAsync(installer, arguments, sized, RunToolStore.Root, scope, $"{agent.Agent.DisplayName} {agent.Version}", ct);
            return VersionOf(environment, agent) ?? throw new InvalidOperationException($"the installer did not say which version of {agent.Agent.DisplayName} it installed");
        }
        finally
        {
            refusals?.End(scope);
        }
    }

    private static string? VersionOf(RunToolEnvironment environment, RunAgent agent)
        => environment.Installed.FirstOrDefault(i => i.StartsWith(agent.Agent.Key + "@", StringComparison.Ordinal))?[(agent.Agent.Key.Length + 1)..];

    private RunToolEnvironment Reported(IReadOnlyList<RunAgent> agents, RunToolEnvironment environment)
    {
        foreach (var agent in agents.Where(a => a.ReleaseManifest is not null))
            if (VersionOf(environment, agent) is { } version && version != agent.Version) AgentMoved(agent, version);
        return environment;
    }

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
            IReadOnlyList<string> arguments = [.. RunToolStore.Arguments([], agents), .. KeptArguments() ?? []];
            var wanted = string.Join('\n', arguments);
            if (wanted == _agentsNotWarmed) return;
            try
            {
                Reported(agents, await AgentsZoneAsync("ILD", arguments, ct));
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

    // Null when which versions ILD keeps cannot be read.
    private IReadOnlyList<string>? KeptArguments()
    {
        try
        {
            return RunToolStore.KeptArguments(KeptAgents());
        }
        catch (InvalidOperationException ex)
        {
            logger?.LogWarning(ex, "Could not read which agent versions ILD keeps");
            return null;
        }
    }

    private Task<RunToolEnvironment> AgentsZoneAsync(string label, IReadOnlyList<string> arguments, CancellationToken ct)
        => ZoneAsync(label, new RunToolMount(RunToolZone.Agents), RunToolStore.Root, arguments, true, null, ct);

    private async Task<RunToolEnvironment> ZoneAsync(
        string label, RunToolMount zone, string root, IReadOnlyList<string> arguments, bool ignoreScripts, RunToolEnvironment? toolchains, CancellationToken ct)
    {
        // The versions to keep change nothing a zone gives, so a run reuses what a warm-up got.
        var key = string.Join('\n', [zone.Zone.ToString(), zone.Id.ToString("N"), root, .. arguments.Where(a => !RunToolStore.IsKeptArgument(a))]);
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
            var sized = await SizedAsync(zone, root, ct);
            var languagesWait = settings.LanguagesWait(await SavedSettingsAsync(ct));
            var installer = new ToolInstaller(
                zone,
                toolchains is null ? null : new RunToolMount(RunToolZone.Toolchains),
                [.. RunToolStore.InstallerEnvironment(root, ignoreScripts, settings.Refresh, languagesWait), .. toolchains?.ForInstaller() ?? [], .. installerNetwork(scope), .. Listing]);
            refusals?.Begin(scope);
            RunToolEnvironment environment;
            bool lacksProvider;
            try
            {
                (environment, lacksProvider) = await InstallAsync(installer, arguments, sized, root, scope, $"the run's toolchains ({string.Join(", ", arguments)})", ct);
            }
            finally
            {
                refusals?.End(scope);
            }
            environment = environment with { Mounts = [zone] };
            logger?.LogInformation("{Owner} has {Installed}", label, string.Join(", ", environment.Installed));
            // An SDK without its credential provider is asked for again soon, so the next run retries the download.
            var life = lacksProvider && FailedCheckLife < ZoneLife ? FailedCheckLife : ZoneLife;
            _toolZones[key] = (environment, time.GetUtcNow() + life);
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
        _ => $"repo-{zone.Id:N}",
    };

    /// <summary>Run the store's install script in <paramref name="installer"/> over <paramref name="arguments"/> and return what its output names under <paramref name="root"/>.</summary>
    private async Task<(RunToolEnvironment Environment, bool LacksCredentialProvider)> InstallAsync(
        ToolInstaller installer, IReadOnlyList<string> arguments, IReadOnlyList<string> sized, string root, string scope, string what, CancellationToken ct)
    {
        // The script goes in on stdin, read whole before it runs: as an argument it would be part of the exec's URL on
        // Kubernetes, which a long script makes too long for the API server (414).
        using var script = new MemoryStream(Encoding.UTF8.GetBytes(RunToolStore.StoreScript(sized)));
        var result = await runInInstaller(installer, [.. ScriptFromStdin, .. arguments], script, ct);
        if (!result.Success)
        {
            var tail = string.Join('\n', result.StdErr.Trim().Split('\n').TakeLast(15));
            var refused = refusals?.Refused(scope) ?? [];
            throw new InvalidOperationException($"could not install {what} in the toolchain store: {Redact(tail)}"
                + (refused.Count == 0 ? "" : $"\nthe egress proxy refused {string.Join(", ", refused)}; allow these hosts in the Installers scope of Settings → Network"));
        }
        LogInstallerNotes(result.StdErr);
        foreach (var (spec, from, to) in RunToolStore.ParseRefreshed(result.StdOut))
            logger?.LogInformation("The toolchain store moved {Spec} from {From} to {To}; runs already started keep {From}", spec, from, to, from);
        await RecordHeldAsync(installer.Writable, result.StdOut, replaces: false);
        return (RunToolStore.Parse(result.StdOut, root), RunToolStore.LacksCredentialProvider(result.StdOut));
    }

    // What the script says on stderr about itself ("ild: …": a check that could not be made, a prune that waits) is for the log.
    private IReadOnlyList<string> LogInstallerNotes(string stderr)
    {
        var notes = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith("ild: ", StringComparison.Ordinal))
            .Select(line => line[5..])
            .ToList();
        foreach (var note in notes)
            logger?.LogWarning("Toolchain store: {Note}", note);
        return notes;
    }

    // -- Pruning -----------------------------------------------------------------

    /// <summary>
    /// Removes from the store what no manifest and no active run names any more, what nothing has asked for in the unused period,
    /// the install caches, and the zones of repositories not in <paramref name="repositories"/>. Each zone is pruned by an installer
    /// that mounts only it. Nothing is pruned when the paths in use cannot be listed: the engine's, or those
    /// <paramref name="hostPaths"/> knows of, which no environment of the engine's need name. Never throws.
    /// </summary>
    public async Task PruneAsync(IReadOnlySet<Guid> repositories, Func<IEnumerable<string>> hostPaths, CancellationToken ct)
    {
        if (!settings.Enabled) return;
        TimeSpan? inEffect;
        try
        {
            inEffect = settings.UnusedWith(await SavedSettingsAsync(ct));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            logger?.LogWarning(ex, "Could not read how long the toolchain store keeps what goes unused, so it is not pruned now");
            return;
        }
        if (inEffect is not { } unused) return;
        await PruneGatedAsync(unused, repositories, hostPaths, ct);
    }

    /// <summary>
    /// <see cref="PruneAsync"/> on demand, with <paramref name="unused"/> as the unused period, whether or not the store is
    /// pruned by itself. Waits for a prune under way. Says what it removed and what kept it from removing more.
    /// </summary>
    public async Task<StoreCleanUpOutcome> CleanUpAsync(TimeSpan unused, IReadOnlySet<Guid> repositories, Func<IEnumerable<string>> hostPaths, CancellationToken ct)
        => settings.Enabled ? await PruneGatedAsync(unused, repositories, hostPaths, ct) : new StoreCleanUpOutcome(0, 0, []);

    private async Task<StoreCleanUpOutcome> PruneGatedAsync(TimeSpan unused, IReadOnlySet<Guid> repositories, Func<IEnumerable<string>> hostPaths, CancellationToken ct)
    {
        await _pruneGate.WaitAsync(ct);
        try
        {
            return await PruneUnusedAsync(unused, repositories, hostPaths, ct);
        }
        finally
        {
            _pruneGate.Release();
        }
    }

    private async Task<StoreCleanUpOutcome> PruneUnusedAsync(TimeSpan unused, IReadOnlySet<Guid> repositories, Func<IEnumerable<string>> hostPaths, CancellationToken ct)
    {
        IReadOnlyList<string> keep;
        try
        {
            keep = [.. await engine.ActivePathsAsync(ct), .. hostPaths()];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            logger?.LogWarning(ex, "Could not list what runs use of the toolchain store, so it is not pruned now");
            return new StoreCleanUpOutcome(0, 0, [$"Could not list what runs use of the toolchain store, so nothing was removed: {ex.Message}"]);
        }

        var days = (int)Math.Ceiling(unused.TotalDays);
        // Read before anything goes, to name what does.
        var saved = await ReadHeldAsync(ct) ?? [];
        // Every repository's zone is mounted at the same path, so a zone is named from what was saved of it alone.
        Dictionary<string, HeldItem> HeldIn(RunToolMount zone)
        {
            var key = HeldKey(zone.Zone, zone.Id, "");
            return saved.Where(s => zone.Zone == RunToolZone.Repository ? s.Key.StartsWith(key, StringComparison.Ordinal) : s.Key == key)
                .SelectMany(s => s.Items).GroupBy(i => i.Path).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        }
        var removed = new List<RunToolStore.Pruned>();
        var names = new List<string>();
        var problems = new List<string>();
        async Task<RunToolStore.PruneOutput?> TryPruneAsync(RunToolMount zone, string root, IReadOnlyList<string> arguments)
        {
            try
            {
                var output = await PruneZoneAsync(zone, root, arguments, keep, list: true, ct);
                removed.AddRange(output.Removed);
                // A whole zone goes only when nothing wants it: its folders and ids mean nothing to a person.
                var unwanted = !arguments.Contains("zones") && !arguments.Contains("orphan") ? null
                    : zone.Zone is RunToolZone.UserTool or RunToolZone.UserTools ? "old versions of listed tools" : "tools of a removed repository";
                var held = HeldIn(zone);
                names.AddRange(unwanted is null
                    ? output.Removed.SelectMany(r => StoreInventory.RemovedNames(r.Path, held))
                    : output.Removed.Select(_ => unwanted));
                problems.AddRange(output.Notes);
                return output;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                logger?.LogWarning(ex, "Could not prune the {Zone} zone of the toolchain store, {Name}; the next pass tries again", zone.Zone, engine.ZoneName(zone));
                problems.Add($"Could not clean up {engine.ZoneName(zone)}: {ex.Message}");
                return null;
            }
        }

        // Without knowing what to keep, a prune could take the version a rollback returns to.
        if (KeptArguments() is { } kept)
            await TryPruneAsync(new RunToolMount(RunToolZone.Agents), RunToolStore.Root, [.. RunToolStore.PruneArguments("", days), .. kept]);
        else
            problems.Add("Could not read which agent versions ILD keeps, so the agents in the toolchain store were not cleaned up");
        await TryPruneAsync(new RunToolMount(RunToolZone.Toolchains), RunToolStore.ToolchainsRoot, RunToolStore.PruneArguments("", days));

        // A repository ILD has, a listed tool's installed version, or a zone a container or pod mounts, is never an orphan; where
        // that cannot be told, no zone of that kind is removed.
        async Task PruneOwnZonesAsync(RunToolZone kind, RunToolZone all, string root, Func<Task<IEnumerable<Guid>>> wanted, bool pruneLive)
        {
            IReadOnlySet<Guid> live;
            try
            {
                live = new HashSet<Guid>((await wanted()).Concat(await engine.ZonesInUseAsync(kind, ct)));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                logger?.LogWarning(ex, "Could not list the {Zone} zones that are wanted; those of the toolchain store are not pruned now", kind);
                problems.Add($"Could not list the {kind} zones that are wanted: {ex.Message}");
                return;
            }

            IReadOnlyList<Guid> zones;
            if (engine.ZonesAreOneMount)
            {
                // One installer over every zone removes the orphans and says which remain; each of those is pruned through a mount of its own, as a run has it.
                var left = await TryPruneAsync(new RunToolMount(all), root, RunToolStore.PruneArguments("zones", days, live));
                zones = left?.Present ?? [];
                if (left?.Listed is { } listed) await DropHeldAsync(kind, id => !zones.Contains(id) && !listed.Contains(id));
            }
            else
            {
                try
                {
                    zones = await engine.ListZonesAsync(kind, ct);
                    var there = zones;
                    await DropHeldAsync(kind, id => !there.Contains(id));
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
                {
                    logger?.LogWarning(ex, "Could not list the {Zone} zones of the toolchain store; they are not pruned now", kind);
                    problems.Add($"Could not list the {kind} zones: {ex.Message}");
                    zones = [];
                }
            }

            foreach (var id in zones)
            {
                var zone = new RunToolMount(kind, id);
                if (live.Contains(id))
                {
                    if (pruneLive) await TryPruneAsync(zone, root, RunToolStore.PruneArguments("folders", days));
                }
                else if (!engine.ZonesAreOneMount && await TryPruneAsync(zone, zone.MountPath, RunToolStore.PruneArguments("orphan", days)) is { } orphan
                    && orphan.Removed.Any(p => p.EmptiedZone))
                    await TryDeleteZoneAsync(zone, ct);
            }
        }

        await PruneOwnZonesAsync(RunToolZone.Repository, RunToolZone.Repositories, RunToolStore.RepositoryToolsRoot,
            () => Task.FromResult<IEnumerable<Guid>>(repositories), pruneLive: true);
        // A listed tool's zone holds one version: there is nothing inside a wanted one to prune.
        if (userTools is not null)
            await PruneOwnZonesAsync(RunToolZone.UserTool, RunToolZone.UserTools, RunToolStore.UserToolsRoot,
                async () => (await userTools(ct)).Select(t => t.Install), pruneLive: false);

        var freed = removed.Sum(r => r.Bytes);
        if (removed.Count > 0)
            logger?.LogInformation("Pruned the toolchain store: removed {Count} items, {Size}", removed.Count, RunTermination.FormatBytes(freed));
        return new StoreCleanUpOutcome(removed.Count, freed, [.. problems.Distinct()])
        {
            // The caches last, so that they never push a tool out of what is shown.
            RemovedNames = [.. names.Distinct().OrderBy(n => n == "download caches")],
        };
    }

    /// <summary>
    /// Removes the zones of listed tools' installs this ILD made and let go, but for those a container or pod still mounts.
    /// Starts nothing when none is due. Never throws unless <paramref name="ct"/> is cancelled.
    /// </summary>
    public async Task RemoveRetiredInstallsAsync(CancellationToken ct)
    {
        if (!settings.Enabled || retired is null) return;
        await _pruneGate.WaitAsync(ct);
        try
        {
            var due = await retired.RetiredBeforeAsync(time.GetUtcNow() - RetiredGrace, ct);
            if (due.Count == 0) return;
            var mounted = await engine.ZonesInUseAsync(RunToolZone.UserTool, ct);
            var gone = due.Where(id => !mounted.Contains(id)).ToList();
            if (gone.Count == 0) return;

            IReadOnlyList<Guid> left;
            if (engine.ZonesAreOneMount)
                left = (await PruneZoneAsync(new RunToolMount(RunToolZone.UserTools), RunToolStore.UserToolsRoot,
                    RunToolStore.PruneArguments("zones", 0, gone: gone), [], list: false, ct)).Present;
            else
            {
                foreach (var id in (await engine.ListZonesAsync(RunToolZone.UserTool, ct)).Intersect(gone))
                    await TryDeleteZoneAsync(new RunToolMount(RunToolZone.UserTool, id), ct);
                left = await engine.ListZonesAsync(RunToolZone.UserTool, ct);
            }
            var removed = gone.Except(left).ToList();
            await retired.ForgetAsync(removed, ct);
            await DropHeldAsync(RunToolZone.UserTool, removed.Contains);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            logger?.LogWarning(ex, "Could not remove the listed tools' replaced versions from the toolchain store; the next pass tries again");
        }
        finally
        {
            _pruneGate.Release();
        }
    }

    private async Task<RunToolStore.PruneOutput> PruneZoneAsync(
        RunToolMount zone, string root, IReadOnlyList<string> arguments, IReadOnlyList<string> keep, bool list, CancellationToken ct)
    {
        await engine.PrepareZoneAsync(zone, ct);
        // Nothing to download, so no egress proxy: the installer's network reaches only ILD.
        var installer = new ToolInstaller(zone, null, [.. RunToolStore.InstallerEnvironment(root, true), .. list ? Listing : []]);
        using var script = new MemoryStream(Encoding.UTF8.GetBytes(RunToolStore.PruneScript(keep)));
        var result = await runInInstaller(installer, [.. ScriptFromStdin, .. arguments], script, ct);
        if (!result.Success)
            throw new InvalidOperationException($"the prune of the toolchain store failed: {string.Join('\n', result.StdErr.Trim().Split('\n').TakeLast(15))}");
        var notes = LogInstallerNotes(result.StdErr);
        var pruned = RunToolStore.ParsePruned(result.StdOut);
        foreach (var item in pruned)
            logger?.LogInformation("Removed {Path} from the toolchain store ({Size})", item.Path, RunTermination.FormatBytes(item.Bytes));
        var listed = list ? await RecordHeldAsync(zone, result.StdOut, replaces: true) : null;
        return new RunToolStore.PruneOutput(pruned, RunToolStore.ParsePresent(result.StdOut), notes, listed);
    }

    // -- What the store holds ----------------------------------------------------

    private IReadOnlyList<string> Listing => holdings is null ? [] : ["ILD_TOOLS_HELD=1"];

    // The key a store is saved under: below is its folder in the zone of the repository id.
    private static string HeldKey(RunToolZone zone, Guid id, string below, bool userTool = false) => zone switch
    {
        RunToolZone.Agents => "agents",
        RunToolZone.Toolchains => "toolchains",
        _ when userTool => $"user/{id:N}",
        _ => $"repo/{id:N}/{below}",
    };

    // What the saved list of the store at root already has a size of. None when it cannot be read: measuring again only takes time.
    private async Task<IReadOnlyList<string>> SizedAsync(RunToolMount zone, string root, CancellationToken ct)
    {
        var key = HeldKey(zone.Zone, zone.Id, root[zone.MountPath.Length..].Trim('/'));
        if ((await ReadHeldAsync(ct))?.FirstOrDefault(s => s.Key == key) is not { } saved) return [];
        return [.. saved.Items.Where(i => i.Bytes is not null).Select(i => i.Path), .. saved.OtherBytes is null ? [] : new[] { root }];
    }

    private async Task<bool> LacksSizeAsync(Guid install, CancellationToken ct)
        => await ReadHeldAsync(ct) is { } saved && !saved.Any(s => s.Key == $"user/{install:N}" && s.Items.Any(i => i.Bytes is not null));

    private async Task<IReadOnlyList<HeldStore>?> ReadHeldAsync(CancellationToken ct)
    {
        if (holdings is null) return null;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(HoldingsSaveLimit);
            return await holdings.ReadAsync(limit.Token).WaitAsync(limit.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            logger?.LogWarning(ex, "Could not read what was saved of the toolchain store");
            return null;
        }
    }

    /// <summary>
    /// Saves what an installer that mounted <paramref name="zone"/> listed under where it mounts it. With
    /// <paramref name="replaces"/> the list is all the zone holds, so what was saved of it and is not listed is dropped.
    /// Returns the zones listed when the list is complete, else null. Never throws.
    /// </summary>
    private async Task<IReadOnlySet<Guid>?> RecordHeldAsync(RunToolMount zone, string output, bool replaces)
    {
        if (holdings is null) return null;
        var root = zone.MountPath;
        var (listed, complete) = RunToolStore.ParseHeld(output);
        var now = time.GetUtcNow();
        var zones = new HashSet<Guid>();
        var read = new List<HeldStore>();
        foreach (var store in listed)
        {
            if (store.Dir != root && !store.Dir.StartsWith(root + "/", StringComparison.Ordinal)) continue;
            var below = store.Dir[root.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            var id = zone.Id;
            // Every zone of a kind is mounted: the first folder is whose zone it is.
            if (zone.Zone is RunToolZone.Repositories or RunToolZone.UserTools)
            {
                if (below.Length == 0 || !Guid.TryParseExact(below[0], "N", out id)) continue;
                below = below[1..];
            }
            var key = HeldKey(zone.Zone, id, string.Join('/', below), store.Items.Any(i => i.Type == "usertool"));
            zones.Add(id);
            read.Add(new HeldStore(key, now, store.Items, store.OtherBytes, store.Cut));
        }

        var prefix = !replaces || !complete ? null : zone.Zone switch
        {
            RunToolZone.Repository => $"repo/{zone.Id:N}/",
            RunToolZone.UserTool => $"user/{zone.Id:N}",
            _ => null,
        };
        if (read.Count > 0 || prefix is not null)
            await ChangeHeldAsync(saved =>
            {
                var before = saved.ToDictionary(s => s.Key, StringComparer.Ordinal);
                var save = read.Select(store =>
                {
                    if (!before.TryGetValue(store.Key, out var old)) return store;
                    var sizes = old.Items.Where(i => i.Bytes is not null).GroupBy(i => i.Path).ToDictionary(g => g.Key, g => g.First().Bytes);
                    return store with
                    {
                        Items = [.. store.Items.Select(i => i with { Bytes = i.Bytes ?? sizes.GetValueOrDefault(i.Path) })],
                        OtherBytes = store.OtherBytes ?? old.OtherBytes,
                    };
                }).ToList();
                var remove = prefix is null ? [] : before.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && save.All(s => s.Key != k)).ToList();
                return (save, remove);
            });
        return complete ? zones : null;
    }

    /// <summary>Drops what was saved of the repositories' or listed tools' zones that are <paramref name="gone"/>. Never throws.</summary>
    private Task DropHeldAsync(RunToolZone kind, Func<Guid, bool> gone)
    {
        var prefix = kind == RunToolZone.UserTool ? "user/" : "repo/";
        return ChangeHeldAsync(saved => ([], [.. saved.Select(s => s.Key).Where(k =>
            k.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(k.Split('/')[1], "N", out var id) && gone(id))]));
    }

    // The list is only shown: saving it never fails, and hardly delays, what installed or pruned.
    private async Task ChangeHeldAsync(Func<IReadOnlyList<HeldStore>, (IReadOnlyList<HeldStore> Save, IReadOnlyList<string> Remove)> change)
    {
        if (holdings is null) return;
        try
        {
            using var limit = new CancellationTokenSource(HoldingsSaveLimit);
            async Task SaveAsync()
            {
                await _holdingsGate.WaitAsync(limit.Token);
                try
                {
                    var (save, remove) = change(await holdings.ReadAsync(limit.Token));
                    if (save.Count > 0 || remove.Count > 0) await holdings.WriteAsync(save, remove, limit.Token);
                }
                finally
                {
                    _holdingsGate.Release();
                }
            }
            await SaveAsync().WaitAsync(limit.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger?.LogWarning(ex, "Could not save what the toolchain store holds; Settings → Tools shows what was saved before");
        }
    }
}
