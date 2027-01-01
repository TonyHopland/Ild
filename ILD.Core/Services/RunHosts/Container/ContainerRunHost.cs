using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Core.Services.RunHosts.Tools;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.RunHosts.Container;

/// <summary>
/// The run host that puts each loop run in a container of its own, on the machine ILD runs on, through the
/// Docker-compatible API that Docker and Podman both serve. A run has a named volume for its files and a network of
/// its own that reaches only ILD, and all three carry the run's labels. There are no owner references: ending the
/// run deletes the container, the volume and the network, and the sweeper deletes what a killed ILD left.
/// </summary>
public sealed class ContainerRunHost : ExecRunHost, IDirectRouteEngine, IChatEngine, IToolchainStoreEngine, IDisposable
{
    public const string RunLeftoverKind = "container-run";

    internal const uint RunnerUid = 10001;

    private readonly ContainerRunHostOptions _options;
    private readonly DockerApiClient _api;
    private readonly ConcurrentDictionary<Guid, string> _addresses = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _startGates = new();
    private bool? _podman;

    public ContainerRunHost(ContainerRunHostOptions options, IProcessRunner runner, ILogger? logger = null)
        : base(runner, logger)
    {
        _options = options;
        _api = new DockerApiClient(options.Socket);
    }

    /// <summary>How often a starting container is looked at.</summary>
    internal TimeSpan ReadyPollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>How long apart the two stats samples are, when the engine gives no earlier one to measure the CPU against.</summary>
    internal TimeSpan CpuSampleInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a command whose stream ended may take to report how it ended before it counts as cut off.</summary>
    internal TimeSpan ExitStatusTimeout { get; init; } = DockerExec.DefaultStatusTimeout;

    public override RunHostKind Kind => RunHostKind.Container;

    public override string? AttachTargetFor(string? path) => RunHolders.Named(path) is { Kind: RunHolderKind.Run } run ? RunNames.Run(run.Id) : null;

    public override string LeftoverKind => RunLeftoverKind;

    public override TimeSpan SweepInterval => _options.SweepInterval;

    protected override string Noun => "container";

    protected override string IldUrl => RunFacingUrl(_options.IldUrl);

    protected override int EgressProxyPort => _options.EgressProxyPort;

    private static string Escaped(string name) => Uri.EscapeDataString(name);

    // -- Lifecycle ---------------------------------------------------------------

    protected override string RunEnvironmentName(Guid run) => RunNames.Run(run);

    protected override async Task<bool> IsRunReadyAsync(Guid run, CancellationToken ct)
        => await IsHealthyAsync(run, ct) && InPool(_addresses.GetValueOrDefault(run));

    protected override async Task<Func<Task>> MakeRunAsync(RunEnvironmentRequest request, RunToolEnvironment? tools, CancellationToken ct)
    {
        var owner = request.OwnerId;
        // Only what this call made is removed when it fails: an environment a retry reached keeps its run's checkout.
        var made = new Made();
        try
        {
            var name = RunNames.Run(owner);
            await RemoveNetworkOutsidePoolAsync(name, $"run {owner:N}", ct);
            made.Volume = await TolerateConflictAsync(() => _api.PostAsync("/volumes/create", new { Name = name, Labels = RunNames.Labels(_options.Instance, runId: owner) }, ct));
            made.Network = await TolerateConflictAsync(() => CreateInternalNetworkAsync(name, RunNames.Labels(_options.Instance, runId: owner), ct));
            var ild = await IldAddressAsync(name, $"run {owner:N}", ct);
            made.Container = await CreateContainerAsync(request, ild, tools, ct);
            await _api.PostAsync($"/containers/{Escaped(name)}/start", null, ct, HttpStatusCode.NotModified);
            _addresses[owner] = await WaitReadyAsync(name, $"run {owner:N}", ct);
        }
        catch
        {
            await DeleteQuietlyAsync(owner, made);
            throw;
        }

        return () => DeleteQuietlyAsync(owner, made);
    }

    protected override async Task<bool> RemoveRunAsync(Guid run, CancellationToken ct)
    {
        _addresses.TryRemove(run, out _);
        _startGates.TryRemove(run, out _);
        await DeleteObjectsAsync(run, ct);
        return true;
    }

    /// <summary>Which of a run's objects one <see cref="CreateAsync"/> call made, as opposed to found.</summary>
    private sealed class Made
    {
        public bool Container { get; set; }
        public bool Volume { get; set; }
        public bool Network { get; set; }
    }

    // Container first, then the volume it held, then the network once ILD has left it.
    private async Task DeleteObjectsAsync(Guid owner, CancellationToken ct, Made? only = null)
    {
        var name = Escaped(RunNames.Run(owner));
        if (only?.Container ?? true)
            await IgnoreNotFoundAsync(() => _api.SendAsync(HttpMethod.Delete, $"/containers/{name}?force=true&v=true", null, ct));
        if (only?.Volume ?? true)
            await IgnoreNotFoundAsync(() => _api.SendAsync(HttpMethod.Delete, $"/volumes/{name}?force=true", null, ct));
        if (!(only?.Network ?? true)) return;
        await RemoveNetworkAsync(name, ct);
    }

    /// <summary>Takes ILD off the network, then deletes it.</summary>
    private async Task RemoveNetworkAsync(string escapedName, CancellationToken ct)
    {
        if (_options.IldContainer is { } ild)
        {
            // Refused when ILD was never connected (the run failed before that); a connection that stays is what the network delete reports.
            try { await _api.PostAsync($"/networks/{escapedName}/disconnect", new { Container = ild, Force = true }, ct); }
            catch (DockerApiException) { }
        }
        await IgnoreNotFoundAsync(() => _api.SendAsync(HttpMethod.Delete, $"/networks/{escapedName}", null, ct));
    }

    private async Task DeleteQuietlyAsync(Guid owner, Made made)
    {
        try
        {
            _addresses.TryRemove(owner, out _);
            await DeleteObjectsAsync(owner, CancellationToken.None, made);
        }
        catch (Exception ex) { Logger?.LogWarning(ex, "Could not remove the objects of run {Run} after its container failed to start; the next sweep removes them", owner); }
    }

    /// <summary>Every run, chat and installer network is a /28 of the subnet pool, so the whole pool is other runs' address space.</summary>
    public override Task<IReadOnlyList<ILD.Core.Services.Implementations.Network.IpRange>> IsolatedRangesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ILD.Core.Services.Implementations.Network.IpRange>>(
            ILD.Core.Services.Implementations.Network.IpRange.TryParse(_options.SubnetPool, out var pool) ? [pool] : []);

    private bool InPool(string? address)
        => ILD.Core.Services.Implementations.Network.IpRange.TryParse(_options.SubnetPool, out var pool) && IPAddress.TryParse(address, out var parsed) && pool.Contains(parsed);

    /// <summary>
    /// Removes a network that is not a subnet of the pool, with the container on it: one made before networks were cut from the pool, or
    /// under another pool. The egress proxy serves only the pool, so nothing on such a network has a way out. The volume keeps what the container held.
    /// </summary>
    private async Task RemoveNetworkOutsidePoolAsync(string name, string subject, CancellationToken ct)
    {
        var network = await _api.GetAsync($"/networks/{Escaped(name)}", ct, HttpStatusCode.NotFound);
        var subnets = (network?["IPAM"]?["Config"] as JsonArray ?? []).Select(c => c?["Subnet"]?.GetValue<string>()).Where(s => !string.IsNullOrEmpty(s)).ToList();
        if (subnets.Count == 0 || !NetworkSubnets.TryParse(_options.SubnetPool, out var pool)) return;
        if (subnets.All(s => NetworkSubnets.TryParse(s!, out var subnet) && NetworkSubnets.Contains(pool, subnet))) return;

        Logger?.LogInformation("Replacing the network of {Subject}, and its container: its subnet {Subnet} is not in {Pool}, which is all the egress proxy serves",
            subject, string.Join(", ", subnets), _options.SubnetPool);
        await IgnoreNotFoundAsync(() => _api.SendAsync(HttpMethod.Delete, $"/containers/{Escaped(name)}?force=true", null, ct));
        await RemoveNetworkAsync(Escaped(name), ct);
    }

