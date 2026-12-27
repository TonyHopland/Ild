using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Core.Services.RunHosts.Tools;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.RunHosts.Kubernetes;

/// <summary>
/// The run host that puts each loop run in a pod of its own, with a volume of its own. The run's ConfigMap owns the pod,
/// the volume claim and the network policy. A run is taken down pod first: the policies go only once the pod is gone.
/// </summary>
public sealed class KubernetesRunHost : ExecRunHost, IDirectRouteEngine, IChatEngine
{
    public const string RunLeftoverKind = "kubernetes-run";

    private readonly IKubernetes _client;
    private readonly KubernetesRunHostOptions _options;
    private readonly string _namespace;
    private readonly KubernetesManifests _manifests;
    private readonly ConcurrentDictionary<Guid, string> _podAddresses = new();

    // One replacement of an ended run pod at a time, so concurrent commands on a dead pod make it once.
    private readonly SemaphoreSlim _runPodGate = new(1, 1);

    public KubernetesRunHost(
        IKubernetes client, KubernetesRunHostOptions options, string namespaceName, IProcessRunner runner, ILogger? logger = null)
        : base(runner, logger)
    {
        _client = client;
        _options = options;
        _namespace = namespaceName;
        _manifests = new KubernetesManifests(options, namespaceName);
    }

    /// <summary>How often a starting pod is looked at.</summary>
    internal TimeSpan ReadyPollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How ILD's name in <c>ILD_API_URL</c> is resolved for a pod that has no DNS of its own.</summary>
    internal Func<string, CancellationToken, Task<System.Net.IPAddress[]>> ResolveIld { get; init; } = (host, ct) => System.Net.Dns.GetHostAddressesAsync(host, ct);

