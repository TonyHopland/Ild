using ILD.Core.Services.RunHosts.Local;
using System.Diagnostics;
using System.Text;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Core.Services.RunHosts.Kubernetes;
using ILD.Core.Services.RunHosts.Tools;
using ILD.Data.Enums;
using ILD.Tests.Fakes;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Logging;
using Porta.Pty;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests;

public sealed class KubernetesRunHostTests(KubernetesRunHostTests.BaseRepository baseRepository) : IAsyncLifetime, IClassFixture<KubernetesRunHostTests.BaseRepository>
{
    private const string Instance = "main";

    private readonly Guid _run = Guid.NewGuid();
    private static readonly Guid Repo = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherRepo = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private readonly string _scratch = Path.Combine(Path.GetTempPath(), $"ild-k8s-{Guid.NewGuid():N}");
    private readonly RecordingLogger<KubernetesRunHost> _log = new();
    private FakeKubernetesApi _api = null!;
    private KubernetesRunHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_scratch);
        _api = await FakeKubernetesApi.StartAsync();
        _host = NewHost(Options());
    }

    public async ValueTask DisposeAsync()
    {
        await _api.DisposeAsync();
        if (Directory.Exists(_scratch)) Directory.Delete(_scratch, recursive: true);
    }

    private static KubernetesRunHostOptions Options(string instance = Instance, string? toolsClaim = null, string image = "registry.example/ild-runner:1") => KubernetesRunHostOptions.From(name => name switch
    {
        "ILD_API_URL" => "http://ild.example:8080",
        "ILD_K8S_RUNNER_IMAGE" => image,
        "ILD_K8S_INSTANCE" => instance,
        "ILD_K8S_STORAGE_CLASS" => "run-scratch",
        "ILD_K8S_ILD_NAMESPACE" => "ild-system",
        "ILD_K8S_TOOLS_CLAIM" => toolsClaim,
        "ILD_NETWORK_PROXY_PORT" => "3128",
        "GIT_AUTHOR_NAME" => "Ada",
        "DO_NOT_TRACK" => "1",
        _ => null,
    }) with { ReadyTimeout = TestLimits.Wait };

    [Fact]
    public void Listed_tools_are_mounted_read_only_in_the_chat_pod_without_making_it_another_pod()
    {
        var manifests = new KubernetesManifests(Options(toolsClaim: "ild-tools"), "ild-runs");
        var listed = new RunToolMount(RunToolZone.UserTool, Guid.NewGuid(), "terraform");

        var (without, with) = (manifests.ChatPod(), manifests.ChatPod(listedTools: [listed]));

        Assert.Equal(without.Metadata.Annotations[ChatSpecStamp.Key], with.Metadata.Annotations[ChatSpecStamp.Key]);
        var mount = Assert.Single(with.Spec.Containers[0].VolumeMounts, m => m.MountPath == "/opt/ild-user-tools/terraform");
        Assert.Equal(($"user-tools/{listed.Id:N}", true), (mount.SubPath, mount.ReadOnlyProperty));
    }

    private static void AssertAdaIdentity(V1Container container)
        => Assert.Equal(
            ["GIT_AUTHOR_EMAIL=ild@localhost", "GIT_AUTHOR_NAME=Ada", "GIT_COMMITTER_EMAIL=ild@localhost", "GIT_COMMITTER_NAME=Ada"],
            container.Env.Where(e => e.Name.StartsWith("GIT_AUTHOR_", StringComparison.Ordinal) || e.Name.StartsWith("GIT_COMMITTER_", StringComparison.Ordinal))
                .Select(e => $"{e.Name}={e.Value}").Order(StringComparer.Ordinal));

    private KubernetesRunHost NewHost(KubernetesRunHostOptions options, IReadOnlyList<RunAgent>? agents = null, TimeProvider? time = null, ExecRunHostServices? services = null, string? agentReadRoot = null, IKubernetes? client = null, RunReadLimits? readLimits = null)
        => new(client ?? _api.Client(), options, FakeKubernetesApi.Namespace, new ProcessRunner(), _log) { AgentReadRoot = () => agentReadRoot ?? AgentIsolation.AgentReadRoot, Credentials = EgressProxyTests.Creds, Time = time ?? TimeProvider.System, Forwards = services?.Forwards, CommitIdentity = services?.CommitIdentity, Probe = services?.Probe, Refusals = services?.Refusals, InstalledUserTools = services?.InstalledUserTools, PreviewData = services?.PreviewData, ReadyPollInterval = TimeSpan.FromMilliseconds(10), Agents = () => agents ?? [], ChatToolsRoot = () => Path.Combine(_scratch, "chat-tools"), RunAgentsRoot = () => Path.Combine(_scratch, "run-agents"), ReadLimits = readLimits ?? RunReadLimits.Default, ResolveIld = (_, _) => Task.FromResult(new[] { System.Net.IPAddress.Parse("10.96.0.20") }), ClusterNameServer = () => "10.96.0.10" };

    private string WorkingDirectory => RunPaths.WorkingDirectory(_run);

    private static string Name(Guid run) => RunNames.Run(run);

    private string MakeBaseRepository(params (string Path, string Content)[] files) => MakeBaseRepositoryIn("base", files);

    private string MakeBaseRepositoryIn(string name, params (string Path, string Content)[] files)
    {
        var path = Path.Combine(_scratch, name);
        ChatRepositoryClonerLifecycleTests.CopyDirectory(baseRepository.Folder, path);
        if (files.Length == 0) return path;
        foreach (var (file, content) in files) File.WriteAllText(Path.Combine(path, file), content);
        Git(path, "add", "-A");
        Git(path, "-c", "user.email=t@example.test", "-c", "user.name=T", "commit", "-q", "--amend", "--no-edit");
        return path;
    }

    /// <summary>The repository with one commit that every test's base repository is a copy of.</summary>
    public sealed class BaseRepository : IDisposable
    {
        public string Folder { get; } = Directory.CreateTempSubdirectory("ild-k8s-base-").FullName;

        public BaseRepository()
        {
            Git(Folder, "init", "-q", "-b", "main", "--template=");
            File.WriteAllText(Path.Combine(Folder, "a.txt"), "a");
            Git(Folder, "add", "-A");
            Git(Folder, "-c", "user.email=t@example.test", "-c", "user.name=T", "commit", "-q", "-m", "first");
            Git(Folder, "remote", "add", "origin", "https://user:secret@forge.example/acme/app.git");
        }

        public void Dispose() => Directory.Delete(Folder, recursive: true);
    }

    private static void Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd());
    }

    private async Task<RunEnvironment> CreateRunAsync()
    {
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.ExitAsync(0);
        };
        return await _host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "ild/wi-1-run", Repo), TestContext.Current.CancellationToken);
    }

    private static ProcessStartInfo Command(string workingDirectory, string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    // -- Create ------------------------------------------------------------------

    [Fact]
    public async Task Create_makes_the_owner_first_and_every_other_object_names_it_as_owner_with_the_run_labels()
    {
        var env = await CreateRunAsync();

        Assert.Equal(WorkingDirectory, env.WorkingDirectory);
        Assert.Equal([$"configmaps/{Name(_run)}", $"persistentvolumeclaims/{Name(_run)}", $"networkpolicies/{Name(_run)}", $"pods/{Name(_run)}"], _api.Created);

        var secret = _api.Get<V1ConfigMap>("configmaps", Name(_run))!;
        foreach (var meta in new[]
        {
            secret.Metadata,
            _api.Get<V1PersistentVolumeClaim>("persistentvolumeclaims", Name(_run))!.Metadata,
            _api.Get<V1NetworkPolicy>("networkpolicies", Name(_run))!.Metadata,
            _api.Get<V1Pod>("pods", Name(_run))!.Metadata,
        })
        {
            Assert.Equal("ild", meta.Labels["app.kubernetes.io/managed-by"]);
            Assert.Equal(Instance, meta.Labels["ild/instance"]);
            Assert.Equal(_run.ToString("N"), meta.Labels["ild/run"]);
        }
        foreach (var meta in new[]
        {
            _api.Get<V1PersistentVolumeClaim>("persistentvolumeclaims", Name(_run))!.Metadata,
            _api.Get<V1NetworkPolicy>("networkpolicies", Name(_run))!.Metadata,
            _api.Get<V1Pod>("pods", Name(_run))!.Metadata,
        })
        {
            var owner = Assert.Single(meta.OwnerReferences);
            Assert.Equal("ConfigMap", owner.Kind);
            Assert.Equal(secret.Metadata.Name, owner.Name);
            Assert.Equal(secret.Metadata.Uid, owner.Uid);
        }
    }

    [Fact]
    public async Task Create_waits_for_the_pod_to_be_ready_before_putting_the_code_in()
    {
        _api.PodReadsBeforeReady = 3;
        await CreateRunAsync();

        Assert.Contains(_api.Execs, e => e.Joined.Contains("git clone"));
        Assert.All(_api.Execs, e => Assert.Equal("v5.channel.k8s.io", e.Protocol));
    }

    [Fact]
    public async Task Create_gives_the_pod_no_privileges_a_burstable_size_and_the_chosen_volume()
    {
        await CreateRunAsync();

        var pod = _api.Get<V1Pod>("pods", Name(_run))!;
        Assert.False(pod.Spec.AutomountServiceAccountToken);
        Assert.True(pod.Spec.SecurityContext.RunAsNonRoot);
        Assert.Equal("RuntimeDefault", pod.Spec.SecurityContext.SeccompProfile.Type);
        var container = Assert.Single(pod.Spec.Containers);
        Assert.Equal("registry.example/ild-runner:1", container.Image);
        Assert.Equal(["/usr/bin/tini", "--", "sleep", "infinity"], container.Command);
        AssertAdaIdentity(container);
        Assert.Equal("1", container.Env.Single(e => e.Name == "DO_NOT_TRACK").Value);
        Assert.Equal(["ALL"], container.SecurityContext.Capabilities.Drop);
        Assert.False(container.SecurityContext.AllowPrivilegeEscalation);
        Assert.Equal("100m", container.Resources.Requests["cpu"].ToString());
        Assert.Equal("8Gi", container.Resources.Limits["memory"].ToString());
        Assert.NotEqual(container.Resources.Requests["memory"].ToString(), container.Resources.Limits["memory"].ToString());
        Assert.Equal("kubernetes.io/hostname", Assert.Single(pod.Spec.TopologySpreadConstraints).TopologyKey);

        var claim = _api.Get<V1PersistentVolumeClaim>("persistentvolumeclaims", Name(_run))!;
        Assert.Equal(["ReadWriteOnce"], claim.Spec.AccessModes);
        Assert.Equal("run-scratch", claim.Spec.StorageClassName);
        Assert.Equal("10Gi", claim.Spec.Resources.Requests["storage"].ToString());
    }

    [Fact]
    public async Task Create_leaves_the_cluster_to_choose_the_storage_class_when_none_is_set()
    {
        var options = KubernetesRunHostOptions.From(name => name switch
        {
            "ILD_API_URL" => "http://ild.example:8080",
            "ILD_K8S_RUNNER_IMAGE" => "registry.example/ild-runner:1",
            _ => null,
        });
        _host = NewHost(options);

        await CreateRunAsync();

        Assert.Null(_api.Get<V1PersistentVolumeClaim>("persistentvolumeclaims", Name(_run))!.Spec.StorageClassName);
    }

    [Fact]
    public async Task Create_gives_the_pod_the_clusters_nameserver_the_policy_shuts_and_ilds_service_address_for_ilds_name()
    {
        await CreateRunAsync();

        var spec = _api.Get<V1Pod>("pods", Name(_run))!.Spec;
        Assert.Equal("None", spec.DnsPolicy);
        Assert.Equal(["10.96.0.10"], spec.DnsConfig.Nameservers);
        var alias = Assert.Single(spec.HostAliases);
        Assert.Equal("10.96.0.20", alias.Ip);
        Assert.Equal(["ild.example"], alias.Hostnames);
    }

    [Fact]
    public async Task A_run_that_asks_for_dns_keeps_the_clusters_resolver_and_may_reach_it()
    {
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.ExitAsync(0);
        };
        await _host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "ild/wi-1-run", Repo, Dns: true), TestContext.Current.CancellationToken);

        var spec = _api.Get<V1Pod>("pods", Name(_run))!.Spec;
        Assert.Null(spec.DnsPolicy);
        Assert.Null(spec.HostAliases);
        var policy = _api.Get<V1NetworkPolicy>("networkpolicies", Name(_run))!.Spec;
        Assert.Equal([53, 53], policy.Egress[1].Ports.Select(p => int.Parse(p.Port.Value)).ToArray());
    }

    [Fact]
    public async Task Create_lets_the_pod_reach_only_ild_and_be_reached_only_by_ild()
    {
        await CreateRunAsync();

        var policy = _api.Get<V1NetworkPolicy>("networkpolicies", Name(_run))!.Spec;
        Assert.Equal(["Ingress", "Egress"], policy.PolicyTypes);
        Assert.Equal(_run.ToString("N"), policy.PodSelector.MatchLabels["ild/run"]);
        var toIld = policy.Egress[0];
        Assert.Equal("ild", toIld.To.Single().PodSelector.MatchLabels["app.kubernetes.io/name"]);
        Assert.Equal([8080, 3128, 8442], toIld.Ports.Select(p => int.Parse(p.Port.Value)).ToArray());
        Assert.Single(policy.Egress);
        Assert.Equal("ild", policy.Ingress.Single().FromProperty.Single().PodSelector.MatchLabels["app.kubernetes.io/name"]);
    }

    [Fact]
    public async Task Create_takes_a_pod_that_is_already_healthy_as_it_is()
    {
        await CreateRunAsync();
        _api.Created.Clear();
        _api.ClearExecs();

        var again = await _host.CreateAsync(new RunEnvironmentRequest(_run, "/unused", "ild/wi-1-run", Repo), TestContext.Current.CancellationToken);

        Assert.Equal(WorkingDirectory, again.WorkingDirectory);
        Assert.Empty(_api.Created);
        // Only the question of whether its preparation finished.
        Assert.Contains("$1/.git", Assert.Single(_api.Execs).Command.Single(c => c.Contains(".git")));
    }

    [Fact]
    public async Task Create_that_fails_to_put_the_code_in_removes_what_it_made_and_says_why()
    {
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.WriteStderrAsync("fatal: bad bundle\n");
            await e.ExitAsync(e.Joined.Contains("git clone") ? 128 : 0);
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "b", Repo), TestContext.Current.CancellationToken));

        Assert.Contains("fatal: bad bundle", ex.Message);
        Assert.Empty(_api.Names("pods"));
        Assert.Empty(_api.Names("configmaps"));
    }

    // -- Shutdown and the chat pod's spec -----------------------------------------

    [Fact]
    public async Task Shutdown_deletes_the_chat_pod_and_open_sign_in_pods_and_leaves_run_pods()
    {
        _api.OnExec = async e =>
        {
            if (e.WantsStdin && !e.Tty) await e.ReadStdinToEndAsync();
            if (!e.Tty) await e.ExitAsync(0);
        };
        var ct = TestContext.Current.CancellationToken;
        await _host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "ild/wi-1-run", Repo), ct);
        await _host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", ct);
        await using var signIn = await _host.OpenSignInAsync(null, "claude", [], 80, 24, ct);
        var signInPod = SignInPod();
        var violations = GuardPolicies();

        await _host.ShutdownAsync(ct);

        Assert.Contains($"pods/{RunNames.Chat(Instance)}", _api.Deleted);
        Assert.Contains($"pods/{signInPod}", _api.Deleted);
        Assert.Null(_api.Get<V1NetworkPolicy>("networkpolicies", signInPod));
        Assert.Empty(violations);
        Assert.DoesNotContain($"pods/{Name(_run)}", _api.Deleted);
    }

    [Fact]
    public async Task A_chat_pod_made_from_another_spec_is_replaced_and_one_from_the_same_is_kept()
    {
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.ExitAsync(0);
        };
        var ct = TestContext.Current.CancellationToken;
        await _host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", ct);
        var chat = RunNames.Chat(Instance);

        await NewHost(Options()).CheckAsync(ct);
        Assert.DoesNotContain($"pods/{chat}", _api.Deleted);

        // A new runner image.
        var upgraded = NewHost(Options(image: "registry.example/ild-runner:2"));
        await upgraded.CheckAsync(ct);
        Assert.Contains($"pods/{chat}", _api.Deleted);

        await upgraded.CreateChatFolderAsync(Guid.NewGuid(), "/unused", ct);
        Assert.Equal("registry.example/ild-runner:2", _api.Get<V1Pod>("pods", chat)!.Spec.Containers.Single().Image);
    }

    // -- Provider sign-in --------------------------------------------------------

    private string SignInPod() => Assert.Single(_api.Names("pods"), n => n.StartsWith("ild-signin-", StringComparison.Ordinal));

    [Fact]
    public async Task The_sign_in_terminal_runs_in_a_pod_of_its_own_with_its_home()
    {
        _api.OnExec = async e =>
        {
            if (e.WantsStdin && !e.Tty) await e.ReadStdinToEndAsync();
            if (!e.Tty) await e.ExitAsync(0);
        };
        var ct = TestContext.Current.CancellationToken;

        var terminal = await _host.OpenSignInAsync(ManagedAgentCatalog.ClaudeCode, "/usr/local/bin/claude", ["setup-token"], 100, 30, ct);
        var name = SignInPod();
        var pod = _api.Get<V1Pod>("pods", name)!;
        Assert.Equal(RunPaths.SignInRole, pod.Metadata.Labels[RunPaths.RoleLabel]);
        // No run label: no run's NetworkPolicy selects it, so the OAuth flow can reach the provider.
        Assert.False(pod.Metadata.Labels.ContainsKey(RunPaths.RunLabel));
        Assert.False(pod.Spec.AutomountServiceAccountToken);
        Assert.Equal("/tmp/home", pod.Spec.Containers.Single().Env.Single(e => e.Name == "HOME").Value);
        Assert.Equal("1", EnvOf(pod, "DO_NOT_TRACK"));
        Assert.Empty(pod.Spec.Volumes ?? []);
        var shell = Assert.Single(_api.Execs, e => e.Pod == name && e.Tty);
        Assert.Equal(["claude", "setup-token"], shell.Command.TakeLast(2));

        var violations = GuardPolicies();
        await terminal.DisposeAsync();
        Assert.Contains($"pods/{name}", _api.Deleted);
        Assert.Null(_api.Get<V1NetworkPolicy>("networkpolicies", name));
        Assert.Empty(violations);
    }

    [Fact]
    public async Task A_terminal_is_listed_by_the_time_it_opens_however_slow_the_server_is_to_go_on()
    {
        _api.OnExec = async e =>
        {
            if (e.WantsStdin && !e.Tty) await e.ReadStdinToEndAsync();
            if (!e.Tty) await e.ExitAsync(0);
        };
        _api.AfterHandshake = () => Task.Delay(TimeSpan.FromMilliseconds(300));

        await using var terminal = await _host.OpenSignInAsync(null, "claude", [], 80, 24, TestContext.Current.CancellationToken);

        Assert.Single(_api.Execs, e => e.Pod == SignInPod() && e.Tty);
    }

    [Fact]
    public async Task A_sign_in_pod_left_behind_is_swept_and_one_still_open_is_not()
    {
        _api.OnExec = e => e.Tty ? Task.CompletedTask : e.ExitAsync(0);
        var ct = TestContext.Current.CancellationToken;
        await using var open = await _host.OpenSignInAsync(null, "claude", [], 80, 24, ct);
        var name = SignInPod();

        Assert.DoesNotContain(await _host.ListLeftoversAsync(new HashSet<Guid>(), ct), l => l.Location == name);

        // Another ILD, or this one after a restart, has no terminal open in it.
        var restarted = NewHost(Options());
        var leftover = Assert.Single(await restarted.ListLeftoversAsync(new HashSet<Guid>(), ct), l => l.Location == name);
        Assert.True(await restarted.DeleteLeftoverAsync(leftover, ct));
        Assert.Contains($"pods/{name}", _api.Deleted);
    }

    // -- Toolchains --------------------------------------------------------------

    private const string AgentNodeLine = """{"kind":"agentnode","spec":"node@24","version":"24.11.0","path":["/opt/ild-tools/mise/installs/node/24.11.0/bin"],"env":{}}""";
    private const string PiLine = """{"kind":"agent","key":"pi","version":"1.5.0","path":["/opt/ild-tools/agents/pi/1.5.0/wrap"]}""";
    private const string NodeLine = """{"kind":"tool","spec":"node@24","version":"24.11.0","path":["/opt/ild-toolchains/mise/installs/node/24.11.0/bin"],"env":{}}""";

    // Answers each installer pod with the lines of the real script's output that are in the zone it installs into (its
    // ILD_TOOLS_ROOT), and records the pod it ran in with the command.
    private List<(string Pod, IReadOnlyList<string> Command)> AnswerInstallers(params string[] lines)
    {
        var installs = new List<(string Pod, IReadOnlyList<string> Command)>();
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (e.Pod.StartsWith("ild-tools-", StringComparison.Ordinal))
            {
                lock (installs) installs.Add((e.Pod, e.Command));
                _installerPods[e.Pod] = _api.Get<V1Pod>("pods", e.Pod)!;
                var root = EnvOf(_api.Get<V1Pod>("pods", e.Pod)!, "ILD_TOOLS_ROOT");
                await e.WriteStdoutAsync(string.Join('\n', lines.Where(l => l.Contains($"\"{root}/", StringComparison.Ordinal))) + "\n");
            }
            await e.ExitAsync(0);
        };
        return installs;
    }

    // The installer pods as they were while they ran: they are deleted when the install ends.
    private readonly Dictionary<string, V1Pod> _installerPods = [];

    private V1Pod Installer(string pod) => _installerPods[pod];

    private static string EnvOf(V1Pod pod, string name) => pod.Spec.Containers.Single().Env.Single(e => e.Name == name).Value;

    private static string RepoZonePath(string folder) => $"{folder}/mise/installs/npm-prettier/3.3.0/bin";

    private static string PrettierLine(string folder)
        => $$$"""{"kind":"tool","spec":"npm:prettier@3","version":"3.3.0","path":["{{{RepoZonePath(folder)}}}"],"env":{}}""";

    // The folder names the toolchain the repository's tools are installed against.
    private static readonly string PrettierFolder = RunToolStore.RepositoryFolder([new RunTool("npm:prettier", "3")], false, ["node@24.11.0"]);

    [Fact]
    public async Task A_run_made_with_no_agent_installed_still_mounts_the_agents_zone()
    {
        var host = NewHost(Options(toolsClaim: "ild-tools"), []);
        var installs = AnswerInstallers(AgentNodeLine);

        await host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "ild/wi-1-run", Repo), TestContext.Current.CancellationToken);

        Assert.Equal("agentnode=node@24", Assert.Single(installs).Command[^1]);
        var mounts = _api.Get<V1Pod>("pods", Name(_run))!.Spec.Containers.Single().VolumeMounts;
        Assert.Contains(mounts, m => m.MountPath == RunToolStore.Root && m.SubPath == "ild" && m.ReadOnlyProperty == true);
    }

    [Fact]
    public async Task An_installer_pod_reaches_only_ilds_proxy_through_a_policy_made_first_and_removed_with_it()
    {
        var host = NewHost(Options(toolsClaim: "ild-tools"), [new RunAgent(ManagedAgentCatalog.Pi, "1.5.0")]);
        AnswerInstallers(AgentNodeLine, PiLine);
        var inner = _api.OnExec!;
        V1NetworkPolicy? policy = null;
        _api.OnExec = e =>
        {
            if (e.Pod.StartsWith("ild-tools-", StringComparison.Ordinal)) policy = _api.Get<V1NetworkPolicy>("networkpolicies", e.Pod);
            return inner(e);
        };

        await host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "ild/wi-1-run", Repo), TestContext.Current.CancellationToken);

        var pod = Assert.Single(_installerPods.Values);
        Assert.NotNull(policy);
        Assert.Equal(["Ingress", "Egress"], policy.Spec.PolicyTypes);
        Assert.Equal(pod.Metadata.Labels["ild/installer"], policy.Spec.PodSelector.MatchLabels["ild/installer"]);
        var toIld = Assert.Single(policy.Spec.Egress);
        Assert.Equal("ild", toIld.To.Single().PodSelector.MatchLabels["app.kubernetes.io/name"]);
        Assert.Equal([3128], toIld.Ports.Select(p => int.Parse(p.Port.Value)).ToArray());
        Assert.Empty(policy.Spec.Ingress);

        // Names are resolved only by the proxy: ILD's own name is pinned in the pod, and the nameserver is nothing.
        Assert.Equal("None", pod.Spec.DnsPolicy);
        Assert.Equal(["127.0.0.1"], pod.Spec.DnsConfig.Nameservers);
        Assert.Equal("10.96.0.20", Assert.Single(pod.Spec.HostAliases).Ip);
        Assert.EndsWith("@ild.example:3128", EnvOf(pod, "HTTPS_PROXY"));
        Assert.True(AgentIsolationEgressTests.TryReadUrl(EgressProxyTests.Creds, EnvOf(pod, "HTTPS_PROXY"), out var scope));
        Assert.Equal(new LaunchScope(LaunchKind.Installer, Installer: "agents"), scope);
        Assert.Equal("1", EnvOf(pod, "NODE_USE_ENV_PROXY"));

        // Created before the pod, and gone with it.
        Assert.True(_api.Created.IndexOf($"networkpolicies/{pod.Metadata.Name}") < _api.Created.IndexOf($"pods/{pod.Metadata.Name}"));
        Assert.Contains($"networkpolicies/{pod.Metadata.Name}", _api.Deleted);
        Assert.Null(_api.Get<V1NetworkPolicy>("networkpolicies", pod.Metadata.Name));
    }

    [Fact]
    public async Task With_a_tools_claim_each_zone_of_the_store_is_filled_by_an_installer_pod_that_mounts_only_it_and_mounted_read_only_in_the_run()
    {
        var host = NewHost(Options(toolsClaim: "ild-tools"), [new RunAgent(ManagedAgentCatalog.Pi, "1.5.0")]);
        var installs = AnswerInstallers(AgentNodeLine, PiLine, NodeLine);

        await host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(("package.json", "{}")), "ild/wi-1-run", Repo), TestContext.Current.CancellationToken);

        Assert.Equal(2, installs.Count);
        var agents = installs.Single(i => i.Command.Contains("agentnode=node@24"));
        Assert.Equal(["agentnode=node@24", "agent=pi|@earendil-works/pi-coding-agent|1.5.0|pi"], agents.Command.TakeLast(2));
        var toolchains = installs.Single(i => i.Command.Contains("tool=node@24"));
        Assert.DoesNotContain("agentnode=node@24", toolchains.Command);
        foreach (var (pod, _) in installs) Assert.Contains($"pods/{pod}", _api.Deleted);

        var agentInstaller = Installer(agents.Pod);
        Assert.Equal("ild-tools", agentInstaller.Spec.Volumes.Single().PersistentVolumeClaim.ClaimName);
        Assert.Null(agentInstaller.Spec.Volumes.Single().PersistentVolumeClaim.ReadOnlyProperty);
        Assert.False(agentInstaller.Metadata.Labels.ContainsKey(RunPaths.RunLabel));
        var agentMount = agentInstaller.Spec.Containers.Single().VolumeMounts.Single();
        Assert.Equal((RunToolStore.Root, "ild", false), (agentMount.MountPath, agentMount.SubPath, agentMount.ReadOnlyProperty));
        var toolchainMount = Installer(toolchains.Pod).Spec.Containers.Single().VolumeMounts.Single();
        Assert.Equal((RunToolStore.ToolchainsRoot, "toolchains"), (toolchainMount.MountPath, toolchainMount.SubPath));

        var run = _api.Get<V1Pod>("pods", Name(_run))!;
        var claim = run.Spec.Volumes.Single(v => v.PersistentVolumeClaim?.ClaimName == "ild-tools");
        Assert.True(claim.PersistentVolumeClaim.ReadOnlyProperty);
        var mounts = run.Spec.Containers.Single().VolumeMounts.Where(m => m.Name == claim.Name).ToList();
        Assert.Equal([(RunToolStore.ToolchainsRoot, "toolchains"), (RunToolStore.Root, "ild")], mounts.Select(m => (m.MountPath, m.SubPath)).OrderBy(m => m.MountPath));
        Assert.All(mounts, m => Assert.True(m.ReadOnlyProperty));
        var path = run.Spec.Containers.Single().Env.Single(e => e.Name == "PATH").Value;
        Assert.StartsWith("/opt/ild-toolchains/mise/installs/node/24.11.0/bin:/opt/ild-tools/agents/pi/1.5.0/wrap:", path);
    }

    [Fact]
    public async Task A_repositorys_own_tools_are_installed_into_its_own_folder_by_a_pod_that_cannot_see_the_agents_or_another_repository()
    {
        var host = NewHost(Options(toolsClaim: "ild-tools"), [new RunAgent(ManagedAgentCatalog.Pi, "1.5.0")]);
        var installs = AnswerInstallers(AgentNodeLine, PiLine, NodeLine, PrettierLine(PrettierFolder));
        var repo = MakeBaseRepository(("package.json", "{}"), ("mise.toml", "[tools]\n\"npm:prettier\" = \"3\"\n"));

        await host.CreateAsync(new RunEnvironmentRequest(_run, repo, "ild/wi-1-run", Repo), TestContext.Current.CancellationToken);

        var installer = Installer(installs.Single(i => i.Command.Contains("tool=npm:prettier@3")).Pod);
        Assert.Equal(PrettierFolder, EnvOf(installer, "ILD_TOOLS_ROOT"));
        Assert.DoesNotContain(installer.Spec.Containers.Single().Env, e => e.Name == "npm_config_ignore_scripts");
        var mounts = installer.Spec.Containers.Single().VolumeMounts;
        Assert.Equal(
            [(RunToolStore.RepositoryToolsRoot, $"repo-tools/{Repo:N}", (bool?)false), (RunToolStore.ToolchainsRoot, "toolchains", true)],
            mounts.Select(m => (m.MountPath, m.SubPath, m.ReadOnlyProperty)).OrderBy(m => m.MountPath));
        Assert.StartsWith("/opt/ild-toolchains/mise/installs/node/24.11.0/bin:", EnvOf(installer, "PATH"), StringComparison.Ordinal);
        Assert.DoesNotContain(mounts, m => m.MountPath == RunToolStore.Root);

        var run = _api.Get<V1Pod>("pods", Name(_run))!;
        Assert.Contains(run.Spec.Containers.Single().VolumeMounts, m => m.SubPath == $"repo-tools/{Repo:N}" && m.ReadOnlyProperty == true);
        Assert.StartsWith(RepoZonePath(PrettierFolder), run.Spec.Containers.Single().Env.Single(e => e.Name == "PATH").Value.Split(':').Single(p => p.StartsWith(RunToolStore.RepositoryToolsRoot, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Another_repositorys_run_does_not_mount_the_first_repositorys_folder()
    {
        var host = NewHost(Options(toolsClaim: "ild-tools"));
        AnswerInstallers(NodeLine, PrettierLine(PrettierFolder));
        var repo = MakeBaseRepository(("package.json", "{}"), ("mise.toml", "[tools]\n\"npm:prettier\" = \"3\"\n"));
        var other = MakeBaseRepositoryIn("other", ("package.json", "{}"));
        var otherRun = Guid.NewGuid();

        await host.CreateAsync(new RunEnvironmentRequest(_run, repo, "b", Repo), TestContext.Current.CancellationToken);
        await host.CreateAsync(new RunEnvironmentRequest(otherRun, other, "b", OtherRepo), TestContext.Current.CancellationToken);

        var mounts = _api.Get<V1Pod>("pods", Name(otherRun))!.Spec.Containers.Single().VolumeMounts;
        Assert.DoesNotContain(mounts, m => m.MountPath == RunToolStore.RepositoryToolsRoot);
        Assert.DoesNotContain(mounts, m => m.SubPath?.StartsWith("repo-tools", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task The_installer_pod_makes_its_zones_folder_first_with_a_fixed_command_and_never_mounts_the_claims_root_in_the_container_that_installs()
    {
        var host = NewHost(Options(toolsClaim: "ild-tools"));
        var installs = AnswerInstallers(NodeLine);

        await host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(("package.json", "{}")), "b", Repo), TestContext.Current.CancellationToken);

        var spec = Installer(Assert.Single(installs, i => i.Command.Contains("tool=node@24")).Pod).Spec;
        var init = Assert.Single(spec.InitContainers);
        Assert.Equal(["mkdir", "-p", "/claim/toolchains"], init.Command);
        Assert.All(spec.Containers.Single().VolumeMounts, m => Assert.NotNull(m.SubPath));
    }

    [Fact]
    public async Task Without_a_tools_claim_a_run_has_only_its_image_and_the_startup_check_says_so()
    {
        var host = NewHost(Options(), [new RunAgent(ManagedAgentCatalog.Pi, "1.5.0")]);

        await host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(("package.json", "{}")), "ild/wi-1-run", Repo), TestContext.Current.CancellationToken);
        await host.CheckAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain(_api.Created, c => c.StartsWith("pods/ild-tools-", StringComparison.Ordinal));
        var run = _api.Get<V1Pod>("pods", Name(_run))!;
        Assert.DoesNotContain(run.Spec.Containers.Single().Env, e => e.Name == "PATH");
        Assert.Contains(_log.Warnings, w => w.Contains("ILD_K8S_TOOLS_CLAIM"));
    }

    // -- Forwards ----------------------------------------------------------------

    [Fact]
    public async Task A_pod_whose_hosts_file_cannot_be_written_keeps_the_loopback_form_and_says_so_once()
    {
        await CreateRunAsync();
        _api.OnExec = e => e.ExitAsync(e.Command.Contains(ExecRunHost.HostsScript) ? 3 : 0);
        _host = NewHost(Options(), services: new ExecRunHostServices { Forwards = _ => Task.FromResult<IReadOnlyList<RunForward>>([new(15432, "postgres", 5432)]) });
        var ct = TestContext.Current.CancellationToken;

        for (var i = 0; i < 2; i++)
            using (var process = await _host.StartCommandAsync(RunCommand.Prepared(Command(WorkingDirectory, "make-it"), _run), ct))
                await process.WaitForExitAsync(ct);

        // The hosts script runs as the pod's own user (the exec has no other), and the relay gets no address.
        var syncs = _api.Execs.Where(e => e.Command.Contains(ExecRunHost.ForwardsScript)).ToList();
        Assert.Equal(2, syncs.Count);
        Assert.All(syncs, sync => Assert.Equal(["15432", "postgres", "5432", "-"], sync.Command.TakeLast(4)));
        Assert.Single(_log.Warnings, w => w.Contains("hosts file"));
    }

    // -- Exec --------------------------------------------------------------------

    [Fact]
    public async Task A_dropped_stream_fails_the_command_instead_of_leaving_it_waiting()
    {
        await CreateRunAsync();
        _api.OnExec = async e =>
        {
            await e.WriteStdoutAsync("partial");
            await e.DropAsync();
        };

        using var process = await _host.StartCommandAsync(RunCommand.Prepared(Command(WorkingDirectory, "long-job"), _run), TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        Assert.NotEqual(0, process.ExitCode);
        Assert.Equal("partial", await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken));
        Assert.Contains("connection to the run's pod", await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task An_agent_launch_runs_the_cli_by_name_as_the_pod_has_it_and_without_the_local_uid_crossing()
    {
        await CreateRunAsync();
        var psi = Command(WorkingDirectory, "/data/agents/claude-code/v1/node_modules/.bin/claude", "-p");

        using var process = await _host.StartCommandAsync(
            RunCommand.Agent(psi, _run, null, NetworkMode.Off, new Dictionary<string, string?>
            {
                ["FROM_CONTEXT"] = "1", ["OPENAI_BASE_URL"] = "http://ild.example:8080/gateway",
            }), TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        var exec = _api.Execs.Last();
        Assert.DoesNotContain("/usr/bin/setpriv", exec.Command);
        Assert.Equal(["claude", "-p"], exec.Command.TakeLast(2));
        Assert.Contains("FROM_CONTEXT=1", Env(exec));
        Assert.Contains("OPENAI_BASE_URL=http://ild.example:8080/gateway", Env(exec));
    }

    [Fact]
    public async Task An_agent_prompt_of_500_KB_reaches_the_exec_over_stdin_and_is_not_in_its_command()
    {
        await CreateRunAsync();
        var prompt = new string('p', 500_000);
        var services = new ServiceCollection();
        services.AddSingleton<IRunHost>(_host);
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var agentSeen = false;
        _api.OnExec = async e =>
        {
            if (e.WantsStdin && !e.Tty)
            {
                var stdin = await e.ReadStdinToEndAsync();
                if (e.Joined.Contains("setsid -w", StringComparison.Ordinal) && stdin.Length >= prompt.Length) agentSeen = true;
            }
            await e.ExitAsync(0);
        };

        await new ClaudeCodeAdapter(scopes).ExecuteAsync(new AgentExecutionContext(
            Provider: new AiProvider { Name = "k8s-claude", Type = "claude-code", BaseUrl = string.Empty, Model = string.Empty, Config = "{\"binaryPath\":\"claude\"}" },
            Prompt: prompt,
            RunContext: new LoopRunContext(_run, "wi", "t", "d", WorkingDirectory, "main", [], null),
            ExecutionCount: 0,
            Cancel: TestContext.Current.CancellationToken));

        var launch = LaunchExec();
        Assert.True(launch.WantsStdin);
        Assert.True(agentSeen);
        Assert.Equal(prompt, Encoding.UTF8.GetString(await launch.ReadStdinToEndAsync()));
        Assert.All(_api.Execs, e => Assert.DoesNotContain(e.Command.Concat(Env(e)), c => c.Contains("pppppppppp", StringComparison.Ordinal)));
    }

    // -- The direct route (network mode Off) -------------------------------------

    private string OpenPolicyName => RunNames.OpenPolicy(Name(_run));

    private async Task<IRunProcess> StartAsync(NetworkMode mode, bool prepared = false, KubernetesRunHost? host = null)
    {
        var process = await LaunchAsync(mode, prepared, host);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return process;
    }

    // A launch that is not waited for, so one that is held keeps running.
    private async Task<IRunProcess> LaunchAsync(NetworkMode mode, bool prepared = false, KubernetesRunHost? host = null)
    {
        var psi = Command(WorkingDirectory, "ssh", "-T", "git@github.com");
        var command = prepared ? RunCommand.Prepared(psi, _run, networkMode: mode) : RunCommand.Agent(psi, _run, Guid.NewGuid(), mode, null);
        return await (host ?? _host).StartCommandAsync(command, TestContext.Current.CancellationToken);
    }

    private static bool IsOffLaunch(FakeExec e) => e.Joined.Contains($"/{ExecRunHost.OffPrefix}", StringComparison.Ordinal) && e.Joined.Contains("setsid -w", StringComparison.Ordinal);

    // The exec of every launch in mode Off stays running until released; anything else ends at once.
    private TaskCompletionSource HoldOffLaunches()
    {
        var release = new TaskCompletionSource();
        _api.OnExec = async e =>
        {
            if (IsOffLaunch(e)) await release.Task;
            await e.ExitAsync(0);
        };
        return release;
    }

    // As if the pod always said a process group in mode Off were alive, which is all a run can make it say.
    private void PlantAnOffFile()
        => _api.OnExec = e => e.ExitAsync(e.Joined.Contains("setsid -w", StringComparison.Ordinal) ? 0 : 1);

    private async Task<IRunProcess> ChatLaunchAsync(Guid chat, NetworkMode mode)
        => await _host.StartCommandAsync(RunCommand.Prepared(Command(ChatFolder(chat), "git", "status"), chat, networkMode: mode), TestContext.Current.CancellationToken);

    private string ChatOpenPolicyName => RunNames.OpenPolicy(ChatPodName);

    private static readonly string[] ProxyVariables = ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy", "NODE_USE_ENV_PROXY", "NO_PROXY", "no_proxy"];

    [Fact]
    public async Task A_launch_stages_the_check_shim_with_its_wrappers_executable_and_swaps_its_directory_for_the_staged_one_at_the_front_of_the_PATH()
    {
        var readRoot = Path.Combine(_scratch, "agent-read");
        var shim = Directory.CreateDirectory(Path.Combine(readRoot, "ild-check-shim", _run.ToString("N"))).FullName;
        var wrapper = Path.Combine(shim, "dotnet");
        var config = Path.Combine(shim, "config.json");
        File.WriteAllText(wrapper, "#!/bin/sh\n");
        File.WriteAllText(config, "{}");
        _host = NewHost(Options(), agentReadRoot: readRoot);
        await CreateRunAsync();
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.ExitAsync(0);
        };

        using var process = await _host.StartCommandAsync(
            RunCommand.Agent(Command(WorkingDirectory, "claude"), _run, null, NetworkMode.Monitor, new Dictionary<string, string?> { ["PATH"] = $"{shim}:/opt/bin" }, [wrapper, config])
                with { FilesExecutable = [wrapper] },
            TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        var staged = $"{RunPaths.AgentReadDirectory}/ild-check-shim/{_run:N}";
        var writes = _api.Execs.Where(e => e.Command.Contains(ExecRunHost.WriteFileScript)).Select(e => (Path: e.Command[^2], Mode: e.Command[^1])).ToList();
        Assert.Contains(($"{staged}/dotnet", "rx"), writes);
        Assert.Contains(($"{staged}/config.json", "ro"), writes);
        var launch = LaunchExec();
        Assert.Contains($"{staged}:/opt/bin", launch.Command.Concat(Env(launch)).SelectMany(c => c.Split(new[] { '=', ' ', '"', '\'' }, StringSplitOptions.RemoveEmptyEntries)));
        Assert.DoesNotContain(launch.Command.Concat(Env(launch)), c => c.Contains(readRoot, StringComparison.Ordinal));
    }

    // The exec of a started command: the one that runs the wrapper. Its environment is in the file the wrapper sources.
    private FakeExec LaunchExec() => _api.Execs.Last(e => e.Command.Any(c => c.Contains("setsid -w", StringComparison.Ordinal)));

    private IReadOnlyList<string> Env(FakeExec exec) => _api.EnvironmentOf(exec);

    private IEnumerable<string> LaunchProxyVariables()
        => Env(LaunchExec()).Where(c => ProxyVariables.Any(v => c.StartsWith(v + "=", StringComparison.Ordinal)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_launch_in_off_makes_an_allow_all_egress_policy_owned_by_the_runs_secret_and_gets_no_proxy_variables(bool prepared)
    {
        await CreateRunAsync();
        Assert.Null(_api.Get<V1NetworkPolicy>("networkpolicies", OpenPolicyName));

        using var process = await StartAsync(NetworkMode.Off, prepared);

        var policy = _api.Get<V1NetworkPolicy>("networkpolicies", OpenPolicyName)!;
        Assert.Equal(["Egress"], policy.Spec.PolicyTypes);
        Assert.Empty(Assert.Single(policy.Spec.Egress).To ?? []);
        Assert.Empty(Assert.Single(policy.Spec.Egress).Ports ?? []);
        Assert.Equal(_run.ToString("N"), policy.Spec.PodSelector.MatchLabels["ild/run"]);
        Assert.Equal("ild", policy.Metadata.Labels["app.kubernetes.io/managed-by"]);
        Assert.Equal(Instance, policy.Metadata.Labels["ild/instance"]);
        Assert.Equal(_run.ToString("N"), policy.Metadata.Labels["ild/run"]);
        Assert.Equal("open", policy.Metadata.Labels["ild/role"]);
        var owner = Assert.Single(policy.Metadata.OwnerReferences);
        Assert.Equal("ConfigMap", owner.Kind);
        Assert.Equal(Name(_run), owner.Name);
        Assert.Empty(LaunchProxyVariables());
        // The run's own policy is untouched: the route is another policy on top of it.
        Assert.Equal(["Ingress", "Egress"], _api.Get<V1NetworkPolicy>("networkpolicies", Name(_run))!.Spec.PolicyTypes);
    }

    [Theory]
    [InlineData(NetworkMode.Monitor)]
    [InlineData(NetworkMode.Whitelist)]
    public async Task Returning_to_a_proxied_mode_with_no_off_process_left_deletes_the_open_policy(NetworkMode mode)
    {
        await CreateRunAsync();
        using (await StartAsync(NetworkMode.Off)) { }
        Assert.NotNull(_api.Get<V1NetworkPolicy>("networkpolicies", OpenPolicyName));

        using var process = await StartAsync(mode);

        Assert.Null(_api.Get<V1NetworkPolicy>("networkpolicies", OpenPolicyName));
        Assert.Contains($"networkpolicies/{OpenPolicyName}", _api.Deleted);
        Assert.NotEmpty(LaunchProxyVariables());
    }


    [Fact]
    public async Task A_planted_off_file_does_not_keep_the_open_policy_once_ilds_own_off_launches_have_ended()
    {
        await CreateRunAsync();
        using (await StartAsync(NetworkMode.Off)) { }
        PlantAnOffFile();

        using var process = await StartAsync(NetworkMode.Monitor);

        Assert.Null(_api.Get<V1NetworkPolicy>("networkpolicies", OpenPolicyName));
        Assert.NotEmpty(LaunchProxyVariables());
    }

    [Fact]
    public async Task A_restarted_ild_closes_an_open_policy_it_finds_on_its_first_proxied_launch()
    {
        await CreateRunAsync();
        var release = HoldOffLaunches();
        using var off = await LaunchAsync(NetworkMode.Off);
        _api.OnExec = e => e.ExitAsync(0);
        var restarted = NewHost(Options());

        using var process = await StartAsync(NetworkMode.Monitor, host: restarted);

        Assert.Null(_api.Get<V1NetworkPolicy>("networkpolicies", OpenPolicyName));
        release.SetResult();
    }

    [Fact]
    public async Task A_planted_off_file_does_not_keep_the_chat_pods_open_policy_once_no_off_chat_launch_is_live()
    {
        var ended = Guid.NewGuid();
        var other = Guid.NewGuid();
        await _host.CreateChatFolderAsync(ended, "/unused", TestContext.Current.CancellationToken);
        await _host.CreateChatFolderAsync(other, "/unused", TestContext.Current.CancellationToken);
        using (var off = await ChatLaunchAsync(ended, NetworkMode.Off)) await off.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(_api.Get<V1NetworkPolicy>("networkpolicies", ChatOpenPolicyName));
        PlantAnOffFile();

        using var process = await ChatLaunchAsync(other, NetworkMode.Monitor);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.Null(_api.Get<V1NetworkPolicy>("networkpolicies", ChatOpenPolicyName));
    }


    [Fact]
    public async Task Two_pods_in_off_cannot_reach_each_other_because_a_pods_policy_takes_ingress_from_ilds_pod_only_and_the_open_policy_adds_none()
    {
        await CreateRunAsync();
        using var process = await StartAsync(NetworkMode.Off);

        foreach (var name in new[] { Name(_run), OpenPolicyName })
        {
            var spec = _api.Get<V1NetworkPolicy>("networkpolicies", name)!.Spec;
            if (name == OpenPolicyName)
            {
                Assert.DoesNotContain("Ingress", spec.PolicyTypes);
                Assert.Empty(spec.Ingress ?? []);
                continue;
            }
            Assert.Contains("Ingress", spec.PolicyTypes);
            var from = Assert.Single(Assert.Single(spec.Ingress).FromProperty);
            Assert.Equal(Options().IldPodSelector, from.PodSelector.MatchLabels);
            Assert.Equal(new Dictionary<string, string> { ["kubernetes.io/metadata.name"] = "ild-system" }, from.NamespaceSelector.MatchLabels);
            Assert.Null(from.IpBlock);
        }
    }

    [Fact]
    public async Task The_runs_that_have_a_direct_route_are_the_ones_with_an_open_policy()
    {
        await CreateRunAsync();
        Assert.Empty(await _host.DirectRoutesAsync(TestContext.Current.CancellationToken));

        using var process = await StartAsync(NetworkMode.Off);

        Assert.Equal([new DirectRoute(_run, Chat: false)], await _host.DirectRoutesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_sweep_removes_an_open_policy_a_dead_run_left_and_deleting_the_run_removes_it_too()
    {
        var ct = TestContext.Current.CancellationToken;
        var dead = Guid.NewGuid();
        _api.Seed("networkpolicies", RunNames.OpenPolicy(Name(dead)), Instance, dead);

        var leftover = Assert.Single(await _host.ListLeftoversAsync(new HashSet<Guid>(), ct));
        Assert.Equal(dead.ToString("N"), leftover.Location);
        Assert.True(await _host.DeleteLeftoverAsync(leftover, ct));

        Assert.Contains($"networkpolicies/{RunNames.OpenPolicy(Name(dead))}", _api.Deleted);
        Assert.Null(_api.Get<V1NetworkPolicy>("networkpolicies", RunNames.OpenPolicy(Name(dead))));
    }

    [Fact]
    public async Task Ending_the_run_takes_the_open_policy_with_its_secret()
    {
        var env = await CreateRunAsync();
        using (await StartAsync(NetworkMode.Off)) { }

        await _host.DeleteAsync(env, TestContext.Current.CancellationToken);

        Assert.Null(_api.Get<V1NetworkPolicy>("networkpolicies", OpenPolicyName));
    }

    [Fact]
    public async Task The_sweep_removes_the_chat_pods_open_policy_when_the_pod_is_gone()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = RunNames.OpenPolicy(RunNames.Chat(Instance));
        _api.Seed("networkpolicies", name, Instance, Guid.Empty);
        // Not a run's: it carries no run label.
        _api.Get<V1NetworkPolicy>("networkpolicies", name)!.Metadata.Labels.Remove("ild/run");
        _api.Get<V1NetworkPolicy>("networkpolicies", name)!.Metadata.Labels["ild/role"] = "open";

        var leftover = Assert.Single(await _host.ListLeftoversAsync(new HashSet<Guid>(), ct), l => l.Location == name);
        Assert.True(await _host.DeleteLeftoverAsync(leftover, ct));

        Assert.Null(_api.Get<V1NetworkPolicy>("networkpolicies", name));
    }

    [Fact]
    public async Task A_run_that_asks_for_dns_still_gets_the_alias_cluster_dns_cannot_resolve()
    {
        _host = NewHost(Options() with { IldUrl = "http://ild:8080" });
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.ExitAsync(0);
        };
        await _host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "ild/wi-1-run", Repo, Dns: true), TestContext.Current.CancellationToken);

        var spec = _api.Get<V1Pod>("pods", Name(_run))!.Spec;
        Assert.Null(spec.DnsPolicy);
        Assert.Contains("ild-api", Assert.Single(spec.HostAliases).Hostnames);
    }

    [Fact]
    public async Task Ild_is_reached_by_the_name_ild_api_which_the_run_is_given_as_a_host_alias()
    {
        _host = NewHost(Options() with { IldUrl = "http://ild:8080" });
        await CreateRunAsync();
        var psi = Command(WorkingDirectory, "curl");

        using var process = await _host.StartCommandAsync(RunCommand.Prepared(psi, _run), TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        var noProxy = Assert.Single(Env(_api.Execs.Last()), c => c.StartsWith("NO_PROXY=", StringComparison.Ordinal))[9..].Split(',');
        Assert.Contains("ild-api", noProxy);
        Assert.DoesNotContain(noProxy, e => "x.preview.ild".EndsWith(e.TrimStart('.'), StringComparison.Ordinal) && e is not ("localhost" or "127.0.0.1" or "::1" or "[::1]"));
        Assert.Equal("http://ild-api:8080", _host.GatewayApiUrl(null, RunPaths.WorkingDirectory(_run)));
        var mcp = IldMcpServer.BuildEnvironment(null, environment: new RunFacingEnvironment(new TestProcessEnvironment { { "ILD_API_URL", "http://ild:8080" } }, _host, RunPaths.WorkingDirectory(_run)));
        Assert.Contains(new Uri((string)mcp["ILD_API_URL"]!).Host, noProxy);
        var names = Assert.Single(_api.Get<V1Pod>("pods", Name(_run))!.Spec.HostAliases).Hostnames;
        Assert.Contains("ild-api", names);
    }

    [Fact]
    public async Task The_policy_leaves_out_the_gateway_listener_port_when_it_is_switched_off()
    {
        _host = NewHost(Options() with { GatewayTlsPort = 0 });
        await CreateRunAsync();

        var toIld = _api.Get<V1NetworkPolicy>("networkpolicies", Name(_run))!.Spec.Egress[0];
        Assert.Equal([8080, 3128], toIld.Ports.Select(p => int.Parse(p.Port.Value)).ToArray());
    }

    // -- Every command gets the proxy and its declared files ----------------------

    [Fact]
    public async Task No_exec_url_carries_the_launchs_proxy_credential_which_travels_in_the_pods_env_file()
    {
        await CreateRunAsync();

        using var process = await _host.StartCommandAsync(
            RunCommand.Agent(Command(WorkingDirectory, "claude", "-p", "hi"), _run, Guid.NewGuid(), NetworkMode.Monitor, null),
            TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        // The credential is the password of the proxy URL, which is in the environment of the launch.
        var proxyUrl = Assert.Single(Env(_api.Execs.Last()), e => e.StartsWith("HTTPS_PROXY=", StringComparison.Ordinal))["HTTPS_PROXY=".Length..];
        var credential = new Uri(proxyUrl).UserInfo.Split(':', 2)[1];
        Assert.True(credential.Length >= 16);
        Assert.NotEmpty(_api.Execs);
        foreach (var exec in _api.Execs)
        {
            // What the API server logs for an exec is its URL: the pod, the container and the command's arguments.
            Assert.DoesNotContain(credential, exec.Joined, StringComparison.Ordinal);
            Assert.DoesNotContain("HTTPS_PROXY=", exec.Joined, StringComparison.Ordinal);
        }
    }

    // -- Delete and sweep --------------------------------------------------------

    [Fact]
    public async Task Delete_removes_the_pod_first_then_the_owner_and_the_cluster_garbage_collects_the_rest()
    {
        var env = await CreateRunAsync();
        var violations = GuardPolicies();

        await _host.DeleteAsync(env, TestContext.Current.CancellationToken);

        Assert.Equal([$"pods/{Name(_run)}", $"configmaps/{Name(_run)}"], _api.Deleted);
        Assert.Empty(_api.Names("pods"));
        Assert.Empty(_api.Names("persistentvolumeclaims"));
        Assert.Empty(_api.Names("networkpolicies"));
        Assert.Empty(violations);
    }

    // Records every NetworkPolicy delete that arrives while the pod it protects still exists.
    private List<string> GuardPolicies()
    {
        var violations = new List<string>();
        _api.BeforeDelete = what =>
        {
            if (what.StartsWith("networkpolicies/", StringComparison.Ordinal))
            {
                var policy = what["networkpolicies/".Length..];
                var pod = policy.EndsWith("-open", StringComparison.Ordinal) ? policy[..^"-open".Length] : policy;
                if (_api.Get<V1Pod>("pods", pod) is not null) violations.Add(what);
            }
            return Task.CompletedTask;
        };
        return violations;
    }

    [Fact]
    public async Task A_pod_stuck_terminating_is_deleted_with_a_grace_period_of_0_and_the_runs_policies_go_only_after_that()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = NewHost(Options() with { ReadyTimeout = TimeSpan.FromMilliseconds(50) });
        var dead = Guid.NewGuid();
        SeedRun(dead, Instance);
        _api.Seed("networkpolicies", RunNames.OpenPolicy(Name(dead)), Instance, dead);
        _api.Get<V1Pod>("pods", Name(dead))!.Metadata.DeletionTimestamp = DateTime.UtcNow;
        var violations = GuardPolicies();

        Assert.True(await host.DeleteLeftoverAsync(new RunLeftover(KubernetesRunHost.RunLeftoverKind, dead.ToString("N")), ct));

        Assert.Empty(_api.Names("pods"));
        Assert.Equal(2, _api.Deleted.Count(d => d == $"pods/{Name(dead)}"));
        Assert.Empty(_api.Names("networkpolicies"));
        Assert.Contains($"networkpolicies/{Name(dead)}", _api.Deleted);
        Assert.Empty(violations);
    }

    [Fact]
    public async Task An_installers_policy_is_deleted_only_after_its_pod_is_gone()
    {
        var host = NewHost(Options(toolsClaim: "ild-tools"), [new RunAgent(ManagedAgentCatalog.Pi, "1.5.0")]);
        var violations = GuardPolicies();
        AnswerInstallers(AgentNodeLine, PiLine, NodeLine);

        await host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "ild/wi-1-run", Repo), TestContext.Current.CancellationToken);

        Assert.Contains(_api.Deleted, d => d.StartsWith("networkpolicies/ild-tools-", StringComparison.Ordinal));
        Assert.Empty(violations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_removal_of_an_installer_pod_leaves_it_and_its_policy_to_the_sweep_and_fails_nothing(bool timesOut)
    {
        var ct = TestContext.Current.CancellationToken;
        var client = timesOut ? new k8s.Kubernetes(new k8s.KubernetesClientConfiguration { Host = _api.Address }, new InstallerDeleteTimesOut()) : null;
        var host = NewHost(Options(toolsClaim: "ild-tools"), [new RunAgent(ManagedAgentCatalog.Pi, "1.5.0")], client: client);
        AnswerInstallers(AgentNodeLine, PiLine, NodeLine);
        if (!timesOut)
            _api.BeforeDelete = what => what.StartsWith("pods/ild-tools-", StringComparison.Ordinal)
                ? throw new InvalidOperationException("the API server fails")
                : Task.CompletedTask;

        await host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "ild/wi-1-run", Repo), ct);

        var pod = Assert.Single(_installerPods.Keys);
        Assert.NotNull(_api.Get<V1NetworkPolicy>("networkpolicies", pod));
        Assert.Equal(pod, Assert.Single(await host.ListLeftoversAsync(new HashSet<Guid> { _run }, ct)).Location);
    }

    // What the client throws when the API server does not answer a delete within its timeout.
    private sealed class InstallerDeleteTimesOut : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => request.Method == HttpMethod.Delete && request.RequestUri!.AbsolutePath.Contains("/pods/ild-tools-", StringComparison.Ordinal)
                ? throw new TaskCanceledException("the request timed out")
                : base.SendAsync(request, cancellationToken);
    }

    [Fact]
    public async Task A_sign_in_pod_has_an_egress_policy_made_before_it()
    {
        _api.OnExec = async e =>
        {
            if (e.WantsStdin && !e.Tty) await e.ReadStdinToEndAsync();
            if (!e.Tty) await e.ExitAsync(0);
        };
        var ct = TestContext.Current.CancellationToken;

        await using var signIn = await _host.OpenSignInAsync(null, "claude", [], 80, 24, ct);
        var pod = SignInPod();
        var policy = _api.Get<V1NetworkPolicy>("networkpolicies", pod)!;
        Assert.True(_api.Created.IndexOf($"networkpolicies/{pod}") < _api.Created.IndexOf($"pods/{pod}"));
        Assert.Equal(["Ingress", "Egress"], policy.Spec.PolicyTypes);
        Assert.Empty(policy.Spec.Ingress);
        Assert.Empty(Assert.Single(policy.Spec.Egress).To ?? []);
        Assert.Equal(_api.Get<V1Pod>("pods", pod)!.Metadata.Labels["ild/signin"], policy.Spec.PodSelector.MatchLabels["ild/signin"]);
    }

    [Fact]
    public async Task A_sign_in_policy_left_without_its_pod_is_a_leftover_and_deleted()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = "ild-signin-" + Guid.NewGuid().ToString("N");
        _api.SeedSignIn(name, Instance, "networkpolicies");

        var leftover = Assert.Single(await _host.ListLeftoversAsync(new HashSet<Guid>(), ct));

        Assert.Equal(name, leftover.Location);
        Assert.True(await _host.DeleteLeftoverAsync(leftover, ct));
        Assert.Empty(_api.Names("networkpolicies"));
    }

    [Fact]
    public async Task The_owner_is_a_config_map_and_every_owner_reference_is_of_that_kind()
    {
        await CreateRunAsync();
        using var process = await StartAsync(NetworkMode.Off);

        var owner = _api.Get<V1ConfigMap>("configmaps", Name(_run))!;
        Assert.Equal(_run.ToString("N"), owner.Data["run"]);
        foreach (var meta in new[]
        {
            _api.Get<V1PersistentVolumeClaim>("persistentvolumeclaims", Name(_run))!.Metadata,
            _api.Get<V1NetworkPolicy>("networkpolicies", Name(_run))!.Metadata,
            _api.Get<V1NetworkPolicy>("networkpolicies", OpenPolicyName)!.Metadata,
            _api.Get<V1Pod>("pods", Name(_run))!.Metadata,
        })
            Assert.Equal("ConfigMap", Assert.Single(meta.OwnerReferences).Kind);
    }

    [Fact]
    public async Task The_settings_warning_names_a_missing_default_deny_and_is_silent_when_it_is_there()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Contains("default-deny", await _host.WarningAsync(ct));

        // Other policies do not count, nor one that allows something.
        _api.Seed("networkpolicies", "other", Instance, Guid.NewGuid());
        Assert.NotNull(await _host.WarningAsync(ct));

        _api.SeedPolicy("ild-default-deny", new V1NetworkPolicySpec
        {
            PodSelector = new V1LabelSelector { MatchLabels = new Dictionary<string, string> { ["app.kubernetes.io/managed-by"] = "ild" } },
            PolicyTypes = ["Ingress", "Egress"],
            Egress = [new V1NetworkPolicyEgressRule()],
        });
        Assert.NotNull(await _host.WarningAsync(ct));

        _api.SeedPolicy("ild-default-deny", new V1NetworkPolicySpec
        {
            PodSelector = new V1LabelSelector { MatchLabels = new Dictionary<string, string> { ["app.kubernetes.io/managed-by"] = "ild" } },
            PolicyTypes = ["Ingress", "Egress"],
        });
        Assert.Null(await _host.WarningAsync(ct));
    }

    [Fact]
    public async Task A_default_deny_for_every_pod_of_the_namespace_counts_too()
    {
        _api.SeedPolicy("default-deny-all", new V1NetworkPolicySpec
        {
            PodSelector = new V1LabelSelector(),
            PolicyTypes = ["Ingress", "Egress"],
        });

        Assert.Null(await _host.WarningAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_settings_warning_says_nothing_when_the_policies_cannot_be_listed()
    {
        await _api.DisposeAsync();
        _api = await FakeKubernetesApi.StartAsync();
        var host = new KubernetesRunHost(new k8s.Kubernetes(new k8s.KubernetesClientConfiguration { Host = "http://127.0.0.1:1" }), Options(), FakeKubernetesApi.Namespace, new ProcessRunner(), _log);

        Assert.Null(await host.WarningAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Delete_of_a_run_that_is_already_gone_is_not_an_error()
    {
        await _host.DeleteAsync(new RunEnvironment(Guid.NewGuid(), "/ild-run/x/repo"), TestContext.Current.CancellationToken);

        Assert.Empty(_api.Deleted);
    }

    private void SeedRun(Guid run, string instance, bool secret = true, string managedBy = "ild")
    {
        if (secret) _api.Seed("configmaps", Name(run), instance, run, managedBy);
        _api.Seed("pods", Name(run), instance, run, managedBy);
        _api.Seed("persistentvolumeclaims", Name(run), instance, run, managedBy);
        _api.Seed("networkpolicies", Name(run), instance, run, managedBy);
    }

    [Fact]
    public async Task The_sweeper_deletes_finished_and_missing_runs_and_keeps_live_ones_and_other_installs_objects()
    {
        var live = Guid.NewGuid();
        var finished = Guid.NewGuid();
        var orphan = Guid.NewGuid();
        var otherInstance = Guid.NewGuid();
        var notOurs = Guid.NewGuid();
        SeedRun(live, Instance);
        SeedRun(finished, Instance);
        SeedRun(orphan, Instance, secret: false);
        SeedRun(otherInstance, "other");
        SeedRun(notOurs, Instance, managedBy: "someone-else");
        var sweeper = new RunHostSweeper(new RoutingRunHost(FakeLocal(), _host), _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { live }));

        await sweeper.SweepAsync(_host, TestContext.Current.CancellationToken);

        foreach (var kind in new[] { "configmaps", "pods", "persistentvolumeclaims", "networkpolicies" })
        {
            var left = _api.Names(kind);
            Assert.Contains(Name(live), left);
            Assert.Contains(Name(otherInstance), left);
            Assert.Contains(Name(notOurs), left);
            Assert.DoesNotContain(Name(finished), left);
            Assert.DoesNotContain(Name(orphan), left);
        }
    }

    [Fact]
    public async Task A_sweep_while_the_cluster_cannot_be_reached_lists_nothing_instead_of_failing_startup()
    {
        var unreachable = new KubernetesRunHost(
            new k8s.Kubernetes(new k8s.KubernetesClientConfiguration { Host = "http://127.0.0.1:1" }), Options(), FakeKubernetesApi.Namespace, new ProcessRunner(), _log);

        var leftovers = await unreachable.ListLeftoversAsync(new HashSet<Guid>(), TestContext.Current.CancellationToken);

        Assert.Empty(leftovers);
        Assert.Contains(_log.Warnings, w => w.Contains("Could not list"));
    }

    [Fact]
    public async Task The_startup_check_warns_when_the_storage_class_keeps_volumes_after_their_claim_is_gone()
    {
        _api.StorageClasses.Add(new V1StorageClass { Metadata = new V1ObjectMeta { Name = "run-scratch" }, Provisioner = "p", ReclaimPolicy = "Retain" });

        await _host.CheckStorageAsync(TestContext.Current.CancellationToken);

        Assert.Contains(_log.Warnings, w => w.Contains("run-scratch") && w.Contains("Retain"));
    }

    [Fact]
    public async Task The_startup_check_is_quiet_for_a_class_that_deletes_and_for_the_default_class_when_none_is_set()
    {
        _api.StorageClasses.Add(new V1StorageClass { Metadata = new V1ObjectMeta { Name = "run-scratch" }, Provisioner = "p", ReclaimPolicy = "Delete" });
        await _host.CheckStorageAsync(TestContext.Current.CancellationToken);
        Assert.Empty(_log.Warnings);

        _api.StorageClasses.Add(new V1StorageClass
        {
            Metadata = new V1ObjectMeta { Name = "std", Annotations = new Dictionary<string, string> { ["storageclass.kubernetes.io/is-default-class"] = "true" } },
            Provisioner = "p",
            ReclaimPolicy = "Retain",
        });
        var noClass = NewHost(Options() with { StorageClass = null });
        await noClass.CheckStorageAsync(TestContext.Current.CancellationToken);
        Assert.Contains(_log.Warnings, w => w.Contains("std"));
    }

    // -- Terminal, preview and routing ------------------------------------------

    [Fact]
    public async Task A_terminal_is_given_the_size_it_was_opened_with()
    {
        await CreateRunAsync();
        _api.OnExec = async e =>
        {
            while (!e.StdinSoFar().Contains('x')) await Task.Delay(10);
            await e.ExitAsync(0);
        };
        var exited = new TaskCompletionSource();

        using var pty = await _host.OpenTerminalAsync(
            new PtyOptions { Cwd = WorkingDirectory, App = "/bin/bash", Cols = 120, Rows = 30, Name = "t" }, NetworkMode.Monitor, TestContext.Current.CancellationToken);
        pty.ProcessExited += (_, _) => exited.TrySetResult();
        // The size goes over the socket ahead of the input, so it is there once the input has been answered.
        await pty.WriterStream.WriteAsync("x"u8.ToArray(), TestContext.Current.CancellationToken);
        await exited.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        var exec = _api.Execs.Last();
        Assert.True(exec.Tty);
        Assert.Contains(exec.Resizes, r => r.Contains("120") && r.Contains("30"));
    }

    private PtyOptions Terminal() => new() { Cwd = WorkingDirectory, App = "/bin/bash", Cols = 80, Rows = 24, Name = "t" };

    [Theory]
    [InlineData(NetworkMode.Monitor)]
    [InlineData(NetworkMode.Whitelist)]
    public async Task A_terminal_in_a_proxied_mode_has_no_open_policy(NetworkMode mode)
    {
        await CreateRunAsync();

        using var pty = await _host.OpenTerminalAsync(Terminal(), mode, TestContext.Current.CancellationToken);

        Assert.Null(_api.Get<V1NetworkPolicy>("networkpolicies", OpenPolicyName));
    }

    [Fact]
    public async Task A_terminal_in_off_has_the_direct_route_and_keeps_the_route_until_it_ends()
    {
        await CreateRunAsync();
        var end = new TaskCompletionSource();
        _api.OnExec = async e =>
        {
            if (e.Tty) await end.Task;
            await e.ExitAsync(0);
        };
        var exited = new TaskCompletionSource();

        using var pty = await _host.OpenTerminalAsync(Terminal(), NetworkMode.Off, TestContext.Current.CancellationToken);
        pty.ProcessExited += (_, _) => exited.TrySetResult();

        Assert.NotNull(_api.Get<V1NetworkPolicy>("networkpolicies", OpenPolicyName));

        using (await StartAsync(NetworkMode.Monitor)) { }
        Assert.NotNull(_api.Get<V1NetworkPolicy>("networkpolicies", OpenPolicyName));

        end.SetResult();
        await exited.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        using (await StartAsync(NetworkMode.Monitor)) { }
        Assert.Null(_api.Get<V1NetworkPolicy>("networkpolicies", OpenPolicyName));
    }

    [Fact]
    public async Task Closing_a_terminal_whose_shell_still_runs_ends_the_session_its_wrapper_was_given()
    {
        await CreateRunAsync();
        var end = new TaskCompletionSource();
        _api.OnExec = async e =>
        {
            if (e.Tty) await end.Task;
            await e.ExitAsync(0);
        };

        var pty = await _host.OpenTerminalAsync(Terminal(), NetworkMode.Monitor, TestContext.Current.CancellationToken);
        var shell = _api.Execs.Last(e => e.Tty);
        var session = shell.Command[^2];
        Assert.StartsWith("terminals/", session);

        pty.Dispose();

        var deadline = DateTime.UtcNow + TestLimits.Wait;
        while (!_api.Execs.Any(e => e.Command.Contains(ExecRunHost.EndTerminalScript) && e.Command[^1] == session) && DateTime.UtcNow < deadline)
            await Task.Delay(20, TestContext.Current.CancellationToken);
        end.SetResult();

        Assert.Contains(_api.Execs, e => e.Command.Contains(ExecRunHost.EndTerminalScript) && e.Command[^1] == session);
    }

    private const string GatewayToken = "gateway-token-value-1";
    private const string ApiToken = "ild-api-token-value-2";

    private static Dictionary<string, string?> Secrets() => new() { ["ANTHROPIC_API_KEY"] = GatewayToken, ["ILD_API_TOKEN"] = ApiToken };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_commands_environment_travels_only_in_a_private_file_written_over_stdin(bool asAgent)
    {
        await CreateRunAsync();
        var psi = Command(WorkingDirectory, "claude", "-p", "hi");

        using var process = await _host.StartCommandAsync(
            asAgent ? RunCommand.Agent(psi, _run, null, NetworkMode.Monitor, Secrets()) : RunCommand.Prepared(psi, _run, Secrets()),
            TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        var launch = LaunchExec();
        Assert.Contains($"ANTHROPIC_API_KEY={GatewayToken}", Env(launch));
        Assert.Contains($"ILD_API_TOKEN={ApiToken}", Env(launch));
        // The one place the secret is sent: the write of the file, by a command that has no secret in it, to a path only the command's wrapper is told.
        var write = Assert.Single(_api.Execs, e => e.Command.Contains(ExecRunHost.WriteEnvironmentFileScript));
        Assert.Contains(GatewayToken, write.StdinSoFar());
        Assert.StartsWith(RunPaths.ProcessDirectory + "/", write.Command[^1]);
        Assert.Equal(write.Command[^1], launch.Command[6]);
        Assert.Contains("umask 077", ExecRunHost.WriteEnvironmentFileScript);
    }

    [Fact]
    public async Task A_terminals_environment_travels_only_in_a_private_file_written_over_stdin()
    {
        await CreateRunAsync();

        using var pty = await _host.OpenTerminalAsync(
            new PtyOptions
            {
                Cwd = WorkingDirectory, App = "/bin/bash", Cols = 80, Rows = 24, Name = "t",
                Environment = new Dictionary<string, string> { ["ILD_API_TOKEN"] = ApiToken },
            }, NetworkMode.Monitor, TestContext.Current.CancellationToken);

        var terminal = Assert.Single(_api.Execs, e => e.Tty);
        var write = Assert.Single(_api.Execs, e => e.Command.Contains(ExecRunHost.WriteEnvironmentFileScript));
        Assert.Contains($"export ILD_API_TOKEN='{ApiToken}'", write.StdinSoFar());
        Assert.Equal(write.Command[^1], terminal.Command[5]);
        Assert.StartsWith($"{RunPaths.ProcessDirectory}/{_run:N}/", write.Command[^1]);
    }

    [Fact]
    public async Task The_preview_proxy_is_pointed_at_the_pods_address()
    {
        await CreateRunAsync();

        var target = await _host.PreviewTargetAsync(WorkingDirectory, 5173, TestContext.Current.CancellationToken);

        Assert.Equal("http://10.42.0.7:5173/", target.ToString());
    }

    [Fact]
    public void The_gateway_is_reached_at_ilds_service()
        => Assert.Equal("http://ild.example:8080", _host.GatewayApiUrl(null, RunPaths.WorkingDirectory(_run)));

    private static FakeRunHost FakeLocal() => new();

    // -- Chats -------------------------------------------------------------------

    private static string ChatPodName => "ild-chat-main";

    private static string ChatFolder(Guid chat) => RunPaths.ChatRoot(chat);

    [Fact]
    public async Task The_chat_pod_claim_and_policy_are_made_once_for_every_chat_and_carry_no_run_label()
    {
        await _host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", TestContext.Current.CancellationToken);
        await _host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", TestContext.Current.CancellationToken);

        Assert.Equal(1, _api.Created.Count(c => c == $"pods/{ChatPodName}"));
        Assert.Equal(1, _api.Created.Count(c => c == $"persistentvolumeclaims/{ChatPodName}"));
        Assert.Equal(1, _api.Created.Count(c => c == $"networkpolicies/{ChatPodName}"));

        var pod = _api.Get<V1Pod>("pods", ChatPodName)!;
        var claim = _api.Get<V1PersistentVolumeClaim>("persistentvolumeclaims", ChatPodName)!;
        var policy = _api.Get<V1NetworkPolicy>("networkpolicies", ChatPodName)!;
        foreach (var labels in new[] { pod.Metadata.Labels, claim.Metadata.Labels, policy.Metadata.Labels })
        {
            Assert.Equal("chat", labels[RunPaths.RoleLabel]);
            Assert.Equal(Instance, labels[RunPaths.InstanceLabel]);
            Assert.False(labels.ContainsKey(RunPaths.RunLabel));
        }
        Assert.Null(claim.Metadata.OwnerReferences);
        Assert.Equal("run-scratch", claim.Spec.StorageClassName);
        Assert.Equal(policy.Spec.PodSelector.MatchLabels, new Dictionary<string, string> { [RunPaths.RoleLabel] = "chat", [RunPaths.InstanceLabel] = Instance });
        Assert.Equal(["Ingress", "Egress"], policy.Spec.PolicyTypes);

        var container = pod.Spec.Containers.Single();
        Assert.Equal(RunPaths.ChatsRoot, container.WorkingDir);
        Assert.Equal(ChatPodName, pod.Spec.Volumes.Single(v => v.Name == "work").PersistentVolumeClaim.ClaimName);
        Assert.Equal(RunPaths.ChatsRoot, container.VolumeMounts.Single(v => v.Name == "work").MountPath);
        Assert.Null(container.Resources.Limits);
        Assert.NotEmpty(container.Resources.Requests);
        AssertAdaIdentity(container);
        Assert.Equal("1", container.Env.Single(e => e.Name == "DO_NOT_TRACK").Value);
        Assert.DoesNotContain(container.VolumeMounts, v => v.Name == "tools");
    }

    [Fact]
    public async Task The_chat_pod_mounts_the_agents_and_toolchain_zones_read_only_whenever_there_is_a_store_and_never_a_repositorys()
    {
        var host = NewHost(Options(toolsClaim: "ild-tools"));

        await host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", TestContext.Current.CancellationToken);

        var pod = _api.Get<V1Pod>("pods", ChatPodName)!;
        Assert.True(pod.Spec.Volumes.Single(v => v.Name == "tools").PersistentVolumeClaim.ReadOnlyProperty);
        var mounts = pod.Spec.Containers.Single().VolumeMounts.Where(v => v.Name == "tools").OrderBy(m => m.MountPath).ToList();
        Assert.Equal([(RunToolStore.ToolchainsRoot, "toolchains"), (RunToolStore.Root, "ild")], mounts.Select(m => (m.MountPath, m.SubPath)));
        Assert.All(mounts, m => Assert.True(m.ReadOnlyProperty));
    }

    [Fact]
    public async Task A_chat_does_not_get_the_tools_only_a_repository_may_hold()
    {
        var host = NewHost(Options(toolsClaim: "ild-tools"));
        var chat = Guid.NewGuid();
        var installs = AnswerInstallers(NodeLine, PrettierLine(PrettierFolder));
        var repo = MakeBaseRepository(("package.json", "{}"), ("mise.toml", "[tools]\n\"npm:prettier\" = \"3\"\n"));

        await host.AddChatToolsAsync(ChatFolder(chat), repo, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(installs, i => i.Command.Any(a => a.Contains("npm:", StringComparison.Ordinal)));
        Assert.Contains(_log.At(Microsoft.Extensions.Logging.LogLevel.Information), m => m.Contains("npm:prettier@3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Install_scripts_are_off_in_the_agents_and_toolchain_zones_and_on_in_a_repositorys_unless_it_opts_out()
    {
        var host = NewHost(Options(toolsClaim: "ild-tools"), [new RunAgent(ManagedAgentCatalog.Pi, "1.5.0")]);
        var installs = AnswerInstallers(AgentNodeLine, PiLine, NodeLine, PrettierLine(PrettierFolder));
        var repo = MakeBaseRepository(("package.json", "{}"), ("mise.toml", "[tools]\n\"npm:prettier\" = \"3\"\n"));

        await host.CreateAsync(new RunEnvironmentRequest(_run, repo, "b", Repo), TestContext.Current.CancellationToken);

        foreach (var (pod, command) in installs)
        {
            var env = Installer(pod).Spec.Containers.Single().Env;
            var ignores = env.Any(e => e.Name == "npm_config_ignore_scripts" && e.Value == "true");
            Assert.Equal(!command.Contains("tool=npm:prettier@3"), ignores);
        }
    }

    [Fact]
    public async Task A_repository_that_opts_out_of_install_scripts_gets_them_off_in_its_zone_too()
    {
        var host = NewHost(Options(toolsClaim: "ild-tools"));
        var folder = RunToolStore.RepositoryFolder([new RunTool("npm:prettier", "3")], true, ["node@24.11.0"]);
        var installs = AnswerInstallers(NodeLine, PrettierLine(folder));
        var repo = MakeBaseRepository(("package.json", "{}"), ("mise.toml", "[tools]\n\"npm:prettier\" = \"3\"\n"), ("ild.config.json", """{"run":{"ignoreScripts":true}}"""));

        await host.CreateAsync(new RunEnvironmentRequest(_run, repo, "b", Repo), TestContext.Current.CancellationToken);

        var installer = Installer(installs.Single(i => i.Command.Contains("tool=npm:prettier@3")).Pod);
        Assert.Contains(installer.Spec.Containers.Single().Env, e => e.Name == "npm_config_ignore_scripts" && e.Value == "true");
        Assert.Equal(folder, EnvOf(installer, "ILD_TOOLS_ROOT"));
    }

    [Fact]
    public async Task A_chat_pod_that_failed_is_replaced_and_its_claim_is_kept()
    {
        await _host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", TestContext.Current.CancellationToken);
        _api.Get<V1Pod>("pods", ChatPodName)!.Status = new V1PodStatus { Phase = "Failed" };

        await _host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", TestContext.Current.CancellationToken);

        Assert.Equal(2, _api.Created.Count(c => c == $"pods/{ChatPodName}"));
        Assert.Contains($"pods/{ChatPodName}", _api.Deleted);
        Assert.DoesNotContain($"persistentvolumeclaims/{ChatPodName}", _api.Deleted);
        Assert.Equal(1, _api.Created.Count(c => c == $"persistentvolumeclaims/{ChatPodName}"));
        Assert.Equal(ChatPodName, _api.Execs.Last().Pod);
    }

    [Fact]
    public async Task A_chat_pod_is_replaced_when_the_listed_tools_change_and_its_claim_is_kept()
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = new List<RunUserTool>();
        var host = NewHost(Options(toolsClaim: "ild-tools"), [], services: new() { InstalledUserTools = _ => Task.FromResult<IReadOnlyList<RunUserTool>>([.. tools]) });
        AnswerInstallers(AgentNodeLine);
        await host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", ct);
        await host.ReapIdleChatAsync(ct);
        Assert.DoesNotContain($"pods/{ChatPodName}", _api.Deleted);
        tools.Add(new RunUserTool("terraform", Guid.NewGuid(), "1.0", [], new Dictionary<string, string>()));

        await host.ReapIdleChatAsync(ct);
        await host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", ct);

        Assert.Equal(2, _api.Created.Count(c => c == $"pods/{ChatPodName}"));
        var mounts = _api.Get<V1Pod>("pods", ChatPodName)!.Spec.Containers.Single().VolumeMounts;
        Assert.Contains(mounts, m => m.MountPath == "/opt/ild-user-tools/terraform" && m.SubPath == $"user-tools/{tools[0].Install:N}");
        Assert.DoesNotContain($"persistentvolumeclaims/{ChatPodName}", _api.Deleted);
    }

    [Fact]
    public async Task A_chat_pod_that_is_terminating_is_waited_out_before_a_new_one_is_made()
    {
        await _host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", TestContext.Current.CancellationToken);
        _api.Get<V1Pod>("pods", ChatPodName)!.Metadata.DeletionTimestamp = DateTime.UtcNow;
        var client = _api.Client();
        var goes = Task.Run(async () =>
        {
            await Task.Delay(100, TestContext.Current.CancellationToken);
            await client.CoreV1.DeleteNamespacedPodAsync(ChatPodName, FakeKubernetesApi.Namespace, new V1DeleteOptions { GracePeriodSeconds = 0 }, cancellationToken: TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        await _host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", TestContext.Current.CancellationToken);
        await goes;

        Assert.Equal(2, _api.Created.Count(c => c == $"pods/{ChatPodName}"));
        Assert.Null(_api.Get<V1Pod>("pods", ChatPodName)!.Metadata.DeletionTimestamp);
    }

    [Fact]
    public async Task Kill_all_for_a_chat_ends_what_runs_in_the_chat_pod_and_starts_no_pod_that_is_not_there()
    {
        var chat = Guid.NewGuid();
        Assert.Equal(0, await _host.KillAllAsync(chat, TestContext.Current.CancellationToken));
        Assert.Empty(_api.Execs);
        Assert.DoesNotContain(ChatPodName, _api.Names("pods"));

        await _host.CreateChatFolderAsync(chat, "/unused", TestContext.Current.CancellationToken);
        _api.OnExec = async e =>
        {
            await e.WriteStdoutAsync("1\n");
            await e.ExitAsync(0);
        };

        Assert.Equal(1, await _host.KillAllAsync(chat, TestContext.Current.CancellationToken));
        var kill = _api.Execs.Last();
        Assert.Equal(ChatPodName, kill.Pod);
        Assert.Equal(ExecRunHost.KillAllScript, kill.Command[5]);
    }

    // -- Idle chat pod -----------------------------------------------------------

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);

    private (KubernetesRunHost Host, ManualTimeProvider Clock) IdleHost(TimeSpan? timeout = null)
    {
        var clock = new ManualTimeProvider();
        return (NewHost(Options() with { ChatIdleTimeout = timeout ?? IdleTimeout }, time: clock), clock);
    }

    [Fact]
    public async Task An_idle_chat_pod_is_deleted_after_the_timeout_and_its_claim_and_policy_stay_and_the_next_chat_makes_it_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, clock) = IdleHost();
        var chat = Guid.NewGuid();
        await host.CreateChatFolderAsync(chat, "/unused", ct);

        clock.Advance(IdleTimeout);
        await host.ReapIdleChatAsync(ct);

        Assert.DoesNotContain(ChatPodName, _api.Names("pods"));
        Assert.Contains(ChatPodName, _api.Names("persistentvolumeclaims"));
        Assert.Contains(ChatPodName, _api.Names("networkpolicies"));
        Assert.Contains(_log.At(Microsoft.Extensions.Logging.LogLevel.Information), m => m.Contains("Removed the chat pod", StringComparison.Ordinal));

        Assert.True(await host.DirectoryExistsAsync(ChatFolder(chat), ct));

        Assert.Contains(ChatPodName, _api.Names("pods"));
        Assert.Equal(2, _api.Created.Count(c => c == $"pods/{ChatPodName}"));
        Assert.Equal(1, _api.Created.Count(c => c == $"persistentvolumeclaims/{ChatPodName}"));
        Assert.Contains(_log.At(Microsoft.Extensions.Logging.LogLevel.Information), m => m.Contains("is back", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Run_pods_are_never_touched_by_the_idle_deletion_whatever_state_their_run_is_in()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, clock) = IdleHost();
        await host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", ct);
        var running = Guid.NewGuid();
        var awaitingHuman = Guid.NewGuid();
        var parked = Guid.NewGuid();
        _api.Seed("pods", Name(running), Instance, running, podPhase: "Running");
        _api.Seed("pods", Name(awaitingHuman), Instance, awaitingHuman, podPhase: "Running");
        _api.Seed("pods", Name(parked), Instance, parked, podPhase: "Succeeded");
        foreach (var run in new[] { running, awaitingHuman, parked })
            _api.Seed("persistentvolumeclaims", Name(run), Instance, run);
        var execs = _api.Execs.Count;

        clock.Advance(IdleTimeout * 10);
        await host.ReapIdleChatAsync(ct);

        Assert.DoesNotContain(ChatPodName, _api.Names("pods"));
        Assert.Equal(new[] { Name(awaitingHuman), Name(parked), Name(running) }.Order(), _api.Names("pods").Order());
        Assert.Equal([$"pods/{ChatPodName}"], _api.Deleted);
        Assert.Equal(execs, _api.Execs.Count);
    }

    [Fact]
    public async Task The_chat_pod_stays_when_the_idle_timeout_is_off()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, clock) = IdleHost(TimeSpan.Zero);
        await host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", ct);

        clock.Advance(TimeSpan.FromDays(30));
        await host.ReapIdleChatAsync(ct);

        Assert.Contains(ChatPodName, _api.Names("pods"));
        Assert.Empty(_api.Deleted);
    }

    [Fact]
    public async Task The_sweep_deletes_an_idle_chat_pod()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, clock) = IdleHost();
        await host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", ct);
        var sweeper = new RunHostSweeper(new RoutingRunHost(FakeLocal(), host), _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()));

        clock.Advance(IdleTimeout);
        await sweeper.SweepAsync(host, ct);

        Assert.DoesNotContain(ChatPodName, _api.Names("pods"));
    }

    [Fact]
    public void The_idle_timeout_is_thirty_minutes_unless_set_and_zero_turns_it_off()
    {
        KubernetesRunHostOptions From(string? minutes) => KubernetesRunHostOptions.From(name => name switch
        {
            "ILD_API_URL" => "http://ild.example:8080",
            "ILD_K8S_RUNNER_IMAGE" => "img",
            "ILD_CHAT_IDLE_TIMEOUT_MINUTES" => minutes,
            _ => null,
        });

        Assert.Equal(TimeSpan.FromMinutes(30), From(null).ChatIdleTimeout);
        Assert.Equal(TimeSpan.FromMinutes(5), From("5").ChatIdleTimeout);
        Assert.Equal(TimeSpan.Zero, From("0").ChatIdleTimeout);
        Assert.Throws<InvalidOperationException>(() => From("-1"));
    }

    [Fact]
    public async Task The_sweeper_leaves_the_chat_objects_alone()
    {
        await _host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", TestContext.Current.CancellationToken);
        var sweeper = new RunHostSweeper(new RoutingRunHost(FakeLocal(), _host), _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()));

        await sweeper.SweepAsync(_host, TestContext.Current.CancellationToken);

        Assert.Equal([ChatPodName], _api.Names("pods"));
        Assert.Equal([ChatPodName], _api.Names("persistentvolumeclaims"));
        Assert.Equal([ChatPodName], _api.Names("networkpolicies"));
    }

    [Fact]
    public async Task A_service_in_a_chat_cannot_be_previewed()
    {
        await Assert.ThrowsAsync<NotSupportedException>(() => _host.PreviewTargetAsync(RunPaths.ChatRoot(Guid.NewGuid()), 5173, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_toolchains_of_the_repositories_a_chat_clones_reach_its_commands()
    {
        var host = NewHost(Options(toolsClaim: "ild-tools"));
        var chat = Guid.NewGuid();
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (e.Pod.StartsWith("ild-tools-", StringComparison.Ordinal))
                await e.WriteStdoutAsync("""
                    {"kind":"tool","spec":"node@20","version":"20.19.1","path":["/opt/ild-toolchains/mise/installs/node/20.19.1/bin"],"env":{}}

                    """);
            await e.ExitAsync(0);
        };

        await host.AddChatToolsAsync(ChatFolder(chat), MakeBaseRepository(("package.json", "{}"), (".nvmrc", "v20\n")), TestContext.Current.CancellationToken);
        Assert.Contains(_api.Created, c => c.StartsWith("pods/ild-tools-", StringComparison.Ordinal));

        using var process = await host.StartCommandAsync(RunCommand.Prepared(Command(ChatFolder(chat), "node", "-v"), chat), TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        var exec = _api.Execs.Last();
        Assert.Equal(ChatPodName, exec.Pod);
        Assert.StartsWith("PATH=/opt/ild-toolchains/mise/installs/node/20.19.1/bin:", Env(exec).Single(c => c.StartsWith("PATH=", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_store_a_chat_gets_no_toolchains_and_no_installer()
    {
        var chat = Guid.NewGuid();

        await _host.AddChatToolsAsync(ChatFolder(chat), MakeBaseRepository(("package.json", "{}")), TestContext.Current.CancellationToken);

        Assert.DoesNotContain(_api.Created, c => c.StartsWith("pods/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_routing_host_creates_loop_runs_in_pods_and_leaves_the_leftovers_of_both_hosts_to_their_own()
    {
        var routing = new RoutingRunHost(FakeLocal(), _host);
        var env = await CreateRunThroughAsync(routing);
        SeedRun(Guid.NewGuid(), Instance);

        var leftovers = await routing.ListLeftoversAsync(new HashSet<Guid> { _run }, TestContext.Current.CancellationToken);

        Assert.Equal(WorkingDirectory, env.WorkingDirectory);
        var leftover = Assert.Single(leftovers, l => l.Kind == KubernetesRunHost.RunLeftoverKind);
        Assert.True(await routing.DeleteLeftoverAsync(leftover, TestContext.Current.CancellationToken));
        Assert.DoesNotContain(Name(Guid.ParseExact(leftover.Location, "N")), _api.Names("configmaps"));
    }

    private async Task<RunEnvironment> CreateRunThroughAsync(IRunHost host)
    {
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.ExitAsync(0);
        };
        return await host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "b", Repo), TestContext.Current.CancellationToken);
    }

    // -- Settings ----------------------------------------------------------------

    [Theory]
    [InlineData("http://localhost:5000", "must be an address the run's pods can reach")]
    [InlineData("http://127.0.0.1:8080", "must be an address the run's pods can reach")]
    [InlineData(null, "ILD_API_URL must be ILD's Service address")]
    public void Settings_refuse_an_ild_address_a_pod_cannot_reach(string? apiUrl, string expected)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => KubernetesRunHostOptions.From(name => name switch
        {
            "ILD_API_URL" => apiUrl,
            "ILD_K8S_RUNNER_IMAGE" => "img",
            _ => null,
        }));

        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void Settings_require_the_runner_image()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => KubernetesRunHostOptions.From(name => name == "ILD_API_URL" ? "http://ild:8080" : null));

        Assert.Contains("ILD_K8S_RUNNER_IMAGE", ex.Message);
    }

    [Fact]
    public void Settings_default_to_low_requests_and_generous_limits_and_a_default_instance()
    {
        var options = KubernetesRunHostOptions.From(name => name switch { "ILD_API_URL" => "http://ild:8080", "ILD_K8S_RUNNER_IMAGE" => "img", _ => null });

        Assert.Equal("default", options.Instance);
        Assert.Null(options.StorageClass);
        Assert.Equal("100m", options.CpuRequest);
        Assert.Equal("4", options.CpuLimit);
        Assert.Equal(8080, options.IldPort);
    }

    [Fact]
    public void A_path_belongs_to_the_run_whose_directory_it_is_below()
    {
        Assert.Equal(_run, RunPaths.OwnerOf($"/ild-run/{_run:N}/repo/src/a.cs"));
        Assert.Equal(_run, RunPaths.OwnerOf($"/ild-run/{_run:N}"));
        Assert.Null(RunPaths.OwnerOf("/ild-run/not-a-run/repo"));
        Assert.Null(RunPaths.OwnerOf("/worktrees/ild/repo"));
        Assert.Null(RunPaths.OwnerOf(null));
    }

    // -- A run pod that ended ------------------------------------------------------

    private async Task<V1Pod> EndRunPodAsync(string phase)
    {
        await CreateRunAsync();
        var pod = _api.Get<V1Pod>("pods", Name(_run))!;
        pod.Status = new V1PodStatus { Phase = phase, Reason = "Evicted" };
        return pod;
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("Succeeded")]
    public async Task A_command_in_an_ended_run_pod_makes_the_pod_again_on_the_same_claim_and_keeps_the_secret_and_volume(string phase)
    {
        var ended = await EndRunPodAsync(phase);
        var claimName = ended.Spec.Volumes.Single(v => v.Name == "work").PersistentVolumeClaim.ClaimName;
        var ct = TestContext.Current.CancellationToken;

        using var process = await _host.StartCommandAsync(RunCommand.Prepared(Command(WorkingDirectory, "echo", "hi"), _run), ct);
        await process.WaitForExitAsync(ct);

        Assert.Contains($"pods/{Name(_run)}", _api.Deleted);
        Assert.Equal(2, _api.Created.Count(c => c == $"pods/{Name(_run)}"));
        var fresh = _api.Get<V1Pod>("pods", Name(_run))!;
        Assert.Equal(claimName, fresh.Spec.Volumes.Single(v => v.Name == "work").PersistentVolumeClaim.ClaimName);
        Assert.Equal(ended.Metadata.OwnerReferences.Single().Name, fresh.Metadata.OwnerReferences.Single().Name);
        Assert.Equal("Running", fresh.Status?.Phase ?? "Running");
        Assert.DoesNotContain($"configmaps/{Name(_run)}", _api.Deleted);
        Assert.DoesNotContain($"persistentvolumeclaims/{Name(_run)}", _api.Deleted);
        Assert.Single(_api.Names("configmaps"));
        Assert.Single(_api.Names("persistentvolumeclaims"));
    }

    [Fact]
    public async Task A_run_pod_and_the_one_replacing_it_get_the_identity_that_applies_when_made_and_the_chat_pod_does_not()
    {
        var identity = new CommitIdentity("Grace", "grace@example.test");
        _host = NewHost(Options(), services: new ExecRunHostServices
        {
            CommitIdentity = (repository, _) => Task.FromResult(repository == Repo ? identity : null),
        });
        var ct = TestContext.Current.CancellationToken;
        string AuthorOf(string pod) => _api.Get<V1Pod>("pods", pod)!.Spec.Containers[0].Env.Single(e => e.Name == "GIT_AUTHOR_NAME").Value;

        var ended = await EndRunPodAsync("Failed");
        Assert.Equal("Grace", ended.Spec.Containers[0].Env.Single(e => e.Name == "GIT_AUTHOR_NAME").Value);
        identity = new CommitIdentity("Hopper", "hopper@example.test");
        using var process = await _host.StartCommandAsync(RunCommand.Prepared(Command(WorkingDirectory, "echo", "hi"), _run), ct);
        await process.WaitForExitAsync(ct);
        await _host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", ct);

        Assert.Equal("Hopper", AuthorOf(Name(_run)));
        Assert.Equal("Ada", AuthorOf(RunNames.Chat(Instance)));
    }

    [Fact]
    public async Task A_run_pod_stuck_terminating_on_a_lost_node_is_removed_with_a_grace_period_of_0_and_made_again()
    {
        var ended = await EndRunPodAsync("Failed");
        ended.Metadata.DeletionTimestamp = DateTime.UtcNow;
        var ct = TestContext.Current.CancellationToken;

        using var process = await _host.StartCommandAsync(RunCommand.Prepared(Command(WorkingDirectory, "echo", "hi"), _run), ct);
        await process.WaitForExitAsync(ct);
        await _host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepositoryIn("again"), "ild/wi-1-run", Repo), ct);

        Assert.Equal(2, _api.Created.Count(c => c == $"pods/{Name(_run)}"));
        Assert.Null(_api.Get<V1Pod>("pods", Name(_run))!.Metadata.DeletionTimestamp);
        Assert.Single(_api.Names("persistentvolumeclaims"));
    }

    [Fact]
    public async Task A_start_retried_on_a_run_pod_stuck_terminating_removes_it_with_a_grace_period_of_0()
    {
        var ended = await EndRunPodAsync("Failed");
        ended.Metadata.DeletionTimestamp = DateTime.UtcNow;

        await _host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepositoryIn("again"), "ild/wi-1-run", Repo), TestContext.Current.CancellationToken);

        Assert.Equal(2, _api.Created.Count(c => c == $"pods/{Name(_run)}"));
        Assert.Single(_api.Names("configmaps"));
    }

    [Fact]
    public async Task A_start_retried_on_an_ended_run_pod_replaces_the_pod_and_keeps_the_volume()
    {
        await EndRunPodAsync("Failed");

        await _host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepositoryIn("again"), "ild/wi-1-run", Repo), TestContext.Current.CancellationToken);

        Assert.Contains($"pods/{Name(_run)}", _api.Deleted);
        Assert.Equal(2, _api.Created.Count(c => c == $"pods/{Name(_run)}"));
        Assert.DoesNotContain($"configmaps/{Name(_run)}", _api.Deleted);
        Assert.DoesNotContain($"persistentvolumeclaims/{Name(_run)}", _api.Deleted);
        Assert.Single(_api.Names("persistentvolumeclaims"));
    }

    [Fact]
    public async Task A_start_that_fails_on_objects_it_did_not_make_leaves_them_for_the_next_try()
    {
        await EndRunPodAsync("Failed");
        _api.PodReadsBeforeReady = int.MaxValue;
        var host = NewHost(Options() with { ReadyTimeout = TimeSpan.FromMilliseconds(50) });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepositoryIn("again"), "ild/wi-1-run", Repo), TestContext.Current.CancellationToken));

        Assert.DoesNotContain($"configmaps/{Name(_run)}", _api.Deleted);
        Assert.Single(_api.Names("configmaps"));
        Assert.Single(_api.Names("persistentvolumeclaims"));
    }

    // -- A run pod that is gone ------------------------------------------------------

    [Fact]
    public async Task A_run_whose_pod_was_deleted_is_made_again_on_its_surviving_volume_and_what_came_back_is_told()
    {
        await CreateRunAsync();
        var claimName = _api.Get<V1Pod>("pods", Name(_run))!.Spec.Volumes.Single(v => v.Name == "work").PersistentVolumeClaim.ClaimName;
        var ct = TestContext.Current.CancellationToken;
        await _api.Client().CoreV1.DeleteNamespacedPodAsync(Name(_run), FakeKubernetesApi.Namespace, cancellationToken: ct);
        Assert.Empty(_api.Names("pods"));

        var recovered = await _host.RecoverAsync(_run, ct);

        var fresh = _api.Get<V1Pod>("pods", Name(_run))!;
        Assert.Equal(claimName, fresh.Spec.Volumes.Single(v => v.Name == "work").PersistentVolumeClaim.ClaimName);
        Assert.Equal(2, _api.Created.Count(c => c == $"pods/{Name(_run)}"));
        Assert.Single(_api.Names("persistentvolumeclaims"));
        Assert.Contains("on the volume that survived", recovered);
        Assert.Null(await _host.RecoverAsync(_run, ct));
    }

    [Fact]
    public async Task A_command_in_a_run_pod_that_is_gone_says_so_and_does_not_make_the_pod_again()
    {
        await CreateRunAsync();
        var ct = TestContext.Current.CancellationToken;
        await _api.Client().CoreV1.DeleteNamespacedPodAsync(Name(_run), FakeKubernetesApi.Namespace, cancellationToken: ct);

        var failure = await Assert.ThrowsAsync<RunPodLostException>(
            () => _host.StartCommandAsync(RunCommand.Prepared(Command(WorkingDirectory, "echo", "hi"), _run), ct));

        Assert.Equal(RunTermination.LostText("pod"), failure.Message);
        Assert.DoesNotContain("404", failure.Message);
        Assert.Empty(_api.Names("pods"));
    }

    [Fact]
    public async Task Two_requests_to_make_a_lost_pod_again_at_once_make_it_once_and_the_second_finds_it_there()
    {
        await CreateRunAsync();
        var ct = TestContext.Current.CancellationToken;
        await _api.Client().CoreV1.DeleteNamespacedPodAsync(Name(_run), FakeKubernetesApi.Namespace, cancellationToken: ct);

        var answers = await Task.WhenAll(_host.RecoverAsync(_run, ct), _host.RecoverAsync(_run, ct), _host.RecoverAsync(_run, ct));

        Assert.Single(answers, a => a is not null);
        Assert.Equal(2, _api.Created.Count(c => c == $"pods/{Name(_run)}"));
    }

    [Fact]
    public async Task A_run_with_no_record_of_what_it_was_made_from_is_not_made_again()
    {
        await CreateRunAsync();
        var client = _api.Client();
        var ct = TestContext.Current.CancellationToken;
        await client.CoreV1.DeleteNamespacedPodAsync(Name(_run), FakeKubernetesApi.Namespace, cancellationToken: ct);
        await client.CoreV1.DeleteNamespacedConfigMapAsync(Name(_run), FakeKubernetesApi.Namespace, cancellationToken: ct);

        Assert.Null(await _host.RecoverAsync(_run, ct));
        Assert.Empty(_api.Names("pods"));
    }

    [Fact]
    public async Task A_checkpoint_of_a_run_whose_pod_is_gone_keeps_nothing_and_runs_nothing()
    {
        await CreateRunAsync();
        var ct = TestContext.Current.CancellationToken;
        await _api.Client().CoreV1.DeleteNamespacedPodAsync(Name(_run), FakeKubernetesApi.Namespace, cancellationToken: ct);
        var commands = 0;
        _api.OnExec = async e =>
        {
            commands++;
            await e.ExitAsync(0);
        };

        Assert.Null(await _host.CheckpointAsync(_run, ct));
        Assert.Equal(0, commands);
        Assert.Empty(_api.Names("pods"));
    }

    [Fact]
    public async Task The_request_a_run_was_made_from_is_kept_in_its_owner_so_a_lost_pod_can_be_made_again()
    {
        await CreateRunAsync();

        var owner = _api.Get<V1ConfigMap>("configmaps", Name(_run))!;

        var request = KubernetesManifests.RequestOf(_run, owner);
        Assert.Equal("ild/wi-1-run", request!.BranchName);
        Assert.Equal(Repo, request.RepositoryId);
    }

    // -- A run with an active work item is never taken down --------------------------

    [Fact]
    public async Task The_sweep_and_the_startup_listing_leave_the_pods_of_runs_that_are_halted_failed_or_waiting_alone_and_take_a_deleted_runs()
    {
        var ct = TestContext.Current.CancellationToken;
        var halted = Guid.NewGuid();
        var failed = Guid.NewGuid();
        var waiting = Guid.NewGuid();
        var deleted = Guid.NewGuid();
        foreach (var run in new[] { halted, failed, waiting, deleted }) SeedRun(run, Instance);
        // The ones the database still has: everything but Completed and Cancelled.
        var host = new KubernetesRunHost(_api.Client(), Options(), FakeKubernetesApi.Namespace, new ProcessRunner(), _log)
        {
            RetainedRuns = _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { halted, failed, waiting }),
        };

        var listed = await host.ListLeftoversAsync(new HashSet<Guid>(), ct);
        await new RunHostSweeper(new RoutingRunHost(FakeLocal(), host), _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>())).SweepAsync(host, ct);

        Assert.Equal([Name(deleted).Replace("ild-run-", "")], listed.Select(l => l.Location.Replace("ild-run-", "")));
        Assert.Equal(new[] { Name(failed), Name(halted), Name(waiting) }.Order(), _api.Names("pods").Order());
    }

    private static (int Code, byte[] Out, string Err) RunLocal(string script, byte[]? stdin, params string[] args)
    {
        var psi = new ProcessStartInfo("/bin/bash") { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = stdin is not null };
        foreach (var a in new[] { "-c", script, "bash" }.Concat(args)) psi.ArgumentList.Add(a);
        psi.Environment["GIT_AUTHOR_NAME"] = psi.Environment["GIT_COMMITTER_NAME"] = "T";
        psi.Environment["GIT_AUTHOR_EMAIL"] = psi.Environment["GIT_COMMITTER_EMAIL"] = "t@example.test";
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        if (stdin is not null) { p.StandardInput.BaseStream.Write(stdin); p.StandardInput.Close(); }
        using var output = new MemoryStream();
        p.StandardOutput.BaseStream.CopyTo(output);
        p.WaitForExit();
        return (p.ExitCode, output.ToArray(), err.Result);
    }

    [Fact]
    public async Task A_run_whose_pod_and_volume_were_deleted_is_made_again_and_gets_its_commits_and_edits_back_from_its_checkpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var baseRepo = MakeBaseRepository();
        const string Branch = "ild/wi-1-run";
        // What the run did in its pod: a commit, an edit to a tracked file and a new file.
        var podClone = Path.Combine(_scratch, "pod");
        Git(_scratch, "clone", "-q", baseRepo, podClone);
        Git(podClone, "checkout", "-q", "-b", Branch);
        File.WriteAllText(Path.Combine(podClone, "work.txt"), "committed");
        Git(podClone, "add", "-A");
        Git(podClone, "-c", "user.email=t@example.test", "-c", "user.name=T", "commit", "-q", "-m", "work");
        File.WriteAllText(Path.Combine(podClone, "a.txt"), "edited");
        File.WriteAllText(Path.Combine(podClone, "new.txt"), "untracked");
        var head = Process.Start(new ProcessStartInfo("git", ["-C", podClone, "rev-parse", "HEAD"]) { RedirectStandardOutput = true })!;
        var committed = (await head.StandardOutput.ReadToEndAsync(ct)).Trim();

        // The new pod: a clone of the base, as the host makes it; the host's scripts run for real against these two directories.
        var newClone = Path.Combine(_scratch, "again");
        Git(_scratch, "clone", "-q", baseRepo, newClone);
        byte[]? restoreBundle = null;
        _api.OnExec = async e =>
        {
            var script = e.Command.FirstOrDefault(c => c == ExecRunHost.CheckpointScript || c == ExecRunHost.RestoreScript);
            if (script is null)
            {
                if (e.WantsStdin) await e.ReadStdinToEndAsync();
                await e.ExitAsync(0);
                return;
            }
            var tail = e.Command.SkipWhile(c => c != "bash").Skip(1).ToArray();
            if (script == ExecRunHost.CheckpointScript)
            {
                var (code, bundle, _) = RunLocal(script, null, podClone);
                await e.WriteStdoutBytesAsync(bundle);
                await e.ExitAsync(code);
            }
            else
            {
                restoreBundle = await e.ReadStdinToEndAsync();
                var (code, _, err) = RunLocal(script, restoreBundle, [newClone, .. tail.Skip(1)]);
                await e.WriteStderrAsync(err);
                await e.ExitAsync(code);
            }
        };
        await _host.CreateAsync(new RunEnvironmentRequest(_run, baseRepo, Branch, Repo), ct);

        Assert.True(await _host.CheckpointAsync(_run, ct));

        // The pod and its volume are deleted; the run's record in its ConfigMap is not.
        var client = _api.Client();
        await client.CoreV1.DeleteNamespacedPodAsync(Name(_run), FakeKubernetesApi.Namespace, cancellationToken: ct);
        await client.CoreV1.DeleteNamespacedPersistentVolumeClaimAsync(Name(_run), FakeKubernetesApi.Namespace, cancellationToken: ct);
        _api.ForgetCheckout(Name(_run));
        var recovered = await _host.RecoverAsync(_run, ct);

        Assert.NotEmpty(restoreBundle!);
        Assert.Equal(committed, GitOut(newClone, "rev-parse", "HEAD"));
        Assert.Equal(Branch, GitOut(newClone, "rev-parse", "--abbrev-ref", "HEAD"));
        Assert.Equal("committed", File.ReadAllText(Path.Combine(newClone, "work.txt")));
        Assert.Equal("edited", File.ReadAllText(Path.Combine(newClone, "a.txt")));
        Assert.Equal("untracked", File.ReadAllText(Path.Combine(newClone, "new.txt")));
        Assert.Contains("restored from the last checkpoint", recovered);
        Assert.Null(await _host.RecoverAsync(_run, ct));
    }

    [Fact]
    public async Task A_checkpoint_that_cannot_be_restored_is_kept_and_the_next_try_restores_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var baseRepo = MakeBaseRepository();
        var podClone = Path.Combine(_scratch, "pod");
        Git(_scratch, "clone", "-q", baseRepo, podClone);
        File.WriteAllText(Path.Combine(podClone, "new.txt"), "untracked");
        var restoreExit = 1;
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            var exit = e.Command.Contains(ExecRunHost.RestoreScript) ? restoreExit : 0;
            if (e.Command.Contains(ExecRunHost.CheckpointScript))
            {
                var made = RunLocal(ExecRunHost.CheckpointScript, null, podClone);
                await e.WriteStdoutBytesAsync(made.Out);
                exit = made.Code;
            }
            await e.ExitAsync(exit);
        };
        await _host.CreateAsync(new RunEnvironmentRequest(_run, baseRepo, "main", Repo), ct);
        Assert.True(await _host.CheckpointAsync(_run, ct));
        var kept = GitOut(baseRepo, "rev-parse", $"refs/ild/runs/{_run:N}");
        await _api.Client().CoreV1.DeleteNamespacedPodAsync(Name(_run), FakeKubernetesApi.Namespace, cancellationToken: ct);
        _api.ForgetCheckout(Name(_run));

        await Assert.ThrowsAsync<RunEnvironmentUnpreparedException>(() => _host.RecoverAsync(_run, ct));
        // The pod is left half prepared, marked as such beside its checkout, and a checkpoint of it would replace the kept one.
        File.WriteAllText(Path.Combine(_scratch, RunPaths.PreparingMarker), "");
        File.WriteAllText(Path.Combine(podClone, "new.txt"), "half made");
        Assert.False(await _host.CheckpointAsync(_run, ct));

        Assert.Equal(kept, GitOut(baseRepo, "rev-parse", $"refs/ild/runs/{_run:N}"));
        restoreExit = 0;
        Assert.Contains("restored from the last checkpoint", await _host.RecoverAsync(_run, ct));
    }

    [Theory]
    // More than ILD_MAX_BUNDLE_MB.
    [InlineData("head -c 2000000 /dev/urandom > \"$1/large.bin\"\n" + ExecRunHost.CheckpointScript, "larger than 1 MB")]
    // A commit git's object check refuses.
    [InlineData("""
        cd -- "$1" && echo more > more.txt && git add -A || exit 1
        c=$(printf 'tree %s\nparent %s\nauthor x 0 +0000\ncommitter x 0 +0000\n\nbad\n' "$(git write-tree)" "$(git rev-parse HEAD)" | git hash-object -t commit -w --literally --stdin) || exit 1
        git update-ref refs/ild/checkpoint "$c" && git bundle create --quiet - refs/ild/checkpoint --not --remotes=origin
        """, "missingEmail")]
    // A commit whose files the bundle leaves out.
    [InlineData("""
        cd -- "$1" && echo more > more.txt && git add -A || exit 1
        c=$(git commit-tree "$(git write-tree)" -p HEAD -m gap) || exit 1
        printf '# v2 git bundle\n%s refs/ild/checkpoint\n\n' "$c" && echo "$c" | git pack-objects --quiet --stdout
        """, "bad tree object")]
    public async Task A_refused_checkpoint_keeps_the_earlier_one(string refused, string reason)
    {
        var ct = TestContext.Current.CancellationToken;
        _host = NewHost(Options(), readLimits: new RunReadLimits { MaxBundleBytes = RunReadLimits.Megabyte });
        var baseRepo = MakeBaseRepository();
        var podClone = Path.Combine(_scratch, "pod");
        Git(_scratch, "clone", "-q", baseRepo, podClone);
        File.WriteAllText(Path.Combine(podClone, "new.txt"), "untracked");
        var checkpoint = ExecRunHost.CheckpointScript;
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (e.Command.Contains(ExecRunHost.CheckpointScript))
                await e.WriteStdoutBytesAsync(RunLocal(checkpoint, null, podClone).Out);
            await e.ExitAsync(0);
        };
        await _host.CreateAsync(new RunEnvironmentRequest(_run, baseRepo, "ild/wi-1-run", Repo), ct);
        Assert.True(await _host.CheckpointAsync(_run, ct));
        var kept = GitOut(baseRepo, "rev-parse", $"refs/ild/runs/{_run:N}");

        checkpoint = refused;

        Assert.False(await _host.CheckpointAsync(_run, ct));
        Assert.Equal(kept, GitOut(baseRepo, "rev-parse", $"refs/ild/runs/{_run:N}"));
        Assert.Contains(_log.Warnings, w => w.Contains("checkpoint") && w.Contains(reason));
    }

    [Fact]
    public async Task Checkpoints_leave_the_base_repository_to_gits_automatic_clean_up()
    {
        var ct = TestContext.Current.CancellationToken;
        var baseRepo = MakeBaseRepository();
        // Due at the second pack, and done before git returns.
        Git(baseRepo, "config", "gc.autoPackLimit", "1");
        Git(baseRepo, "config", "gc.autoDetach", "false");
        var podClone = Path.Combine(_scratch, "pod");
        Git(_scratch, "clone", "-q", baseRepo, podClone);
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (e.Command.Contains(ExecRunHost.CheckpointScript))
                await e.WriteStdoutBytesAsync(RunLocal(ExecRunHost.CheckpointScript, null, podClone).Out);
            await e.ExitAsync(0);
        };
        await _host.CreateAsync(new RunEnvironmentRequest(_run, baseRepo, "ild/wi-1-run", Repo), ct);

        for (var i = 0; i < 4; i++)
        {
            File.WriteAllText(Path.Combine(podClone, "new.txt"), $"state {i}");
            Assert.True(await _host.CheckpointAsync(_run, ct));
        }

        Assert.InRange(Directory.GetFiles(Path.Combine(baseRepo, ".git", "objects", "pack"), "*.pack").Length, 1, 2);
    }

    [Fact]
    public async Task A_checkpoint_is_not_given_to_another_run_and_goes_when_the_sweep_takes_its_run()
    {
        var ct = TestContext.Current.CancellationToken;
        var baseRepo = MakeBaseRepository();
        var podClone = Path.Combine(_scratch, "pod");
        Git(_scratch, "clone", "-q", baseRepo, podClone);
        File.WriteAllText(Path.Combine(podClone, "new.txt"), "untracked");
        byte[]? given = null;
        _api.OnExec = async e =>
        {
            if (e.Command.Contains(ExecRunHost.CheckpointScript))
            {
                var (code, bundle, _) = RunLocal(ExecRunHost.CheckpointScript, null, podClone);
                await e.WriteStdoutBytesAsync(bundle);
                await e.ExitAsync(code);
                return;
            }
            var stdin = e.WantsStdin ? await e.ReadStdinToEndAsync() : null;
            if (e.Command.Contains(ILD.Core.Services.RunHosts.Local.LocalRunHost.CloneScript)) given = stdin;
            await e.ExitAsync(0);
        };
        await _host.CreateAsync(new RunEnvironmentRequest(_run, baseRepo, "ild/wi-1-run", Repo), ct);
        Assert.True(await _host.CheckpointAsync(_run, ct));
        Assert.Contains(_run.ToString("N"), GitOut(baseRepo, "for-each-ref", "refs/ild/runs"));

        await _host.CreateAsync(new RunEnvironmentRequest(Guid.NewGuid(), baseRepo, "ild/wi-2-run", Repo), ct);

        var bundleFile = Path.Combine(_scratch, "given.bundle");
        File.WriteAllBytes(bundleFile, given!);
        Assert.DoesNotContain("refs/ild/", GitOut(baseRepo, "bundle", "list-heads", bundleFile));

        foreach (var leftover in await _host.ListLeftoversAsync(new HashSet<Guid>(), ct))
            await _host.DeleteLeftoverAsync(leftover, ct);

        Assert.Empty(_api.Names("pods"));
        Assert.Equal("", GitOut(baseRepo, "for-each-ref", "refs/ild/runs"));
    }

    private static string GitOut(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var text = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        return text;
    }

    [Fact]
    public async Task A_command_that_meets_the_pod_missing_again_while_it_is_being_made_fails_instead_of_waiting_on_the_repository_lock_its_caller_holds()
    {
        var ct = TestContext.Current.CancellationToken;
        var baseRepo = MakeBaseRepository();
        await _host.CreateAsync(new RunEnvironmentRequest(_run, baseRepo, "ild/wi-1-run", Repo), ct);
        var client = _api.Client();
        await client.CoreV1.DeleteNamespacedPodAsync(Name(_run), FakeKubernetesApi.Namespace, cancellationToken: ct);
        // The pod made again is gone by the time its first command runs in it.
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await client.CoreV1.DeleteNamespacedPodAsync(Name(_run), FakeKubernetesApi.Namespace, cancellationToken: ct);
            await e.ExitAsync(0);
        };

        // As the Start node does: the repository's lock held around the creation.
        using var held = await ILD.Core.Services.Implementations.BaseRepoClone.LockAsync(Repo, ct);
        var create = _host.CreateAsync(new RunEnvironmentRequest(_run, baseRepo, "ild/wi-1-run", Repo), ct);

        await Assert.ThrowsAsync<RunPodLostException>(() => create.WaitAsync(TestLimits.Wait, ct));
    }

    [Fact]
    public async Task Renaming_the_runs_branch_moves_the_branch_its_owner_ConfigMap_keeps_so_a_restore_uses_the_new_one()
    {
        await CreateRunAsync();

        await _host.RenameBranchAsync(_run, "feature/new", TestContext.Current.CancellationToken);

        Assert.Contains($"configmaps/{Name(_run)}", _api.Patched);
        var request = KubernetesManifests.RequestOf(_run, _api.Get<V1ConfigMap>("configmaps", Name(_run))!)!;
        Assert.Equal("feature/new", request.BranchName);
        Assert.Equal(Repo, request.RepositoryId);
    }

    [Fact]
    public async Task Renaming_the_branch_of_a_run_with_no_kept_request_or_no_owner_changes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        _api.Seed("configmaps", Name(_run), Instance, _run);

        await _host.RenameBranchAsync(_run, "feature/new", ct);
        await _host.RenameBranchAsync(Guid.NewGuid(), "feature/new", ct);

        Assert.Empty(_api.Patched);
    }

    [Fact]
    public async Task A_run_made_before_its_request_was_kept_is_given_the_request_when_its_start_meets_its_existing_owner()
    {
        var ct = TestContext.Current.CancellationToken;
        _api.Seed("configmaps", Name(_run), Instance, _run);
        Assert.Null(KubernetesManifests.RequestOf(_run, _api.Get<V1ConfigMap>("configmaps", Name(_run))!));
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.ExitAsync(0);
        };

        await _host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "ild/wi-1-run", Repo), ct);

        Assert.Contains($"configmaps/{Name(_run)}", _api.Patched);
        Assert.Equal("ild/wi-1-run", KubernetesManifests.RequestOf(_run, _api.Get<V1ConfigMap>("configmaps", Name(_run))!)!.BranchName);
    }

    [Fact]
    public async Task Run_pods_go_to_the_nodes_chosen_and_stay_longer_on_a_node_that_is_not_ready_when_asked()
    {
        var host = NewHost(Options() with { RunNodeSelector = new Dictionary<string, string> { ["ild/runs"] = "yes" }, RunTolerationSeconds = 1800 });
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.ExitAsync(0);
        };

        await host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "ild/wi-1-run", Repo), TestContext.Current.CancellationToken);

        var spec = _api.Get<V1Pod>("pods", Name(_run))!.Spec;
        Assert.Equal("yes", spec.NodeSelector["ild/runs"]);
        Assert.All(spec.Tolerations, t => Assert.Equal(1800, t.TolerationSeconds));
        Assert.Equal(["node.kubernetes.io/not-ready", "node.kubernetes.io/unreachable"], spec.Tolerations.Select(t => t.Key).Order());
    }

    [Fact]
    public void The_run_node_selector_and_toleration_are_read_from_settings_and_malformed_ones_stop_startup()
    {
        KubernetesRunHostOptions From(string? selector, string? seconds) => KubernetesRunHostOptions.From(name => name switch
        {
            "ILD_API_URL" => "http://ild.example:8080",
            "ILD_K8S_RUNNER_IMAGE" => "img",
            "ILD_K8S_RUN_NODE_SELECTOR" => selector,
            "ILD_K8S_RUN_TOLERATION_SECONDS" => seconds,
            _ => null,
        });

        var options = From("pool=runs,size=large", "900");
        Assert.Equal("runs", options.RunNodeSelector["pool"]);
        Assert.Equal(900, options.RunTolerationSeconds);
        Assert.Empty(From(null, null).RunNodeSelector);
        Assert.Null(From(null, null).RunTolerationSeconds);
        Assert.Throws<InvalidOperationException>(() => From("nonsense", null));
        Assert.Throws<InvalidOperationException>(() => From(null, "-5"));
    }

    // -- Installers left by a crash ------------------------------------------------

    [Fact]
    public async Task Installer_pods_ILD_has_not_got_open_are_listed_as_leftovers_and_deleted()
    {
        var ct = TestContext.Current.CancellationToken;
        _api.SeedTools("ild-tools-" + Guid.NewGuid().ToString("N"), Instance);
        _api.SeedTools("ild-tools-" + Guid.NewGuid().ToString("N"), "other");
        var orphan = Assert.Single(_api.Names("pods"), n => n.StartsWith("ild-tools-", StringComparison.Ordinal) && _api.Get<V1Pod>("pods", n)!.Metadata.Labels["ild/instance"] == Instance);

        var leftover = Assert.Single(await _host.ListLeftoversAsync(new HashSet<Guid>(), ct));

        Assert.Equal(orphan, leftover.Location);
        Assert.True(await _host.DeleteLeftoverAsync(leftover, ct));
        Assert.Contains($"pods/{orphan}", _api.Deleted);
    }

    [Fact]
    public async Task An_installers_network_policy_left_without_its_pod_is_a_leftover_and_deleted()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = "ild-tools-" + Guid.NewGuid().ToString("N");
        _api.SeedTools(name, Instance, "networkpolicies");

        var leftover = Assert.Single(await _host.ListLeftoversAsync(new HashSet<Guid>(), ct));

        Assert.Equal(name, leftover.Location);
        Assert.True(await _host.DeleteLeftoverAsync(leftover, ct));
        Assert.Contains($"networkpolicies/{name}", _api.Deleted);
    }

    [Fact]
    public async Task An_installer_pod_that_is_open_is_not_swept_and_has_requests_and_no_limits()
    {
        var host = NewHost(Options(toolsClaim: "ild-tools"));
        var ct = TestContext.Current.CancellationToken;
        var seen = new List<string>();
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (e.Pod.StartsWith("ild-tools-", StringComparison.Ordinal))
            {
                _installerPods[e.Pod] = _api.Get<V1Pod>("pods", e.Pod)!;
                seen.AddRange((await host.ListLeftoversAsync(new HashSet<Guid>(), ct)).Select(l => l.Location));
                await e.WriteStdoutAsync(NodeLine + "\n");
            }
            await e.ExitAsync(0);
        };

        await host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(("package.json", "{}")), "b", Repo), ct);

        Assert.Empty(seen);
        var resources = Installer(_installerPods.Keys.First()).Spec.Containers.Single().Resources;
        Assert.Equal("100m", resources.Requests["cpu"].ToString());
        Assert.Equal("256Mi", resources.Requests["memory"].ToString());
        Assert.Null(resources.Limits);
    }

    [Fact]
    public async Task Shutdown_deletes_the_installer_pods_that_are_open()
    {
        var host = NewHost(Options(toolsClaim: "ild-tools"));
        var ct = TestContext.Current.CancellationToken;
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (e.Pod.StartsWith("ild-tools-", StringComparison.Ordinal))
            {
                await host.ShutdownAsync(ct);
                await e.WriteStdoutAsync(NodeLine + "\n");
            }
            await e.ExitAsync(0);
        };

        await host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(("package.json", "{}")), "b", Repo), ct);

        Assert.Contains(_api.Deleted, d => d.StartsWith("pods/ild-tools-", StringComparison.Ordinal));
    }

    // -- Limits and sign-in --------------------------------------------------------

    [Fact]
    public async Task A_limit_of_zero_means_no_limit_and_the_pod_has_no_limits_key()
    {
        var options = KubernetesRunHostOptions.From(name => name switch
        {
            "ILD_API_URL" => "http://ild.example:8080",
            "ILD_K8S_RUNNER_IMAGE" => "img",
            "ILD_RUN_CPU_LIMIT" => "0",
            "ILD_RUN_MEMORY_LIMIT" => "0",
            _ => null,
        }) with { ReadyTimeout = TestLimits.Wait };
        var host = NewHost(options);

        await host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "b", Repo), TestContext.Current.CancellationToken);

        var resources = _api.Get<V1Pod>("pods", Name(_run))!.Spec.Containers.Single().Resources;
        Assert.Null(resources.Limits);
        Assert.Equal("100m", resources.Requests["cpu"].ToString());
        Assert.Null(options.CpuLimit);
        Assert.Null(options.MemoryLimit);
    }

    [Fact]
    public async Task One_limit_of_zero_leaves_out_only_that_limit()
    {
        var options = Options() with { CpuLimit = null };
        await NewHost(options).CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "b", Repo), TestContext.Current.CancellationToken);

        var limits = _api.Get<V1Pod>("pods", Name(_run))!.Spec.Containers.Single().Resources.Limits;
        Assert.Equal(["memory"], limits.Keys);
    }

    [Fact]
    public async Task A_sign_in_installs_only_the_agent_it_is_for_and_its_pod_has_requests_and_no_limits()
    {
        var listed = new RunUserTool("terraform", Guid.NewGuid(), "1.0", [], new Dictionary<string, string>());
        var host = NewHost(Options(toolsClaim: "ild-tools"), [new RunAgent(ManagedAgentCatalog.Pi, "1.5.0"), new RunAgent(ManagedAgentCatalog.ClaudeCode, "2.0.0")],
            services: new() { InstalledUserTools = _ => Task.FromResult<IReadOnlyList<RunUserTool>>([listed]) });
        var installs = AnswerInstallers(AgentNodeLine, PiLine);
        var ct = TestContext.Current.CancellationToken;

        await using var signIn = await host.OpenSignInAsync(ManagedAgentCatalog.Pi, "pi", [], 80, 24, ct);

        var install = Assert.Single(installs);
        Assert.Contains(install.Command, c => c.StartsWith("agent=pi|", StringComparison.Ordinal));
        Assert.DoesNotContain(install.Command, c => c.StartsWith("agent=claude", StringComparison.Ordinal));
        var pod = _api.Get<V1Pod>("pods", SignInPod())!;
        var resources = pod.Spec.Containers.Single().Resources;
        Assert.Equal("100m", resources.Requests["cpu"].ToString());
        Assert.Equal("256Mi", resources.Requests["memory"].ToString());
        Assert.Null(resources.Limits);
        Assert.Contains("/wrap", EnvOf(pod, "PATH"));
        Assert.DoesNotContain(pod.Spec.Containers.Single().VolumeMounts, m => m.MountPath.StartsWith("/opt/ild-user-tools", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_CLI_opened_to_change_its_settings_has_each_listed_tool_read_only_with_it_on_path()
    {
        var listed = new RunUserTool("terraform", Guid.NewGuid(), "1.0", ["/opt/ild-user-tools/terraform/current/bin"], new Dictionary<string, string>());
        var host = NewHost(Options(toolsClaim: "ild-tools"), [], services: new() { InstalledUserTools = _ => Task.FromResult<IReadOnlyList<RunUserTool>>([listed]) });
        AnswerInstallers();
        var setup = new SignInSetup(new Dictionary<string, string>(), [], new Dictionary<string, string?>(), Guid.NewGuid(), NetworkMode.Whitelist);

        await using var terminal = await host.OpenSignInAsync(null, "claude", [], 80, 24, TestContext.Current.CancellationToken, setup);

        var pod = _api.Get<V1Pod>("pods", SignInPod())!;
        var mount = Assert.Single(pod.Spec.Containers.Single().VolumeMounts, m => m.MountPath == "/opt/ild-user-tools/terraform");
        Assert.Equal(($"user-tools/{listed.Install:N}", true), (mount.SubPath, mount.ReadOnlyProperty));
        Assert.Contains(listed.Path[0], EnvOf(pod, "PATH"));
    }

    [Fact]
    public async Task A_sign_in_for_no_managed_agent_installs_none()
    {
        var host = NewHost(Options(toolsClaim: "ild-tools"), [new RunAgent(ManagedAgentCatalog.Pi, "1.5.0")]);
        var installs = AnswerInstallers();

        await using var signIn = await host.OpenSignInAsync(null, "foo", [], 80, 24, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(installs, i => i.Command.Any(c => c.StartsWith("agent=", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("Main_1")]
    [InlineData("-main")]
    [InlineData("main-")]
    [InlineData("a b")]
    public void An_instance_that_is_not_a_DNS_label_is_refused(string instance)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Options(instance));

        Assert.Contains("ILD_K8S_INSTANCE", ex.Message);
    }

    [Fact]
    public void An_instance_too_long_for_the_names_derived_from_it_is_refused()
        => Assert.Throws<InvalidOperationException>(() => Options(new string('a', 51)));

    [Fact]
    public async Task Closing_stdin_without_the_v5_protocol_is_an_error_and_not_a_silent_hang()
    {
        await _api.DisposeAsync();
        _api = await FakeKubernetesApi.StartAsync(offerV5: false);
        _host = NewHost(Options());
        var run = Guid.NewGuid();
        _api.Seed("pods", Name(run), Instance, run);
        _api.OnExec = async e => { await e.ReadStdinToEndAsync(); await e.ExitAsync(0); };

        using var exec = await PodExec.OpenAsync(_api.Client(), FakeKubernetesApi.Namespace, Name(run), ["cat"], stdin: true, tty: false, TestContext.Current.CancellationToken);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => exec.CloseStdinAsync(TestContext.Current.CancellationToken));

        Assert.Contains("v5.channel.k8s.io", ex.Message);
    }

    [Fact]
    public async Task Pruning_the_claim_runs_an_installer_for_each_shared_zone_and_one_for_every_repositorys_zone_told_what_active_runs_use()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = NewHost(Options(toolsClaim: "ild-tools"), [new RunAgent(ManagedAgentCatalog.Pi, "1.5.0")]);
        AnswerInstallers(AgentNodeLine, PiLine, NodeLine);
        await host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(("package.json", "{}")), "ild/wi-1-run", Repo), ct);
        var prunes = new List<(string Pod, IReadOnlyList<string> Command, string Script)>();
        _api.OnExec = async e =>
        {
            var script = e.WantsStdin ? System.Text.Encoding.UTF8.GetString(await e.ReadStdinToEndAsync()) : "";
            if (e.Pod.StartsWith("ild-tools-", StringComparison.Ordinal))
            {
                lock (prunes) prunes.Add((e.Pod, e.Command, script));
                _installerPods[e.Pod] = _api.Get<V1Pod>("pods", e.Pod)!;
                await e.WriteStdoutAsync(e.Command.Contains("zones") ? $$"""{"kind":"present","id":"{{Repo:N}}"}""" + "\n" : """{"kind":"removed","path":"/opt/ild-repo-tools/abc","bytes":4096}""" + "\n");
            }
            await e.ExitAsync(0);
        };

        await host.PruneToolStoreAsync(new HashSet<Guid> { Repo }, ct);

        Assert.Equal(4, prunes.Count);
        Assert.All(prunes, p =>
        {
            Assert.Contains("unused-days=14", p.Command);
            Assert.Contains("/opt/ild-toolchains/mise/installs/node/24.11.0/bin", p.Script);
            Assert.Contains("/opt/ild-tools/agents/pi/1.5.0/wrap", p.Script);
            Assert.Contains($"pods/{p.Pod}", _api.Deleted);
        });
        var zones = prunes.Single(p => p.Command.Contains("zones"));
        Assert.Contains($"live={Repo:N}", zones.Command);
        var mount = Installer(zones.Pod).Spec.Containers.Single().VolumeMounts.Single();
        Assert.Equal((RunToolStore.RepositoryToolsRoot, "repo-tools", false), (mount.MountPath, mount.SubPath, mount.ReadOnlyProperty));
        // A live repository is pruned through its own folder, as a run mounts it: its paths are /opt/ild-repo-tools/<hash>/…, which a mount of the whole claim folder would not match.
        Assert.Equal(["ild", $"repo-tools/{Repo:N}", "toolchains"], prunes.Where(p => p.Pod != zones.Pod).Select(p => Installer(p.Pod).Spec.Containers.Single().VolumeMounts.Single().SubPath).Order(StringComparer.Ordinal));
        Assert.Contains("folders", prunes.Single(p => Installer(p.Pod).Spec.Containers.Single().VolumeMounts.Single().SubPath == $"repo-tools/{Repo:N}").Command);
    }

    [Fact]
    public async Task Nothing_is_pruned_when_the_pods_that_use_the_store_cannot_be_listed()
    {
        var host = NewHost(Options(toolsClaim: "ild-tools"), []);
        var prunes = 0;
        _api.OnExec = async e =>
        {
            if (e.Pod.StartsWith("ild-tools-", StringComparison.Ordinal)) Interlocked.Increment(ref prunes);
            await e.ExitAsync(0);
        };
        _api.ListPodsStatus = 500;

        await host.PruneToolStoreAsync(new HashSet<Guid>(), TestContext.Current.CancellationToken);

        Assert.Equal(0, prunes);
    }

    [Fact]
    public async Task A_zone_a_pod_still_mounts_is_listed_live_even_when_ILD_no_longer_has_its_repository()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = NewHost(Options(toolsClaim: "ild-tools"), []);
        var gone = Guid.NewGuid();
        _api.Seed("pods", "ild-run-" + Guid.NewGuid().ToString("N"), "another-ild", Guid.NewGuid());
        var pod = _api.Get<V1Pod>("pods", _api.Names("pods").Single(n => n.StartsWith("ild-run-", StringComparison.Ordinal)))!;
        pod.Spec = new V1PodSpec
        {
            Containers = [new V1Container { Name = "runner", VolumeMounts = [new V1VolumeMount { Name = "tools", MountPath = RunToolStore.RepositoryToolsRoot, SubPath = $"repo-tools/{gone:N}", ReadOnlyProperty = true }] }],
        };
        var prunes = new List<IReadOnlyList<string>>();
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (e.Pod.StartsWith("ild-tools-", StringComparison.Ordinal)) lock (prunes) prunes.Add(e.Command);
            await e.ExitAsync(0);
        };

        await host.PruneToolStoreAsync(new HashSet<Guid>(), ct);

        Assert.Contains($"live={gone:N}", prunes.Single(p => p.Contains("zones")));
    }
}