    private const int SubnetAttempts = 8;

    /// <summary>
    /// Makes an internal network on the first free /28 of the subnet pool. A network with a subnet of its own is what lets ILD be put back on it
    /// at a fixed address, and does not use up the engine's default pools, which hold about 30 networks.
    /// </summary>
    private async Task<JsonNode?> CreateInternalNetworkAsync(string name, IDictionary<string, string> labels, CancellationToken ct)
    {
        NetworkSubnets.TryParse(_options.SubnetPool, out var pool);
        var refused = new HashSet<uint>();
        for (var attempt = 0; attempt < SubnetAttempts; attempt++)
        {
            var used = new List<(uint Start, int Prefix)>();
            foreach (var listed in (await _api.GetAsync("/networks", ct))?.AsArray() ?? [])
                foreach (var config in listed?["IPAM"]?["Config"]?.AsArray() ?? [])
                    if (config?["Subnet"]?.GetValue<string>() is { } cidr && NetworkSubnets.TryParse(cidr, out var subnet))
                        used.Add(subnet);

            var free = NetworkSubnets.Candidates(pool)
                .Cast<uint?>()
                .FirstOrDefault(c => !refused.Contains(c!.Value) && !used.Any(u => NetworkSubnets.Overlaps(u, (c.Value, NetworkSubnets.NetworkPrefix))));
            if (free is not { } start)
                throw new InvalidOperationException($"No free /{NetworkSubnets.NetworkPrefix} is left in {_options.SubnetPool} for the network {name}; widen {ContainerRunHostOptions.SubnetPoolSetting} or remove networks that are no longer used.");

            try
            {
                return await _api.PostAsync("/networks/create", new
                {
                    Name = name,
                    Internal = true,
                    CheckDuplicate = true,
                    Labels = labels,
                    IPAM = new { Config = new[] { new { Subnet = NetworkSubnets.Cidr(start, NetworkSubnets.NetworkPrefix), Gateway = NetworkSubnets.Gateway(start) } } },
                }, ct);
            }
            catch (DockerApiException ex) when (SaysSubnetIsTaken(ex))
            {
                // Another network took it since the list was read, or the engine knows of an overlap the list does not show (a route of the host).
                refused.Add(start);
                Logger?.LogInformation("The engine refused {Subnet} for the network {Name}, so the next one is tried: {Reason}", NetworkSubnets.Cidr(start, NetworkSubnets.NetworkPrefix), name, ex.Message);
            }
        }

        throw new InvalidOperationException($"The engine refused {SubnetAttempts} subnets of {_options.SubnetPool} in a row for the network {name}; check {ContainerRunHostOptions.SubnetPoolSetting} against the networks of the host.");
    }