    /// <summary>The first nameserver that is not a loopback one in ILD's own resolver configuration, which is the cluster's DNS; null when it has none. Replaced in tests.</summary>
    internal Func<string?> ClusterNameServer { get; init; } = () =>
    {
        try
        {
            return File.ReadLines("/etc/resolv.conf")
                .Select(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .Where(p => p.Length >= 2 && p[0] == "nameserver" && System.Net.IPAddress.TryParse(p[1], out var ip) && !System.Net.IPAddress.IsLoopback(ip))
                .Select(p => p[1])
                .FirstOrDefault();
        }
        catch (IOException) { return null; }
    };

    private string? _nameServer;
    private bool _nameServerKnown;

    // What a run's or chat's pod is given for DNS: read once, since a pod made with another is replaced as stale.
    private string? NameServer()
    {
        if (!_nameServerKnown) { _nameServer = ClusterNameServer(); _nameServerKnown = true; }
        return _nameServer;
    }

    public override RunHostKind Kind => RunHostKind.Kubernetes;

    public override string LeftoverKind => RunLeftoverKind;

    public override TimeSpan SweepInterval => _options.SweepInterval;

    protected override string Noun => "pod";

    public override bool HostsChats => true;

    protected override bool UsesToolStore => _options.UsesToolStore;

    protected override string IldUrl => RunFacingUrl(_options.IldUrl);

    protected override int EgressProxyPort => _options.EgressProxyPort;

    // -- Lifecycle ---------------------------------------------------------------

    protected override string RunEnvironmentName(Guid run) => RunNames.Run(run);

    protected override Task<bool> IsRunReadyAsync(Guid run, CancellationToken ct) => IsHealthyAsync(run, ct);

    protected override async Task<Func<Task>> MakeRunAsync(RunEnvironmentRequest request, RunToolEnvironment? tools, CancellationToken ct)
    {
        var owner = request.OwnerId;
        var (ownerObject, madeOwner) = await CreateOwnerAsync(request, ct);
        try
        {
            // A pod that ended (evicted, its node shut down) is replaced from the manifest as it is now, on the claim it had.
            await RemoveEndedRunPodAsync(owner, ct);
            var reference = KubernetesManifests.OwnerReference(ownerObject);
            await CreateIfMissingAsync(() => _client.CoreV1.CreateNamespacedPersistentVolumeClaimAsync(_manifests.Claim(owner, reference), _namespace, cancellationToken: ct));
            await CreateIfMissingAsync(() => _client.NetworkingV1.CreateNamespacedNetworkPolicyAsync(_manifests.Policy(owner, reference, request.Dns), _namespace, cancellationToken: ct));
            var ildAddress = request.Dns && RunFacingHost(new Uri(_options.IldUrl).Host) == new Uri(_options.IldUrl).Host ? null : await IldAddressAsync(ct);
            await CreateIfMissingAsync(() => _client.CoreV1.CreateNamespacedPodAsync(_manifests.Pod(owner, reference, tools, ildAddress, request.Dns, NameServer()), _namespace, cancellationToken: ct));
            var pod = await WaitReadyAsync(RunNames.Run(owner), $"run {owner:N}", ct);
            _podAddresses[owner] = pod.Status.PodIP;
        }
        catch
        {
            await UndoAsync();
            throw;
        }

        return UndoAsync;

        // Only what this call made: a run that already had its objects keeps its volume through a failed retry.
        Task UndoAsync() => madeOwner ? DeleteOwnerQuietlyAsync(owner) : Task.CompletedTask;
    }

    protected override async Task RemoveRunAsync(Guid run, CancellationToken ct)
    {
        _podAddresses.TryRemove(run, out _);
        if (!await TearDownRunAsync(run, ct))
            Logger?.LogWarning("The pod of run {Run} is still there; its NetworkPolicies stay until it is gone and the next sweep tries again", run);
    }

    /// <summary>
    /// Takes a run's objects down in the one order that never leaves a pod without its policy: the pod first, and only once it is
    /// gone the owner, the policies and the claim. False, with the policies left in place, when the pod cannot be removed.
    /// </summary>
    private async Task<bool> TearDownRunAsync(Guid owner, CancellationToken ct)
    {
        var name = RunNames.Run(owner);
        if (!await RemovePodAsync(name, ct)) return false;
        var options = new V1DeleteOptions { PropagationPolicy = "Background" };
        // The owner takes whatever carries a reference to it; each is also deleted by name for a leftover whose owner is already gone.
        await IgnoreNotFoundAsync(() => _client.CoreV1.DeleteNamespacedConfigMapAsync(name, _namespace, options, cancellationToken: ct));
        await IgnoreNotFoundAsync(() => _client.NetworkingV1.DeleteNamespacedNetworkPolicyAsync(name, _namespace, options, cancellationToken: ct));
        await IgnoreNotFoundAsync(() => _client.NetworkingV1.DeleteNamespacedNetworkPolicyAsync(RunNames.OpenPolicy(name), _namespace, options, cancellationToken: ct));
        await IgnoreNotFoundAsync(() => _client.CoreV1.DeleteNamespacedPersistentVolumeClaimAsync(name, _namespace, options, cancellationToken: ct));
        return true;
    }

    /// <summary>
    /// Deletes a pod with the grace period it asks for and waits until it is gone; a pod still there after the ready timeout (a node
    /// that never confirms) is deleted with a grace period of 0 and waited for once more. False when it is still there.
    /// </summary>
    private async Task<bool> RemovePodAsync(string name, CancellationToken ct)
    {
        await IgnoreNotFoundAsync(() => _client.CoreV1.DeleteNamespacedPodAsync(name, _namespace, cancellationToken: ct));
        if (await WaitPodGoneAsync(name, ct)) return true;
        Logger?.LogWarning("The pod {Name} is still there after {Seconds:0} s; deleting it with a grace period of 0", name, _options.ReadyTimeout.TotalSeconds);
        await IgnoreNotFoundAsync(() => _client.CoreV1.DeleteNamespacedPodAsync(name, _namespace, new V1DeleteOptions { GracePeriodSeconds = 0 }, cancellationToken: ct));
        return await WaitPodGoneAsync(name, ct);
    }

    protected override Task<bool> IsRunningAsync(Guid owner, CancellationToken ct) => IsHealthyAsync(owner, ct);

    private async Task<bool> IsHealthyAsync(Guid owner, CancellationToken ct)
    {
        try
        {
            var pod = await _client.CoreV1.ReadNamespacedPodAsync(RunNames.Run(owner), _namespace, cancellationToken: ct);
            if (!IsReady(pod)) return false;
            _podAddresses[owner] = pod.Status.PodIP;
            return true;
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    private async Task<(V1ConfigMap Owner, bool Made)> CreateOwnerAsync(RunEnvironmentRequest request, CancellationToken ct)
    {
        var owner = request.OwnerId;
        try
        {
            return (await _client.CoreV1.CreateNamespacedConfigMapAsync(_manifests.Owner(owner, request), _namespace, cancellationToken: ct), true);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict)
        {
            var existing = await _client.CoreV1.ReadNamespacedConfigMapAsync(RunNames.Run(owner), _namespace, cancellationToken: ct);
            if (KubernetesManifests.RequestOf(owner, existing) is null)
            {
                try
                {
                    existing = await _client.CoreV1.PatchNamespacedConfigMapAsync(KubernetesManifests.RequestPatch(request), RunNames.Run(owner), _namespace, cancellationToken: ct);
                }
                catch (HttpOperationException patchFailure)
                {
                    Logger?.LogWarning(patchFailure, "Could not record what run {Run} was made from (ILD's Role needs the patch verb on configmaps); a lost pod of it cannot be made again", owner);
                }
            }
            return (existing, false);
        }
    }

    /// <summary>Deletes the pod when it has ended or is going away, and waits until it is gone, so a new one can take its name.</summary>
    private async Task RemoveEndedRunPodAsync(Guid owner, CancellationToken ct)
    {
        var name = RunNames.Run(owner);
        var pod = await ReadPodOrNullAsync(name, ct);
        if (pod is null || pod.Metadata.DeletionTimestamp is null && pod.Status?.Phase is not ("Failed" or "Succeeded")) return;
        Remember(owner, TerminationOf(pod));
        await DeletePodAndWaitAsync(name, ct);
    }

    protected override async Task<RunState> ReadRunStateAsync(Guid run, CancellationToken ct)
    {
        var pod = await ReadPodOrNullAsync(RunNames.Run(run), ct);
        return pod is null ? new RunState(Found: false, Ended: null) : new RunState(Found: true, TerminationOf(pod));
    }

    /// <summary>Why the pod's container ended, from its status; null for a pod whose container has not.</summary>
    internal static RunTermination? TerminationOf(V1Pod pod)
    {
        var terminated = (pod.Status?.ContainerStatuses ?? [])
            .SelectMany(c => new[] { c.State?.Terminated, c.LastState?.Terminated })
            .OfType<V1ContainerStateTerminated>()
            .ToList();
        var endedAt = terminated.Select(t => t.FinishedAt).Where(at => at is not null).Max();
        DateTimeOffset? ended = endedAt is { } at ? new DateTimeOffset(at, TimeSpan.Zero) : null;

        if (terminated.FirstOrDefault(t => t.Reason == "OOMKilled") is { } killed)
            return new RunTermination(RunTerminationKind.OutOfMemory, MemoryLimitOf(pod), EndedAt: killed.FinishedAt is { } finished ? new DateTimeOffset(finished, TimeSpan.Zero) : ended);
        var detail = pod.Status?.Message;
        if (pod.Status?.Reason == "Evicted") return new RunTermination(RunTerminationKind.Evicted, Detail: detail, EndedAt: ended);
        if (pod.Status?.Reason == "NodeLost") return new RunTermination(RunTerminationKind.NodeLost, Detail: detail, EndedAt: ended);
        if (pod.Metadata?.DeletionTimestamp is { } deleted) return new RunTermination(RunTerminationKind.Deleted, EndedAt: new DateTimeOffset(deleted, TimeSpan.Zero));
        if (terminated.FirstOrDefault() is { } other)
            return new RunTermination(RunTerminationKind.Other, Detail: $"{(string.IsNullOrEmpty(other.Reason) ? "terminated" : other.Reason)}, exit code {other.ExitCode}", EndedAt: ended);
        return null;
    }

    private static long? MemoryLimitOf(V1Pod pod)
        => pod.Spec?.Containers?
            .Select(c => c.Resources?.Limits is { } limits && limits.TryGetValue("memory", out var memory) ? (long?)memory.ToInt64() : null)
            .FirstOrDefault(limit => limit is not null);

    private async Task DeletePodAndWaitAsync(string name, CancellationToken ct)
    {
        // Also when it is already terminating: on a lost node the kubelet never confirms the delete, and only a grace period of 0 removes the pod.
        await IgnoreNotFoundAsync(() => _client.CoreV1.DeleteNamespacedPodAsync(name, _namespace, new V1DeleteOptions { GracePeriodSeconds = 0 }, cancellationToken: ct));
        await WaitPodGoneOrThrowAsync(name, ct);
    }

    /// <summary>
    /// Makes an ended run pod again from its own record (labels, owner and spec, so it keeps the claim and the tool
    /// mounts it had), and waits until it is ready. False when the pod is not an ended one, which is not for this to mend.
    /// </summary>
    private async Task<bool> ReplaceEndedRunPodAsync(Guid owner, CancellationToken ct)
    {
        var name = RunNames.Run(owner);
        await _runPodGate.WaitAsync(ct);
        try
        {
            var pod = await ReadPodOrNullAsync(name, ct);
            if (pod is null) return false;
            if (IsReady(pod) && pod.Metadata.DeletionTimestamp is null) return true;
            if (pod.Metadata.DeletionTimestamp is null && pod.Status?.Phase is not ("Failed" or "Succeeded")) return false;

            Remember(owner, TerminationOf(pod));
            Logger?.LogInformation("The pod of run {Run} ended ({Why}); making it again on its volume", owner, WhyNotReady(pod));
            await DeletePodAndWaitAsync(name, ct);
            var fresh = new V1Pod
            {
                Metadata = new V1ObjectMeta
                {
                    Name = name,
                    NamespaceProperty = _namespace,
                    Labels = pod.Metadata.Labels,
                    Annotations = pod.Metadata.Annotations,
                    OwnerReferences = pod.Metadata.OwnerReferences,
                },
                Spec = pod.Spec,
            };
            fresh.Spec.NodeName = null;
            await CreateIfMissingAsync(() => _client.CoreV1.CreateNamespacedPodAsync(fresh, _namespace, cancellationToken: ct));
            var ready = await WaitReadyAsync(name, $"run {owner:N}", ct);
            _podAddresses[owner] = ready.Status.PodIP;
            return true;
        }
        finally
        {
            _runPodGate.Release();
        }
    }

    private static async Task CreateIfMissingAsync<T>(Func<Task<T>> create)
    {
        try { await create(); }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.Conflict) { }
    }

    private static async Task IgnoreNotFoundAsync<T>(Func<Task<T>> call)
    {
        try { await call(); }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound) { }
    }

    private async Task DeleteOwnerQuietlyAsync(Guid owner)
    {
        try { await RemoveRunAsync(owner, CancellationToken.None); }
        catch (Exception ex) { Logger?.LogWarning(ex, "Could not remove the objects of run {Run} after its pod failed to start; the next sweep removes them", owner); }
    }

    private static bool IsReady(V1Pod pod)
        => pod.Status?.Phase == "Running" && !string.IsNullOrEmpty(pod.Status.PodIP)
            && pod.Status.ContainerStatuses?.All(c => c.Ready) == true;

    private async Task<V1Pod> WaitReadyAsync(string name, string subject, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        while (true)
        {
            var pod = await _client.CoreV1.ReadNamespacedPodAsync(name, _namespace, cancellationToken: ct);
            if (IsReady(pod)) return pod;
            if (pod.Status?.Phase is "Failed" or "Succeeded")
                throw new InvalidOperationException($"the pod of {subject} ended before it was ready: {WhyNotReady(pod)}");
            if (started.Elapsed > _options.ReadyTimeout)
                throw new InvalidOperationException($"the pod of {subject} was not ready after {_options.ReadyTimeout.TotalSeconds:0} s: {WhyNotReady(pod)}");
            await Task.Delay(ReadyPollInterval, ct);
        }
    }

    private static string WhyNotReady(V1Pod pod)
    {
        var condition = pod.Status?.Conditions?.FirstOrDefault(c => c.Status == "False" && !string.IsNullOrEmpty(c.Message));
        return condition?.Message ?? pod.Status?.Reason ?? pod.Status?.Phase ?? "no status";
    }

    public override async Task CheckAsync(CancellationToken ct = default)
    {
        if (await WarningAsync(ct) is { } warning)
            Logger?.LogWarning("{Warning}", warning);
        await CheckStorageAsync(ct);
        try
        {
            await RetireStaleChatPodAsync(ct);
        }
        catch (Exception ex) when (ex is HttpOperationException or HttpRequestException)
        {
            Logger?.LogWarning(ex, "Could not check the chat pod; it is checked again when a chat next needs it");
        }
        if (_options.Toolchains && _options.ToolsClaim is null)
            Logger?.LogWarning(
                "{Claim} is not set, so runs get no toolchains or agents from the store and have only what the runner image {Image} has. " +
                "Set it to a ReadWriteMany claim for the store, or use a runner image of your own that has them, with {Toolchains}=off",
                KubernetesRunHostOptions.ToolsClaimSetting, _options.RunnerImage, RunHostOptions.ToolchainsSetting);
    }

    // -- Toolchains --------------------------------------------------------------

    protected override string ToolZoneName(RunToolMount zone) => $"{_options.ToolsClaim}/{zone.SubPath}";

    protected override TimeSpan? ToolRefresh => _options.ToolchainsRefresh;

    protected override int ToolMinReleaseAgeDays => _options.ToolchainsMinReleaseAgeDays;

    protected override TimeSpan? ToolUnused => _options.ToolchainsUnused;

    protected override async Task<IReadOnlySet<Guid>> RepositoriesInUseAsync(CancellationToken ct)
    {
        const string zones = "repo-tools/";
        var pods = await _client.CoreV1.ListNamespacedPodAsync(_namespace, labelSelector: $"{RunPaths.ManagedByLabel}={RunPaths.ManagedByValue}", cancellationToken: ct);
        return pods.Items
            .SelectMany(p => p.Spec?.Containers ?? [])
            .SelectMany(c => c.VolumeMounts ?? [])
            .Select(m => m.SubPath)
            .Where(sub => sub is not null && sub.StartsWith(zones, StringComparison.Ordinal))
            .Select(sub => Guid.TryParseExact(sub![zones.Length..], "N", out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToHashSet();
    }

    // The repositories' zones are folders of one claim: one installer mounts them all, only to remove those of repositories ILD no longer has and list the rest.
    protected override bool RepositoryZonesAreOneMount => true;

    // Every pod ILD made in the namespace, whichever ILD's: the claim is shared, so another ILD's runs name paths in it as well.
    protected override async Task<IReadOnlyList<string>> ActiveToolPathsAsync(CancellationToken ct)
    {
        var pods = await _client.CoreV1.ListNamespacedPodAsync(_namespace, labelSelector: $"{RunPaths.ManagedByLabel}={RunPaths.ManagedByValue}", cancellationToken: ct);
        return RunToolStore.ActivePaths(pods.Items
            .SelectMany(p => p.Spec?.Containers ?? [])
            .SelectMany(c => c.Env ?? [])
            .Where(e => e.Value is not null)
            .Select(e => $"{e.Name}={e.Value}"));
    }

    protected override async Task StartToolInstallerAsync(string name, Guid installer, ToolInstaller toolInstaller, CancellationToken ct)
    {
        // The policy first, so the pod never runs a moment without it.
        await _client.NetworkingV1.CreateNamespacedNetworkPolicyAsync(_manifests.ToolsPolicy(installer), _namespace, cancellationToken: ct);
        await _client.CoreV1.CreateNamespacedPodAsync(
            _manifests.ToolsInstaller(installer, toolInstaller.Writable, toolInstaller.ReadOnly, toolInstaller.Environment, await IldAddressAsync(ct)), _namespace, cancellationToken: ct);
        await WaitReadyAsync(name, "the toolchain installer", ct);
    }

    protected override async Task RemoveToolInstallerAsync(string name)
    {
        // The policy only after the pod is gone; one the pod outlives stays for the sweep, which tries again.
        if (await RemovePodAsync(name, CancellationToken.None))
            await IgnoreNotFoundAsync(() => _client.NetworkingV1.DeleteNamespacedNetworkPolicyAsync(name, _namespace, cancellationToken: CancellationToken.None));
        else
            Logger?.LogWarning("The installer pod {Name} is still there; its NetworkPolicy stays until it is gone and the next sweep tries again", name);
    }

    // -- Provider sign-in --------------------------------------------------------

    // A policy of its own that lets the OAuth flow reach the provider, made first so the pod never runs a moment without one.
    protected override async Task StartSignInAsync(string name, Guid id, RunToolEnvironment? tools, SignInSetup? setup, CancellationToken ct)
    {
        // A CLI opened to change its settings is held to what a run is, unless the network mode is Off.
        var policy = _manifests.SignInPolicy(name, id, setup is not null && setup.Mode != ILD.Data.Enums.NetworkMode.Off);
        await _client.NetworkingV1.CreateNamespacedNetworkPolicyAsync(policy, _namespace, cancellationToken: ct);
        var ildAddress = setup is null ? null : await IldAddressAsync(ct);
        await _client.CoreV1.CreateNamespacedPodAsync(
            _manifests.SignIn(name, id, SignInHome, tools?.For(SignInHome) ?? [], tools?.Zones ?? [], ildAddress), _namespace, cancellationToken: ct);
        await WaitReadyAsync(name, "the provider sign-in", ct);
    }

    protected override async Task RemoveSignInAsync(string name)
    {
        try
        {
            if (await RemovePodAsync(name, CancellationToken.None))
                await IgnoreNotFoundAsync(() => _client.NetworkingV1.DeleteNamespacedNetworkPolicyAsync(name, _namespace, cancellationToken: CancellationToken.None));
            else
                Logger?.LogWarning("The sign-in pod {Name} is still there; its NetworkPolicy stays until it is gone and the next sweep tries again", name);
        }
        catch (Exception ex) when (ex is HttpOperationException or HttpRequestException)
        {
            Logger?.LogWarning(ex, "Could not remove the sign-in pod {Name}; the next sweep removes it", name);
        }
    }

    // -- Preview -----------------------------------------------------------------

    protected override async Task<string> RunAddressAsync(Guid owner, CancellationToken ct)
    {
        if (!_podAddresses.TryGetValue(owner, out var address))
        {
            var pod = await _client.CoreV1.ReadNamespacedPodAsync(RunNames.Run(owner), _namespace, cancellationToken: ct);
            address = pod.Status?.PodIP is { Length: > 0 } ip ? ip : throw new InvalidOperationException($"the pod of run {owner:N} has no address yet");
            _podAddresses[owner] = address;
        }
        return address;
    }

    public override async Task<ContainerStats?> GetStatsAsync(Guid owner, CancellationToken ct = default)
    {
        if (!await IsRunningAsync(owner, ct)) return ContainerStats.NotRunning;
        var output = await RunScriptAsync(owner, PodStatsParser.Script, [], ct);
        if (!output.Success) throw new InvalidOperationException($"Reading the cgroup figures of the pod of run {owner:N} failed: {output.StdErr.Trim()}");
        return PodStatsParser.Parse(output.StdOut)
            ?? throw new InvalidOperationException($"The pod of run {owner:N} has no readable cgroup figures: {output.StdErr.Trim()}");
    }

    protected override async Task<bool> RunExistsAsync(ExecOwner owner, CancellationToken ct)
    {
        // A chat pod that is not there has nothing running to kill, and asking would make it.
        try
        {
            var pod = await _client.CoreV1.ReadNamespacedPodAsync(owner.Chat ? ChatPodName : RunNames.Run(owner.Id), _namespace, cancellationToken: ct);
            return !owner.Chat || IsReady(pod);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    // The exec API has no field for an environment, and its command is part of the request's URL, which the API server's audit log
    // records: the base class puts the environment in a file in the pod instead, so none is passed here.
    protected override async Task<IExecStream> OpenExecInAsync(
        string name, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? environment, bool stdin, bool tty, bool asRoot, CancellationToken ct)
        => await PodExec.OpenAsync(_client, _namespace, name, command, stdin, tty, ct);

    // A pod nothing restarts (RestartPolicy Never) that was evicted or lost its node: made again once, then the command retried.
    protected override async Task<bool> ReviveRunAsync(Guid run, Exception failure, CancellationToken ct)
        => !ct.IsCancellationRequested && await ReplaceEndedRunPodAsync(run, ct);

    // The branch the owner ConfigMap keeps is the one RecoverAsync checks out and a checkpoint is restored onto.
    public override async Task RenameBranchAsync(Guid run, string newName, CancellationToken ct = default)
    {
        try
        {
            if (KubernetesManifests.RequestOf(run, await _client.CoreV1.ReadNamespacedConfigMapAsync(RunNames.Run(run), _namespace, cancellationToken: ct)) is null)
                return;
            await _client.CoreV1.PatchNamespacedConfigMapAsync(KubernetesManifests.BranchPatch(newName), RunNames.Run(run), _namespace, cancellationToken: ct);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
        }
        catch (HttpOperationException ex)
        {
            throw new InvalidOperationException($"the cluster would not record the run's new branch (ILD's Role needs the patch verb on configmaps): {ex.Message}", ex);
        }
    }

    protected override async Task<RunEnvironmentRequest?> ReadRunRequestAsync(Guid run, CancellationToken ct)
    {
        try
        {
            return KubernetesManifests.RequestOf(run, await _client.CoreV1.ReadNamespacedConfigMapAsync(RunNames.Run(run), _namespace, cancellationToken: ct));
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // -- Direct route (network mode Off) ------------------------------------------

    private string PolicyOf(ExecOwner owner) => RunNames.OpenPolicy(owner.Chat ? ChatPodName : RunNames.Run(owner.Id));

    protected override IDirectRouteEngine DirectRouteEngine => this;

    async Task IDirectRouteEngine.OpenAsync(ExecOwner owner, CancellationToken ct)
    {
        if (owner.Chat)
        {
            await CreateIfMissingAsync(() => _client.NetworkingV1.CreateNamespacedNetworkPolicyAsync(_manifests.ChatOpenPolicy(), _namespace, cancellationToken: ct));
            return;
        }
        var ownerObject = await _client.CoreV1.ReadNamespacedConfigMapAsync(RunNames.Run(owner.Id), _namespace, cancellationToken: ct);
        await CreateIfMissingAsync(() => _client.NetworkingV1.CreateNamespacedNetworkPolicyAsync(
            _manifests.OpenPolicy(owner.Id, KubernetesManifests.OwnerReference(ownerObject)), _namespace, cancellationToken: ct));
    }

    Task IDirectRouteEngine.CloseAsync(ExecOwner owner, CancellationToken ct)
        => IgnoreNotFoundAsync(() => _client.NetworkingV1.DeleteNamespacedNetworkPolicyAsync(PolicyOf(owner), _namespace, cancellationToken: ct));

    async Task<bool> IDirectRouteEngine.HasAsync(ExecOwner owner, CancellationToken ct)
    {
        try
        {
            await _client.NetworkingV1.ReadNamespacedNetworkPolicyAsync(PolicyOf(owner), _namespace, cancellationToken: ct);
            return true;
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    async Task<IReadOnlyList<DirectRoute>> IDirectRouteEngine.ListAsync(CancellationToken ct)
    {
        var policies = await _client.NetworkingV1.ListNamespacedNetworkPolicyAsync(
            _namespace, labelSelector: RunNames.Selector(_options.Instance, RunPaths.OpenRole), cancellationToken: ct);
        return policies.Items
            .Select(p => p.Metadata.Labels.TryGetValue(RunPaths.RunLabel, out var run) && Guid.TryParseExact(run, "N", out var id)
                ? new DirectRoute(id, Chat: false)
                : new DirectRoute(Guid.Empty, Chat: true))
            .ToList();
    }

    // -- Chats -------------------------------------------------------------------

    private string ChatPodName => RunNames.Chat(_options.Instance);

    protected override IChatEngine ChatEngine => this;

    string IChatEngine.Name => ChatPodName;

    Task<bool> IChatEngine.ExistsAsync(CancellationToken ct) => RunExistsAsync(new ExecOwner(Guid.Empty, Chat: true), ct);

    async Task<bool> IChatEngine.IsUpAsync(CancellationToken ct)
    {
        await ChatIldAddressAsync(ct);
        var pod = await ChatPodStateAsync(ct);
        return pod is not null && IsReady(pod) && pod.Metadata.DeletionTimestamp is null && IsCurrent(pod);
    }

    // The chat pod is made when it is missing, and replaced when it has ended, is going away or is stale. The claim keeps the chats' folders through that.
    async Task IChatEngine.MakeAsync(CancellationToken ct)
    {
        var existing = await ChatPodStateAsync(ct);
        if (existing is not null && (existing.Metadata.DeletionTimestamp is not null || existing.Status?.Phase is "Failed" or "Succeeded" || !IsCurrent(existing)))
        {
            if (existing.Metadata.DeletionTimestamp is null)
                await IgnoreNotFoundAsync(() => _client.CoreV1.DeleteNamespacedPodAsync(ChatPodName, _namespace, new V1DeleteOptions { GracePeriodSeconds = 0 }, cancellationToken: ct));
            await WaitPodGoneOrThrowAsync(ChatPodName, ct);
            existing = null;
        }

        if (existing is null)
        {
            await CreateIfMissingAsync(() => _client.CoreV1.CreateNamespacedPersistentVolumeClaimAsync(_manifests.ChatClaim(), _namespace, cancellationToken: ct));
            // A new pod starts with no direct route, whatever the one before it had.
            await IgnoreNotFoundAsync(() => _client.NetworkingV1.DeleteNamespacedNetworkPolicyAsync(RunNames.OpenPolicy(ChatPodName), _namespace, cancellationToken: ct));
            await CreateIfMissingAsync(() => _client.NetworkingV1.CreateNamespacedNetworkPolicyAsync(_manifests.ChatPolicy(), _namespace, cancellationToken: ct));
            await CreateIfMissingAsync(() => _client.CoreV1.CreateNamespacedPodAsync(_manifests.ChatPod(_chatIldAddress, NameServer()), _namespace, cancellationToken: ct));
        }
        await WaitReadyAsync(ChatPodName, "the chats", ct);
    }

    private string? _chatSpec;
    private string? _chatIldAddress;
    private bool _chatIldAddressKnown;

    private async Task ChatIldAddressAsync(CancellationToken ct)
    {
        if (_chatIldAddressKnown) return;
        _chatIldAddress = await IldAddressAsync(ct);
        _chatIldAddressKnown = true;
    }

    /// <summary>
    /// ILD's Service address, which a pod without DNS is given for ILD's name; null when ILD is named by address. A Service that
    /// is recreated gets a new address, so a pod made before that must be replaced.
    /// </summary>
    private async Task<string?> IldAddressAsync(CancellationToken ct)
    {
        var host = new Uri(_options.IldUrl).Host;
        if (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out _)) return null;
        try
        {
            var addresses = await ResolveIld(host, ct);
            return (addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) ?? addresses.First()).ToString();
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException)
        {
            throw new InvalidOperationException($"ILD_API_URL names {host}, which ILD cannot resolve, so a pod without DNS cannot be given its address ({ex.Message})", ex);
        }
    }

    // Whether the chat pod was made from the spec ILD would make it from now.
    private bool IsCurrent(V1Pod pod)
        => ChatSpecStamp.IsCurrent(
            pod.Metadata.Annotations is { } annotations && annotations.TryGetValue(ChatSpecStamp.Key, out var stored) ? stored : null,
            _chatSpec ??= _manifests.ChatPod(_chatIldAddress, NameServer()).Metadata.Annotations[ChatSpecStamp.Key]);

    /// <summary>Deletes a chat pod made from another runner image or other settings, so it is not left running until the next chat.</summary>
    internal async Task RetireStaleChatPodAsync(CancellationToken ct)
    {
        await ChatIldAddressAsync(ct);
        if (await ChatPodStateAsync(ct) is not { } pod || pod.Metadata.DeletionTimestamp is not null || IsCurrent(pod)) return;
        Logger?.LogInformation("Replacing the chat pod: the runner image or ILD's settings changed since it was made");
        await IgnoreNotFoundAsync(() => _client.CoreV1.DeleteNamespacedPodAsync(ChatPodName, _namespace, new V1DeleteOptions { GracePeriodSeconds = 0 }, cancellationToken: ct));
    }

    // -- Shutdown ----------------------------------------------------------------

    /// <summary>
    /// What ILD puts away when it stops, after the drain. The chat pod and any sign-in or installer pod are deleted: the chats' folders
    /// are in their claim, and the next chat makes the pod from the runner image as it is then. A run's pod stays: a
    /// pod cannot be stopped, and it is what a parked run resumes in.
    /// </summary>
    public override async Task ShutdownAsync(CancellationToken ct)
    {
        async Task RemoveAsync(string name)
        {
            try
            {
                // A sign-in or installer pod has a policy of its own, deleted only once the pod is gone.
                if (await RemovePodAsync(name, ct) && name != ChatPodName)
                    await IgnoreNotFoundAsync(() => _client.NetworkingV1.DeleteNamespacedNetworkPolicyAsync(name, _namespace, cancellationToken: ct));
            }
            catch (Exception ex) when (ex is HttpOperationException or HttpRequestException or OperationCanceledException)
            {
                Logger?.LogWarning(ex, "Could not delete the pod {Name}; it is replaced or swept when ILD next starts", name);
            }
        }

        await Task.WhenAll(RemoveAsync(ChatPodName), RemoveOpenSideEnvironmentsAsync(RemoveAsync));
    }

    protected override TimeSpan ChatIdleTimeout => _options.ChatIdleTimeout;

    Task IChatEngine.RemoveAsync(CancellationToken ct)
        => IgnoreNotFoundAsync(() => _client.CoreV1.DeleteNamespacedPodAsync(ChatPodName, _namespace, new V1DeleteOptions { GracePeriodSeconds = 0 }, cancellationToken: ct));

    private Task<V1Pod?> ChatPodStateAsync(CancellationToken ct) => ReadPodOrNullAsync(ChatPodName, ct);

    private async Task<V1Pod?> ReadPodOrNullAsync(string name, CancellationToken ct)
    {
        try
        {
            return await _client.CoreV1.ReadNamespacedPodAsync(name, _namespace, cancellationToken: ct);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task WaitPodGoneOrThrowAsync(string name, CancellationToken ct)
    {
        if (!await WaitPodGoneAsync(name, ct))
            throw new InvalidOperationException($"the old pod {name} was still there after {_options.ReadyTimeout.TotalSeconds:0} s");
    }

    /// <summary>True once the pod is gone; false when it is still there after the ready timeout.</summary>
    private async Task<bool> WaitPodGoneAsync(string name, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        while (await ReadPodOrNullAsync(name, ct) is not null)
        {
            if (started.Elapsed > _options.ReadyTimeout) return false;
            await Task.Delay(ReadyPollInterval, ct);
        }
        return true;
    }

    // -- Isolation ---------------------------------------------------------------

    /// <summary>The IPs of every pod ILD made (runs, the chat pod, installers, sign-ins): a cluster has no network of its own per run, so these are what a run must not reach.</summary>
    public override async Task<IReadOnlyList<ILD.Core.Services.Implementations.Network.IpRange>> IsolatedRangesAsync(CancellationToken ct = default)
    {
        var pods = await _client.CoreV1.ListNamespacedPodAsync(_namespace, labelSelector: RunNames.Selector(_options.Instance), cancellationToken: ct);
        return pods.Items
            .SelectMany(p => (p.Status?.PodIPs?.Select(i => i.Ip) ?? []).Append(p.Status?.PodIP))
            .Distinct()
            .Select(ip => System.Net.IPAddress.TryParse(ip, out var address) ? address : null)
            .OfType<System.Net.IPAddress>()
            .Select(ILD.Core.Services.Implementations.Network.IpRange.Single)
            .ToList();
    }

    /// <summary>
    /// The endpoints of <c>default/kubernetes</c>: the ClusterIP is not the only way to the API server, and a node address reaches it as well.
    /// Reading them needs a Role the operator may not have granted (<c>docs/kubernetes</c>); without it the ClusterIP alone is protected.
    /// </summary>
    public override async Task<IReadOnlyList<System.Net.IPAddress>> ControlPlaneAddressesAsync(CancellationToken ct = default)
    {
        var endpoints = await _client.CoreV1.ReadNamespacedEndpointsAsync("kubernetes", "default", cancellationToken: ct);
        return (endpoints.Subsets ?? [])
            .SelectMany(s => s.Addresses ?? [])
            .Select(a => System.Net.IPAddress.TryParse(a.Ip, out var address) ? address : null)
            .OfType<System.Net.IPAddress>()
            .Distinct()
            .ToList();
    }

    // -- Sweep -------------------------------------------------------------------

    protected override bool IsEngineFailure(Exception ex) => ex is HttpOperationException or HttpRequestException;

    protected override bool IsOpenRoute(string location) => location == RunNames.OpenPolicy(ChatPodName);

    protected override async Task<SweepFacts> FindLeftoverFactsAsync(CancellationToken ct)
    {
                var runs = new List<string>();
        void Collect(IEnumerable<IMetadata<V1ObjectMeta>> items)
        {
            foreach (var item in items)
                if (item.Metadata.Labels is { } labels && labels.TryGetValue(RunPaths.RunLabel, out var run))
                    runs.Add(run);
        }

        Collect((await _client.CoreV1.ListNamespacedConfigMapAsync(_namespace, labelSelector: RunNames.Selector(_options.Instance), cancellationToken: ct)).Items);
        Collect((await _client.CoreV1.ListNamespacedPodAsync(_namespace, labelSelector: RunNames.Selector(_options.Instance), cancellationToken: ct)).Items);
        Collect((await _client.CoreV1.ListNamespacedPersistentVolumeClaimAsync(_namespace, labelSelector: RunNames.Selector(_options.Instance), cancellationToken: ct)).Items);
        Collect((await _client.NetworkingV1.ListNamespacedNetworkPolicyAsync(_namespace, labelSelector: RunNames.Selector(_options.Instance), cancellationToken: ct)).Items);

        // Sign-in and installer pods carry no run label; an installer's or sign-in's NetworkPolicy goes with its pod, and one left without a pod is found by its role.
        var sideEnvironments = new List<SideEnvironmentFact>();
        foreach (var role in new[] { RunPaths.SignInRole, RunPaths.ToolsRole })
            sideEnvironments.AddRange((await _client.CoreV1.ListNamespacedPodAsync(
                    _namespace, labelSelector: RunNames.Selector(_options.Instance, role), cancellationToken: ct)).Items
                .Where(p => p.Metadata.Name is not null).Select(p => new SideEnvironmentFact(p.Metadata.Name, role)));
        foreach (var role in new[] { RunPaths.SignInRole, RunPaths.ToolsRole })
            sideEnvironments.AddRange((await _client.NetworkingV1.ListNamespacedNetworkPolicyAsync(
                    _namespace, labelSelector: RunNames.Selector(_options.Instance, role), cancellationToken: ct)).Items
                .Where(p => p.Metadata.Name is not null).Select(p => new SideEnvironmentFact(p.Metadata.Name, role)));

        // The chat's direct route belongs to its pod, which has no owner reference to take the policy with it.
        var chatRoute = RunNames.OpenPolicy(ChatPodName);
        var openRoutes = new List<OpenRouteFact>();
        if ((await _client.NetworkingV1.ListNamespacedNetworkPolicyAsync(_namespace, labelSelector: RunNames.Selector(_options.Instance, RunPaths.OpenRole), cancellationToken: ct)).Items
                .Any(p => p.Metadata.Name == chatRoute))
            openRoutes.Add(new OpenRouteFact(chatRoute, Unused: await ChatPodStateAsync(ct) is null));
        return new SweepFacts(runs, sideEnvironments, openRoutes);
    }

    // The pod first, and its policy only once it is gone.
    protected override async Task<bool> DeleteSideEnvironmentAsync(string name, bool isInstaller, CancellationToken ct)
    {
        if (!await RemovePodAsync(name, ct)) return false;
        await IgnoreNotFoundAsync(() => _client.NetworkingV1.DeleteNamespacedNetworkPolicyAsync(name, _namespace, cancellationToken: ct));
        return true;
    }

    protected override Task DeleteOpenRouteAsync(string name, CancellationToken ct)
        => IgnoreNotFoundAsync(() => _client.NetworkingV1.DeleteNamespacedNetworkPolicyAsync(name, _namespace, cancellationToken: ct));

    protected override async Task<bool> DeleteRunAsync(Guid run, CancellationToken ct)
    {
        if (!await TearDownRunAsync(run, ct))
        {
            Logger?.LogWarning("The pod of run {Run} is still there; its NetworkPolicies stay until it is gone and the next sweep tries again", run);
            return false;
        }
        _podAddresses.TryRemove(run, out _);
        return true;
    }

    /// <summary>
    /// Warns when the namespace has no default-deny NetworkPolicy for ILD's pods: a pod without its own policy, or one started before
    /// the CNI has applied it, is then fully open. Asked each time, with a limit, so a slow API does not hold the settings page; says
    /// nothing when the policies cannot be listed.
    /// </summary>
    public override async Task<string?> WarningAsync(CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var policies = (await _client.NetworkingV1.ListNamespacedNetworkPolicyAsync(_namespace, cancellationToken: limit.Token)).Items;
            return policies.Any(IsDefaultDeny)
                ? null
                : $"Namespace {_namespace} has no default-deny NetworkPolicy for ILD's pods, so a run's pod without its own policy, or started before the network plugin has applied it, has unrestricted network access. Apply docs/kubernetes/default-deny-networkpolicy.yaml.";
        }
        catch (Exception ex) when (ex is HttpOperationException or HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    // Selects every pod ILD makes or every pod of the namespace, and has the two policy types with no rule to allow anything.
    private static bool IsDefaultDeny(V1NetworkPolicy policy)
        => policy.Spec is { } spec
            && (spec.PodSelector?.MatchLabels is null or { Count: 0 }
                || spec.PodSelector.MatchLabels is { Count: 1 } labels && labels.TryGetValue(RunPaths.ManagedByLabel, out var value) && value == RunPaths.ManagedByValue)
            && spec.PodSelector?.MatchExpressions is null or { Count: 0 }
            && spec.PolicyTypes is { } types && types.Contains("Ingress") && types.Contains("Egress")
            && spec.Ingress is null or { Count: 0 } && spec.Egress is null or { Count: 0 };

    /// <summary>
    /// Warns when the volumes of runs would outlive them: a StorageClass whose reclaim policy is not <c>Delete</c>
    /// keeps the disk after its claim is gone. Says so rather than failing when the class cannot be read.
    /// </summary>
    public async Task CheckStorageAsync(CancellationToken ct = default)
    {
        try
        {
            var classes = (await _client.StorageV1.ListStorageClassAsync(cancellationToken: ct)).Items;
            var chosen = _options.StorageClass is { } name
                ? classes.FirstOrDefault(c => c.Metadata.Name == name)
                : classes.FirstOrDefault(c => c.Metadata.Annotations?.TryGetValue("storageclass.kubernetes.io/is-default-class", out var isDefault) == true && isDefault == "true");
            if (chosen is null)
            {
                Logger?.LogWarning("There is no {Class} StorageClass, so the volume of a run cannot be provisioned", _options.StorageClass ?? "default");
                return;
            }
            if (!string.Equals(chosen.ReclaimPolicy ?? "Delete", "Delete", StringComparison.Ordinal))
                Logger?.LogWarning(
                    "StorageClass {Class} has reclaimPolicy {Policy}: the volume of a run is kept after the run is removed. Use a class with reclaimPolicy Delete for runs",
                    chosen.Metadata.Name, chosen.ReclaimPolicy);
        }
        catch (Exception ex) when (ex is HttpOperationException or HttpRequestException)
        {
            Logger?.LogInformation("Could not read the StorageClasses to check their reclaim policy ({Reason}); it needs read access to storageclasses", ex.Message);
        }
    }

}
