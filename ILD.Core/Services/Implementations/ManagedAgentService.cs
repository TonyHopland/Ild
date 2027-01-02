using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Tools;
using ILD.Data.DTOs;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Installs and version-checks the managed coding agents (Pi, OpenCode,
/// Claude Code). Under <c>dotnet run</c> ILD installs them itself (<see cref="ManagedAgentInstall"/>); where runs are in
/// containers or pods only the toolchain store installs them, and ILD records which versions (<see cref="ManagedAgentVersions"/>).
/// </summary>
public sealed partial class ManagedAgentService : IManagedAgentService
{
    private const string RegistryBase = "https://registry.npmjs.org";
    private static readonly TimeSpan VersionLookupTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(10);

    private readonly HttpClient _http;
    private readonly IProcessRunner _runner;
    private readonly ILogger<ManagedAgentService>? _logger;
    private readonly string _dataRoot;
    private readonly IManagedAgentUsage? _usage;
    private readonly IProcessEnvironment _environment;
    private readonly AutoInstallForecast? _forecast;
    private readonly AgentInstallsUnderWay? _installs;
    private readonly IInstalls _versions;

    private const string FromRunnerImage = "Agents come from the runner image while ILD_RUN_TOOLCHAINS is off, so ILD does not install them.";

    // One in-flight update per agent, shared across every instance: the typed
    // HttpClient registration makes this service transient, so two racing
    // POST .../update requests run on different instances. A static lock store
    // is the only thing that actually serializes them — otherwise instance A's
    // PruneOldVersions could delete instance B's just-swapped version dir.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public ManagedAgentService(
        HttpClient http,
        IProcessRunner runner,
        ILogger<ManagedAgentService>? logger = null,
        IManagedAgentUsage? usage = null,
        AutoInstallForecast? forecast = null,
        IProcessEnvironment? environment = null,
        AgentInstallsUnderWay? installs = null,
        RunHostSelection? hosts = null)
        : this(http, runner, ManagedAgentInstall.ResolveDataRoot(environment), logger, usage, forecast, environment, installs, hosts?.AgentStore)
    {
    }

    /// <summary>Test seam: construct against an explicit data root instead of the resolved one.</summary>
    public ManagedAgentService(
        HttpClient http,
        IProcessRunner runner,
        string dataRoot,
        ILogger<ManagedAgentService>? logger = null,
        IManagedAgentUsage? usage = null,
        AutoInstallForecast? forecast = null,
        IProcessEnvironment? environment = null,
        AgentInstallsUnderWay? installs = null,
        IAgentStoreHost? store = null)
    {
        _versions = store is null ? new LocalInstalls(this) : new StoreInstalls(this, store);
        _installs = installs;
        _environment = environment ?? ProcessEnvironment.Current;
        _http = http;
        _runner = runner;
        _logger = logger;
        _dataRoot = dataRoot;
        _usage = usage;
        _forecast = forecast;
    }

    public IReadOnlyList<ManagedAgent> Agents => ManagedAgentCatalog.All;

    public async Task<IReadOnlyList<ManagedAgentStatus>> GetStatusesAsync(CancellationToken ct = default)
    {
        var statuses = await Task.WhenAll(Agents.Select(a => GetStatusAsync(a, ct)));
        return statuses;
    }

    public async Task<ManagedAgentStatus> GetStatusAsync(ManagedAgent agent, CancellationToken ct = default)
    {
        if (!_versions.Offered)
            return new ManagedAgentStatus(agent.Key, agent.DisplayName, agent.NpmPackage, null, null, false, null, FromRunnerImage: true);

        // Read before the version and the failure after it, so an install ending in between is not reported as
        // neither under way, done nor failed.
        var installing = _installs?.IsInstalling(agent.Key) ?? false;
        string? installed, heldBack, previous;
        try
        {
            installed = await _versions.SelectedAsync(agent, ct);
            heldBack = _versions.Held(agent);
            previous = _versions.Previous(agent);
        }
        // What is selected is not known, so nothing is offered.
        catch (InvalidOperationException ex)
        {
            return new ManagedAgentStatus(agent.Key, agent.DisplayName, agent.NpmPackage, null, null, false, ex.Message);
        }
        var (latest, error) = await GetLatestVersionAsync(agent, ct);

        // Actionable whenever the latest version is known and either nothing is
        // installed yet (fresh deployment — install it) or the installed copy is
        // behind (update it). Agents are no longer baked into the image, so the
        // not-installed case is the normal first-boot state and must be installable.
        var updateAvailable = latest is not null && (installed is null || IsNewer(latest, installed));

        // A hold left behind an installed version that has since moved past it no longer holds anything.
        var held = heldBack is { } h && (installed is null || !IsNewer(installed, h)) ? h : null;
        var forecast = installed is not null ? _forecast?.Get(agent.Key) : null;
        // Nothing is promised that the installed version already has or that a hold rules out.
        if (forecast is { } due && (!IsNewer(due.Version, installed!) || (held is not null && !IsNewer(due.Version, held)))) forecast = null;
        return new ManagedAgentStatus(
            agent.Key,
            agent.DisplayName,
            agent.NpmPackage,
            installed,
            latest,
            updateAvailable,
            error,
            previous,
            held,
            forecast?.Version,
            forecast?.After,
            installing,
            _installs?.FailureOf(agent.Key));
    }

    public async Task<ManagedAgentStatus> UpdateAsync(string agentKey, CancellationToken ct = default)
    {
        var agent = ManagedAgentCatalog.Find(agentKey)
            ?? throw new KeyNotFoundException($"No managed agent with key '{agentKey}'.");
        if (!_versions.Offered) throw new InvalidOperationException(FromRunnerImage);

        using (_installs?.Begin(agent.Key))
        {
            var gate = Locks.GetOrAdd(agent.Key, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            try
            {
                await InstallLatestAsync(agent, ct);
                // The user chose the newest version over whatever a rollback had held back.
                _versions.LiftHold(agent);
            }
            finally
            {
                gate.Release();
            }
        }

        return await GetStatusAsync(agent, ct);
    }

    public async Task<ManagedAgentStatus> RollbackAsync(string agentKey, string? expectedPreviousVersion = null, CancellationToken ct = default)
    {
        var agent = ManagedAgentCatalog.Find(agentKey)
            ?? throw new KeyNotFoundException($"No managed agent with key '{agentKey}'.");
        if (!_versions.Offered) throw new InvalidOperationException(FromRunnerImage);

        var gate = Locks.GetOrAdd(agent.Key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var previous = _versions.Previous(agent)
                ?? throw new InvalidOperationException($"{agent.DisplayName} has no previous version to roll back to.");
            if (expectedPreviousVersion is not null && expectedPreviousVersion != previous)
                throw new InvalidOperationException(
                    $"{agent.DisplayName} would now roll back to {previous}, not {expectedPreviousVersion}; reload and try again.");

            await _versions.RollbackAsync(agent, ct);
            _installs?.ClearFailure(agent.Key);
            _logger?.LogInformation("Rolled managed agent {Agent} back to {Version}", agent.Key, previous);
            return await GetStatusAsync(agent, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<AutoUpdatePlan?> GetAutoUpdatePlanAsync(
        string agentKey, TimeSpan cooldown, DateTimeOffset now, CancellationToken ct = default)
    {
        var agent = ManagedAgentCatalog.Find(agentKey)
            ?? throw new KeyNotFoundException($"No managed agent with key '{agentKey}'.");

        // A release manifest names only the newest build and no publish date, so no cooldown can be honoured.
        if (agent.NpmPackage is null) return null;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(VersionLookupTimeout);
            using var doc = await _http.GetFromJsonAsync<JsonDocument>($"{RegistryBase}/{agent.NpmPackage}", cts.Token);
            if (doc is null
                || !doc.RootElement.TryGetProperty("dist-tags", out var tags)
                || !tags.TryGetProperty("latest", out var latestElement)
                || latestElement.GetString() is not { Length: > 0 } latest
                || !doc.RootElement.TryGetProperty("time", out var time)
                || time.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("versions", out var versions)
                || versions.ValueKind != JsonValueKind.Object)
            {
                _logger?.LogWarning("npm packument for {Package} has no latest tag, release times or versions", agent.NpmPackage);
                return null;
            }

            var cutoff = now - cooldown;
            var held = _versions.Held(agent);
            string? target = null;
            (string Version, DateTimeOffset Published)? upcoming = null;
            foreach (var release in time.EnumerateObject())
            {
                // Exactly MAJOR.MINOR.PATCH: drops prereleases and the "created"/"modified" keys.
                // `time` also keeps unpublished versions, which can no longer be installed.
                if (!StableVersionRegex().IsMatch(release.Name)
                    || !versions.TryGetProperty(release.Name, out _)
                    || IsNewer(release.Name, latest)
                    || release.Value.ValueKind != JsonValueKind.String
                    || (held is not null && !IsNewer(release.Name, held))
                    || !DateTimeOffset.TryParse(release.Value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var published))
                {
                    continue;
                }

                if (published > cutoff)
                {
                    if (upcoming is null || IsNewer(release.Name, upcoming.Value.Version)) upcoming = (release.Name, published);
                }
                else if (target is null || IsNewer(release.Name, target))
                {
                    target = release.Name;
                }
            }

            return upcoming is { } next && (target is null || IsNewer(next.Version, target))
                ? new AutoUpdatePlan(target, next.Version, next.Published + cooldown)
                : new AutoUpdatePlan(target, null, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to read the release history of {Package}", agent.NpmPackage);
            return null;
        }
    }

    public async Task<AutoUpdateResult> AutoUpdateAsync(string agentKey, string version, CancellationToken ct = default)
    {
        var agent = ManagedAgentCatalog.Find(agentKey)
            ?? throw new KeyNotFoundException($"No managed agent with key '{agentKey}'.");

        using var underWay = _installs?.Begin(agent.Key);
        var gate = Locks.GetOrAdd(agent.Key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // Re-read under the gate: the caller's view of the installed version may be
            // stale by the time its turn comes, and an update must never go backwards.
            if (await _versions.SelectedAsync(agent, ct) is { } installed && !IsNewer(version, installed))
                return AutoUpdateResult.NotNewer;
            // The caller planned outside the gate, so a rollback may have held this version since.
            var held = _versions.Held(agent);
            if (held is not null && !IsNewer(version, held))
                return AutoUpdateResult.HeldBack;

            // Switched in at once, in use or not: a running process keeps the install it was
            // launched from, and only new launches follow the pointer.
            await InstallRecordingFailureAsync(agent, version, ct);
            if (held is not null)
                _versions.LiftHold(agent);
            return AutoUpdateResult.Installed;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ManagedAgentStatus> EnsureInstalledAsync(string agentKey, CancellationToken ct = default)
    {
        var agent = ManagedAgentCatalog.Find(agentKey)
            ?? throw new KeyNotFoundException($"No managed agent with key '{agentKey}'.");

        // Fast path: already there — nothing to do. We do NOT upgrade a present-but-behind
        // install here; that stays a user-triggered action under Settings → Tools.
        if (!_versions.Offered || await _versions.SelectedAsync(agent, ct) is not null)
            return await GetStatusAsync(agent, ct);

        using (_installs?.Begin(agent.Key))
        {
            var gate = Locks.GetOrAdd(agent.Key, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            try
            {
                // Re-check under the lock: a racing Update/Ensure may have installed
                // it while we waited, so we don't redundantly reinstall.
                if (await _versions.SelectedAsync(agent, ct) is null)
                    await InstallLatestAsync(agent, ct);
            }
            finally
            {
                gate.Release();
            }
        }

        return await GetStatusAsync(agent, ct);
    }

    private async Task InstallLatestAsync(ManagedAgent agent, CancellationToken ct)
    {
        await InstallRecordingFailureAsync(agent, "latest", ct);

        // npm can succeed and leave a CLI that does not start, which would otherwise read as never installed.
        if (await _versions.SelectedAsync(agent, ct) is null)
            _installs?.RecordFailure(agent.Key, $"{agent.DisplayName} was installed, but '{agent.BinaryName} --version' gave no version.");
    }

    private async Task InstallRecordingFailureAsync(ManagedAgent agent, string version, CancellationToken ct)
    {
        _installs?.ClearFailure(agent.Key);
        try
        {
            await _versions.InstallAsync(agent, version, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _installs?.RecordFailure(agent.Key, ex.Message);
            throw;
        }
    }

    public async Task RemoveOldVersionsWhenIdleAsync(string agentKey, CancellationToken ct = default)
    {
        var agent = ManagedAgentCatalog.Find(agentKey)
            ?? throw new KeyNotFoundException($"No managed agent with key '{agentKey}'.");

        // Not waited for: an install or rollback holding the gate is about to leave its own
        // new version dir on disk, which a cleanup must not mistake for a leftover.
        var gate = Locks.GetOrAdd(agent.Key, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, ct)) return;
        try
        {
            _versions.RemoveOldInstalls(agent);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Where the versions of the agents are kept and installed: ILD's own machine, or the toolchain store.</summary>
    private interface IInstalls
    {
        /// <summary>False when agents come from the runner image, so there is nothing to install or roll back.</summary>
        bool Offered { get; }

        Task<string?> SelectedAsync(ManagedAgent agent, CancellationToken ct);

        string? Previous(ManagedAgent agent);

        string? Held(ManagedAgent agent);

        void LiftHold(ManagedAgent agent);

        /// <summary>Installs <paramref name="version"/> (an exact version, or <c>latest</c>) and selects it; a failure changes nothing.</summary>
        Task InstallAsync(ManagedAgent agent, string version, CancellationToken ct);

        /// <summary>Selects <see cref="Previous"/>, which there is, and holds the version it leaves.</summary>
        Task RollbackAsync(ManagedAgent agent, CancellationToken ct);

        void RemoveOldInstalls(ManagedAgent agent);
    }

    private async Task<(string? Version, string? Error)> GetLatestVersionAsync(ManagedAgent agent, CancellationToken ct)
    {
        if (agent.Release is { } release)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(VersionLookupTimeout);
                return (await ReadReleaseManifestAsync(release, cts.Token)).Version is { } version
                    ? (version, null)
                    : (null, $"The {agent.DisplayName} release manifest did not name a version.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to fetch latest version for {Agent}", agent.Key);
                return (null, $"Could not reach the {agent.DisplayName} release server: {ex.Message}");
            }
        }

        // The registry serves the latest dist-tag manifest at /{pkg}/latest; its
        // `version` field is the newest published version.
        var url = $"{RegistryBase}/{agent.NpmPackage}/latest";
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(VersionLookupTimeout);
            using var doc = await _http.GetFromJsonAsync<JsonDocument>(url, cts.Token);
            if (doc is not null
                && doc.RootElement.TryGetProperty("version", out var v)
                && v.ValueKind == JsonValueKind.String
                && v.GetString() is { Length: > 0 } version)
            {
                return (version, null);
            }
            return (null, "npm registry did not return a version.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to fetch latest version for {Package}", agent.NpmPackage);
            return (null, $"Could not reach the npm registry: {ex.Message}");
        }
    }

    /// <summary>Extract the leading <c>major.minor.patch</c> from arbitrary version output.</summary>
    public static string? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = SemverRegex().Match(text);
        return match.Success ? match.Value : null;
    }

    /// <summary>True when <paramref name="latest"/> is a strictly higher version than <paramref name="installed"/>.</summary>
    public static bool IsNewer(string latest, string installed)
    {
        var l = ParseTriple(latest);
        var i = ParseTriple(installed);
        if (l is null || i is null) return false;

        for (var idx = 0; idx < 3; idx++)
        {
            if (l[idx] != i[idx]) return l[idx] > i[idx];
        }
        return false;
    }

    private static BigInteger[]? ParseTriple(string version)
    {
        var match = SemverRegex().Match(version);
        if (!match.Success) return null;
        return
        [
            BigInteger.Parse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture),
            BigInteger.Parse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture),
            BigInteger.Parse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture),
        ];
    }

    private static string FirstNonEmpty(string a, string b)
    {
        var trimmedA = a.Trim();
        if (trimmedA.Length > 0) return trimmedA;
        var trimmedB = b.Trim();
        return trimmedB.Length > 0 ? trimmedB : "no output";
    }

    [GeneratedRegex(@"^[0-9]+\.[0-9]+\.[0-9]+$")]
    private static partial Regex StableVersionRegex();

    [GeneratedRegex(@"([0-9]+)\.([0-9]+)\.([0-9]+)")]
    private static partial Regex SemverRegex();
}