    // Docker and Podman answer a taken subnet with different statuses, so the wording decides. A 409 is about the name.
    private static bool SaysSubnetIsTaken(DockerApiException ex)
        => ex.Status != HttpStatusCode.Conflict
            && (ex.Message.Contains("overlap", StringComparison.OrdinalIgnoreCase)
                || (ex.Message.Contains("subnet", StringComparison.OrdinalIgnoreCase) && ex.Message.Contains("is already used", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Makes the object; false when it was there already.</summary>
    private static async Task<bool> TolerateConflictAsync(Func<Task<JsonNode?>> create)
    {
        try { await create(); return true; }
        catch (DockerApiException ex) when (ex.Status == HttpStatusCode.Conflict) { return false; }
    }

    private static async Task IgnoreNotFoundAsync(Func<Task<JsonNode?>> call)
    {
        try { await call(); }
        catch (DockerApiException ex) when (ex.Status == HttpStatusCode.NotFound) { }
    }

    protected override Task<bool> IsRunningAsync(Guid owner, CancellationToken ct) => IsHealthyAsync(owner, ct);

    private async Task<bool> IsHealthyAsync(Guid owner, CancellationToken ct)
    {
        var container = await _api.GetAsync($"/containers/{Escaped(RunNames.Run(owner))}/json", ct, HttpStatusCode.NotFound);
        if (container?["State"]?["Running"]?.GetValue<bool>() != true) return false;
        var address = AddressIn(container, RunNames.Run(owner));
        if (address is null) return false;
        _addresses[owner] = address;
        return true;
    }

    private static string? AddressIn(JsonNode? container, string network)
        => container?["NetworkSettings"]?["Networks"]?[network]?["IPAddress"]?.GetValue<string>() is { Length: > 0 } ip ? ip : null;

    /// <summary>
    /// Where the run (or the chat container) reaches ILD on its network: ILD's own container, which is connected to the network, when ILD runs
    /// in one, and otherwise the network's gateway, which is the host.
    /// </summary>
    private async Task<string> IldAddressAsync(string network, string subject, CancellationToken ct)
    {
        if (_options.IldContainer is { } ild)
        {
            var inspected = await _api.GetAsync($"/containers/{Escaped(ild)}/json", ct)
                ?? throw new InvalidOperationException($"container {ild}, which {ContainerRunHostOptions.IldContainerSetting} names as ILD's own, cannot be read");
            if (AddressIn(inspected, network) is null)
            {
                await _api.PostAsync($"/networks/{Escaped(network)}/connect", new { Container = ild }, ct);
                inspected = await _api.GetAsync($"/containers/{Escaped(ild)}/json", ct);
            }
            return AddressIn(inspected, network)
                ?? throw new InvalidOperationException($"ILD's container {ild} has no address on the network of {subject}");
        }

        var created = await _api.GetAsync($"/networks/{Escaped(network)}", ct);
        return created?["IPAM"]?["Config"]?.AsArray().Select(c => c?["Gateway"]?.GetValue<string>()).FirstOrDefault(g => !string.IsNullOrEmpty(g))
            ?? throw new InvalidOperationException($"the network of {subject} has no gateway address, so it cannot reach ILD");
    }

    /// <summary>Where a container sits on a network of its own: the network, ILD's address on it, whether it has DNS, and the options of its state directory (none for a container that has no state directory).</summary>
    private sealed record Placement(string Network, string IldAddress, bool Dns, string? StateOptions = null);

    /// <summary>
    /// The create request every container ILD makes shares: the runner image as the runner user, with every capability
    /// dropped and no new privileges. A <paramref name="placement"/> puts it on a network of its own, reaching only ILD;
    /// without one it is on the engine's default network, as the sign-in needs to reach its provider. A run's
    /// <paramref name="limits"/> are its memory and CPU; every container has the process limit.
    /// </summary>
    private object ContainerBody(
        IEnumerable<string> env, IDictionary<string, string> labels, IEnumerable<string> binds,
        string? workingDirectory = null, Placement? placement = null, (long Memory, long NanoCpus)? limits = null)
    {
        var host = new Dictionary<string, object>
        {
            ["Binds"] = binds.ToArray(),
            ["CapDrop"] = new[] { "ALL" },
            ["SecurityOpt"] = new[] { "no-new-privileges" },
            ["RestartPolicy"] = new { Name = "no" },
        };
        var body = new Dictionary<string, object>
        {
            ["Image"] = _options.RunnerImage,
            ["Entrypoint"] = new[] { "/usr/bin/tini", "--" },
            ["Cmd"] = new[] { "sleep", "infinity" },
            ["User"] = $"{RunnerUid}:{RunnerUid}",
            ["Env"] = env.ToArray(),
            ["Labels"] = labels,
            ["HostConfig"] = host,
        };
        if (workingDirectory is not null) body["WorkingDir"] = workingDirectory;
        if (_options.PidsLimit is { } pids) host["PidsLimit"] = pids;
        if (limits is { } l)
        {
            host["Memory"] = l.Memory;
            host["NanoCpus"] = l.NanoCpus;
        }
        if (placement is not null)
        {
            if (placement.StateOptions is not null)
                host["Tmpfs"] = new Dictionary<string, string> { [RunPaths.StateDirectory] = $"rw,nosuid,nodev,size=64m,mode=0700,{placement.StateOptions}" };
            host["NetworkMode"] = placement.Network;
            host["ExtraHosts"] = IldHosts(placement.IldAddress);
            host["Dns"] = NameServers(placement.Dns);
            body["NetworkingConfig"] = new { EndpointsConfig = new Dictionary<string, object> { [placement.Network] = new { } } };
        }
        return body;
    }

    /// <summary>
    /// Creates the container; false when it is there already and <paramref name="tolerateConflict"/> says that is all right.
    /// A missing runner image is reported as what to do about it.
    /// </summary>
    private async Task<bool> PostCreateAsync(string name, object body, bool tolerateConflict, CancellationToken ct)
    {
        try
        {
            await _api.PostAsync($"/containers/create?name={Escaped(name)}", body, ct);
            return true;
        }
        catch (DockerApiException ex) when (tolerateConflict && ex.Status == HttpStatusCode.Conflict)
        {
            return false;
        }
        catch (DockerApiException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException($"the runner image {_options.RunnerImage} is not on this machine; build or pull it first ({ex.Message})", ex);
        }
    }

    /// <summary>Makes the run's container; false when an attempt had left it.</summary>
    private async Task<bool> CreateContainerAsync(RunEnvironmentRequest request, string ildAddress, RunToolEnvironment? tools, CancellationToken ct)
    {
        var owner = request.OwnerId;
        var identity = await RunGitIdentityAsync(request.RepositoryId, _options.GitIdentity, ct);
        var name = RunNames.Run(owner);
        var body = ContainerBody(
            env: new[] { $"HOME={RunPaths.HomeDirectory(owner)}" }
                .Concat(identity.Concat(_options.AgentTelemetry).Select(e => $"{e.Key}={e.Value}"))
                .Concat(tools?.For(RunPaths.HomeDirectory(owner)) ?? []),
            labels: RunNames.Labels(_options.Instance, runId: owner),
            binds: new[] { $"{name}:{RunPaths.RunsRoot}:rw" }.Concat(ToolBinds(tools?.Zones ?? [])),
            // The volume's root, which the image gives the runner. An engine makes a missing working directory as root
            // (Podman does), and the runner could then not make the run's own directory in it: the runner makes that.
            workingDirectory: RunPaths.RunsRoot,
            placement: new Placement(name, ildAddress, request.Dns, await StateOwnerOptionAsync(ct)),
            limits: (_options.MemoryBytes ?? 0, _options.NanoCpus ?? 0));
        // False when an attempt had left the container, or it is the run's own on a retry: started by the caller.
        return await PostCreateAsync(name, body, tolerateConflict: true, ct);
    }

    // -- Toolchains --------------------------------------------------------------

    protected override ToolchainStoreSettings ToolchainSettings
        => new(_options.Toolchains, _options.ToolchainsRefresh, _options.ToolchainsMinReleaseAgeDays, _options.ToolchainsUnused);

    protected override IToolchainStoreEngine ToolchainEngine => this;

    // The zones every chat mounts: the agents' and the shared toolchains.
    private static readonly RunToolMount[] ChatToolZones = [new(RunToolZone.Agents), new(RunToolZone.Toolchains)];

    private IEnumerable<string> ToolBinds(IEnumerable<RunToolMount> zones)
        => zones.Select(z => $"{z.VolumeName(_options.ToolsVolume)}:{z.MountPath}:ro");

    Task IToolchainStoreEngine.PrepareZoneAsync(RunToolMount zone, CancellationToken ct)
        => TolerateConflictAsync(() => _api.PostAsync("/volumes/create", new { Name = zone.VolumeName(_options.ToolsVolume), Labels = RunNames.Labels(instance: null, RunPaths.ToolsRole) }, ct));

    string IToolchainStoreEngine.ZoneName(RunToolMount zone) => zone.VolumeName(_options.ToolsVolume);

    // Every container ILD made on this engine, whichever ILD's, stopped ones too (a run that is parked starts again in the same environment):
    // the store is shared, so another ILD's runs name paths in it as well.
    async Task<IReadOnlyList<string>> IToolchainStoreEngine.ActivePathsAsync(CancellationToken ct)
    {
        var filter = DockerApiClient.LabelFilter($"{RunPaths.ManagedByLabel}={RunPaths.ManagedByValue}");
        var environment = new List<string>();
        foreach (var listed in (await _api.GetAsync($"/containers/json?all=true&filters={filter}", ct))?.AsArray() ?? [])
        {
            if (listed?["Id"]?.GetValue<string>() is not { } id) continue;
            // Gone since it was listed: it names nothing.
            var container = await _api.GetAsync($"/containers/{Escaped(id)}/json", ct, HttpStatusCode.NotFound);
            foreach (var entry in container?["Config"]?["Env"]?.AsArray() ?? [])
                if (entry?.GetValue<string>() is { } variable) environment.Add(variable);
        }
        return RunToolStore.ActivePaths(environment);
    }

    // What a zone's volume name is before the id: the kinds that have a volume each.
    private string ZonePrefix(RunToolZone zone)
        => new RunToolMount(zone).VolumeName(_options.ToolsVolume)[..^Guid.Empty.ToString("N").Length];

    async Task<IReadOnlySet<Guid>> IToolchainStoreEngine.ZonesInUseAsync(RunToolZone zone, CancellationToken ct)
    {
        var filter = DockerApiClient.LabelFilter($"{RunPaths.ManagedByLabel}={RunPaths.ManagedByValue}");
        var prefix = ZonePrefix(zone);
        var used = new HashSet<Guid>();
        foreach (var listed in (await _api.GetAsync($"/containers/json?all=true&filters={filter}", ct))?.AsArray() ?? [])
        {
            if (listed?["Id"]?.GetValue<string>() is not { } id) continue;
            var container = await _api.GetAsync($"/containers/{Escaped(id)}/json", ct, HttpStatusCode.NotFound);
            foreach (var bind in container?["HostConfig"]?["Binds"]?.AsArray() ?? [])
                if (bind?.GetValue<string>() is { } text && text.StartsWith(prefix, StringComparison.Ordinal)
                    && Guid.TryParseExact(text[prefix.Length..].Split(':')[0], "N", out var found))
                    used.Add(found);
        }
        return used;
    }

    async Task<IReadOnlyList<Guid>> IToolchainStoreEngine.ListZonesAsync(RunToolZone zone, CancellationToken ct)
    {
        var filter = DockerApiClient.LabelFilter($"{RunPaths.ManagedByLabel}={RunPaths.ManagedByValue}", $"{RunPaths.RoleLabel}={RunPaths.ToolsRole}");
        var prefix = ZonePrefix(zone);
        return
        [
            .. ((await _api.GetAsync($"/volumes?filters={filter}", ct))?["Volumes"]?.AsArray() ?? [])
                .Select(v => v?["Name"]?.GetValue<string>())
                .Where(name => name is not null && name.StartsWith(prefix, StringComparison.Ordinal))
                .Select(name => Guid.TryParseExact(name![prefix.Length..], "N", out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty),
        ];
    }

    // A volume a container still mounts is not deleted (the engine says so); it is left, and a later pass tries again.
    async Task IToolchainStoreEngine.DeleteZoneAsync(RunToolMount zone, CancellationToken ct)
    {
        var name = zone.VolumeName(_options.ToolsVolume);
        try
        {
            await IgnoreNotFoundAsync(() => _api.SendAsync(HttpMethod.Delete, $"/volumes/{Escaped(name)}", null, ct));
            Logger?.LogInformation("Removed the toolchain store volume {Volume}", name);
        }
        catch (DockerApiException ex) when (ex.Status == HttpStatusCode.Conflict)
        {
            Logger?.LogInformation(ex, "The toolchain store volume {Volume} is still in use; it stays for now", name);
        }
    }

    /// <summary>
    /// A short-lived container of the runner image with only the zone being installed mounted writable (and the shared
    /// toolchains read-only for a repository's) and a network of its own that is internal and reaches only ILD, so mise and npm download through
    /// the egress proxy and nothing else. It carries no run label, so the sweep never takes it for a run's.
    /// </summary>
    async Task IToolchainStoreEngine.StartInstallerAsync(string name, Guid id, ToolInstaller toolInstaller, CancellationToken ct)
    {
        var labels = RunNames.Labels(_options.Instance, RunPaths.ToolsRole);
        string[] binds =
        [
            $"{toolInstaller.Writable.VolumeName(_options.ToolsVolume)}:{toolInstaller.Writable.MountPath}:rw",
            .. toolInstaller.ReadOnly is { } shared ? ToolBinds([shared]) : [],
            // An empty volume takes its owner from what the image has where it is first mounted, and a listed tool's path is not in
            // the image: mounted at the repositories' tools too, which is, the new volume is the runner's to write.
            .. toolInstaller.Writable.Zone == RunToolZone.UserTool
                ? new[] { $"{toolInstaller.Writable.VolumeName(_options.ToolsVolume)}:{RunToolStore.RepositoryToolsRoot}:rw" }
                : [],
        ];
        await CreateInternalNetworkAsync(name, labels, ct);
        var ild = await IldAddressAsync(name, "the toolchain installer", ct);
        await PostCreateAsync(
            name, ContainerBody(toolInstaller.Environment, labels, binds, placement: new Placement(name, ild, Dns: false), limits: (_options.MemoryBytes ?? 0, _options.NanoCpus ?? 0)),
            tolerateConflict: false, ct);
        await _api.PostAsync($"/containers/{Escaped(name)}/start", null, ct, HttpStatusCode.NotModified);
        await WaitRunningAsync(name, ct);
    }

    private async Task WaitRunningAsync(string name, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        while (true)
        {
            var container = await _api.GetAsync($"/containers/{Escaped(name)}/json", ct)
                ?? throw new InvalidOperationException($"the toolchain installer {name} is gone");
            if (container["State"]?["Running"]?.GetValue<bool>() == true) return;
            if (container["State"]?["Status"]?.GetValue<string>() is "exited" or "dead")
                throw new InvalidOperationException($"the toolchain installer {name} ended before it was ready: {WhyNotReady(container)}");
            if (started.Elapsed > _options.ReadyTimeout)
                throw new InvalidOperationException($"the toolchain installer {name} was not ready after {_options.ReadyTimeout.TotalSeconds:0} s: {WhyNotReady(container)}");
            await Task.Delay(ReadyPollInterval, ct);
        }
    }

    /// <summary>
    /// The tmpfs option that hands the state directory to the runner's uid. Docker passes uid/gid on to the kernel;
    /// Podman refuses them as unknown and has its own <c>U</c>, which chowns the mount to the container's user.
    /// </summary>
    private async Task<string> StateOwnerOptionAsync(CancellationToken ct)
    {
        var podman = _podman ?? await DetectPodmanAsync(ct);
        return podman ? "U" : $"uid={RunnerUid},gid={RunnerUid}";
    }

    // Only a definite answer is kept: a 5xx or a socket proxy's 403 says nothing about the engine, and a wrong "Docker"
    // would hand every container options Podman refuses until ILD restarts.
    private async Task<bool> DetectPodmanAsync(CancellationToken ct)
    {
        var (status, _) = await _api.InfoAsync(libpod: true, ct);
        if ((int)status is >= 200 and < 300) { _podman = true; return true; }
        if (status == HttpStatusCode.NotFound) { _podman = false; return false; }

        // The Docker-compatible API names its engine: Podman lists a "Podman Engine" component.
        try
        {
            if (await _api.GetAsync("/version", ct) is { } version && version["Components"] is JsonArray components)
            {
                var podman = components.Any(c => c?["Name"]?.GetValue<string>()?.Contains("Podman", StringComparison.OrdinalIgnoreCase) == true);
                _podman = podman;
                return podman;
            }
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or SocketException or JsonException or InvalidOperationException)
        {
            Logger?.LogWarning(ex, "Could not tell whether the engine is Podman; this container gets the Docker state options");
        }
        return false;
    }

    private async Task<string> WaitReadyAsync(string name, string subject, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        while (true)
        {
            var container = await _api.GetAsync($"/containers/{Escaped(name)}/json", ct)
                ?? throw new InvalidOperationException($"the container of {subject} is gone");
            if (container["State"]?["Running"]?.GetValue<bool>() == true && AddressIn(container, name) is { } address)
                return address;
            if (container["State"]?["Status"]?.GetValue<string>() is "exited" or "dead")
                throw new InvalidOperationException($"the container of {subject} ended before it was ready: {WhyNotReady(container)}");
            if (started.Elapsed > _options.ReadyTimeout)
                throw new InvalidOperationException($"the container of {subject} was not ready after {_options.ReadyTimeout.TotalSeconds:0} s: {WhyNotReady(container)}");
            await Task.Delay(ReadyPollInterval, ct);
        }
    }

    private static string WhyNotReady(JsonNode container)
    {
        var state = container["State"];
        return state?["Error"]?.GetValue<string>() is { Length: > 0 } error ? error
            : state?["Status"]?.GetValue<string>() is { } status ? $"{status}, exit code {state["ExitCode"]}"
            : "no status";
    }

    // A chat container that is stopped has nothing running to kill, and asking would start it again.
    protected override async Task<bool> RunExistsAsync(ExecOwner owner, CancellationToken ct)
        => owner.Chat ? await ChatContainerRunningAsync(ct) : await _api.GetAsync($"/containers/{Escaped(RunNames.Run(owner.Id))}/json", ct, HttpStatusCode.NotFound) is not null;

    // The engine's exec-create takes the environment in its own field, so it never travels in the command.
    protected override bool ExecTakesEnvironment => true;

    protected override async Task<IExecStream> OpenExecInAsync(
        string name, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? environment, bool stdin, bool tty, bool asRoot, CancellationToken ct)
        => await DockerExec.OpenAsync(_api, name, command, stdin, tty, ExitStatusTimeout, ct, asRoot ? "0" : null, environment);

    // Stopped when ILD shut down, or by a restart of the engine or machine: started again, with all it held. Engines
    // refuse an exec into a stopped container with different statuses (Docker 409, Podman 500), so its state decides.
    // A refused exec never ran, so in a running container, just started for another command or never stopped, it is
    // tried once more, and a second refusal stands. In a running container a failed start of an exec is not, as the
    // command may have run; in a stopped one it is tried again after the start.
    protected override async Task<bool> ReviveRunAsync(Guid run, Exception failure, CancellationToken ct)
    {
        if (failure is not DockerApiException) return false;
        var gate = _startGates.GetOrAdd(run, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var container = await _api.GetAsync($"/containers/{Escaped(RunNames.Run(run))}/json", ct, HttpStatusCode.NotFound);
            if (IsStopped(container))
            {
                await StartStoppedRunAsync(run, ct);
                return true;
            }
            return IsRunning(container) && failure is DockerExecRefusedException;
        }
        finally { gate.Release(); }
    }

    // Docker and Podman make the hosts file root's in each container, and root writes it without a capability.
    protected override bool HostsFileIsRoots => true;

    private static bool IsRunning(JsonNode? inspected) => inspected?["State"]?["Running"]?.GetValue<bool>() == true;

    private static bool IsStopped(JsonNode? inspected) => inspected?["State"]?["Status"]?.GetValue<string>() is "exited" or "stopped" or "created";

    public override async Task<ContainerStats?> GetStatsAsync(Guid owner, CancellationToken ct = default)
    {
        var name = Escaped(RunNames.Run(owner));
        var inspected = await _api.GetAsync($"/containers/{name}/json", ct, HttpStatusCode.NotFound);
        if (!IsRunning(inspected)) return ContainerStats.NotRunning;
        var stats = await ReadStatsUnlessStoppedAsync(name, ct);
        if (stats is null) return ContainerStats.NotRunning;
        if (!ContainerStatsParser.HasCpuInterval(stats))
        {
            await Task.Delay(CpuSampleInterval, ct);
            if (await ReadStatsUnlessStoppedAsync(name, ct) is { } later) return ContainerStatsParser.Parse(later, inspected, earlier: stats);
            return ContainerStats.NotRunning;
        }
        return ContainerStatsParser.Parse(stats, inspected);
    }

    private async Task<JsonNode?> ReadStatsUnlessStoppedAsync(string name, CancellationToken ct)
    {
        // Docker samples twice before answering, which gives the CPU an interval; Podman does not.
        var stats = await _api.GetAsync($"/containers/{name}/stats?stream=false", ct, HttpStatusCode.NotFound, HttpStatusCode.Conflict);
        if (stats is not null) return stats;
        if (!IsRunning(await _api.GetAsync($"/containers/{name}/json", ct, HttpStatusCode.NotFound))) return null;
        throw new InvalidOperationException($"The engine gave no stats for the running container {name}.");
    }

    protected override async Task<RunState> ReadRunStateAsync(Guid run, CancellationToken ct)
    {
        var inspected = await _api.GetAsync($"/containers/{Escaped(RunNames.Run(run))}/json", ct, HttpStatusCode.NotFound);
        return inspected is null ? new RunState(Found: false, Ended: null) : new RunState(Found: true, TerminationOf(inspected));
    }

    /// <summary>Why the container ended, from its inspection; null for one that is running.</summary>
    internal static RunTermination? TerminationOf(JsonNode inspected)
    {
        var state = inspected["State"];
        if (state is null) return null;
        DateTimeOffset? finished = DateTimeOffset.TryParse(state["FinishedAt"]?.GetValue<string>(), out var at) && at.Year > 1 ? at : null;
        if (state["OOMKilled"]?.GetValue<bool>() == true)
        {
            var limit = inspected["HostConfig"]?["Memory"]?.GetValue<long>() is > 0 and var bytes ? bytes : (long?)null;
            return new RunTermination(RunTerminationKind.OutOfMemory, limit, EndedAt: finished);
        }
        if (state["Status"]?.GetValue<string>() is "exited" or "dead")
            return new RunTermination(RunTerminationKind.Other, Detail: $"it exited with code {state["ExitCode"]?.GetValue<long>()}", EndedAt: finished);
        return null;
    }

    private async Task StartStoppedRunAsync(Guid owner, CancellationToken ct)
    {
        var name = RunNames.Run(owner);
        Logger?.LogInformation("Starting the stopped container of run {Run} again", owner);
        await _api.PostAsync($"/containers/{Escaped(name)}/start", null, ct, HttpStatusCode.NotModified);
        // Its address on its network can change with a start.
        _addresses[owner] = await WaitReadyAsync(name, $"run {owner:N}", ct);
    }

    // -- Direct route (network mode Off) ------------------------------------------

    /// <summary>
    /// The network that gives one run's container, or the chat container, its route out: not internal, with DNS. Every owner has a network
    /// of its own, so two containers in mode Off cannot reach each other's ports.
    /// </summary>
    internal string OpenNetworkName(ExecOwner owner) => RunNames.OpenNetwork(_options.Instance, OwnerKey(owner));

    private static string OwnerKey(ExecOwner owner) => owner.Chat ? "chat" : owner.Id.ToString("N");

    /// <summary>The one network every run and the chats shared before each had its own; what an older ILD left attached is still taken away.</summary>
    internal string SharedOpenNetworkName => RunNames.SharedOpenNetwork(_options.Instance);

    private Dictionary<string, string> OpenLabels(ExecOwner owner)
        => new(RunNames.Labels(_options.Instance, RunPaths.OpenRole)) { [RunPaths.OpenOwnerLabel] = OwnerKey(owner) };

    private string ContainerOf(ExecOwner owner) => owner.Chat ? ChatName : RunNames.Run(owner.Id);

    private async Task<bool> OnNetworkAsync(string container, string network, CancellationToken ct)
        => (await _api.GetAsync($"/containers/{Escaped(container)}/json", ct, HttpStatusCode.NotFound))?["NetworkSettings"]?["Networks"]?[network] is not null;

    // A run made with DNS on has the engine's own nameserver (no Dns in its HostConfig), which closing the route writes back.
    private async Task<bool> UsesEngineDnsAsync(string container, CancellationToken ct)
        => (await _api.GetAsync($"/containers/{Escaped(container)}/json", ct))?["HostConfig"]?["Dns"] is not JsonArray { Count: > 0 };

    protected override IDirectRouteEngine DirectRouteEngine => this;

    async Task IDirectRouteEngine.OpenAsync(ExecOwner owner, CancellationToken ct)
    {
        var container = ContainerOf(owner);
        var network = OpenNetworkName(owner);
        await TolerateConflictAsync(() => _api.PostAsync("/networks/create", new { Name = network, Internal = false, CheckDuplicate = true, Labels = OpenLabels(owner) }, ct));
        if (!await OnNetworkAsync(container, network, ct))
        {
            try { await _api.PostAsync($"/networks/{Escaped(network)}/connect", new { Container = container }, ct); }
            // Another launch, or an earlier attempt, connected it first.
            catch (DockerApiException)
            {
                if (!await OnNetworkAsync(container, network, ct)) throw;
            }
        }
        // The container was made with no nameserver, which HostConfig fixes; root, who owns the file, writes one for as long as it has the route.
        await SetNameServerAsync(container, await GatewayNameServerAsync(network, ct), ct);
    }

    async Task IDirectRouteEngine.CloseAsync(ExecOwner owner, CancellationToken ct)
    {
        var container = ContainerOf(owner);
        var attached = new List<string>();
        foreach (var network in new[] { OpenNetworkName(owner), SharedOpenNetworkName })
            if (await OnNetworkAsync(container, network, ct)) attached.Add(network);
        if (attached.Count == 0) return;
        // What the container was made with: nothing when its HostConfig has a nameserver, else the engine's own for its network.
        await SetNameServerAsync(container, await UsesEngineDnsAsync(container, ct) ? await GatewayNameServerAsync(container, ct) : NameServers(dns: false)[0], ct);
        foreach (var network in attached)
            await _api.PostAsync($"/networks/{Escaped(network)}/disconnect", new { Container = container }, ct);
    }

    async Task<bool> IDirectRouteEngine.HasAsync(ExecOwner owner, CancellationToken ct)
        => await OnNetworkAsync(ContainerOf(owner), OpenNetworkName(owner), ct) || await OnNetworkAsync(ContainerOf(owner), SharedOpenNetworkName, ct);

    async Task<IReadOnlyList<DirectRoute>> IDirectRouteEngine.ListAsync(CancellationToken ct)
    {
        var routes = new HashSet<DirectRoute>();
        foreach (var name in await OpenNetworksAsync(ct))
        {
            var network = await _api.GetAsync($"/networks/{Escaped(name)}", ct, HttpStatusCode.NotFound);
            foreach (var attached in (network?["Containers"] as JsonObject)?.Select(c => c.Value?["Name"]?.GetValue<string>()?.TrimStart('/')) ?? [])
            {
                if (attached == ChatName) routes.Add(new DirectRoute(Guid.Empty, Chat: true));
                else if (RunNames.TryParseRun(attached, out var run))
                    routes.Add(new DirectRoute(run, Chat: false));
            }
        }
        return routes.ToList();
    }

    // The networks of role open this instance made, those of one owner each and the old shared one.
    private async Task<List<string>> OpenNetworksAsync(CancellationToken ct)
    {
        var filter = DockerApiClient.LabelFilter(RunNames.SelectorPairs(_options.Instance, RunPaths.OpenRole));
        return ((await _api.GetAsync($"/networks?filters={filter}", ct))?.AsArray() ?? [])
            .Select(n => n?["Name"]?.GetValue<string>()).OfType<string>().ToList();
    }

    /// <summary>
    /// Where a container on the open network resolves names: Podman's DNS answers on the network's gateway; Docker's resolver is in
    /// every container on a network of its own, at 127.0.0.11.
    /// </summary>
    private async Task<string> GatewayNameServerAsync(string network, CancellationToken ct)
    {
        if (!(_podman ?? await DetectPodmanAsync(ct))) return "127.0.0.11";
        var inspected = await _api.GetAsync($"/networks/{Escaped(network)}", ct);
        return inspected?["IPAM"]?["Config"]?.AsArray().Select(c => c?["Gateway"]?.GetValue<string>()).FirstOrDefault(g => !string.IsNullOrEmpty(g))
            ?? throw new InvalidOperationException($"the network {network} has no gateway address, which is where names are resolved on it");
    }

    // Root owns the file and needs no capability to write it; a failed write is reported, since the redirect's status is the script's.
    private async Task SetNameServerAsync(string container, string nameServer, CancellationToken ct)
    {
        const string script = "printf 'nameserver %s\\n' \"$1\" > /etc/resolv.conf";
        using var exec = await DockerExec.OpenAsync(
            _api, container, IldScript("/bin/sh", script, nameServer), stdin: false, tty: false, ExitStatusTimeout, ct, user: "0", RootEnvironment);
        var output = new StreamReader(exec.Stdout).ReadToEndAsync(ct);
        var error = new StreamReader(exec.Stderr!).ReadToEndAsync(ct);
        var status = await exec.Status;
        await Task.WhenAll(output, error);
        if (status != 0)
            throw new InvalidOperationException($"could not set the nameserver of {container}: {(await error).Trim()}");
    }

    // -- Shutdown ----------------------------------------------------------------

    /// <summary>
    /// What ILD puts away when it stops, after the drain has parked its runs. The chat container and any sign-in container
    /// are removed: what chats keep is in their volume, and the next chat makes the container from the runner image as
    /// it is then. Each run's container is stopped, not removed, so nothing runs while ILD is down while a parked run,
    /// its checkout and its agent session wait in it; ILD starts it again when the run next needs it.
    /// </summary>
    public override async Task ShutdownAsync(CancellationToken ct)
    {
        var work = new List<Task> { RemoveContainerAsync(ChatName, "the chat container", ct) };
        work.Add(RemoveOpenSideEnvironmentsAsync(name =>
            RemoveContainerAsync(name, name.StartsWith(RunNames.InstallerPrefix, StringComparison.Ordinal) ? "a toolchain installer" : "a sign-in container", ct)));
        try
        {
            var filter = DockerApiClient.LabelFilter(RunNames.SelectorPairs(_options.Instance));
            foreach (var listed in (await _api.GetAsync($"/containers/json?filters={filter}", ct))?.AsArray() ?? [])
                if (listed?["Labels"]?[RunPaths.RunLabel]?.GetValue<string>() is { } run && Guid.TryParseExact(run, "N", out var owner))
                    work.Add(StopRunAsync(owner, ct));
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or SocketException or OperationCanceledException or JsonException)
        {
            Logger?.LogWarning(ex, "Could not list the containers of the runs to stop them; they keep running until ILD next needs them");
        }
        await Task.WhenAll(work);
    }

    private async Task StopRunAsync(Guid owner, CancellationToken ct)
    {
        try
        {
            await _api.PostAsync($"/containers/{Escaped(RunNames.Run(owner))}/stop?t=2", null, ct, HttpStatusCode.NotModified, HttpStatusCode.NotFound);
            _addresses.TryRemove(owner, out _);
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or SocketException or OperationCanceledException)
        {
            Logger?.LogWarning(ex, "Could not stop the container of run {Run}", owner);
        }
    }

    private async Task RemoveContainerAsync(string name, string subject, CancellationToken ct)
    {
        try
        {
            await IgnoreNotFoundAsync(() => _api.SendAsync(HttpMethod.Delete, $"/containers/{Escaped(name)}?force=true", null, ct));
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or SocketException or OperationCanceledException)
        {
            Logger?.LogWarning(ex, "Could not remove {Subject} {Name}; it is replaced when ILD next needs it", subject, name);
        }
    }

    // -- Chats -------------------------------------------------------------------

    protected override TimeSpan ChatIdleTimeout => _options.ChatIdleTimeout;

    protected override IChatEngine ChatEngine => this;

    Task IChatEngine.RemoveAsync(CancellationToken ct) => RemoveContainerAsync(ChatName, "the chat container", ct);

    async Task<bool> IChatEngine.IsOutdatedAsync(CancellationToken ct)
    {
        if (!_options.Toolchains) return false;
        var container = await _api.GetAsync($"/containers/{Escaped(ChatName)}/json", ct, HttpStatusCode.NotFound);
        if (container is null || await ChatUserToolsAsync(ct) is not { Certain: true, Present: var tools }) return false;
        return (container["Config"]?["Labels"]?[ChatUserToolsKey]?.GetValue<string>() ?? "") != ChatUserToolsStamp(tools);
    }

    string IChatEngine.Name => ChatName;

    Task<bool> IChatEngine.IsUpAsync(CancellationToken ct) => ChatContainerRunningAsync(ct);

    Task<bool> IChatEngine.ExistsAsync(CancellationToken ct) => RunExistsAsync(new ExecOwner(Guid.Empty, Chat: true), ct);

    /// <summary>The chat container, its volume and its network: one of each for the instance, kept running.</summary>
    internal string ChatName => RunNames.Chat(_options.Instance);

    public override bool HostsChats => true;

    // No run label: the sweep, which deletes what a run left, never takes the chat container for one.
    private Dictionary<string, string> ChatLabels() => RunNames.Labels(_options.Instance, RunPaths.ChatRole);

    // The chat container is made and started; a stopped one is replaced, and what it held is in the volume.
    async Task IChatEngine.MakeAsync(CancellationToken ct)
    {
        await TolerateConflictAsync(() => _api.PostAsync("/volumes/create", new { Name = ChatName, Labels = ChatLabels() }, ct));
        if (_options.Toolchains)
            foreach (var zone in ChatToolZones)
                await ToolchainEngine.PrepareZoneAsync(zone, ct);
        await RemoveNetworkOutsidePoolAsync(ChatName, "the chat container", ct);
        await TolerateConflictAsync(() => CreateInternalNetworkAsync(ChatName, ChatLabels(), ct));
        await IgnoreNotFoundAsync(() => _api.SendAsync(HttpMethod.Delete, $"/containers/{Escaped(ChatName)}?force=true", null, ct));
        var ild = await IldAddressAsync(ChatName, "the chat container", ct);
        var tools = (await ChatUserToolsAsync(ct)).Present;
        await CreateChatContainerAsync(ild, tools, ct);
        await _api.PostAsync($"/containers/{Escaped(ChatName)}/start", null, ct, HttpStatusCode.NotModified);
        await WaitReadyAsync(ChatName, "the chats", ct);
    }

    private async Task<bool> ChatContainerRunningAsync(CancellationToken ct)
    {
        var container = await _api.GetAsync($"/containers/{Escaped(ChatName)}/json", ct, HttpStatusCode.NotFound);
        return container?["State"]?["Running"]?.GetValue<bool>() == true && InPool(AddressIn(container, ChatName))
            && ChatSpecStamp.IsCurrent(container["Config"]?["Labels"]?[ChatSpecStamp.Key]?.GetValue<string>(), await ChatSpecAsync(ct));
    }

    private string? _chatSpec;

    /// <summary>
    /// What the chat container is made from: the runner image's id, so a rebuilt or pulled image under the same name
    /// counts, and the settings it is given. A chat container made from anything else is replaced, since the chat
    /// container is long-lived and nothing else would ever bring it up to date. Read once per ILD process.
    /// </summary>
    private async Task<string> ChatSpecAsync(CancellationToken ct)
    {
        if (_chatSpec is { } known) return known;
        // The image's name is the path: Docker and Podman both take one with slashes there.
        var image = await _api.GetAsync($"/images/{_options.RunnerImage}/json", ct, HttpStatusCode.NotFound);
        string[] parts =
        [
            image?["Id"]?.GetValue<string>() ?? "", _options.RunnerImage, _options.IldHost, _options.ToolsVolume,
            _options.Toolchains ? "tool-zones" : "no-tools", "no-dns",
            .. _options.GitIdentity.Concat(_options.AgentTelemetry).OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value}"),
        ];
        return _chatSpec = ChatSpecStamp.Of(string.Join('\n', parts));
    }

    /// <summary>Removes a chat container made from another runner image or other settings, so it is not left running until the next chat.</summary>
    internal async Task RetireStaleChatContainerAsync(CancellationToken ct)
    {
        var container = await _api.GetAsync($"/containers/{Escaped(ChatName)}/json", ct, HttpStatusCode.NotFound);
        if (container is null) return;
        var address = AddressIn(container, ChatName);
        if (ChatSpecStamp.IsCurrent(container["Config"]?["Labels"]?[ChatSpecStamp.Key]?.GetValue<string>(), await ChatSpecAsync(ct)) && (address is null || InPool(address))) return;
        Logger?.LogInformation("Replacing the chat container: the runner image, ILD's settings or the subnet pool changed since it was made");
        await RemoveContainerAsync(ChatName, "the chat container", ct);
    }

    private string[] IldHosts(string ildAddress)
        => RunFacingHost(_options.IldHost) == _options.IldHost
            ? [$"{_options.IldHost}:{ildAddress}"]
            : [$"{_options.IldHost}:{ildAddress}", $"{RunFacingHost(_options.IldHost)}:{ildAddress}"];

    // Names are resolved only by ILD's egress proxy: ILD's own name comes from ExtraHosts, and the nameserver is nothing, so an
    // engine that forwards DNS out of an internal network has nowhere to forward to.
    private static string[] NameServers(bool dns) => dns ? [] : ["127.0.0.1"];

    private async Task CreateChatContainerAsync(string ildAddress, IReadOnlyList<RunUserTool> tools, CancellationToken ct)
    {
        // The same settings as a run's container, but no memory or CPU limit, as chats had in ILD's own container.
        var body = ContainerBody(
            env: _options.GitIdentity.Concat(_options.AgentTelemetry).Select(e => $"{e.Key}={e.Value}"),
            labels: new Dictionary<string, string>(ChatLabels()) { [ChatSpecStamp.Key] = await ChatSpecAsync(ct), [ChatUserToolsKey] = ChatUserToolsStamp(tools) },
            // Every chat shares this container, so it mounts the agents and the shared toolchains, never a repository's own tools.
            binds: new[] { $"{ChatName}:{RunPaths.ChatsRoot}:rw" }.Concat(ToolBinds(_options.Toolchains ? [.. ChatToolZones, .. tools.Select(t => t.Mount)] : [])),
            workingDirectory: RunPaths.ChatsRoot,
            placement: new Placement(ChatName, ildAddress, Dns: false, await StateOwnerOptionAsync(ct)));
        // Made by another request a moment ago, when it is there already: started by the caller.
        await PostCreateAsync(ChatName, body, tolerateConflict: true, ct);
    }

    // -- Provider sign-in --------------------------------------------------------

    // No run label: the sweep, which deletes what a run left, never takes it for a run's.
    private Dictionary<string, string> SignInLabels() => RunNames.Labels(_options.Instance, RunPaths.SignInRole);

    // The engine's default network, for the OAuth flow; no volume of a run or chat. A CLI opened to change its settings
    // calls its model through the gateway, so it has a network of its own that reaches ILD: an internal one, as a run's,
    // unless the network mode is Off.
    protected override async Task StartSignInAsync(string name, Guid id, RunToolEnvironment? tools, SignInSetup? setup, CancellationToken ct)
    {
        Placement? placement = null;
        var direct = setup?.Mode == ILD.Data.Enums.NetworkMode.Off;
        string? ild = null;
        if (setup is not null)
        {
            await CreateInternalNetworkAsync(name, SignInLabels(), ct);
            ild = await IldAddressAsync(name, "the provider's CLI", ct);
            if (!direct) placement = new Placement(name, ild, Dns: false);
        }
        var env = new[] { $"HOME={SignInHome}" }.Concat(_options.AgentTelemetry.Select(e => $"{e.Key}={e.Value}")).Concat(tools?.For(SignInHome) ?? []);
        var body = ContainerBody(env, SignInLabels(), ToolBinds(tools?.Zones ?? []), placement: placement);
        if (direct) ((Dictionary<string, object>)((Dictionary<string, object>)body)["HostConfig"])["ExtraHosts"] = IldHosts(ild!);
        await PostCreateAsync(name, body, tolerateConflict: false, ct);
        await _api.PostAsync($"/containers/{Escaped(name)}/start", null, ct, HttpStatusCode.NotModified);
        if (direct) await _api.PostAsync($"/networks/{Escaped(name)}/connect", new { Container = name }, ct);
        await WaitRunningAsync(name, ct);
    }

    // -- Preview -----------------------------------------------------------------

    protected override async Task<string> RunAddressAsync(Guid owner, CancellationToken ct)
    {
        if (!_addresses.TryGetValue(owner, out var address))
        {
            var container = await _api.GetAsync($"/containers/{Escaped(RunNames.Run(owner))}/json", ct);
            address = AddressIn(container, RunNames.Run(owner)) ?? throw new InvalidOperationException($"the container of run {owner:N} has no address yet");
            _addresses[owner] = address;
        }
        return address;
    }

    // -- Sweep -------------------------------------------------------------------

    protected override bool IsEngineFailure(Exception ex) => ex is DockerApiException or HttpRequestException or IOException;

    protected override bool IsOpenRoute(string location) => location.StartsWith(SharedOpenNetworkName, StringComparison.Ordinal);

    protected override async Task<SweepFacts> FindLeftoverFactsAsync(CancellationToken ct)
    {
        var filter = DockerApiClient.LabelFilter(RunNames.SelectorPairs(_options.Instance));
        var runs = new List<string>();
        void Collect(JsonNode? items, Func<JsonNode, JsonNode?> labelsOf)
        {
            foreach (var item in items?.AsArray() ?? [])
                if (item is not null && labelsOf(item)?[RunPaths.RunLabel]?.GetValue<string>() is { } run)
                    runs.Add(run);
        }

        var containers = await _api.GetAsync($"/containers/json?all=true&filters={filter}", ct);
        Collect(containers, c => c["Labels"]);
        Collect((await _api.GetAsync($"/volumes?filters={filter}", ct))?["Volumes"], v => v["Labels"]);
        var networks = await _api.GetAsync($"/networks?filters={filter}", ct);
        Collect(networks, n => n["Labels"]);

        // Sign-in and installer containers carry no run label; an installer's network is removed with it, and one whose container is gone, or never came, is found by its role.
        var sideEnvironments = new List<SideEnvironmentFact>();
        foreach (var listed in containers?.AsArray() ?? [])
            if (listed?["Names"]?.AsArray().FirstOrDefault()?.GetValue<string>()?.TrimStart('/') is { } name)
                sideEnvironments.Add(new SideEnvironmentFact(name, listed["Labels"]?[RunPaths.RoleLabel]?.GetValue<string>()));
        foreach (var listed in networks?.AsArray() ?? [])
            if (listed?["Name"]?.GetValue<string>() is { } network)
                sideEnvironments.Add(new SideEnvironmentFact(network, listed["Labels"]?[RunPaths.RoleLabel]?.GetValue<string>()));

        // An open network is unused once nothing is on it (the old shared one too), and made again by the next launch in mode Off.
        var openRoutes = new List<OpenRouteFact>();
        foreach (var listed in networks?.AsArray() ?? [])
            if (listed?["Labels"]?[RunPaths.RoleLabel]?.GetValue<string>() == RunPaths.OpenRole && listed["Name"]?.GetValue<string>() is { } openName)
                openRoutes.Add(new OpenRouteFact(
                    openName, ((await _api.GetAsync($"/networks/{Escaped(openName)}", ct, HttpStatusCode.NotFound))?["Containers"] as JsonObject)?.Count is null or 0));
        return new SweepFacts(runs, sideEnvironments, openRoutes);
    }

    protected override async Task<bool> RemoveSideEnvironmentAsync(string name, CancellationToken ct)
    {
        await IgnoreNotFoundAsync(() => _api.SendAsync(HttpMethod.Delete, $"/containers/{Escaped(name)}?force=true&v=true", null, ct));
        // A sign-in has one only when its CLI was opened to change settings; removing what is not there does nothing.
        await RemoveNetworkAsync(Escaped(name), ct);
        return true;
    }

    protected override Task DeleteOpenRouteAsync(string name, CancellationToken ct)
        => IgnoreNotFoundAsync(() => _api.SendAsync(HttpMethod.Delete, $"/networks/{Escaped(name)}", null, ct));

    // -- Socket ------------------------------------------------------------------

    public override async Task CheckAsync(CancellationToken ct = default)
    {
        if (await WarningAsync(ct) is { } warning)
            Logger?.LogWarning("{Warning}", warning);
        await ReconnectToRunsAsync(ct);
        try
        {
            await RetireStaleChatContainerAsync(ct);
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or SocketException)
        {
            Logger?.LogWarning(ex, "Could not check the chat container; it is checked again when a chat next needs it");
        }
    }

    /// <summary>
    /// Puts ILD on a network at the address the run has for it. A network from before networks got subnets has none ILD may choose an address in,
    /// and the engine refuses; ILD is then connected at an address of the engine's choosing, which the run does not know.
    /// </summary>
    private async Task ConnectIldAsync(string network, string subject, string ild, string? address, CancellationToken ct)
    {
        if (address is not null)
        {
            try
            {
                await _api.PostAsync($"/networks/{Escaped(network)}/connect", new { Container = ild, EndpointConfig = new { IPAMConfig = new { IPv4Address = address } } }, ct);
                Logger?.LogInformation("Reconnected ILD to the network of {Subject} at {Address}", subject, address);
                return;
            }
            catch (DockerApiException ex)
            {
                Logger?.LogWarning("The engine refused to put ILD back on the network of {Subject} at {Address}, so ILD is connected at another address and the container cannot reach ILD until its container is removed and made again: {Reason}",
                    subject, address, ex.Message);
            }
        }

        await _api.PostAsync($"/networks/{Escaped(network)}/connect", new { Container = ild }, ct);
        if (address is null) Logger?.LogInformation("Reconnected ILD to the network of {Subject} at a new address", subject);
    }

    /// <summary>
    /// Puts ILD's own container back on the network of every run of this instance, a stopped one included, and of the chat container,
    /// at the address each was given for ILD. A container that is recreated (an upgrade, <c>docker compose up</c>)
    /// starts on none of them, and without this the runs and chats it left could reach neither the model gateway nor
    /// the MCP endpoint, and their previews could not be reached. A restarted container keeps its networks, but not
    /// always its address on them: where that changed, ILD leaves the network and joins it again at the address the run has.
    /// </summary>
    internal async Task ReconnectToRunsAsync(CancellationToken ct)
    {
        if (_options.IldContainer is not { } ild) return;
        try
        {
            var self = await _api.GetAsync($"/containers/{Escaped(ild)}/json", ct, HttpStatusCode.NotFound);
            if (self is null) return;
            var filter = DockerApiClient.LabelFilter(RunNames.SelectorPairs(_options.Instance));
            var networks = new List<(string Network, string Subject)>();
            foreach (var listed in (await _api.GetAsync($"/containers/json?all=true&filters={filter}", ct))?.AsArray() ?? [])
            {
                if (listed?["Labels"]?[RunPaths.RunLabel]?.GetValue<string>() is { } run && Guid.TryParseExact(run, "N", out var owner))
                    networks.Add((RunNames.Run(owner), $"run {owner:N}"));
                else if (listed?["Labels"]?[RunPaths.RoleLabel]?.GetValue<string>() == RunPaths.ChatRole)
                    networks.Add((ChatName, "the chat container"));
            }

            foreach (var (network, subject) in networks)
            {
                var container = await _api.GetAsync($"/containers/{Escaped(network)}/json", ct, HttpStatusCode.NotFound);
                var prefix = $"{_options.IldHost}:";
                var address = container?["HostConfig"]?["ExtraHosts"]?.AsArray()
                    .Select(h => h?.GetValue<string>())
                    .FirstOrDefault(h => h?.StartsWith(prefix, StringComparison.Ordinal) == true)?[prefix.Length..];
                var current = AddressIn(self, network);
                if (current is not null && (address is null || current == address)) continue;
                try
                {
                    // Podman gives a restarted container a new address on a network it was connected to without a fixed one.
                    if (current is not null)
                        await _api.PostAsync($"/networks/{Escaped(network)}/disconnect", new { Container = ild, Force = true }, ct);
                    await ConnectIldAsync(network, subject, ild, address, ct);
                }
                catch (DockerApiException ex)
                {
                    Logger?.LogWarning("Could not put ILD back on the network of {Subject} at {Address}; it cannot reach ILD until it is retried: {Reason}",
                        subject, address, ex.Message);
                }
            }
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or SocketException)
        {
            Logger?.LogWarning(ex, "Could not put ILD back on the networks of its runs and chats at {Socket}", _options.Socket);
        }
    }

    /// <summary>
    /// Says so when ILD cannot reach the engine, since no run can start then, and when the socket is rootful: whoever
    /// holds it controls every container on the host, which is root there. Asks Podman's own info first, then Docker's;
    /// says nothing about rootless when the engine answers but neither tells.
    /// </summary>
    public override async Task<string?> WarningAsync(CancellationToken ct = default)
    {
        // A socket that stalls must not hold the settings page for the HTTP client's own five minutes.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_options.WarningTimeout);
        try
        {
            var rootless = await IsRootlessAsync(limit.Token);
            if (rootless != false) return null;
            return $"The container engine at {_options.Socket} is not rootless, so whoever holds that socket is root on this machine. Use rootless Podman (or rootless Docker) for runs.";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is HttpRequestException or IOException or SocketException or OperationCanceledException))
        {
            var reason = ex is OperationCanceledException ? "it did not answer within five seconds" : ReasonOf(ex);
            return $"ILD cannot reach the container engine at {_options.Socket} ({reason}), so no run can start. Check that the engine's socket is mounted there and that ILD's user can open it.";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is DockerApiException or System.Text.Json.JsonException))
        {
            Logger?.LogInformation("Could not ask the container engine at {Socket} whether it is rootless ({Reason}); not warning", _options.Socket, ex.Message);
            return null;
        }
    }

    // What the socket said: "Permission denied", not the HTTP client's "Permission denied (docker:80)".
    private static string ReasonOf(Exception ex)
    {
        for (var inner = ex; inner is not null; inner = inner.InnerException)
            if (inner is SocketException socket)
                return socket.Message;
        return ex.Message;
    }

    private async Task<bool?> IsRootlessAsync(CancellationToken ct)
    {
        var (_, podman) = await _api.InfoAsync(libpod: true, ct);
        if (podman?["host"]?["security"]?["rootless"] is JsonValue flag && flag.TryGetValue<bool>(out var rootless))
            return rootless;

        var (_, docker) = await _api.InfoAsync(libpod: false, ct);
        if (docker?["SecurityOptions"] is JsonArray options)
            return options.Any(o => o?.GetValue<string>() == "name=rootless");
        return null;
    }

    public void Dispose()
    {
        _api.Dispose();
    }
}
