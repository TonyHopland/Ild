using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;
using ILD.Core.Services.Interfaces;
using ILD.Data.Stores.Interfaces;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.Enums;
using ILD.Data.Entities;
using ILD.Data.Stores;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Container;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Core.Services.RunHosts.Tools;
using ILD.Tests.Fakes;
using Porta.Pty;

namespace ILD.Tests;

public sealed class ContainerRunHostTests : IAsyncLifetime
{
    private const string Instance = "main";

    private readonly Guid _run = Guid.NewGuid();
    private static readonly Guid Repo = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherRepo = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private readonly string _scratch = Path.Combine(Path.GetTempPath(), $"ild-container-{Guid.NewGuid():N}");
    private readonly RecordingLogger<ContainerRunHost> _log = new();
    private FakeDockerApi _api = null!;
    private ContainerRunHost _host = null!;
    // Every host is disposed: the fake engine's shutdown waits for the connections a live one keeps open.
    private readonly List<ContainerRunHost> _hosts = [];

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_scratch);
        _api = FakeDockerApi.Start();
        _host = NewHost(Options());
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts) host.Dispose();
        await _api.DisposeAsync();
        if (Directory.Exists(_scratch)) Directory.Delete(_scratch, recursive: true);
    }

    private ContainerRunHostOptions Options(string instance = Instance, string? ildContainer = null)
        => ContainerRunHostOptions.From(name => name switch
        {
            "ILD_API_URL" => "http://ild.example:8080",
            "ILD_CONTAINER_SOCKET" => _api.SocketPath,
            "ILD_CONTAINER_RUNNER_IMAGE" => "registry.example/ild-runner:1",
            "ILD_CONTAINER_INSTANCE" => instance,
            "ILD_CONTAINER_ILD_CONTAINER" => ildContainer,
            "ILD_RUN_CPU_LIMIT" => "2",
            "ILD_RUN_MEMORY_LIMIT" => "512Mi",
            "ILD_NETWORK_PROXY_PORT" => "3128",
            "GIT_AUTHOR_NAME" => "Ada",
            "DO_NOT_TRACK" => "1",
            _ => null,
        }) with { ReadyTimeout = TestLimits.Wait };

    private static readonly string[] AdaIdentity =
        ["GIT_AUTHOR_EMAIL=ild@localhost", "GIT_AUTHOR_NAME=Ada", "GIT_COMMITTER_EMAIL=ild@localhost", "GIT_COMMITTER_NAME=Ada"];

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_missing_or_empty_do_not_track_is_not_passed_on(string? value)
        => Assert.Empty(AgentTelemetry.From(_ => value));

    // Not the store's installers and volumes.
    private static bool IsTheRuns(string created) => !created.Contains("/ild-tools-", StringComparison.Ordinal);

    private static bool IsGitIdentity(string variable)
        => variable.StartsWith("GIT_AUTHOR_", StringComparison.Ordinal) || variable.StartsWith("GIT_COMMITTER_", StringComparison.Ordinal);

    private ContainerRunHost NewHost(ContainerRunHostOptions options, IReadOnlyList<RunAgent>? agents = null, TimeProvider? time = null, ExecRunHostServices? services = null, string? agentReadRoot = null, TimeSpan? exitStatusTimeout = null, IReadOnlyList<(string, string)>? kept = null, Action<RunAgent, string>? moved = null, Func<ManagedAgent, string, string?>? whyNoAgent = null)
    {
        var host = new ContainerRunHost(options, new ProcessRunner(), _log)
        {
            AgentReadRoot = () => agentReadRoot ?? AgentIsolation.AgentReadRoot,
            Time = time ?? TimeProvider.System,
            Forwards = services?.Forwards,
            CommitIdentity = services?.CommitIdentity,
            Probe = services?.Probe,
            Refusals = services?.Refusals,
            PreviewData = services?.PreviewData,
            InstalledUserTools = services?.InstalledUserTools,
            RetiredUserTools = services?.RetiredUserTools,
            Credentials = EgressProxyTests.Creds,
            ReadyPollInterval = TimeSpan.FromMilliseconds(10),
            CpuSampleInterval = TimeSpan.FromMilliseconds(10),
            // Long enough for the fake engine to answer on a machine busy with the whole suite; only a command it never ends waits it out.
            ExitStatusTimeout = exitStatusTimeout ?? TestLimits.Wait,
            Agents = () => agents ?? [],
            KeptAgents = () => kept ?? [],
            AgentMoved = moved ?? ((_, _) => { }),
            WhyNoAgent = whyNoAgent ?? ((_, notInstalled) => notInstalled),
            ChatToolsRoot = () => Path.Combine(_scratch, "chat-tools"),
            RunAgentsRoot = () => Path.Combine(_scratch, "run-agents"),
        };
        _hosts.Add(host);
        return host;
    }

    private string WorkingDirectory => RunPaths.WorkingDirectory(_run);

    private static string Name(Guid run) => RunNames.Run(run);

    private string MakeBaseRepository(string folder = "base", params (string Path, string Content)[] files)
    {
        var path = Path.Combine(_scratch, folder);
        Directory.CreateDirectory(path);
        Git(path, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(path, "a.txt"), "a");
        foreach (var (file, content) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(path, file))!);
            File.WriteAllText(Path.Combine(path, file), content);
        }
        Git(path, "add", "-A");
        Git(path, "-c", "user.email=t@example.test", "-c", "user.name=T", "commit", "-q", "-m", "first");
        Git(path, "remote", "add", "origin", "https://user:secret@forge.example/acme/app.git");
        return path;
    }

    private static void Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd());
    }

    private async Task<RunEnvironment> CreateRunAsync(ContainerRunHost? host = null)
    {
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.ExitAsync(0);
        };
        return await (host ?? _host).CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "ild/wi-1-run", Repo), TestContext.Current.CancellationToken);
    }

    private static System.Diagnostics.ProcessStartInfo Command(string workingDirectory, string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    // -- Create ------------------------------------------------------------------

    [Fact]
    public async Task Create_makes_the_volume_then_the_network_then_the_container_each_with_the_run_labels()
    {
        var env = await CreateRunAsync();

        Assert.Equal(WorkingDirectory, env.WorkingDirectory);
        Assert.Equal([$"volumes/{Name(_run)}", $"networks/{Name(_run)}", $"containers/{Name(_run)}"], _api.Created.Where(IsTheRuns));
        foreach (var labels in new[]
        {
            _api.Network(Name(_run))!["Labels"]!,
            _api.Container(Name(_run))!["Labels"]!,
        })
        {
            Assert.Equal("ild", labels["app.kubernetes.io/managed-by"]!.GetValue<string>());
            Assert.Equal(Instance, labels["ild/instance"]!.GetValue<string>());
            Assert.Equal(_run.ToString("N"), labels["ild/run"]!.GetValue<string>());
        }
        Assert.True(_api.Network(Name(_run))!["Internal"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Create_gives_the_container_no_privileges_the_chosen_limits_and_its_own_network_and_volume()
    {
        await CreateRunAsync();

        var container = _api.Container(Name(_run))!;
        var host = container["HostConfig"]!;
        Assert.Equal("registry.example/ild-runner:1", container["Image"]!.GetValue<string>());
        Assert.Equal("10001:10001", container["User"]!.GetValue<string>());
        Assert.Equal(["/usr/bin/tini", "--"], container["Entrypoint"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.Equal(["sleep", "infinity"], container["Cmd"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.Equal(RunPaths.RunsRoot, container["WorkingDir"]!.GetValue<string>());
        Assert.Equal(["ALL"], host["CapDrop"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.Equal(["no-new-privileges"], host["SecurityOpt"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.Equal(512L * 1024 * 1024, host["Memory"]!.GetValue<long>());
        Assert.Equal(2_000_000_000L, host["NanoCpus"]!.GetValue<long>());
        Assert.Equal(4096L, host["PidsLimit"]!.GetValue<long>());
        Assert.Equal(Name(_run), host["NetworkMode"]!.GetValue<string>());
        Assert.Equal([$"{Name(_run)}:/ild-run:rw", "ild-tools-agents:/opt/ild-tools:ro"], host["Binds"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.Contains("uid=10001", host["Tmpfs"]!["/run/ild"]!.GetValue<string>());
        var env = container["Env"]!.AsArray().Select(c => c!.GetValue<string>()).ToList();
        Assert.Contains($"HOME={RunPaths.HomeDirectory(_run)}", env);
        Assert.Equal(AdaIdentity, env.Where(IsGitIdentity).Order(StringComparer.Ordinal));
        Assert.Contains("DO_NOT_TRACK=1", env);
    }

    [Fact]
    public async Task Create_on_podman_hands_the_state_directory_to_the_runner_with_podmans_own_option()
    {
        _api.LibpodInfo = JsonNode.Parse("""{"host":{"security":{"rootless":true}}}""");

        await CreateRunAsync();

        var options = _api.Container(Name(_run))!["HostConfig"]!["Tmpfs"]!["/run/ild"]!.GetValue<string>().Split(',');
        Assert.Contains("U", options);
        Assert.DoesNotContain(options, o => o.StartsWith("uid=", StringComparison.Ordinal));
    }

    private async Task CreateOtherRunAsync(Guid run)
        => await _host.CreateAsync(new RunEnvironmentRequest(run, MakeBaseRepository($"base-{run:N}"), "ild/wi-2-run", Repo), TestContext.Current.CancellationToken);

    private string StateOptions(Guid run)
        => _api.Container(Name(run))!["HostConfig"]!["Tmpfs"]!["/run/ild"]!.GetValue<string>();

    [Theory]
    [InlineData(503)]
    [InlineData(403)]
    public async Task A_failed_podman_probe_is_not_remembered_as_docker(int status)
    {
        var other = Guid.NewGuid();
        _api.LibpodInfo = JsonNode.Parse("""{"host":{"security":{"rootless":true}}}""");
        _api.LibpodInfoStatus = status;

        // Podman refuses the Docker options this container is given while the probe fails.
        await Assert.ThrowsAnyAsync<Exception>(() => CreateRunAsync());
        _api.LibpodInfoStatus = null;
        await CreateOtherRunAsync(other);

        Assert.Contains("U", StateOptions(other).Split(','));
    }

    [Fact]
    public async Task A_failed_podman_probe_is_settled_by_the_engines_version_when_it_names_podman()
    {
        _api.LibpodInfo = JsonNode.Parse("""{"host":{"security":{"rootless":true}}}""");
        _api.LibpodInfoStatus = 403;
        _api.Version = JsonNode.Parse("""{"Components":[{"Name":"Podman Engine"}]}""");

        await CreateRunAsync();

        Assert.Contains("U", StateOptions(_run).Split(','));
    }

    [Fact]
    public async Task A_missing_podman_endpoint_is_asked_about_once()
    {
        await CreateRunAsync();
        await CreateOtherRunAsync(Guid.NewGuid());

        Assert.Equal(1, _api.Requests.Count(r => r.Contains("/libpod/info", StringComparison.Ordinal)));
        Assert.Contains("uid=10001", StateOptions(_run));
    }

    [Fact]
    public async Task Create_gives_the_container_no_working_nameserver_unless_the_run_asks_for_dns()
    {
        await CreateRunAsync();

        Assert.Equal(["127.0.0.1"], _api.Container(Name(_run))!["HostConfig"]!["Dns"]!.AsArray().Select(c => c!.GetValue<string>()));
    }

    [Fact]
    public async Task A_run_that_asks_for_dns_gets_the_engines_resolver()
    {
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.ExitAsync(0);
        };
        await _host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "ild/wi-1-run", Repo, Dns: true), TestContext.Current.CancellationToken);

        Assert.Empty(_api.Container(Name(_run))!["HostConfig"]!["Dns"]!.AsArray());
    }

    [Fact]
    public async Task A_new_environment_probes_for_a_direct_way_out_and_a_refused_connect_makes_the_rules_enforced()
    {
        var probe = new ILD.Core.Services.Implementations.Network.NetworkEnforcementProbe(_ => null, ildReaches: (_, _, _) => Task.FromResult(true));
        _host = NewHost(Options(), services: new ExecRunHostServices { Probe = probe });
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (e.Command.Any(c => c.Contains("/dev/tcp/$1/$2", StringComparison.Ordinal))) await e.WriteStdoutAsync("1\n");
            await e.ExitAsync(0);
        };
        await _host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "ild/wi-1-run", Repo), TestContext.Current.CancellationToken);

        var deadline = DateTime.UtcNow + TestLimits.Wait;
        while (probe.EscapeObserved is null && DateTime.UtcNow < deadline) await Task.Delay(20, TestContext.Current.CancellationToken);

        Assert.False(probe.EscapeObserved);
    }

    [Fact]
    public async Task Create_names_ild_by_the_network_gateway_when_ild_runs_on_the_host()
    {
        await CreateRunAsync();

        var hosts = _api.Container(Name(_run))!["HostConfig"]!["ExtraHosts"]!.AsArray().Select(c => c!.GetValue<string>());
        Assert.Single(hosts, h => h == $"ild.example:{_api.SubnetOf(Name(_run))![..^"0/28".Length]}1");
    }

    [Fact]
    public async Task Create_connects_ilds_own_container_to_the_run_network_and_names_it_by_its_address_there()
    {
        _api.SeedIldContainer("ild-main");
        using var host = NewHost(Options(ildContainer: "ild-main"));

        await CreateRunAsync(host);

        Assert.Equal([Name(_run)], _api.NetworksOf("ild-main"));
        var hosts = _api.Container(Name(_run))!["HostConfig"]!["ExtraHosts"]!.AsArray().Select(c => c!.GetValue<string>());
        Assert.Single(hosts, h => h == $"ild.example:{_api.SubnetOf(Name(_run))![..^"0/28".Length]}5");
    }

    [Fact]
    public async Task Create_waits_for_the_container_to_run_before_putting_the_code_in()
    {
        _api.ContainerReadsBeforeRunning = 3;

        await CreateRunAsync();

        var firstExec = _api.Requests.FindIndex(r => r == $"POST /v1.41/containers/{Name(_run)}/exec");
        Assert.True(_api.Requests.Take(firstExec).Count(r => r == $"GET /v1.41/containers/{Name(_run)}/json") >= 4);
    }

    [Fact]
    public async Task Stats_of_a_running_container_are_read_against_its_limits()
    {
        await CreateRunAsync();
        _api.Stats = JsonNode.Parse("""
            {
              "cpu_stats": { "cpu_usage": { "total_usage": 3000 }, "system_cpu_usage": 20000, "online_cpus": 4 },
              "precpu_stats": { "cpu_usage": { "total_usage": 1000 }, "system_cpu_usage": 16000 },
              "memory_stats": { "usage": 600, "limit": 1000000, "stats": { "inactive_file": 100 } },
              "networks": { "eth0": { "rx_bytes": 7, "tx_bytes": 3 } }
            }
            """);

        var stats = await _host.GetStatsAsync(_run, TestContext.Current.CancellationToken);

        Assert.NotNull(stats);
        Assert.True(stats.Running);
        Assert.Equal(2.0, stats.CpuCores);
        Assert.Equal(2.0, stats.CpuLimitCores);
        Assert.Equal(500, stats.MemoryBytes);
        Assert.Equal(7, stats.NetworkRxBytes);
        Assert.Null(stats.DiskReadBytes);
        Assert.Contains(_api.Requests, r => r.StartsWith($"GET /v1.41/containers/ild-run-{_run:N}/stats", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stats_of_a_stopped_container_say_it_is_not_running_without_asking_for_stats()
    {
        await CreateRunAsync();
        await _host.ShutdownAsync(TestContext.Current.CancellationToken);

        var stats = await _host.GetStatsAsync(_run, TestContext.Current.CancellationToken);

        Assert.False(stats!.Running);
        Assert.DoesNotContain(_api.Requests, r => r.Contains("/stats"));
    }

    [Fact]
    public async Task Stats_of_a_container_that_is_gone_say_it_is_not_running()
    {
        var stats = await _host.GetStatsAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);

        Assert.False(stats!.Running);
    }

    [Fact]
    public async Task Stats_from_a_real_podman_are_read_without_a_content_type_and_take_the_cpu_from_a_second_sample()
    {
        await CreateRunAsync();
        _api.StatsWithoutContentType = true;
        _api.StatsSamples.Enqueue(JsonNode.Parse(PodmanStatsFixtures.First)!);
        _api.StatsSamples.Enqueue(JsonNode.Parse(PodmanStatsFixtures.Second)!);

        var stats = await _host.GetStatsAsync(_run, TestContext.Current.CancellationToken);

        Assert.NotNull(stats);
        Assert.Equal(1.0, stats.CpuCores!.Value, 2);
        Assert.Equal(2, _api.Requests.Count(r => r.Contains("/stats")));
    }

    [Theory]
    [InlineData(409)]
    [InlineData(500)]
    public async Task Stats_the_engine_refuses_for_a_running_container_are_a_failed_read_not_a_stopped_container(int status)
    {
        await CreateRunAsync();
        _api.StatsFailure = status;

        await Assert.ThrowsAnyAsync<Exception>(() => _host.GetStatsAsync(_run, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Create_takes_a_container_that_is_already_running_as_it_is()
    {
        await CreateRunAsync();
        var created = _api.Created.ToList();
        var execs = _api.Execs.Count;

        var env = await _host.CreateAsync(new RunEnvironmentRequest(_run, Path.Combine(_scratch, "base"), "b", Repo), TestContext.Current.CancellationToken);

        Assert.Equal(WorkingDirectory, env.WorkingDirectory);
        Assert.Equal(created, _api.Created);
        // Only the question of whether its preparation finished.
        Assert.Contains(Assert.Single(_api.Execs.Skip(execs)).Command, c => c.Contains("$1/.git"));
    }

    [Fact]
    public async Task Create_that_fails_to_put_the_code_in_removes_everything_it_made_and_says_why()
    {
        _api.SeedIldContainer("ild-main");
        using var host = NewHost(Options(ildContainer: "ild-main"));
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.WriteStderrAsync("fatal: bad bundle\n");
            await e.ExitAsync(e.Joined.Contains("git clone") ? 128 : 0);
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "b", Repo), TestContext.Current.CancellationToken));

        Assert.Contains("fatal: bad bundle", ex.Message);
        Assert.Equal(["ild-main"], _api.Containers());
        // The store is every run's.
        Assert.Equal(["ild-tools-agents"], _api.Volumes());
        Assert.Empty(_api.Networks());
        Assert.Empty(_api.NetworksOf("ild-main"));
    }

    [Fact]
    public async Task Create_without_the_runner_image_on_the_machine_says_to_build_it_and_leaves_nothing()
    {
        _api.ImagePresent = false;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "b", Repo), TestContext.Current.CancellationToken));

        Assert.Contains("registry.example/ild-runner:1", ex.Message);
        Assert.Contains("build or pull", ex.Message);
        // The store is every run's.
        Assert.Equal(["ild-tools-agents"], _api.Volumes());
        Assert.Empty(_api.Networks());
    }

    // -- Forwards ----------------------------------------------------------------

    [Fact]
    public async Task The_name_of_a_forward_is_mapped_by_root_which_owns_the_hosts_file_starting_with_the_systems_path_alone()
    {
        await CreateRunAsync();
        _host = NewHost(Options(), services: new ExecRunHostServices { Forwards = _ => Task.FromResult<IReadOnlyList<RunForward>>([new(15432, "postgres", 5432)]) });

        using var process = await _host.StartCommandAsync(RunCommand.Prepared(Command(WorkingDirectory, "make-it"), _run), TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        var hosts = _api.Execs.Single(e => e.Command.Contains(ExecRunHost.HostsScript));
        Assert.Equal("0", hosts.User);
        // Root starts with the system's PATH alone: the container's has a directory the agent writes ahead of /usr/bin.
        Assert.Equal(["PATH=/usr/sbin:/usr/bin:/sbin:/bin"], hosts.Env);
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

        var impatient = NewHost(Options(), exitStatusTimeout: TimeSpan.FromMilliseconds(200));
        using var process = await impatient.StartCommandAsync(RunCommand.Prepared(Command(WorkingDirectory, "long-job"), _run), TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        Assert.NotEqual(0, process.ExitCode);
        Assert.Equal("partial", await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken));
        Assert.Contains("connection to the run's container", await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Ild_is_reached_by_the_name_ild_api_which_the_run_is_given_as_a_host()
    {
        _host = NewHost(Options() with { IldUrl = "http://ild:8080" });
        await CreateRunAsync();
        var psi = Command(WorkingDirectory, "curl");

        using var process = await _host.StartCommandAsync(RunCommand.Prepared(psi, _run), TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        var noProxy = Assert.Single(_api.Execs.Last().Env, c => c.StartsWith("NO_PROXY=", StringComparison.Ordinal))[9..].Split(',');
        Assert.Contains("ild-api", noProxy);
        Assert.DoesNotContain(noProxy, e => "x.preview.ild".EndsWith(e.TrimStart('.'), StringComparison.Ordinal) && e is not ("localhost" or "127.0.0.1" or "::1" or "[::1]"));
        Assert.Equal("http://ild-api:8080", _host.GatewayApiUrl(null, RunPaths.WorkingDirectory(_run)));
        var mcp = IldMcpServer.BuildEnvironment(null, environment: new RunFacingEnvironment(new TestProcessEnvironment { { "ILD_API_URL", "http://ild:8080" } }, _host, RunPaths.WorkingDirectory(_run)));
        Assert.Contains(new Uri((string)mcp["ILD_API_URL"]!).Host, noProxy);
        var hosts = _api.Container(Name(_run))!["HostConfig"]!["ExtraHosts"]!.AsArray().Select(c => c!.GetValue<string>()).ToList();
        Assert.Contains(hosts, h => h.StartsWith("ild-api:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Through_the_routing_host_a_launch_in_a_run_is_given_ild_by_the_name_on_its_no_proxy()
    {
        // As ILD is wired: the routing host in front. The proxy refuses ILD's own name, so a launch in the run given
        // compose's ild (the operator's setting) rather than ild-api has its model calls refused.
        _host = NewHost(Options() with { IldUrl = "http://ild:8080" });
        await CreateRunAsync();
        var routing = new RoutingRunHost(LocalRunHost.Shared, _host);
        var run = RunPaths.WorkingDirectory(_run);

        Assert.Equal("http://ild-api:8080", routing.GatewayApiUrl("http://ild:8080", run));
        var mcp = IldMcpServer.BuildEnvironment(null, environment: new RunFacingEnvironment(new TestProcessEnvironment { { "ILD_API_URL", "http://ild:8080" } }, routing, run));
        Assert.Equal("ild-api", new Uri((string)mcp["ILD_API_URL"]!).Host);
        // ild-api resolves only in runs; a launch on ILD's own machine keeps the setting.
        Assert.Equal("http://ild:8080", routing.GatewayApiUrl("http://ild:8080", "/somewhere/on/ilds/disk"));
    }

    [Fact]
    public async Task A_command_for_a_container_that_is_gone_says_so_instead_of_hanging()
    {
        var ex = await Assert.ThrowsAsync<RunPodLostException>(
            () => _host.StartCommandAsync(RunCommand.Prepared(Command(WorkingDirectory, "ls"), _run), TestContext.Current.CancellationToken));

        Assert.Contains("The run container no longer exists", ex.Message);
    }

    [Fact]
    public async Task A_command_that_races_its_containers_removal_says_it_is_gone_without_a_warning()
    {
        _api.BeingRemoved.Add(Name(_run));

        var ex = await Assert.ThrowsAsync<RunPodLostException>(
            () => _host.StartCommandAsync(RunCommand.Prepared(Command(WorkingDirectory, "ls"), _run), TestContext.Current.CancellationToken));

        Assert.Contains("The run container no longer exists", ex.Message);
        Assert.DoesNotContain(_log.Warnings, w => w.Contains("why it ended", StringComparison.Ordinal));
    }

    // -- The direct route (network mode Off) -------------------------------------

    private async Task<IRunProcess> StartAsync(NetworkMode mode, bool prepared = false, ContainerRunHost? host = null, Guid? run = null)
    {
        var process = await LaunchAsync(mode, prepared, host, run);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return process;
    }

    // A launch that is not waited for, so one that is held keeps running.
    private async Task<IRunProcess> LaunchAsync(NetworkMode mode, bool prepared = false, ContainerRunHost? host = null, Guid? run = null)
    {
        var owner = run ?? _run;
        var psi = Command(RunPaths.WorkingDirectory(owner), "ssh", "-T", "git@github.com");
        var command = prepared ? RunCommand.Prepared(psi, owner, networkMode: mode) : RunCommand.Agent(psi, owner, Guid.NewGuid(), mode, null);
        return await (host ?? _host).StartCommandAsync(command, TestContext.Current.CancellationToken);
    }

    private string OpenNetwork(Guid run) => _host.OpenNetworkName(new ExecOwner(run, Chat: false));

    private string ChatOpenNetwork => _host.OpenNetworkName(new ExecOwner(Guid.Empty, Chat: true));

    private static bool IsOffLaunch(FakeDockerExec e) => e.Joined.Contains($"/{ExecRunHost.OffPrefix}", StringComparison.Ordinal) && e.Joined.Contains("setsid -w", StringComparison.Ordinal);

    // The exec of every launch in mode Off stays running until released; anything else ends at once.
    private TaskCompletionSource HoldOffLaunches()
    {
        var release = new TaskCompletionSource();
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (IsOffLaunch(e)) await release.Task;
            await e.ExitAsync(0);
        };
        return release;
    }

    // As if the container always said a process group in mode Off were alive, which is all a run can make it say.
    private void PlantAnOffFile()
        => _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.ExitAsync(e.Joined.Contains("setsid -w", StringComparison.Ordinal) || e.Joined.Contains("/etc/resolv.conf", StringComparison.Ordinal) ? 0 : 1);
        };

    private static readonly string[] ProxyVariables = ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy", "NODE_USE_ENV_PROXY", "NO_PROXY", "no_proxy"];

    // The exec of a started command: the one that runs the wrapper, whose own environment is the exec's Env field.
    private FakeDockerExec LaunchExec() => _api.Execs.Last(e => e.Command.Any(c => c.Contains("setsid -w", StringComparison.Ordinal)));

    private IEnumerable<string> LaunchEnvironment() => LaunchExec().Env.Where(c => ProxyVariables.Any(v => c.StartsWith(v + "=", StringComparison.Ordinal)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_launch_in_off_connects_the_container_to_the_open_network_and_gets_no_proxy_variables(bool prepared)
    {
        await CreateRunAsync();
        Assert.DoesNotContain(OpenNetwork(_run), _api.NetworksOf(Name(_run)));

        using var process = await StartAsync(NetworkMode.Off, prepared);

        Assert.Contains(OpenNetwork(_run), _api.NetworksOf(Name(_run)));
        Assert.Empty(LaunchEnvironment());
        Assert.Contains(LaunchExec().Command, c => c.StartsWith($"{_run:N}/{ExecRunHost.OffPrefix}", StringComparison.Ordinal));
        var open = _api.Network(OpenNetwork(_run))!;
        Assert.False(open["Internal"]!.GetValue<bool>());
        Assert.Equal("open", open["Labels"]![RunPaths.RoleLabel]!.GetValue<string>());
        Assert.Equal(Instance, open["Labels"]![RunPaths.InstanceLabel]!.GetValue<string>());
        Assert.Equal(RunPaths.ManagedByValue, open["Labels"]![RunPaths.ManagedByLabel]!.GetValue<string>());
    }

    [Fact]
    public async Task A_launch_in_off_gives_the_container_a_nameserver_that_works_while_the_route_is_open()
    {
        await CreateRunAsync();

        using var process = await StartAsync(NetworkMode.Off);

        var write = _api.Execs.Single(e => e.Joined.Contains("/etc/resolv.conf", StringComparison.Ordinal));
        Assert.Equal("0", write.User);
        Assert.Equal(["PATH=/usr/sbin:/usr/bin:/sbin:/bin"], write.Env);
        Assert.Equal(["/usr/bin/env", "-i", "PATH=/usr/sbin:/usr/bin:/sbin:/bin", "/bin/sh", "-c"], write.Command.Take(5));
        // Docker's resolver is in every container on a network of its own.
        Assert.Equal("127.0.0.11", write.Command[^1]);
        Assert.Equal("127.0.0.1", _api.Container(Name(_run))!["HostConfig"]!["Dns"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task On_podman_the_nameserver_while_the_route_is_open_is_the_open_networks_gateway()
    {
        _api.LibpodInfo = new JsonObject();
        await CreateRunAsync();

        using var process = await StartAsync(NetworkMode.Off);

        var nameserver = _api.Execs.Single(e => e.Joined.Contains("/etc/resolv.conf", StringComparison.Ordinal)).Command[^1];
        Assert.Matches(@"^10\.89\.\d+\.1$", nameserver);
    }

    [Theory]
    [InlineData(NetworkMode.Monitor)]
    [InlineData(NetworkMode.Whitelist)]
    [InlineData(NetworkMode.Blacklist)]
    public async Task Returning_to_a_proxied_mode_with_no_off_process_left_disconnects_the_container_and_restores_the_nameserver(NetworkMode mode)
    {
        await CreateRunAsync();
        using (await StartAsync(NetworkMode.Off)) { }
        Assert.Contains(OpenNetwork(_run), _api.NetworksOf(Name(_run)));

        using var process = await StartAsync(mode);

        Assert.DoesNotContain(OpenNetwork(_run), _api.NetworksOf(Name(_run)));
        var restore = _api.Execs.Last(e => e.Joined.Contains("/etc/resolv.conf", StringComparison.Ordinal));
        Assert.Equal("127.0.0.1", restore.Command[^1]);
        Assert.NotEmpty(LaunchEnvironment());
    }

    [Theory]
    [InlineData(false, "127.0.0.11")]
    [InlineData(true, @"^10\.213\.\d+\.1$")]
    public async Task A_run_with_its_own_dns_gets_the_engines_nameserver_back_when_the_route_closes(bool podman, string expected)
    {
        if (podman) _api.LibpodInfo = new JsonObject();
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.ExitAsync(0);
        };
        await _host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "ild/wi-1-run", Repo, Dns: true), TestContext.Current.CancellationToken);
        using (await StartAsync(NetworkMode.Off)) { }
        var openGateway = _api.Execs.Single(e => e.Joined.Contains("/etc/resolv.conf", StringComparison.Ordinal)).Command[^1];

        using var process = await StartAsync(NetworkMode.Monitor);

        var close = _api.Execs.Last(e => e.Joined.Contains("/etc/resolv.conf", StringComparison.Ordinal));
        Assert.Equal("0", close.User);
        Assert.Equal(["PATH=/usr/sbin:/usr/bin:/sbin:/bin"], close.Env);
        Assert.Matches(expected, close.Command[^1]);
        Assert.NotEqual("127.0.0.1", close.Command[^1]);
        if (podman) Assert.NotEqual(openGateway, close.Command[^1]);
    }



    [Fact]
    public async Task A_planted_off_file_does_not_keep_the_route_once_ilds_own_off_launches_have_ended()
    {
        await CreateRunAsync();
        using (await StartAsync(NetworkMode.Off)) { }
        PlantAnOffFile();

        using var process = await StartAsync(NetworkMode.Monitor);

        Assert.DoesNotContain(OpenNetwork(_run), _api.NetworksOf(Name(_run)));
        Assert.NotEmpty(LaunchEnvironment());
    }


    [Fact]
    public async Task A_restarted_ild_closes_a_route_it_finds_on_its_first_proxied_launch()
    {
        await CreateRunAsync();
        var release = HoldOffLaunches();
        using var off = await LaunchAsync(NetworkMode.Off);
        Assert.Contains(OpenNetwork(_run), _api.NetworksOf(Name(_run)));
        _api.OnExec = async e => await e.ExitAsync(0);
        using var restarted = NewHost(Options());

        using var process = await StartAsync(NetworkMode.Monitor, host: restarted);

        Assert.DoesNotContain(OpenNetwork(_run), _api.NetworksOf(Name(_run)));
        release.SetResult();
    }

    private async Task<IRunProcess> ChatLaunchAsync(Guid chat, NetworkMode mode)
        => await _host.StartCommandAsync(RunCommand.Prepared(Command(ChatFolder(chat), "git", "status"), chat, networkMode: mode), TestContext.Current.CancellationToken);

    private (ILD.Core.Services.Implementations.Network.NetworkEnforcementProbe Probe, Func<int> Asked) ChatProbe()
    {
        var asked = 0;
        var probe = new ILD.Core.Services.Implementations.Network.NetworkEnforcementProbe(
            _ => null, ildReaches: (_, _, _) => { Interlocked.Increment(ref asked); return Task.FromResult(true); });
        _host = NewHost(Options(), services: new ExecRunHostServices { Probe = probe });
        return (probe, () => Volatile.Read(ref asked));
    }

    private int DirectConnects() => _api.Execs.Count(e => e.Command.Any(c => c.Contains("/dev/tcp/$1/$2", StringComparison.Ordinal)));

    [Fact]
    public async Task The_first_proxied_chat_command_probes_the_chat_container_and_a_second_within_the_interval_does_not()
    {
        var (probe, asked) = ChatProbe();
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (e.Command.Any(c => c.Contains("/dev/tcp/$1/$2", StringComparison.Ordinal))) await e.WriteStdoutAsync("1\n");
            await e.ExitAsync(0);
        };
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await _host.CreateChatFolderAsync(first, "/unused", TestContext.Current.CancellationToken);
        await _host.CreateChatFolderAsync(second, "/unused", TestContext.Current.CancellationToken);

        using (var process = await ChatLaunchAsync(first, NetworkMode.Monitor)) await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var deadline = DateTime.UtcNow + TestLimits.Wait;
        while (!probe.Probed(ILD.Core.Services.Implementations.Network.NetworkEnforcementProbe.ChatScope) && DateTime.UtcNow < deadline) await Task.Delay(20, TestContext.Current.CancellationToken);

        Assert.True(probe.Probed(ILD.Core.Services.Implementations.Network.NetworkEnforcementProbe.ChatScope));
        Assert.False(probe.EscapeObserved);
        var probed = asked();
        Assert.Equal(1, DirectConnects());

        using (var process = await ChatLaunchAsync(second, NetworkMode.Monitor)) await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        Assert.Equal(probed, asked());
        Assert.Equal(1, DirectConnects());
    }

    [Fact]
    public async Task A_proxied_chat_command_records_no_verdict_while_a_chat_command_in_off_has_the_direct_route_open()
    {
        var (probe, asked) = ChatProbe();
        var live = Guid.NewGuid();
        var other = Guid.NewGuid();
        await _host.CreateChatFolderAsync(live, "/unused", TestContext.Current.CancellationToken);
        await _host.CreateChatFolderAsync(other, "/unused", TestContext.Current.CancellationToken);
        var release = HoldOffLaunches();
        using var off = await ChatLaunchAsync(live, NetworkMode.Off);

        using var process = await ChatLaunchAsync(other, NetworkMode.Monitor);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var deadline = DateTime.UtcNow + TestLimits.Wait;
        while (asked() == 0 && DateTime.UtcNow < deadline) await Task.Delay(20, TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        Assert.True(asked() > 0);
        Assert.Equal(0, DirectConnects());
        Assert.False(probe.Probed(ILD.Core.Services.Implementations.Network.NetworkEnforcementProbe.ChatScope));
        Assert.Null(probe.EscapeObserved);
        release.SetResult();
    }

    [Fact]
    public async Task A_planted_off_file_does_not_keep_the_chat_containers_route_once_no_off_chat_launch_is_live()
    {
        var ended = Guid.NewGuid();
        var other = Guid.NewGuid();
        await _host.CreateChatFolderAsync(ended, "/unused", TestContext.Current.CancellationToken);
        await _host.CreateChatFolderAsync(other, "/unused", TestContext.Current.CancellationToken);
        using (var off = await ChatLaunchAsync(ended, NetworkMode.Off)) await off.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Contains(ChatOpenNetwork, _api.NetworksOf(ChatContainer));
        PlantAnOffFile();

        using var process = await ChatLaunchAsync(other, NetworkMode.Monitor);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain(ChatOpenNetwork, _api.NetworksOf(ChatContainer));
    }


    [Fact]
    public async Task Two_runs_in_off_are_on_networks_of_their_own_and_each_is_reported_with_a_route()
    {
        var other = Guid.NewGuid();
        await CreateRunAsync();
        await _host.CreateAsync(new RunEnvironmentRequest(other, MakeBaseRepository("base-other"), "ild/wi-2-run", Repo), TestContext.Current.CancellationToken);
        using var first = await StartAsync(NetworkMode.Off);
        using var second = await StartAsync(NetworkMode.Off, run: other);

        Assert.NotEqual(OpenNetwork(_run), OpenNetwork(other));
        Assert.Equal([OpenNetwork(_run)], _api.NetworksOf(Name(_run)).Where(n => n.StartsWith("ild-open-", StringComparison.Ordinal)));
        Assert.Equal([OpenNetwork(other)], _api.NetworksOf(Name(other)).Where(n => n.StartsWith("ild-open-", StringComparison.Ordinal)));
        var routes = await _host.DirectRoutesAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, routes.Count);
        Assert.Contains(new DirectRoute(_run, Chat: false), routes);
        Assert.Contains(new DirectRoute(other, Chat: false), routes);
        Assert.Equal(other.ToString("N"), _api.Network(OpenNetwork(other))!["Labels"]![RunPaths.OpenOwnerLabel]!.GetValue<string>());
    }

    [Fact]
    public async Task Closing_the_route_also_disconnects_a_container_an_older_ild_left_on_the_shared_open_network()
    {
        await CreateRunAsync();
        using (await StartAsync(NetworkMode.Off)) { }
        var shared = _host.SharedOpenNetworkName;
        _api.SeedOpenNetwork(shared, Instance, Name(_run));
        Assert.Contains(shared, _api.NetworksOf(Name(_run)));

        using var process = await StartAsync(NetworkMode.Monitor);

        Assert.DoesNotContain(shared, _api.NetworksOf(Name(_run)));
        Assert.DoesNotContain(OpenNetwork(_run), _api.NetworksOf(Name(_run)));
    }

    [Fact]
    public async Task A_proxied_launch_in_a_run_that_never_had_the_route_asks_nothing_of_the_network()
    {
        await CreateRunAsync();
        var execs = _api.Execs.Count;

        using var process = await StartAsync(NetworkMode.Monitor);

        Assert.DoesNotContain(OpenNetwork(_run), _api.Networks());
        Assert.Equal(execs + 1, _api.Execs.Count);
    }

    [Fact]
    public async Task The_runs_that_have_a_direct_route_are_the_containers_on_the_open_network()
    {
        await CreateRunAsync();
        Assert.Empty(await _host.DirectRoutesAsync(TestContext.Current.CancellationToken));

        using var process = await StartAsync(NetworkMode.Off);

        Assert.Equal([new DirectRoute(_run, Chat: false)], await _host.DirectRoutesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_sweep_removes_the_open_network_once_nothing_is_on_it_and_not_before()
    {
        await CreateRunAsync();
        using (await StartAsync(NetworkMode.Off)) { }
        var ct = TestContext.Current.CancellationToken;

        Assert.DoesNotContain(await _host.ListLeftoversAsync(new HashSet<Guid> { _run }, ct), l => l.Location == OpenNetwork(_run));

        using (await StartAsync(NetworkMode.Monitor)) { }
        var leftover = Assert.Single(await _host.ListLeftoversAsync(new HashSet<Guid> { _run }, ct), l => l.Location == OpenNetwork(_run));
        Assert.True(await _host.DeleteLeftoverAsync(leftover, ct));
        Assert.DoesNotContain(OpenNetwork(_run), _api.Networks());
    }

    [Fact]
    public async Task The_sweep_removes_every_empty_open_network_the_old_shared_one_included_and_keeps_the_ones_in_use()
    {
        var other = Guid.NewGuid();
        await CreateRunAsync();
        await _host.CreateAsync(new RunEnvironmentRequest(other, MakeBaseRepository("base-other"), "ild/wi-2-run", Repo), TestContext.Current.CancellationToken);
        using (await StartAsync(NetworkMode.Off)) { }
        using var live = await StartAsync(NetworkMode.Off, run: other);
        _api.SeedOpenNetwork(_host.SharedOpenNetworkName, Instance);
        var ct = TestContext.Current.CancellationToken;
        using (await StartAsync(NetworkMode.Monitor)) { }

        var leftovers = (await _host.ListLeftoversAsync(new HashSet<Guid> { _run, other }, ct)).Select(l => l.Location).Order().ToList();

        Assert.Equal(new[] { OpenNetwork(_run), _host.SharedOpenNetworkName }.Order(), leftovers);
        foreach (var location in leftovers)
            Assert.True(await _host.DeleteLeftoverAsync(new RunLeftover(ContainerRunHost.RunLeftoverKind, location), ct));
        Assert.Contains(OpenNetwork(other), _api.Networks());
        Assert.DoesNotContain(OpenNetwork(_run), _api.Networks());
        Assert.DoesNotContain(_host.SharedOpenNetworkName, _api.Networks());
    }

    // -- Terminal, files, preview ------------------------------------------------

    [Fact]
    public async Task A_terminal_is_given_the_size_it_was_opened_with()
    {
        await CreateRunAsync();

        using var pty = await _host.OpenTerminalAsync(
            new PtyOptions { Cwd = WorkingDirectory, App = "/bin/bash", Cols = 120, Rows = 30, Name = "t" }, NetworkMode.Monitor, TestContext.Current.CancellationToken);

        var exec = _api.Execs.Last();
        Assert.True(exec.Tty);
        Assert.Contains("120x30", exec.Resizes);
    }

    private const string GatewayToken = "gateway-token-value-1";
    private const string ApiToken = "ild-api-token-value-2";

    private static Dictionary<string, string?> Secrets() => new() { ["ANTHROPIC_API_KEY"] = GatewayToken, ["ILD_API_TOKEN"] = ApiToken };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_commands_environment_travels_in_the_exec_create_env_field(bool asAgent)
    {
        await CreateRunAsync();
        var psi = Command(WorkingDirectory, "claude", "-p", "hi");

        using var process = await _host.StartCommandAsync(
            asAgent ? RunCommand.Agent(psi, _run, null, NetworkMode.Monitor, Secrets()) : RunCommand.Prepared(psi, _run, Secrets()),
            TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        var exec = LaunchExec();
        Assert.Contains($"ANTHROPIC_API_KEY={GatewayToken}", exec.Env);
        Assert.Contains($"ILD_API_TOKEN={ApiToken}", exec.Env);
    }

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
        Assert.Contains($"{staged}:/opt/bin", launch.Command.Concat(launch.Env).SelectMany(c => c.Split(new[] { '=', ' ', '"', '\'' }, StringSplitOptions.RemoveEmptyEntries)));
        Assert.DoesNotContain(launch.Command.Concat(launch.Env), c => c.Contains(readRoot, StringComparison.Ordinal));
    }

    private PtyOptions Terminal() => new() { Cwd = WorkingDirectory, App = "/bin/bash", Cols = 80, Rows = 24, Name = "t" };

    [Theory]
    [InlineData(NetworkMode.Monitor)]
    [InlineData(NetworkMode.Whitelist)]
    public async Task A_terminal_in_a_proxied_mode_is_not_on_the_open_network(NetworkMode mode)
    {
        await CreateRunAsync();

        using var pty = await _host.OpenTerminalAsync(Terminal(), mode, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(OpenNetwork(_run), _api.NetworksOf(Name(_run)));
    }

    [Fact]
    public async Task A_terminal_in_off_is_on_the_open_network()
    {
        await CreateRunAsync();

        using var pty = await _host.OpenTerminalAsync(Terminal(), NetworkMode.Off, TestContext.Current.CancellationToken);

        Assert.Contains(OpenNetwork(_run), _api.NetworksOf(Name(_run)));
    }

    [Fact]
    public async Task An_agent_terminals_CLI_carries_its_mark_and_an_end_that_leaves_processes_running_is_reported()
    {
        await CreateRunAsync();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.OnExec = async e =>
        {
            var ending = e.Command.Contains(ExecRunHost.EndTerminalScript);
            if (e.Tty) await ended.Task;
            else if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.ExitAsync(ending ? 1 : 0);
            if (ending) ended.TrySetResult();
        };

        var terminal = await _host.OpenAgentTerminalAsync(
            RunCommand.Agent(Command(WorkingDirectory, "claude"), _run, null, NetworkMode.Monitor, null), 80, 24, TestContext.Current.CancellationToken);

        var launch = _api.Execs.Single(e => e.Tty);
        var session = launch.Command[launch.Command.ToList().IndexOf("claude") - 1];
        Assert.Contains($"{ProcessMark.Variable}={session}", launch.Env);
        await Assert.ThrowsAsync<IOException>(terminal.EndAsync);
        terminal.Pty.Dispose();
    }

    [Fact]
    public async Task A_terminal_whose_open_is_cancelled_as_it_starts_is_still_ended()
    {
        await CreateRunAsync();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var answered = new TaskCompletionSource();
        _api.BeforeRequest = async request =>
        {
            if (!request.EndsWith("/start", StringComparison.Ordinal) || _api.Execs.LastOrDefault()?.Tty != true) return;
            await cancel.CancelAsync();
            await answered.Task;
        };

        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.OpenTerminalAsync(Terminal(), NetworkMode.Monitor, cancel.Token));
        }
        finally { answered.SetResult(); }

        Assert.Contains(_api.Execs, e => e.Command.Contains(ExecRunHost.EndTerminalScript));
    }

    /// <summary>Gives a few bytes and is then cancelled, as a restore is whose terminal is closed part-way.</summary>
    private sealed class CancelledPartWay(CancellationTokenSource cancel) : MemoryStream
    {
        private bool _given;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_given)
            {
                _given = true;
                "half"u8.CopyTo(buffer.Span);
                return 4;
            }
            await cancel.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
            return 0;
        }
    }

    [Fact]
    public async Task A_file_replacement_cancelled_part_way_leaves_the_file_as_it_was()
    {
        await CreateRunAsync();
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.ExitAsync(0);
        };
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var session = $"{RunPaths.HomeDirectory(_run)}/session.jsonl";

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _host.ReplaceFileAsync(session, new CancelledPartWay(cancel), cancel.Token));

        Assert.DoesNotContain(_api.Execs, e => e.Command.Contains(ExecRunHost.MoveIntoPlaceScript));
        Assert.Contains(_api.Execs, e => e.Command.Any(c => c.StartsWith("rm -f", StringComparison.Ordinal)) && e.Command[^1].StartsWith($"{session}.ild-write-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reading_a_file_from_a_container_that_does_not_answer_can_be_cancelled()
    {
        await CreateRunAsync();
        var silent = new TaskCompletionSource();
        _api.OnExec = _ => silent.Task;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(100));

        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => _host.ReadFileRangeAsync($"{RunPaths.HomeDirectory(_run)}/session.jsonl", 0, 10, _ => Task.CompletedTask, cancel.Token)
                    .WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken));
        }
        finally { silent.SetResult(); }
    }

    [Fact]
    public async Task A_terminals_environment_travels_in_the_exec_create_env_field()
    {
        await CreateRunAsync();

        using var pty = await _host.OpenTerminalAsync(
            new PtyOptions
            {
                Cwd = WorkingDirectory, App = "/bin/bash", Cols = 80, Rows = 24, Name = "t",
                Environment = new Dictionary<string, string> { ["ILD_API_TOKEN"] = ApiToken },
            }, NetworkMode.Monitor, TestContext.Current.CancellationToken);

        var exec = _api.Execs.Last();
        Assert.Contains($"ILD_API_TOKEN={ApiToken}", exec.Env);
        Assert.Contains($"HOME={RunPaths.HomeDirectory(_run)}", exec.Env);
    }


    [Fact]
    public async Task The_preview_proxy_is_pointed_at_the_containers_address_on_its_network()
    {
        await CreateRunAsync();

        var target = await _host.PreviewTargetAsync(WorkingDirectory, 5173, TestContext.Current.CancellationToken);

        Assert.Matches(@"^http://10\.213\.\d+\.2:5173/$", target.ToString());
    }

    [Fact]
    public async Task The_preview_target_of_a_run_this_process_did_not_start_is_read_from_the_engine()
    {
        await CreateRunAsync();
        using var restarted = NewHost(Options());

        var target = await restarted.PreviewTargetAsync(WorkingDirectory, 3000, TestContext.Current.CancellationToken);

        Assert.Matches(@"^http://10\.213\.\d+\.2:3000/$", target.ToString());
    }

    [Fact]
    public void The_gateway_is_reached_at_the_name_ild_is_known_by()
        => Assert.Equal("http://ild.example:8080", _host.GatewayApiUrl(null, RunPaths.WorkingDirectory(_run)));

    // -- Delete and sweep --------------------------------------------------------

    [Fact]
    public async Task Delete_removes_the_container_then_the_volume_then_the_network()
    {
        var env = await CreateRunAsync();

        await _host.DeleteAsync(env, TestContext.Current.CancellationToken);

        Assert.Equal([$"containers/{Name(_run)}", $"volumes/{Name(_run)}", $"networks/{Name(_run)}"], _api.Deleted.Where(IsTheRuns));
    }

    [Fact]
    public async Task Delete_of_a_run_that_never_had_an_agent_added_logs_no_warning()
    {
        var env = await CreateRunAsync();

        await _host.DeleteAsync(env, TestContext.Current.CancellationToken);

        Assert.Empty(_log.Warnings);
    }

    [Fact]
    public async Task Delete_takes_ild_off_the_run_network_so_the_network_can_go()
    {
        _api.SeedIldContainer("ild-main");
        using var host = NewHost(Options(ildContainer: "ild-main"));
        var env = await CreateRunAsync(host);

        await host.DeleteAsync(env, TestContext.Current.CancellationToken);

        Assert.Empty(_api.NetworksOf("ild-main"));
        Assert.Empty(_api.Networks());
    }

    [Fact]
    public async Task Delete_of_a_run_that_is_already_gone_is_not_an_error()
    {
        await _host.DeleteAsync(new RunEnvironment(Guid.NewGuid(), "/ild-run/x/repo"), TestContext.Current.CancellationToken);

        Assert.Empty(_api.Deleted);
    }

    private void SeedRun(Guid run, string instance, bool container = true, string managedBy = "ild")
    {
        _api.Seed("volumes", Name(run), instance, run, managedBy);
        _api.Seed("networks", Name(run), instance, run, managedBy);
        if (container) _api.Seed("containers", Name(run), instance, run, managedBy);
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
        SeedRun(orphan, Instance, container: false);
        SeedRun(otherInstance, "other");
        SeedRun(notOurs, Instance, managedBy: "someone-else");
        var sweeper = new RunHostSweeper(new RoutingRunHost(new FakeRunHost(), _host), _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { live }));

        await sweeper.SweepAsync(_host, TestContext.Current.CancellationToken);

        foreach (var kept in new[] { live, otherInstance, notOurs })
        {
            Assert.Contains(Name(kept), _api.Containers());
            Assert.Contains(Name(kept), _api.Volumes());
            Assert.Contains(Name(kept), _api.Networks());
        }
        foreach (var gone in new[] { finished, orphan })
        {
            Assert.DoesNotContain(Name(gone), _api.Containers());
            Assert.DoesNotContain(Name(gone), _api.Volumes());
            Assert.DoesNotContain(Name(gone), _api.Networks());
        }
    }

    [Fact]
    public async Task A_killed_ild_leaves_nothing_behind_after_the_next_sweep()
    {
        _api.SeedIldContainer("ild-main");
        using var killed = NewHost(Options(ildContainer: "ild-main"));
        await CreateRunAsync(killed);
        Assert.NotEmpty(_api.Networks());

        // The process died with the run mid-way: a new one knows of no run, and finds the objects by their labels.
        using var restarted = NewHost(Options(ildContainer: "ild-main"));
        var sweeper = new RunHostSweeper(new RoutingRunHost(new FakeRunHost(), restarted), _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()));
        await sweeper.SweepAsync(restarted, TestContext.Current.CancellationToken);

        Assert.Equal(["ild-main"], _api.Containers());
        // The store is every run's.
        Assert.Equal(["ild-tools-agents"], _api.Volumes());
        Assert.Empty(_api.Networks());
        Assert.Empty(_api.NetworksOf("ild-main"));
    }

    [Fact]
    public async Task A_sweep_while_the_engine_cannot_be_reached_lists_nothing_instead_of_failing_startup()
    {
        using var unreachable = NewHost(Options() with { Socket = Path.Combine(_scratch, "nothing.sock") });

        var leftovers = await unreachable.ListLeftoversAsync(new HashSet<Guid>(), TestContext.Current.CancellationToken);

        Assert.Empty(leftovers);
    }

    [Fact]
    public async Task A_sweep_while_the_engine_errors_lists_nothing_and_says_so()
    {
        _api.Down = true;

        var leftovers = await _host.ListLeftoversAsync(new HashSet<Guid>(), TestContext.Current.CancellationToken);

        Assert.Empty(leftovers);
        Assert.Contains(_log.Warnings, w => w.Contains("Could not list"));
    }

    // -- Kept preview data: the run's own copy -----------------------------------

    private PreviewDataStore StoreWith(params (string Path, string Content)[] files)
    {
        var store = new PreviewDataStore(Path.Combine(_scratch, "preview-data"));
        foreach (var (path, content) in files)
        {
            var file = Path.Combine(store.FolderOf(Repo), path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }
        return store;
    }

    private string Stored(PreviewDataStore store, string path) => File.ReadAllText(Path.Combine(store.FolderOf(Repo), path));

    private static byte[] TarOf(params (string Path, string Content)[] files)
    {
        using var archive = new MemoryStream();
        using (var writer = new System.Formats.Tar.TarWriter(archive, leaveOpen: true))
            foreach (var (path, content) in files)
                writer.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, path)
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)),
                });
        return archive.ToArray();
    }

    private string Unpacked(byte[] archive, string path)
    {
        var folder = Path.Combine(_scratch, $"unpacked-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        System.Formats.Tar.TarFile.ExtractToDirectory(new MemoryStream(archive), folder, overwriteFiles: false);
        return File.ReadAllText(Path.Combine(folder, path));
    }

    private static bool IsFill(FakeDockerExec e) => e.Joined.Contains("tar -x");

    private static bool IsPack(FakeDockerExec e) => e.Joined.Contains("tar -c");

    [Fact]
    public async Task A_run_made_with_kept_preview_data_gets_a_copy_of_the_stored_copy_in_its_own_folder()
    {
        _host = NewHost(Options(), services: new ExecRunHostServices { PreviewData = StoreWith(("data/seed", "kept")) });
        byte[]? filled = null;
        _api.OnExec = async e =>
        {
            var stdin = e.WantsStdin ? await e.ReadStdinToEndAsync() : null;
            if (IsFill(e)) filled = stdin;
            // The run has no copy yet.
            await e.ExitAsync(e.Joined.Contains("[ -e") && e.Command.Contains(RunPaths.PreviewData(_run)) ? 1 : 0);
        };

        await _host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository(), "ild/wi-1-run", Repo, KeepPreviewData: true), TestContext.Current.CancellationToken);

        var fill = Assert.Single(_api.Execs, IsFill);
        Assert.Equal(Name(_run), fill.Container);
        Assert.Contains(RunPaths.PreviewData(_run), fill.Command);
        Assert.Equal("kept", Unpacked(filled!, "data/seed"));
        // Nothing of ILD's own disk is mounted into the run.
        Assert.DoesNotContain(_api.Container(Name(_run))!["HostConfig"]!["Binds"]!.AsArray(), b => b!.GetValue<string>().Contains(_scratch));
    }

    [Fact]
    public async Task Ending_a_run_cleanly_puts_its_copy_back_in_the_store_and_the_copy_goes_with_the_container()
    {
        var store = StoreWith(("data/seed", "old"));
        _host = NewHost(Options(), services: new ExecRunHostServices { PreviewData = store });
        await CreateRunAsync();
        var archive = TarOf(("data/seed", "changed in the run"), ("data/added", "new"));
        _api.OnExec = async e =>
        {
            if (IsPack(e)) await e.WriteStdoutAsync(archive);
            await e.ExitAsync(0);
        };

        await _host.DeleteAsync(new RunEnvironment(_run, WorkingDirectory, Repo), TestContext.Current.CancellationToken);

        Assert.Contains(RunPaths.PreviewData(_run), Assert.Single(_api.Execs, IsPack).Command);
        Assert.Equal("changed in the run", Stored(store, "data/seed"));
        Assert.Equal("new", Stored(store, "data/added"));
        Assert.DoesNotContain(Name(_run), _api.Containers());
        Assert.DoesNotContain(Name(_run), _api.Volumes());
        Assert.Equal([Repo.ToString("D")], Directory.GetFileSystemEntries(Path.Combine(_scratch, "preview-data")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_run_whose_container_stopped_is_removed_without_putting_its_copy_back()
    {
        var store = StoreWith(("data/seed", "old"));
        _host = NewHost(Options(), services: new ExecRunHostServices { PreviewData = store });
        await CreateRunAsync();
        _api.Stop(Name(_run));
        _api.OnExec = async e =>
        {
            if (IsPack(e)) await e.WriteStdoutAsync(TarOf(("data/seed", "from a crashed run")));
            await e.ExitAsync(0);
        };

        await _host.DeleteAsync(new RunEnvironment(_run, WorkingDirectory, Repo), TestContext.Current.CancellationToken);

        Assert.Equal("old", Stored(store, "data/seed"));
        Assert.DoesNotContain(Name(_run), _api.Containers());
        Assert.DoesNotContain(Name(_run), _api.Volumes());
    }

    [Fact]
    public async Task Reclaiming_a_run_whose_container_stopped_neither_starts_it_again_nor_puts_its_copy_back()
    {
        var store = StoreWith(("data/seed", "old"));
        _host = NewHost(Options(), services: new ExecRunHostServices { PreviewData = store });
        await CreateRunAsync();
        _api.Stop(Name(_run));
        _api.Execs.Clear();
        _api.OnExec = async e =>
        {
            if (IsPack(e)) await e.WriteStdoutAsync(TarOf(("data/seed", "from a crashed run")));
            await e.ExitAsync(0);
        };
        var repositories = new Mock<IRepositoryManager>();
        var reclaimer = new RunReclaimer(repositories.Object, new RoutingRunHost(new FakeRunHost(), _host), new AgentTerminalHolds());
        var run = new ILD.Data.Entities.LoopRun { Id = _run, WorkItemId = "wi-1", WorktreePath = WorkingDirectory, RepositoryId = Repo };

        Assert.True(await reclaimer.ReclaimLocalStateAsync(run));

        Assert.Empty(_api.Execs);
        Assert.Equal("old", Stored(store, "data/seed"));
        Assert.DoesNotContain(Name(_run), _api.Containers());
    }

    [Fact]
    public async Task Reclaiming_a_running_run_puts_its_copy_back()
    {
        var store = StoreWith(("data/seed", "old"));
        _host = NewHost(Options(), services: new ExecRunHostServices { PreviewData = store });
        await CreateRunAsync();
        _api.OnExec = async e =>
        {
            if (IsPack(e)) await e.WriteStdoutAsync(TarOf(("data/seed", "changed in the run")));
            await e.ExitAsync(0);
        };
        var reclaimer = new RunReclaimer(new Mock<IRepositoryManager>().Object, new RoutingRunHost(new FakeRunHost(), _host), new AgentTerminalHolds());
        var run = new ILD.Data.Entities.LoopRun { Id = _run, WorkItemId = "wi-1", WorktreePath = WorkingDirectory, RepositoryId = Repo };

        Assert.True(await reclaimer.ReclaimLocalStateAsync(run));

        Assert.Equal("changed in the run", Stored(store, "data/seed"));
        Assert.DoesNotContain(Name(_run), _api.Containers());
    }

    [Theory]
    [InlineData(0, "this is not a tar archive")]
    [InlineData(1, "")]
    public async Task A_copy_that_cannot_be_put_back_leaves_the_stored_copy_as_it_was(int exitCode, string output)
    {
        var store = StoreWith(("data/seed", "old"));
        _host = NewHost(Options(), services: new ExecRunHostServices { PreviewData = store });
        await CreateRunAsync();
        _api.OnExec = async e =>
        {
            if (IsPack(e)) await e.WriteStdoutAsync(output);
            await e.ExitAsync(IsPack(e) ? exitCode : 0);
        };

        await _host.DeleteAsync(new RunEnvironment(_run, WorkingDirectory, Repo), TestContext.Current.CancellationToken);

        Assert.Equal("old", Stored(store, "data/seed"));
        Assert.Equal([Repo.ToString("D")], Directory.GetFileSystemEntries(Path.Combine(_scratch, "preview-data")).Select(Path.GetFileName));
        Assert.DoesNotContain(Name(_run), _api.Containers());
    }

    [Fact]
    public async Task The_routing_host_creates_loop_runs_in_containers_and_leaves_the_leftovers_of_both_hosts_to_their_own()
    {
        var routing = new RoutingRunHost(new FakeRunHost(), _host);
        var env = await CreateRunAsync(_host);
        var other = Guid.NewGuid();
        SeedRun(other, Instance);

        var leftovers = await routing.ListLeftoversAsync(new HashSet<Guid> { _run }, TestContext.Current.CancellationToken);

        Assert.Equal(RunHostKind.Container, routing.Kind);
        Assert.Equal(WorkingDirectory, env.WorkingDirectory);
        var leftover = Assert.Single(leftovers, l => l.Kind == ContainerRunHost.RunLeftoverKind);
        Assert.Equal(other.ToString("N"), leftover.Location);
        Assert.True(await routing.DeleteLeftoverAsync(leftover, TestContext.Current.CancellationToken));
        Assert.DoesNotContain(Name(other), _api.Containers());
    }

    [Fact]
    public async Task Chats_and_other_paths_stay_on_the_local_host_and_loop_runs_go_to_the_container()
    {
        await CreateRunAsync();
        _api.Execs.Clear();
        var local = new FakeRunHost().WithDirectory("/data/chat-sessions/c1");
        var routing = new RoutingRunHost(local, _host);

        Assert.True(await routing.DirectoryExistsAsync("/data/chat-sessions/c1", TestContext.Current.CancellationToken));
        Assert.Empty(_api.Execs);

        await routing.DirectoryExistsAsync(WorkingDirectory, TestContext.Current.CancellationToken);
        Assert.Single(_api.Execs);
    }

    [Fact]
    public async Task A_recreated_ild_container_is_put_back_on_each_runs_network_at_the_address_the_run_has_for_it()
    {
        _api.SeedIldContainer("ild-main");
        using var host = NewHost(Options(ildContainer: "ild-main"));
        await CreateRunAsync(host);
        var given = _api.Container(Name(_run))!["HostConfig"]!["ExtraHosts"]!.AsArray().Single()!.GetValue<string>();

        _api.SeedIldContainer("ild-main");
        Assert.Empty(_api.NetworksOf("ild-main"));
        using var restarted = NewHost(Options(ildContainer: "ild-main"));
        await restarted.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Equal([Name(_run)], _api.NetworksOf("ild-main"));
        Assert.Equal(given["ild.example:".Length..], _api.Connects[^1]["EndpointConfig"]!["IPAMConfig"]!["IPv4Address"]!.GetValue<string>());
        Assert.Contains(_log.At(Microsoft.Extensions.Logging.LogLevel.Information), m => m.Contains("Reconnected ILD to the network of run", StringComparison.Ordinal));

        var connects = _api.Connects.Count;
        await restarted.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(connects, _api.Connects.Count);
    }

    [Fact]
    public async Task A_restarted_ild_container_that_came_back_at_another_address_is_put_back_at_the_address_the_run_has_for_it()
    {
        _api.SeedIldContainer("ild-main");
        using var host = NewHost(Options(ildContainer: "ild-main"));
        await CreateRunAsync(host);
        var given = _api.Container(Name(_run))!["HostConfig"]!["ExtraHosts"]!.AsArray().Single()!.GetValue<string>()["ild.example:".Length..];
        var moved = given[..(given.LastIndexOf('.') + 1)] + "14";
        Assert.NotEqual(given, moved);

        _api.Readdress("ild-main", Name(_run), moved);
        using var restarted = NewHost(Options(ildContainer: "ild-main"));
        await restarted.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Equal([Name(_run)], _api.NetworksOf("ild-main"));
        Assert.Equal(given, _api.AddressOf("ild-main", Name(_run)));

        var connects = _api.Connects.Count;
        await restarted.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(connects, _api.Connects.Count);
    }

    [Fact]
    public async Task An_engine_that_no_longer_serves_the_version_the_client_was_written_against_is_asked_at_its_oldest()
    {
        _api.MinApiVersion = "1.44";
        using var host = NewHost(Options());

        await CreateRunAsync(host);
        var output = await host.RunToolAsync(WorkingDirectory, "git", ["status"], null, TestContext.Current.CancellationToken);

        Assert.Equal(["1.44"], _api.VersionsAsked);
        Assert.NotNull(output);
    }

    [Theory]
    [InlineData(null, null, "1.41")]
    [InlineData("1.24", "1.44", "1.41")]
    [InlineData("1.44", "1.53", "1.44")]
    [InlineData("1.12", "1.40", "1.40")]
    public void The_api_version_is_the_oldest_the_engine_serves_from_the_one_the_client_was_written_against(string? oldest, string? newest, string expected)
    {
        Assert.Equal(
            Version.Parse(expected),
            DockerApiClient.Choose(oldest is null ? null : Version.Parse(oldest), newest is null ? null : Version.Parse(newest)));
    }

    [Fact]
    public async Task Every_run_chat_and_installer_network_gets_a_small_subnet_of_the_pool()
    {
        await CreateRunAsync();
        await _host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", TestContext.Current.CancellationToken);

        foreach (var network in new[] { Name(_run), ChatContainer })
        {
            var subnet = _api.SubnetOf(network)!;
            Assert.StartsWith("10.213.", subnet, StringComparison.Ordinal);
            Assert.EndsWith("/28", subnet, StringComparison.Ordinal);
        }
        Assert.NotEqual(_api.SubnetOf(Name(_run)), _api.SubnetOf(ChatContainer));
    }

    [Fact]
    public async Task More_runs_than_the_engines_default_pool_has_room_for_all_get_a_network()
    {
        _api.DefaultPoolNetworkLimit = 3;
        var runs = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToList();
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            await e.ExitAsync(0);
        };

        var baseRepository = MakeBaseRepository();
        foreach (var run in runs) await CreateRunAsync(_host, run, baseRepository);

        Assert.All(runs, run => Assert.Contains(Name(run), _api.Networks()));
        Assert.Equal(runs.Count, runs.Select(r => _api.SubnetOf(Name(r))).Distinct().Count());
    }

    [Fact]
    public async Task A_subnet_a_foreign_network_holds_is_skipped()
    {
        _api.SeedForeignNetwork("lan", "10.213.0.0/24");

        await CreateRunAsync();

        Assert.Equal("10.213.1.0/28", _api.SubnetOf(Name(_run)));
    }

    [Theory]
    [InlineData(500, "subnet 10.213.0.0/28 is already used on the host or by another config")]
    [InlineData(403, "Pool overlaps with other one on this address space")]
    public async Task A_subnet_taken_since_the_networks_were_listed_leads_to_the_next_one(int status, string message)
    {
        _api.UnlistedSubnet = ("10.213.0.0/28", status, message);

        await CreateRunAsync();

        Assert.Equal("10.213.0.16/28", _api.SubnetOf(Name(_run)));
    }

    [Fact]
    public async Task A_network_error_that_is_not_about_the_subnet_keeps_the_engines_message()
    {
        _api.NetworkCreateFailure = (403, "access denied by policy");

        var error = await Assert.ThrowsAnyAsync<Exception>(() => CreateRunAsync());

        Assert.Contains("access denied by policy", error.Message);
        Assert.DoesNotContain(ContainerRunHostOptions.SubnetPoolSetting, error.Message);
    }

    [Fact]
    public async Task A_run_network_made_without_a_subnet_gets_a_plain_connect_and_a_warning_when_ild_comes_back()
    {
        _api.SeedIldContainer("ild-main");
        using var host = NewHost(Options(ildContainer: "ild-main"));
        await CreateRunAsync(host);
        _api.ForgetUserSubnet(Name(_run));

        _api.SeedIldContainer("ild-main");
        using var restarted = NewHost(Options(ildContainer: "ild-main"));
        await restarted.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Equal([Name(_run)], _api.NetworksOf("ild-main"));
        Assert.Null(_api.Connects[^1]["EndpointConfig"]);
        Assert.Contains(_log.Warnings, m => m.Contains(Name(_run), StringComparison.Ordinal) || m.Contains($"run {_run:N}", StringComparison.Ordinal));
        Assert.Contains(_log.Warnings, m => m.Contains("made again", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("10.50.0.0/16")]
    [InlineData("192.168.0.0/24")]
    public void The_subnet_pool_is_an_ipv4_network_of_at_least_a_slash_24(string pool)
        => Assert.Equal(pool, ContainerRunHostOptions.From(PoolSetting(pool)).SubnetPool);

    [Theory]
    [InlineData("10.50.0.0/28")]
    [InlineData("10.50.0.0")]
    [InlineData("fd00::/16")]
    [InlineData("soon")]
    public void A_subnet_pool_that_is_not_an_ipv4_network_of_at_least_a_slash_24_is_refused(string pool)
        => Assert.Contains("ILD_CONTAINER_SUBNET_POOL", Assert.Throws<InvalidOperationException>(() => ContainerRunHostOptions.From(PoolSetting(pool))).Message);

    [Fact]
    public void The_subnet_pool_defaults_to_a_private_range()
        => Assert.Equal("10.213.0.0/16", ContainerRunHostOptions.From(PoolSetting(null)).SubnetPool);

    [Theory]
    [InlineData("3128", 3128)]
    [InlineData("70000", 0)]
    [InlineData("-1", 0)]
    [InlineData("soon", 0)]
    public void An_egress_proxy_port_that_is_not_a_port_is_no_proxy(string configured, int port)
        => Assert.Equal(port, ContainerRunHostOptions.From(name => name == ContainerRunHostOptions.EgressProxyPortSetting ? configured : PoolSetting(null)(name)).EgressProxyPort);

    private static Func<string, string?> PoolSetting(string? pool) => name => name switch
    {
        "ILD_API_URL" => "http://ild.example:8080",
        "ILD_CONTAINER_SOCKET" => "/var/run/docker.sock",
        "ILD_CONTAINER_RUNNER_IMAGE" => "img",
        "ILD_CONTAINER_SUBNET_POOL" => pool,
        _ => null,
    };

    // -- Toolchains --------------------------------------------------------------

    private static readonly RunAgent Claude = new(ManagedAgentCatalog.ClaudeCode, "2.1.0");

    private const string AgentNodeLine = """{"kind":"agentnode","spec":"node@24","version":"24.22.2","path":["/opt/ild-tools/mise/installs/node/24/bin"],"env":{}}""";
    private const string NodeLine = """{"kind":"tool","spec":"node@20","version":"20.19.1","path":["/opt/ild-toolchains/mise/installs/node/20.19.1/bin"],"env":{}}""";
    private static readonly string PrettierFolder = RunToolStore.RepositoryFolder([new RunTool("npm:prettier", "3")], false, ["node@20.19.1"]);
    private static string PrettierLine(string folder)
        => $$$"""{"kind":"tool","spec":"npm:prettier@3","version":"3.3.0","path":["{{{folder}}}/mise/installs/npm-prettier/3.3.0/bin"],"env":{}}""";
    private const string PrettierToml = "[tools]\n\"npm:prettier\" = \"3\"\n";

    private const string ClaudeLine = """{"kind":"agent","key":"claude-code","version":"2.1.0","path":["/opt/ild-tools/agents/claude-code/2.1.0/wrap"]}""";

    // Answers each of the store's installers with the lines of the real script's output that are in the zone it installs
    // into (the installer's ILD_TOOLS_ROOT), and the run's own commands with success.
    private List<IReadOnlyList<string>> AnswerInstaller(params string[] lines)
    {
        var installs = new List<IReadOnlyList<string>>();
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (e.Container.StartsWith("ild-tools-", StringComparison.Ordinal))
            {
                lock (installs) installs.Add(e.Command);
                Assert.True(_api.Container(e.Container) is not null, "the installer runs while it exists");
                var root = _api.Container(e.Container)!["Env"]!.AsArray().Select(v => v!.GetValue<string>()).Single(v => v.StartsWith("ILD_TOOLS_ROOT=", StringComparison.Ordinal))["ILD_TOOLS_ROOT=".Length..];
                // The script prints a line for each thing it was asked for, so no agent's when it was asked for none.
                var agentAsked = e.Command.Any(a => a.StartsWith("agent=", StringComparison.Ordinal) || a.StartsWith("release=", StringComparison.Ordinal));
                await e.WriteStdoutAsync(string.Join('\n', lines.Where(l => l.Contains($"\"{root}/", StringComparison.Ordinal) && (agentAsked || !l.StartsWith("{\"kind\":\"agent\",", StringComparison.Ordinal)))) + "\n");
            }
            await e.ExitAsync(0);
        };
        return installs;
    }

    private Task<RunEnvironment> CreateRunAsync(ContainerRunHost host, Guid run, string basePath)
        => host.CreateAsync(new RunEnvironmentRequest(run, basePath, "ild/wi-1-run", Repo), TestContext.Current.CancellationToken);

    [Fact]
    public async Task Create_installs_the_repositorys_toolchains_and_ilds_agents_into_the_store_and_mounts_it_read_only()
    {
        using var host = NewHost(Options(), [Claude]);
        var installs = AnswerInstaller(AgentNodeLine, NodeLine, ClaudeLine);
        var repo = MakeBaseRepository("base", ("package.json", "{}"), (".nvmrc", "v20\n"));

        await CreateRunAsync(host, _run, repo);

        Assert.Equal(2, installs.Count);
        Assert.Equal(["agentnode=node@24", "agent=claude-code|@anthropic-ai/claude-code|2.1.0|claude"], installs.Single(i => i.Contains("agentnode=node@24")).TakeLast(2));
        Assert.Equal(["tool=node@20"], installs.Single(i => i.Contains("tool=node@20")).TakeLast(1));
        foreach (var installer in _api.Created.Where(c => c.StartsWith("containers/ild-tools-", StringComparison.Ordinal)))
            Assert.DoesNotContain(installer["containers/".Length..], _api.Containers());
        Assert.Contains("volumes/ild-tools-agents", _api.Created);
        Assert.Contains("volumes/ild-tools-toolchains", _api.Created);

        var container = _api.Container(Name(_run))!;
        Assert.Equal(["ild-tools-agents:/opt/ild-tools:ro", "ild-tools-toolchains:/opt/ild-toolchains:ro"], BindsOf(container).Skip(1).Order(StringComparer.Ordinal));
        var env = container["Env"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        var home = RunPaths.HomeDirectory(_run);
        Assert.Contains($"PATH=/opt/ild-toolchains/mise/installs/node/20.19.1/bin:/opt/ild-tools/agents/claude-code/2.1.0/wrap:{home}/.local/bin:/opt/ild-tools/mise/installs/node/24/bin:{RunToolEnvironment.ImagePath}", env);
        Assert.Contains($"NPM_CONFIG_PREFIX={home}/.local", env);
    }

    // Answers as AnswerInstaller does, and the question what is on the run's PATH with its container's own.
    private List<IReadOnlyList<string>> AnswerInstallerAndPath(params string[] lines)
    {
        var installs = AnswerInstaller(lines);
        var inner = _api.OnExec;
        _api.OnExec = async e =>
        {
            if (e.Command is not ["/bin/sh", "-c", "printf %s \"$PATH\""]) { await inner(e); return; }
            await e.WriteStdoutAsync(EnvOf(_api.Container(e.Container)!, "PATH"));
            await e.ExitAsync(0);
        };
        return installs;
    }

    private async Task<string> LaunchedPathPrefixAsync(ContainerRunHost host)
    {
        var ct = TestContext.Current.CancellationToken;
        using var process = await host.StartCommandAsync(RunCommand.Agent(Command(WorkingDirectory, "claude"), _run, null, NetworkMode.Monitor, null), ct);
        await process.WaitForExitAsync(ct);
        var command = _api.Execs.Last(e => e.Command.Contains("claude")).Command.ToList();
        return command[command.IndexOf("claude") - 1];
    }

    [Fact]
    public async Task An_agent_installed_after_the_run_was_made_is_on_its_path_on_retry_and_keeps_that_version()
    {
        var ct = TestContext.Current.CancellationToken;
        var agents = new List<RunAgent>();
        using var host = NewHost(Options(), agents);
        AnswerInstallerAndPath(AgentNodeLine, ClaudeLine);
        var basePath = MakeBaseRepository();
        await CreateRunAsync(host, _run, basePath);
        Assert.Contains("ild-tools-agents:/opt/ild-tools:ro", BindsOf(_api.Container(Name(_run))!));

        agents.Add(Claude);
        await CreateRunAsync(host, _run, basePath);
        await host.PrepareAgentAsync(WorkingDirectory, ManagedAgentCatalog.ClaudeCode, null, ct);

        Assert.Equal("/opt/ild-tools/agents/claude-code/2.1.0/wrap", await LaunchedPathPrefixAsync(host));
        Assert.Single(_api.Created, c => c == $"containers/{Name(_run)}");

        agents[0] = Claude with { Version = "2.2.0" };
        await host.PrepareAgentAsync(WorkingDirectory, ManagedAgentCatalog.ClaudeCode, null, ct);
        Assert.Equal("/opt/ild-tools/agents/claude-code/2.1.0/wrap", await LaunchedPathPrefixAsync(host));

        var terminal = await host.OpenAgentTerminalAsync(RunCommand.Agent(Command(WorkingDirectory, "claude"), _run, null, NetworkMode.Monitor, null), 80, 24, ct);
        Assert.Contains("/opt/ild-tools/agents/claude-code/2.1.0/wrap", _api.Execs.Single(e => e.Tty).Command);
        terminal.Pty.Dispose();

        await host.DeleteAsync(new RunEnvironment(_run, WorkingDirectory), ct);
        Assert.Empty(Directory.GetFiles(Path.Combine(_scratch, "run-agents")));
    }

    [Fact]
    public async Task A_run_whose_path_cannot_be_read_is_not_given_another_version_of_its_agent()
    {
        using var host = NewHost(Options(), [Claude]);
        AnswerInstaller(AgentNodeLine, ClaudeLine);
        await CreateRunAsync(host, _run, MakeBaseRepository());
        _api.OnExec = e => e.ExitAsync(1);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => host.PrepareAgentAsync(WorkingDirectory, ManagedAgentCatalog.ClaudeCode, null, TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(Path.Combine(_scratch, "run-agents")));
    }

    [Fact]
    public async Task A_step_waits_for_the_install_of_its_agent_and_of_no_other()
    {
        var ct = TestContext.Current.CancellationToken;
        var agents = new List<RunAgent>();
        using var host = NewHost(Options(), agents,
            whyNoAgent: (agent, notInstalled) => agent == ManagedAgentCatalog.Codex ? "its record cannot be read" : notInstalled);
        AnswerInstallerAndPath(AgentNodeLine, ClaudeLine);
        await CreateRunAsync(host, _run, MakeBaseRepository());
        var install = host.Installs.Begin(ManagedAgentCatalog.ClaudeCode.Key);

        using var waits = new SemaphoreSlim(0);
        Task PrepareAsync(ManagedAgent agent, CancellationToken token)
            => host.PrepareAgentAsync(WorkingDirectory, agent, () => { waits.Release(); return Task.CompletedTask; }, token);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelled = PrepareAsync(ManagedAgentCatalog.ClaudeCode, cancel.Token);
        var waiting = PrepareAsync(ManagedAgentCatalog.ClaudeCode, ct);
        var other = await Assert.ThrowsAsync<AgentUnavailableException>(() => PrepareAsync(ManagedAgentCatalog.Pi, ct));
        Assert.Equal("Pi is not installed. Install it under Settings → Tools, then retry.", other.Message);
        var unreadable = await Assert.ThrowsAsync<AgentUnavailableException>(() => PrepareAsync(ManagedAgentCatalog.Codex, ct));
        Assert.Equal("its record cannot be read", unreadable.Message);
        // Both steps of Claude Code are waiting before one is cancelled.
        Assert.True(await waits.WaitAsync(TestLimits.Wait, ct));
        Assert.True(await waits.WaitAsync(TestLimits.Wait, ct));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(TestLimits.Wait, ct));
        Assert.False(waiting.IsCompleted);

        var chat = Guid.NewGuid();
        await host.CreateChatFolderAsync(chat, "/unused", ct);
        var inChat = await Assert.ThrowsAsync<AgentUnavailableException>(() => host.PrepareAgentAsync(ChatFolder(chat), ManagedAgentCatalog.Pi, null, ct));
        Assert.Equal(other.Message, inChat.Message);

        agents.Add(Claude);
        install.Dispose();
        await waiting.WaitAsync(TestLimits.Wait, ct);

        // Neither the other agent's step nor the chat's waited.
        Assert.Equal(0, waits.CurrentCount);
        Assert.Equal("/opt/ild-tools/agents/claude-code/2.1.0/wrap", await LaunchedPathPrefixAsync(host));
    }

    [Fact]
    public async Task A_step_stops_waiting_for_an_install_that_does_not_end()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        using var host = NewHost(Options(), [], clock);
        AnswerInstallerAndPath(AgentNodeLine);
        await CreateRunAsync(host, _run, MakeBaseRepository());
        using var install = host.Installs.Begin(ManagedAgentCatalog.ClaudeCode.Key);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var prepare = host.PrepareAgentAsync(WorkingDirectory, ManagedAgentCatalog.ClaudeCode, () => { waiting.SetResult(); return Task.CompletedTask; }, ct);
        await waiting.Task.WaitAsync(TestLimits.Wait, ct);
        clock.Advance(TimeSpan.FromMinutes(15));

        var ex = await Assert.ThrowsAsync<AgentUnavailableException>(() => prepare.WaitAsync(TestLimits.Wait, ct));
        Assert.StartsWith("Claude Code was still not installed after waiting 15 minutes.", ex.Message);
    }

    [Fact]
    public async Task Warming_installs_ilds_agents_ahead_so_the_first_run_does_not()
    {
        using var host = NewHost(Options(), [Claude], kept: [("claude-code", "2.1.0"), ("claude-code", "2.0.0")]);
        var installs = AnswerInstaller(AgentNodeLine, ClaudeLine);

        await host.WarmAgentToolsAsync(TestContext.Current.CancellationToken);
        await host.WarmAgentToolsAsync(TestContext.Current.CancellationToken);
        await CreateRunAsync(host, _run, MakeBaseRepository("base", ("README.md", "x")));

        var install = Assert.Single(installs);
        Assert.Equal(
            ["agentnode=node@24", "agent=claude-code|@anthropic-ai/claude-code|2.1.0|claude", "used=claude-code|2.1.0", "used=claude-code|2.0.0"],
            install.TakeLast(4));
        Assert.Contains("ild-tools-agents:/opt/ild-tools:ro", BindsOf(_api.Container(Name(_run))!));
    }

    // As ILD is wired: the service resolved from the container's host, with no process of ILD's own to fall back on.
    [Fact]
    public async Task An_update_and_a_rollback_are_installed_by_the_stores_installer_and_a_prune_keeps_their_versions()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = Path.Combine(_scratch, "data");
        using var host = NewHost(Options(), kept: [("claude-code", "2.0.0")]);
        var installs = AnswerInstaller(AgentNodeLine, ClaudeLine);
        var modes = new List<string>();
        var answer = _api.OnExec!;
        _api.OnExec = async e =>
        {
            if (e.WantsStdin && e.Container.StartsWith("ild-tools-", StringComparison.Ordinal))
                lock (modes)
                    modes.AddRange(_api.Container(e.Container)!["Env"]!.AsArray().Select(v => v!.GetValue<string>()).Where(v => v.StartsWith("ILD_AGENT_INSTALL=", StringComparison.Ordinal)));
            await answer(e);
        };
        var runner = new Mock<IProcessRunner>(MockBehavior.Strict);
        var services = new ServiceCollection()
            .AddSingleton(RunHostSelection.For(new RoutingRunHost(new FakeRunHost(), host)))
            .AddSingleton(runner.Object)
            .AddSingleton<IProcessEnvironment>(new TestProcessEnvironment { { "ILD_DATA_PATH", data } });
        services.AddHttpClient<IManagedAgentService, ManagedAgentService>().ConfigurePrimaryHttpMessageHandler(() => new LatestClaude());
        await using var provider = services.BuildServiceProvider();
        var agents = provider.GetRequiredService<IManagedAgentService>();

        Assert.Equal("2.1.0", (await agents.UpdateAsync("claude-code", ct)).InstalledVersion);
        ManagedAgentVersions.Change(data, ManagedAgentCatalog.ClaudeCode, record => record with { Previous = "2.0.0" });
        Assert.Equal("2.0.0", (await agents.RollbackAsync("claude-code", ct: ct)).InstalledVersion);
        await host.PruneToolStoreAsync(new HashSet<Guid>(), ct);

        Assert.Equal(["ILD_AGENT_INSTALL=update", "ILD_AGENT_INSTALL=exact"], modes);
        Assert.Contains("agent=claude-code|@anthropic-ai/claude-code|2.0.0|claude", installs[1]);
        Assert.Contains(installs, command => command.Contains("prune") && command.Contains("used=claude-code|2.0.0"));
    }

    private sealed class LatestClaude : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""{"version":"2.1.0"}""", Encoding.UTF8, "application/json") });
    }

    [Fact]
    public async Task A_newer_release_than_was_asked_for_is_reported_back_to_ild()
    {
        var agy = new RunAgent(ManagedAgentCatalog.Agy, "1.5.0", "https://releases.example/{platform}.json");
        var moved = new List<(RunAgent, string)>();
        using var host = NewHost(Options(), [agy], moved: (agent, version) => moved.Add((agent, version)));
        AnswerInstaller(AgentNodeLine, """{"kind":"agent","key":"agy","version":"1.6.0","path":["/opt/ild-tools/agents/agy/1.6.0-linux_amd64/wrap"]}""");

        await host.WarmAgentToolsAsync(TestContext.Current.CancellationToken);

        Assert.Equal([(agy, "1.6.0")], moved);
    }

    [Fact]
    public async Task An_installers_network_left_without_its_container_is_a_leftover_and_deleted()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = "ild-tools-" + Guid.NewGuid().ToString("N");
        _api.SeedToolsNetwork(name, Instance);

        var leftover = Assert.Single(await _host.ListLeftoversAsync(new HashSet<Guid>(), ct));

        Assert.Equal(name, leftover.Location);
        Assert.True(await _host.DeleteLeftoverAsync(leftover, ct));
        Assert.Empty(_api.Networks());
    }

    [Fact]
    public async Task The_installer_mounts_only_its_zone_writable_as_the_runner_with_no_privileges_and_no_run_label()
    {
        using var host = NewHost(Options(), [Claude]);
        string? seen = null;
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (e.Container.StartsWith("ild-tools-", StringComparison.Ordinal))
            {
                var config = _api.Container(e.Container)!;
                seen = config.ToJsonString();
                Assert.Equal("10001:10001", config["User"]!.GetValue<string>());
                Assert.Equal(["ild-tools-agents:/opt/ild-tools:rw"], BindsOf(config));
                Assert.Equal(["ALL"], config["HostConfig"]!["CapDrop"]!.AsArray().Select(c => c!.GetValue<string>()));
                Assert.Equal(e.Container, config["HostConfig"]!["NetworkMode"]!.GetValue<string>());
                Assert.Equal(512L * 1024 * 1024, config["HostConfig"]!["Memory"]!.GetValue<long>());
                Assert.Equal(2_000_000_000L, config["HostConfig"]!["NanoCpus"]!.GetValue<long>());
                Assert.Equal(4096L, config["HostConfig"]!["PidsLimit"]!.GetValue<long>());
                Assert.Null(config["Labels"]![RunPaths.RunLabel]);
                Assert.Contains("MISE_DATA_DIR=/opt/ild-tools/mise", config["Env"]!.AsArray().Select(v => v!.GetValue<string>()));
                await e.WriteStdoutAsync(ClaudeLine + "\n");
            }
            await e.ExitAsync(0);
        };

        await CreateRunAsync(host, _run, MakeBaseRepository());

        Assert.NotNull(seen);
    }

    private static string EnvOf(System.Text.Json.Nodes.JsonObject container, string name)
        => container["Env"]!.AsArray().Select(v => v!.GetValue<string>()).Single(v => v.StartsWith(name + "=", StringComparison.Ordinal))[(name.Length + 1)..];

    private static bool IgnoresScripts(System.Text.Json.Nodes.JsonObject container)
        => container["Env"]!.AsArray().Select(v => v!.GetValue<string>()).Contains("npm_config_ignore_scripts=true");

    [Fact]
    public async Task The_installer_is_on_an_internal_network_of_its_own_that_ild_joins_and_goes_through_the_proxy_under_its_zone()
    {
        _api.SeedIldContainer("ild-main");
        using var host = NewHost(Options(ildContainer: "ild-main"), [Claude]);
        string? network = null;
        System.Text.Json.Nodes.JsonObject? config = null;
        string[] ildOnIt = [];
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (e.Container.StartsWith("ild-tools-", StringComparison.Ordinal))
            {
                network = e.Container;
                config = _api.Container(e.Container);
                ildOnIt = [.. _api.NetworksOf("ild-main")];
                Assert.True(_api.Network(e.Container)!["Internal"]!.GetValue<bool>());
                await e.WriteStdoutAsync(ClaudeLine + "\n");
            }
            await e.ExitAsync(0);
        };

        await CreateRunAsync(host, _run, MakeBaseRepository());

        Assert.NotNull(config);
        Assert.Contains(network!, ildOnIt);
        var hostConfig = config["HostConfig"]!;
        Assert.Equal(network, hostConfig["NetworkMode"]!.GetValue<string>());
        Assert.Contains(hostConfig["ExtraHosts"]!.AsArray(), h => h!.GetValue<string>().StartsWith("ild.example:10.213.", StringComparison.Ordinal));
        Assert.Equal(["127.0.0.1"], hostConfig["Dns"]!.AsArray().Select(d => d!.GetValue<string>()));
        Assert.Null(hostConfig["Tmpfs"]);

        var proxy = EnvOf(config, "HTTPS_PROXY");
        Assert.EndsWith("@ild.example:3128", proxy);
        Assert.True(AgentIsolationEgressTests.TryReadUrl(EgressProxyTests.Creds, proxy, out var scope));
        Assert.Equal(new LaunchScope(LaunchKind.Installer, Installer: "agents"), scope);
        foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" })
            Assert.Equal(proxy, EnvOf(config, name));
        Assert.Equal("1", EnvOf(config, "NODE_USE_ENV_PROXY"));
        Assert.Equal(AgentIsolation.EgressNoProxy, EnvOf(config, "NO_PROXY"));
        Assert.Equal(AgentIsolation.EgressNoProxy, EnvOf(config, "no_proxy"));

        // Gone with its installer, and ILD is off it.
        Assert.Contains(network!, _api.DeletedWithVolumes);
        Assert.Contains($"networks/{network}", _api.Deleted);
        Assert.DoesNotContain(network!, _api.Networks());
        Assert.DoesNotContain(network!, _api.NetworksOf("ild-main"));
    }

    [Fact]
    public async Task A_repositorys_own_tools_go_in_a_volume_of_its_own_that_only_its_installer_and_its_runs_mount()
    {
        using var host = NewHost(Options(), [Claude]);
        var snapshots = new Dictionary<string, System.Text.Json.Nodes.JsonObject>();
        var installs = AnswerInstaller(AgentNodeLine, ClaudeLine, NodeLine, PrettierLine(PrettierFolder));
        var inner = _api.OnExec!;
        _api.OnExec = e =>
        {
            if (e.Container.StartsWith("ild-tools-", StringComparison.Ordinal)) snapshots[e.Container] = _api.Container(e.Container)!;
            return inner(e);
        };
        var repo = MakeBaseRepository("base", ("package.json", "{}"), ("mise.toml", PrettierToml));

        await CreateRunAsync(host, _run, repo);

        Assert.Equal(3, installs.Count);
        var volume = $"ild-tools-repo-{Repo:N}";
        Assert.Contains($"volumes/{volume}", _api.Created);
        var byZone = snapshots.Values.ToDictionary(c => EnvOf(c, "ILD_TOOLS_ROOT"));
        Assert.Equal([$"ild-tools-agents:/opt/ild-tools:rw"], BindsOf(byZone[RunToolStore.Root]));
        Assert.Equal([$"ild-tools-toolchains:/opt/ild-toolchains:rw"], BindsOf(byZone[RunToolStore.ToolchainsRoot]));
        // The repository's installer reaches its own volume, and the shared toolchains it builds with read-only: never the agents'.
        Assert.Equal([$"{volume}:/opt/ild-repo-tools:rw", "ild-tools-toolchains:/opt/ild-toolchains:ro"], BindsOf(byZone[PrettierFolder]));
        Assert.StartsWith("/opt/ild-toolchains/mise/installs/node/20.19.1/bin:", EnvOf(byZone[PrettierFolder], "PATH"), StringComparison.Ordinal);

        var run = _api.Container(Name(_run))!;
        Assert.Contains($"{volume}:/opt/ild-repo-tools:ro", BindsOf(run));
        Assert.All(BindsOf(run).Skip(1), b => Assert.EndsWith(":ro", b, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_agents_zone_is_never_the_volume_of_the_one_store_from_before_the_zones()
    {
        using var host = NewHost(Options(), [Claude]);
        var snapshots = new List<System.Text.Json.Nodes.JsonObject>();
        AnswerInstaller(AgentNodeLine, ClaudeLine, NodeLine);
        var inner = _api.OnExec!;
        _api.OnExec = e =>
        {
            if (e.Container.StartsWith("ild-tools-", StringComparison.Ordinal)) lock (snapshots) snapshots.Add(_api.Container(e.Container)!);
            return inner(e);
        };

        await CreateRunAsync(host, _run, MakeBaseRepository("base", ("package.json", "{}")));
        await host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("ild-tools", _api.Volumes());
        var binds = snapshots.Concat([_api.Container(Name(_run))!, _api.Container(ChatContainer)!]).SelectMany(c => BindsOf(c));
        Assert.DoesNotContain(binds, b => b.StartsWith("ild-tools:", StringComparison.Ordinal));
        Assert.Contains("ild-tools-agents:/opt/ild-tools:ro", BindsOf(_api.Container(Name(_run))!));
    }

    [Fact]
    public async Task Another_repositorys_run_does_not_mount_the_first_repositorys_volume()
    {
        using var host = NewHost(Options(), []);
        AnswerInstaller(NodeLine, PrettierLine(PrettierFolder));
        var repo = MakeBaseRepository("base", ("package.json", "{}"), ("mise.toml", PrettierToml));
        var other = MakeBaseRepository("other", ("package.json", "{}"));
        var otherRun = Guid.NewGuid();

        await CreateRunAsync(host, _run, repo);
        await host.CreateAsync(new RunEnvironmentRequest(otherRun, other, "b", OtherRepo), TestContext.Current.CancellationToken);

        Assert.Contains(BindsOf(_api.Container(Name(_run))!), b => b.StartsWith($"ild-tools-repo-{Repo:N}:", StringComparison.Ordinal));
        Assert.DoesNotContain(BindsOf(_api.Container(Name(otherRun))!), b => b.Contains("repo", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Install_scripts_are_off_in_the_agents_and_toolchain_zones_and_on_in_a_repositorys_unless_it_opts_out()
    {
        using var host = NewHost(Options(), [Claude]);
        var snapshots = new List<System.Text.Json.Nodes.JsonObject>();
        AnswerInstaller(AgentNodeLine, ClaudeLine, NodeLine, PrettierLine(PrettierFolder));
        var inner = _api.OnExec!;
        _api.OnExec = e =>
        {
            if (e.Container.StartsWith("ild-tools-", StringComparison.Ordinal)) lock (snapshots) snapshots.Add(_api.Container(e.Container)!);
            return inner(e);
        };

        await CreateRunAsync(host, _run, MakeBaseRepository("base", ("package.json", "{}"), ("mise.toml", PrettierToml)));

        Assert.Equal(3, snapshots.Count);
        foreach (var installer in snapshots)
            Assert.Equal(EnvOf(installer, "ILD_TOOLS_ROOT") != PrettierFolder, IgnoresScripts(installer));
    }

    [Fact]
    public async Task A_chat_container_never_mounts_a_repositorys_own_tools_and_a_chat_does_not_install_them()
    {
        using var host = NewHost(Options(), []);
        var installs = AnswerInstaller(NodeLine, PrettierLine(PrettierFolder));
        var repo = MakeBaseRepository("base", ("package.json", "{}"), ("mise.toml", PrettierToml));

        var chat = Guid.NewGuid();
        await host.CreateChatFolderAsync(chat, "/unused", TestContext.Current.CancellationToken);
        await host.AddChatToolsAsync(ChatFolder(chat), repo, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(installs, i => i.Any(a => a.Contains("npm:", StringComparison.Ordinal)));
        Assert.DoesNotContain(BindsOf(_api.Container(ChatContainer)!), b => b.Contains("repo", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_install_that_fails_fails_the_run_saying_what_and_why_and_leaves_no_container()
    {
        using var host = NewHost(Options(), []);
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (e.Container.StartsWith("ild-tools-", StringComparison.Ordinal))
            {
                await e.WriteStderrAsync("mise ERROR no version of node matches 99\n");
                await e.ExitAsync(1);
                return;
            }
            await e.ExitAsync(0);
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateRunAsync(host, _run, MakeBaseRepository("base", ("package.json", "{}"), (".nvmrc", "99"))));

        Assert.Contains("node@99", ex.Message);
        Assert.Contains("no version of node matches 99", ex.Message);
        Assert.Empty(_api.Containers());
        Assert.Equal(["ild-tools-agents", "ild-tools-toolchains"], _api.Volumes());
    }

    [Fact]
    public async Task A_failed_install_names_the_hosts_the_proxy_refused_and_the_scope_to_allow_them_in()
    {
        var refusals = new InstallerRefusals();
        using var host = NewHost(Options(), [], services: new ExecRunHostServices { Refusals = refusals });
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (e.Container.StartsWith("ild-tools-", StringComparison.Ordinal))
            {
                refusals.Note("toolchains", "downloads.example", 443);
                await e.WriteStderrAsync("curl: (35) TLS connect error\n");
                await e.ExitAsync(1);
                return;
            }
            await e.ExitAsync(0);
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateRunAsync(host, _run, MakeBaseRepository("base", ("package.json", "{}"), (".nvmrc", "99"))));

        Assert.Contains("downloads.example:443", ex.Message);
        Assert.Contains("Installers scope of Settings → Network", ex.Message);
    }

    [Fact]
    public async Task With_toolchains_off_a_run_has_only_its_image_no_store_and_no_path_of_ilds()
    {
        var options = Options() with { Toolchains = false };
        using var host = NewHost(options, [Claude]);
        var installs = AnswerInstaller(NodeLine, ClaudeLine);

        await CreateRunAsync(host, _run, MakeBaseRepository("base", ("package.json", "{}")));

        Assert.Empty(installs);
        Assert.DoesNotContain("ild-tools-agents", _api.Volumes());
        var env = _api.Container(Name(_run))!["Env"]!.AsArray().Select(e => e!.GetValue<string>());
        Assert.DoesNotContain(env, e => e.StartsWith("PATH=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_that_names_no_tool_gets_only_the_agents_node_from_the_store_and_can_still_install_globally()
    {
        var installs = AnswerInstaller(AgentNodeLine);

        await CreateRunAsync(_host, _run, MakeBaseRepository());

        Assert.Equal("agentnode=node@24", Assert.Single(installs)[^1]);
        var env = _api.Container(Name(_run))!["Env"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        Assert.Contains($"NPM_CONFIG_PREFIX={RunPaths.HomeDirectory(_run)}/.local", env);
        Assert.Contains($"PATH={RunPaths.HomeDirectory(_run)}/.local/bin:/opt/ild-tools/mise/installs/node/24/bin:{RunToolEnvironment.ImagePath}", env);
    }

    [Fact]
    public async Task A_command_never_carries_ilds_own_path_into_the_run()
    {
        await CreateRunAsync();
        var commands = new List<string>();
        _api.OnExec = async e =>
        {
            lock (commands) commands.Add(e.Joined);
            await e.ExitAsync(0);
        };
        var psi = Command(WorkingDirectory, "npm", "test");
        psi.Environment["PATH"] = "/ild/side/bin:/usr/bin";

        using var process = await _host.StartCommandAsync(RunCommand.Prepared(psi, _run), TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.Contains(commands, c => c.Contains("npm test", StringComparison.Ordinal));
        Assert.DoesNotContain(commands, c => c.Contains("/ild/side/bin", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_variable_the_caller_sets_on_purpose_reaches_the_run_and_its_path_goes_in_front_of_the_runs_never_in_place_of_it()
    {
        await CreateRunAsync();
        var psi = Command(WorkingDirectory, "npm", "install");
        var environment = new Dictionary<string, string?>
        {
            ["PATH"] = "/caller/bin:/usr/bin",
            ["NPM_CONFIG_PREFIX"] = "/workspace/.npm-global",
            ["NPM_CONFIG_CACHE"] = "/state/npm-cache",
        };

        using var process = await _host.StartCommandAsync(RunCommand.Prepared(psi, environment: environment), TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        var exec = _api.Execs.Last();
        Assert.Contains("NPM_CONFIG_CACHE=/state/npm-cache", exec.Env);
        // The run's own prefix was set when it was made; the host owns it.
        Assert.DoesNotContain(exec.Env, c => c.StartsWith("NPM_CONFIG_PREFIX=", StringComparison.Ordinal));
        // The run's PATH is the container's: the wrapper puts the caller's entries in front of it, and no exec variable replaces it.
        Assert.DoesNotContain(exec.Env, c => c.StartsWith("PATH=", StringComparison.Ordinal));
        Assert.Contains("/caller/bin:/usr/bin", exec.Command);
    }

    // -- Socket ------------------------------------------------------------------

    [Fact]
    public async Task A_rootful_podman_socket_is_warned_about_with_its_path()
    {
        _api.LibpodInfo = JsonNode.Parse("""{"host":{"security":{"rootless":false}}}""");

        var warning = await _host.WarningAsync(TestContext.Current.CancellationToken);

        Assert.Contains(_api.SocketPath, warning);
        Assert.Contains("not rootless", warning);
    }

    [Fact]
    public async Task A_rootful_docker_socket_is_warned_about()
    {
        _api.Info = JsonNode.Parse("""{"SecurityOptions":["name=seccomp,profile=builtin","name=cgroupns"]}""");

        Assert.NotNull(await _host.WarningAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_rootless_socket_is_not_warned_about()
    {
        _api.LibpodInfo = JsonNode.Parse("""{"host":{"security":{"rootless":true}}}""");
        Assert.Null(await _host.WarningAsync(TestContext.Current.CancellationToken));

        _api.LibpodInfo = null;
        _api.Info = JsonNode.Parse("""{"SecurityOptions":["name=seccomp,profile=builtin","name=rootless"]}""");
        Assert.Null(await _host.WarningAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task An_engine_that_answers_but_cannot_say_whether_it_is_rootless_is_not_warned_about()
    {
        Assert.Null(await _host.WarningAsync(TestContext.Current.CancellationToken));

        _api.Info = JsonNode.Parse("""{"Name":"engine without security options"}""");
        Assert.Null(await _host.WarningAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_socket_ild_cannot_reach_is_warned_about_with_its_path_and_why()
    {
        var path = Path.Combine(_scratch, "nothing.sock");
        using var unreachable = NewHost(Options() with { Socket = path });

        var warning = await unreachable.WarningAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(warning);
        Assert.Contains(path, warning);
        Assert.Contains("cannot reach", warning);
        Assert.DoesNotContain("docker:80", warning);
    }

    [Fact]
    public async Task The_unreachable_warning_goes_once_the_socket_answers()
    {
        var path = Path.Combine(_scratch, "later.sock");
        using var host = NewHost(Options() with { Socket = path });
        Assert.NotNull(await host.WarningAsync(TestContext.Current.CancellationToken));

        File.CreateSymbolicLink(path, _api.SocketPath);

        Assert.Null(await host.WarningAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_rootful_socket_that_stops_answering_is_warned_about_as_unreachable()
    {
        _api.LibpodInfo = JsonNode.Parse("""{"host":{"security":{"rootless":false}}}""");
        Assert.Contains("not rootless", await _host.WarningAsync(TestContext.Current.CancellationToken));

        var gone = new TaskCompletionSource();
        _api.BeforeRequest = _ => gone.Task;
        using var impatient = NewHost(Options() with { WarningTimeout = TimeSpan.FromMilliseconds(50) });
        var warning = await impatient.WarningAsync(TestContext.Current.CancellationToken);
        gone.SetResult();

        Assert.Contains("cannot reach", warning);
    }

    [Fact]
    public async Task The_startup_check_logs_the_warning_for_a_rootful_socket_and_is_quiet_otherwise()
    {
        await _host.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Empty(_log.Warnings);

        _api.LibpodInfo = JsonNode.Parse("""{"host":{"security":{"rootless":false}}}""");
        await _host.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Contains(_log.Warnings, w => w.Contains("not rootless"));
    }

    [Fact]
    public async Task The_startup_check_logs_a_socket_it_cannot_reach()
    {
        using var unreachable = NewHost(Options() with { Socket = Path.Combine(_scratch, "nothing.sock") });

        await unreachable.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Contains(_log.Warnings, w => w.Contains("cannot reach"));
    }

    // -- Settings ----------------------------------------------------------------

    [Theory]
    [InlineData(null, "ILD_API_URL")]
    [InlineData("http://localhost:5000", "host name")]
    [InlineData("http://127.0.0.1:5000", "host name")]
    [InlineData("http://10.0.0.5:5000", "host name")]
    public void Settings_refuse_an_ild_address_the_run_cannot_be_given_a_name_for(string? apiUrl, string expected)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ContainerRunHostOptions.From(name => name switch
        {
            "ILD_API_URL" => apiUrl,
            "ILD_CONTAINER_SOCKET" => "/run/user/1000/podman/podman.sock",
            "ILD_CONTAINER_RUNNER_IMAGE" => "img",
            _ => null,
        }));

        Assert.Contains(expected, ex.Message);
    }

    [Theory]
    [InlineData("ILD_CONTAINER_SOCKET")]
    [InlineData("ILD_CONTAINER_RUNNER_IMAGE")]
    public void Settings_require_the_socket_and_the_runner_image(string missing)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ContainerRunHostOptions.From(name => name == missing ? null : name switch
        {
            "ILD_API_URL" => "http://ild:8080",
            "ILD_CONTAINER_SOCKET" => "/run/podman.sock",
            "ILD_CONTAINER_RUNNER_IMAGE" => "img",
            _ => null,
        }));

        Assert.Contains(missing, ex.Message);
    }

    [Fact]
    public void Settings_take_the_socket_as_a_path_or_a_unix_url_and_never_a_relative_path()
    {
        string? Setting(string socket, string name) => name switch
        {
            "ILD_API_URL" => "http://ild:8080",
            "ILD_CONTAINER_SOCKET" => socket,
            "ILD_CONTAINER_RUNNER_IMAGE" => "img",
            _ => null,
        };

        Assert.Equal("/run/podman.sock", ContainerRunHostOptions.From(n => Setting("unix:///run/podman.sock", n)).Socket);
        Assert.Contains("absolute", Assert.Throws<InvalidOperationException>(() => ContainerRunHostOptions.From(n => Setting("podman.sock", n))).Message);
    }

    [Fact]
    public void Settings_default_to_the_limits_of_the_kubernetes_host_and_a_default_instance()
    {
        var options = ContainerRunHostOptions.From(name => name switch
        {
            "ILD_API_URL" => "http://ild:8080",
            "ILD_CONTAINER_SOCKET" => "/run/podman.sock",
            "ILD_CONTAINER_RUNNER_IMAGE" => "img",
            _ => null,
        });

        Assert.Equal("default", options.Instance);
        Assert.Equal(4_000_000_000L, options.NanoCpus);
        Assert.Equal(8L * 1024 * 1024 * 1024, options.MemoryBytes);
        Assert.Equal(4096L, options.PidsLimit);
        Assert.Null(options.IldContainer);
    }

    [Theory]
    [InlineData("0", null)]
    [InlineData("512", 512L)]
    public void The_pids_limit_is_a_count_and_zero_is_no_limit(string value, long? expected)
        => Assert.Equal(expected, ContainerRunHostOptions.PidsLimitOf(value));

    [Theory]
    [InlineData("-1")]
    [InlineData("many")]
    public void A_pids_limit_that_is_not_a_count_names_its_setting(string value)
        => Assert.Contains("ILD_RUN_PIDS_LIMIT", Assert.Throws<InvalidOperationException>(() => ContainerRunHostOptions.PidsLimitOf(value)).Message);

    [Theory]
    [InlineData("4", 4_000_000_000L)]
    [InlineData("1.5", 1_500_000_000L)]
    [InlineData("500m", 500_000_000L)]
    [InlineData("0", null)]
    public void A_cpu_limit_is_read_as_a_kubernetes_quantity(string quantity, long? expected)
        => Assert.Equal(expected, ContainerRunHostOptions.NanoCpusOf(quantity));

    [Theory]
    [InlineData("8Gi", 8L * 1024 * 1024 * 1024)]
    [InlineData("512Mi", 512L * 1024 * 1024)]
    [InlineData("1G", 1_000_000_000L)]
    [InlineData("1048576", 1_048_576L)]
    [InlineData("0", null)]
    public void A_memory_limit_is_read_as_a_kubernetes_quantity(string quantity, long? expected)
        => Assert.Equal(expected, ContainerRunHostOptions.BytesOf(quantity));

    [Theory]
    [InlineData("lots")]
    [InlineData("-1")]
    public void A_limit_that_is_not_a_quantity_is_refused_by_name(string quantity)
    {
        Assert.Contains("ILD_RUN_CPU_LIMIT", Assert.Throws<InvalidOperationException>(() => ContainerRunHostOptions.NanoCpusOf(quantity)).Message);
        Assert.Contains("ILD_RUN_MEMORY_LIMIT", Assert.Throws<InvalidOperationException>(() => ContainerRunHostOptions.BytesOf(quantity)).Message);
    }

    [Fact]
    public void The_kubernetes_host_reads_the_shared_limits_first_and_its_own_older_names_after()
    {
        string? Setting(string cpu, string name) => name switch
        {
            "ILD_API_URL" => "http://ild:8080",
            "ILD_K8S_RUNNER_IMAGE" => "img",
            "ILD_K8S_CPU_LIMIT" => "9",
            "ILD_RUN_CPU_LIMIT" => cpu,
            "ILD_K8S_MEMORY_LIMIT" => "3Gi",
            _ => null,
        };

        var shared = ILD.Core.Services.RunHosts.Kubernetes.KubernetesRunHostOptions.From(n => Setting("2", n));
        var older = ILD.Core.Services.RunHosts.Kubernetes.KubernetesRunHostOptions.From(n => Setting("", n));

        Assert.Equal("2", shared.CpuLimit);
        Assert.Equal("9", older.CpuLimit);
        Assert.Equal("3Gi", shared.MemoryLimit);
    }

    [Fact]
    public async Task The_sweep_removes_installer_containers_a_killed_ild_left()
    {
        _api.SeedSignIn("ild-tools-left", Instance, role: "tools");
        _api.SeedSignIn("ild-tools-other", "other", role: "tools");
        using var host = NewHost(Options());
        var sweeper = new RunHostSweeper(new RoutingRunHost(new FakeRunHost(), host), _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()));

        await sweeper.SweepAsync(host, TestContext.Current.CancellationToken);

        Assert.DoesNotContain("ild-tools-left", _api.Containers());
        Assert.Contains("ild-tools-other", _api.Containers());
    }

    [Fact]
    public async Task Shutdown_removes_the_installer_containers_that_are_open()
    {
        using var host = NewHost(Options(), [Claude]);
        var ct = TestContext.Current.CancellationToken;
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (e.Container.StartsWith("ild-tools-", StringComparison.Ordinal))
            {
                await host.ShutdownAsync(ct);
                await e.WriteStdoutAsync(AgentNodeLine + "\n");
            }
            await e.ExitAsync(0);
        };

        await host.CreateAsync(new RunEnvironmentRequest(Guid.NewGuid(), MakeBaseRepository("shut", ("package.json", "{}")), "b", Repo), ct);

        Assert.Contains(_api.Deleted, d => d.StartsWith("containers/ild-tools-", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ILD_CONTAINER_INSTANCE")]
    [InlineData("ILD_CONTAINER_TOOLS_VOLUME")]
    public void A_name_the_engine_would_refuse_is_refused_when_the_settings_are_read(string setting)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ContainerRunHostOptions.From(name => name switch
        {
            "ILD_CONTAINER_SOCKET" => "/var/run/docker.sock",
            "ILD_CONTAINER_RUNNER_IMAGE" => "img",
            "ILD_API_URL" => "http://ild:8080",
            _ when name == setting => "bad name!",
            _ => null,
        }));

        Assert.Contains(setting, ex.Message);
    }

    [Fact]
    public async Task A_failed_create_on_an_existing_environment_keeps_the_container_and_volume_it_found()
    {
        await CreateRunAsync();
        _api.Stop(Name(_run));
        _api.OnExec = e => e.ExitAsync(1);

        await Assert.ThrowsAnyAsync<Exception>(() => _host.CreateAsync(
            new RunEnvironmentRequest(_run, MakeBaseRepository("base-again"), "ild/wi-1-run", Repo), TestContext.Current.CancellationToken));

        Assert.Contains(Name(_run), _api.Containers());
        Assert.Contains(Name(_run), _api.Volumes());
        Assert.DoesNotContain($"containers/{Name(_run)}", _api.Deleted);
    }

    [Fact]
    public async Task A_failed_create_of_a_new_environment_removes_what_it_made()
    {
        _api.OnExec = e => e.ExitAsync(1);

        await Assert.ThrowsAnyAsync<Exception>(() => _host.CreateAsync(
            new RunEnvironmentRequest(_run, MakeBaseRepository(), "ild/wi-1-run", Repo), TestContext.Current.CancellationToken));

        Assert.DoesNotContain(Name(_run), _api.Containers());
        Assert.DoesNotContain(Name(_run), _api.Volumes());
        Assert.DoesNotContain(Name(_run), _api.Networks());
    }

    [Fact]
    public async Task Create_on_an_environment_that_holds_a_checkout_does_not_clone_into_it_again()
    {
        await CreateRunAsync();
        _api.Stop(Name(_run));
        var before = _api.Execs.Count;
        _api.OnExec = e => e.ExitAsync(0);

        await _host.CreateAsync(new RunEnvironmentRequest(_run, MakeBaseRepository("base-again"), "ild/wi-1-run", Repo), TestContext.Current.CancellationToken);

        var after = _api.Execs.Skip(before).ToList();
        Assert.Contains(after, e => e.Command.Any(c => c.Contains("$1/.git")));
        Assert.DoesNotContain(after, e => e.WantsStdin);
        Assert.DoesNotContain(after, e => e.Command.Any(c => c.Contains("checkout")));
    }

    // -- Shutdown ----------------------------------------------------------------

    [Fact]
    public async Task Shutdown_does_not_throw_when_the_run_listing_fails()
    {
        await CreateRunAsync();
        _api.ContainerListStatus = 500;

        await _host.ShutdownAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Shutdown_does_not_throw_when_the_run_listing_is_not_json()
    {
        await CreateRunAsync();
        _api.ContainerListBody = "not json";

        await _host.ShutdownAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Shutdown_does_not_throw_when_it_is_cancelled()
    {
        await CreateRunAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await _host.ShutdownAsync(cancelled.Token);
    }

    [Fact]
    public async Task Shutdown_removes_the_chat_container_and_stops_each_run_which_starts_again_on_its_next_command()
    {
        await CreateRunAsync();
        await _host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", TestContext.Current.CancellationToken);
        var ct = TestContext.Current.CancellationToken;

        await _host.ShutdownAsync(ct);

        Assert.Contains($"containers/{ChatContainer}", _api.Deleted);
        Assert.True(_api.IsStopped(Name(_run)));
        // The run keeps everything it holds: its container, volume and network are not removed.
        Assert.DoesNotContain($"containers/{Name(_run)}", _api.Deleted);
        Assert.Contains(Name(_run), _api.Volumes());

        using var process = await _host.StartCommandAsync(RunCommand.Prepared(Command(WorkingDirectory, "make-it"), _run), ct);
        await process.WaitForExitAsync(ct);

        Assert.False(_api.IsStopped(Name(_run)));
        Assert.Contains(_api.Execs, e => e.Container == Name(_run) && e.Command.Contains("make-it"));
    }

    // Podman refuses an exec into a stopped container with a 500, Docker with a 409.
    [Theory]
    [InlineData(500)]
    [InlineData(409)]
    public async Task A_run_container_stopped_by_a_restart_of_the_engine_is_started_again_by_its_next_command(int refusal)
    {
        await CreateRunAsync();
        _api.Stop(Name(_run));
        _api.StoppedExecStatus = refusal;
        var ct = TestContext.Current.CancellationToken;

        using var process = await _host.StartCommandAsync(RunCommand.Prepared(Command(WorkingDirectory, "make-it"), _run), ct);
        await process.WaitForExitAsync(ct);

        Assert.Equal(0, process.ExitCode);
        Assert.False(_api.IsStopped(Name(_run)));
    }

    [Fact]
    public async Task A_command_whose_exec_fails_to_start_in_a_running_container_is_not_tried_again()
    {
        await CreateRunAsync();
        _api.ExecStartFailure = 500;
        var ct = TestContext.Current.CancellationToken;

        var failure = await Assert.ThrowsAsync<RunUnreachableException>(
            () => _host.StartCommandAsync(RunCommand.Prepared(Command(WorkingDirectory, "make-it"), _run), ct));

        Assert.Contains("the exec would not start", failure.Message);
        Assert.Single(_api.Execs, e => e.Command.Contains("make-it"));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(409)]
    public async Task Commands_that_meet_a_stopped_run_container_together_all_run_once_it_is_started_once(int refusal)
    {
        await CreateRunAsync();
        _api.Stop(Name(_run));
        _api.StoppedExecStatus = refusal;
        // Not running for a while after its start: a second command let past the first one's wait would start it again.
        _api.ContainerReadsBeforeRunning = 50;
        var ct = TestContext.Current.CancellationToken;
        var start = $"POST /v1.41/containers/{Name(_run)}/start";
        var startsBefore = _api.Requests.Count(start.Equals);
        var secondRefused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<IRunProcess>? second = null;
        var execCreatedSinceHeld = false;
        _api.BeforeRequest = async request =>
        {
            if (second is null && request == start)
            {
                second = Task.Run(() => _host.StartCommandAsync(RunCommand.Prepared(Command(WorkingDirectory, "second"), _run), ct), ct);
                await Task.WhenAny(secondRefused.Task, second).WaitAsync(TestLimits.Wait, ct);
            }
            else if (second is not null)
            {
                execCreatedSinceHeld |= request.EndsWith($"/containers/{Name(_run)}/exec", StringComparison.Ordinal);
                if (execCreatedSinceHeld && request.EndsWith($"/containers/{Name(_run)}/json", StringComparison.Ordinal)) secondRefused.TrySetResult();
            }
        };

        using var first = await _host.StartCommandAsync(RunCommand.Prepared(Command(WorkingDirectory, "first"), _run), ct);
        using var other = await second!;
        await first.WaitForExitAsync(ct);
        await other.WaitForExitAsync(ct);

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(0, other.ExitCode);
        Assert.Equal(startsBefore + 1, _api.Requests.Count(start.Equals));
        Assert.Single(_api.Execs, e => e.Command.Contains("first"));
        Assert.Single(_api.Execs, e => e.Command.Contains("second"));
    }

    // Docker switches the exec connection to the stream with a 101, Podman answers 200.
    [Theory]
    [InlineData(101)]
    [InlineData(200)]
    public async Task A_streaming_command_reads_its_output_whichever_status_the_engine_starts_the_stream_with(int status)
    {
        await CreateRunAsync();
        _api.HijackStatus = status;
        _api.OnExec = async e =>
        {
            await e.WriteStdoutAsync("streamed\n");
            await e.ExitAsync(0);
        };

        using var process = await _host.StartCommandAsync(RunCommand.Prepared(Command(WorkingDirectory, "make-it"), _run), TestContext.Current.CancellationToken);
        var output = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, process.ExitCode);
        Assert.Equal("streamed\n", output);
    }

    [Fact]
    public async Task The_fake_engine_lists_a_stopped_container_only_when_asked_for_all()
    {
        await CreateRunAsync();
        _api.Stop(Name(_run));
        using var client = new DockerApiClient(_api.SocketPath);
        var ct = TestContext.Current.CancellationToken;

        var running = (await client.GetAsync("/containers/json", ct))!.AsArray();
        var all = (await client.GetAsync("/containers/json?all=true", ct))!.AsArray();

        Assert.DoesNotContain(running, c => c!["Names"]![0]!.GetValue<string>() == "/" + Name(_run));
        Assert.Contains(all, c => c!["Names"]![0]!.GetValue<string>() == "/" + Name(_run));
    }

    [Fact]
    public async Task Checking_a_folder_in_a_stopped_run_container_starts_it_again_so_an_editor_can_attach()
    {
        await CreateRunAsync();
        _api.Stop(Name(_run));

        Assert.True(await _host.DirectoryExistsAsync(WorkingDirectory, TestContext.Current.CancellationToken));

        Assert.False(_api.IsStopped(Name(_run)));
    }

    [Fact]
    public async Task A_chat_container_made_from_another_runner_image_is_replaced_at_startup_and_one_from_the_same_is_kept()
    {
        var ct = TestContext.Current.CancellationToken;
        _api.ImageIds["registry.example/ild-runner:1"] = "sha256:aaa";
        await _host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", ct);
        var made = _api.Container(ChatContainer)!["Labels"]![ChatSpecStamp.Key]!.GetValue<string>();

        using (var same = NewHost(Options()))
        {
            await same.CheckAsync(ct);
            Assert.DoesNotContain($"containers/{ChatContainer}", _api.Deleted);
        }

        // compose up --build: the same name, a new image.
        _api.ImageIds["registry.example/ild-runner:1"] = "sha256:bbb";
        using var upgraded = NewHost(Options());
        await upgraded.CheckAsync(ct);
        Assert.Contains($"containers/{ChatContainer}", _api.Deleted);

        await upgraded.CreateChatFolderAsync(Guid.NewGuid(), "/unused", ct);
        Assert.NotEqual(made, _api.Container(ChatContainer)!["Labels"]![ChatSpecStamp.Key]!.GetValue<string>());
    }

    // -- Chats -------------------------------------------------------------------

    private const string ChatContainer = "ild-chat-main";

    private static string ChatFolder(Guid chat) => RunPaths.ChatRoot(chat);

    private static IEnumerable<string> BindsOf(JsonObject container)
        => container["HostConfig"]!["Binds"]!.AsArray().Select(b => b!.GetValue<string>());

    [Fact]
    public async Task The_first_chat_creates_the_shared_chat_container_once_with_a_volume_an_internal_network_and_the_store_read_only()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        var firstPath = await _host.CreateChatFolderAsync(first, "/unused", TestContext.Current.CancellationToken);
        var secondPath = await _host.CreateChatFolderAsync(second, "/unused", TestContext.Current.CancellationToken);

        Assert.Equal(ChatFolder(first), firstPath);
        Assert.Equal(ChatFolder(second), secondPath);
        Assert.Equal(
            [$"volumes/{ChatContainer}", "volumes/ild-tools-agents", "volumes/ild-tools-toolchains", $"networks/{ChatContainer}", $"containers/{ChatContainer}"],
            _api.Created);
        var container = _api.Container(ChatContainer)!;
        Assert.Equal("registry.example/ild-runner:1", container["Image"]!.GetValue<string>());
        Assert.Equal("10001:10001", container["User"]!.GetValue<string>());
        Assert.Equal([$"{ChatContainer}:/ild-chat:rw", "ild-tools-agents:/opt/ild-tools:ro", "ild-tools-toolchains:/opt/ild-toolchains:ro"], BindsOf(container));
        var host = container["HostConfig"]!;
        Assert.Equal(ChatContainer, host["NetworkMode"]!.GetValue<string>());
        Assert.Equal("ALL", host["CapDrop"]!.AsArray().Single()!.GetValue<string>());
        Assert.Equal("no-new-privileges", host["SecurityOpt"]!.AsArray().Single()!.GetValue<string>());
        Assert.Null(host["Memory"]);
        Assert.Null(host["NanoCpus"]);
        Assert.Equal(4096L, host["PidsLimit"]!.GetValue<long>());
        Assert.True(_api.Network(ChatContainer)!["Internal"]!.GetValue<bool>());
        Assert.Equal(AdaIdentity, container["Env"]!.AsArray().Select(e => e!.GetValue<string>()).Where(IsGitIdentity).Order(StringComparer.Ordinal));
        Assert.Contains("DO_NOT_TRACK=1", container["Env"]!.AsArray().Select(e => e!.GetValue<string>()));
    }

    [Fact]
    public async Task A_run_commits_as_its_repositorys_identity_and_the_chat_container_as_the_environments()
    {
        _host = NewHost(Options(), services: new ExecRunHostServices
        {
            CommitIdentity = (repository, _) => Task.FromResult(repository == Repo ? new CommitIdentity("Grace", "grace@example.test") : null),
        });

        await CreateRunAsync();
        await _host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", TestContext.Current.CancellationToken);

        IEnumerable<string> IdentityOf(string container)
            => _api.Container(container)!["Env"]!.AsArray().Select(e => e!.GetValue<string>()).Where(IsGitIdentity).Order(StringComparer.Ordinal);
        Assert.Equal(
            ["GIT_AUTHOR_EMAIL=grace@example.test", "GIT_AUTHOR_NAME=Grace", "GIT_COMMITTER_EMAIL=grace@example.test", "GIT_COMMITTER_NAME=Grace"],
            IdentityOf(Name(_run)));
        Assert.Equal(AdaIdentity, IdentityOf(ChatContainer));
    }

    [Fact]
    public async Task The_chat_container_has_no_run_label_so_the_sweep_never_takes_it_for_a_runs()
    {
        await _host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", TestContext.Current.CancellationToken);

        foreach (var labels in new[] { _api.Container(ChatContainer)!["Labels"]!, _api.Network(ChatContainer)!["Labels"]! })
        {
            Assert.Equal("ild", labels["app.kubernetes.io/managed-by"]!.GetValue<string>());
            Assert.Equal(Instance, labels["ild/instance"]!.GetValue<string>());
            Assert.Equal("chat", labels["ild/role"]!.GetValue<string>());
            Assert.Null(labels["ild/run"]);
        }

        var stale = Guid.NewGuid();
        SeedRun(stale, Instance);
        var leftovers = await _host.ListLeftoversAsync(new HashSet<Guid>(), TestContext.Current.CancellationToken);
        var sweeper = new RunHostSweeper(new RoutingRunHost(new FakeRunHost(), _host), _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()));
        await sweeper.SweepAsync(_host, TestContext.Current.CancellationToken);

        Assert.Equal(stale.ToString("N"), Assert.Single(leftovers).Location);
        Assert.Contains(ChatContainer, _api.Containers());
        Assert.Contains(ChatContainer, _api.Volumes());
        Assert.Contains(ChatContainer, _api.Networks());
    }

    [Fact]
    public async Task A_chats_folder_gets_its_home_made_in_the_chat_container()
    {
        var chat = Guid.NewGuid();

        await _host.CreateChatFolderAsync(chat, "/unused", TestContext.Current.CancellationToken);

        var exec = _api.Execs.Last();
        Assert.Equal(ChatContainer, exec.Container);
        Assert.Contains(RunPaths.ChatHome(chat), exec.Command);
    }

    [Fact]
    public async Task A_stopped_chat_container_is_made_again_on_next_use_and_the_volume_keeps_the_chats()
    {
        var chat = Guid.NewGuid();
        await _host.CreateChatFolderAsync(chat, "/unused", TestContext.Current.CancellationToken);
        _api.Stop(ChatContainer);

        Assert.True(await _host.DirectoryExistsAsync(ChatFolder(chat), TestContext.Current.CancellationToken));

        Assert.Equal(2, _api.Created.Count(c => c == $"containers/{ChatContainer}"));
        Assert.Equal(1, _api.Created.Count(c => c == $"volumes/{ChatContainer}"));
        Assert.Equal(ChatContainer, _api.Execs.Last().Container);
    }

    [Fact]
    public async Task A_running_chat_container_on_a_network_outside_the_subnet_pool_is_made_again_with_its_network_and_the_volume_keeps_the_chats()
    {
        var chat = Guid.NewGuid();
        await _host.CreateChatFolderAsync(chat, "/unused", TestContext.Current.CancellationToken);
        _api.ForgetUserSubnet(ChatContainer);
        Assert.StartsWith("10.89.", _api.SubnetOf(ChatContainer), StringComparison.Ordinal);

        Assert.True(await _host.DirectoryExistsAsync(ChatFolder(chat), TestContext.Current.CancellationToken));

        Assert.StartsWith("10.213.", _api.SubnetOf(ChatContainer), StringComparison.Ordinal);
        Assert.Equal(2, _api.Created.Count(c => c == $"networks/{ChatContainer}"));
        Assert.Equal(2, _api.Created.Count(c => c == $"containers/{ChatContainer}"));
        Assert.Equal(1, _api.Created.Count(c => c == $"volumes/{ChatContainer}"));
        Assert.DoesNotContain($"volumes/{ChatContainer}", _api.Deleted);
    }

    [Fact]
    public async Task A_run_whose_network_is_outside_the_subnet_pool_gets_a_new_network_and_container_and_keeps_its_volume()
    {
        var baseRepository = MakeBaseRepository();
        await CreateRunAsync(_host, _run, baseRepository);
        _api.ForgetUserSubnet(Name(_run));

        await CreateRunAsync(_host, _run, baseRepository);

        Assert.StartsWith("10.213.", _api.SubnetOf(Name(_run)), StringComparison.Ordinal);
        Assert.Equal(2, _api.Created.Count(c => c == $"containers/{Name(_run)}"));
        Assert.Equal(1, _api.Created.Count(c => c == $"volumes/{Name(_run)}"));
        Assert.DoesNotContain($"volumes/{Name(_run)}", _api.Deleted);
    }

    [Fact]
    public async Task A_chat_command_has_the_agents_on_its_path_ahead_of_the_chats_own_and_the_images()
    {
        using var host = NewHost(Options(), [Claude]);
        AnswerInstaller(AgentNodeLine, ClaudeLine);
        var chat = Guid.NewGuid();

        using var process = await host.StartCommandAsync(RunCommand.Prepared(Command($"{ChatFolder(chat)}/repos/widgets", "git", "status"), chat), TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        var home = RunPaths.ChatHome(chat);
        Assert.Equal(
            $"PATH=/opt/ild-tools/agents/claude-code/2.1.0/wrap:{home}/.local/bin:/opt/ild-tools/mise/installs/node/24/bin:{RunToolEnvironment.ImagePath}",
            _api.Execs.Last().Env.Single(c => c.StartsWith("PATH=", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_toolchains_of_the_repositories_a_chat_clones_are_installed_and_put_on_its_path_after_a_restart_too()
    {
        using var host = NewHost(Options(), []);
        var installs = AnswerInstaller(NodeLine);
        var chat = Guid.NewGuid();
        var repo = MakeBaseRepository("base", ("package.json", "{}"), (".nvmrc", "v20\n"));

        await host.AddChatToolsAsync(ChatFolder(chat), repo, TestContext.Current.CancellationToken);

        Assert.Equal("tool=node@20", Assert.Single(installs).Last());
        using var restarted = NewHost(Options(), []);
        using var process = await restarted.StartCommandAsync(RunCommand.Prepared(Command(ChatFolder(chat), "node", "-v"), chat), TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        var path = _api.Execs.Last().Env.Single(c => c.StartsWith("PATH=", StringComparison.Ordinal));
        Assert.StartsWith("PATH=/opt/ild-toolchains/mise/installs/node/20.19.1/bin:", path, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_repository_wanting_another_version_of_a_tool_the_chat_has_does_not_change_it_and_says_so()
    {
        using var host = NewHost(Options(), []);
        var installs = AnswerInstaller(NodeLine);
        var chat = Guid.NewGuid();

        await host.AddChatToolsAsync(ChatFolder(chat), MakeBaseRepository("one", ("package.json", "{}"), (".nvmrc", "v20\n")), TestContext.Current.CancellationToken);
        await host.AddChatToolsAsync(ChatFolder(chat), MakeBaseRepository("two", ("package.json", "{}"), (".nvmrc", "v22\n")), TestContext.Current.CancellationToken);

        Assert.Single(installs);
        Assert.Contains(_log.Warnings, w => w.Contains("node@20", StringComparison.Ordinal) && w.Contains("node@22", StringComparison.Ordinal));
        Assert.Equal(["\"node@20\""], File.ReadAllText(Path.Combine(_scratch, "chat-tools", $"{chat:N}.json")).Trim('[', ']').Split(','));
    }

    [Fact]
    public async Task Deleting_a_chats_folder_removes_it_in_the_chat_container_and_forgets_its_toolchains()
    {
        using var host = NewHost(Options(), []);
        AnswerInstaller(NodeLine);
        var chat = Guid.NewGuid();
        await host.AddChatToolsAsync(ChatFolder(chat), MakeBaseRepository("base", ("package.json", "{}"), (".nvmrc", "v20\n")), TestContext.Current.CancellationToken);

        Assert.True(await host.DeleteAsync([ChatFolder(chat)], TestContext.Current.CancellationToken));

        var exec = _api.Execs.Last();
        Assert.Equal(ChatContainer, exec.Container);
        Assert.Contains(ChatFolder(chat), exec.Command);
        Assert.False(File.Exists(Path.Combine(_scratch, "chat-tools", $"{chat:N}.json")));
    }

    [Fact]
    public async Task Kill_all_for_a_chat_ends_what_runs_in_the_chat_container()
    {
        var chat = Guid.NewGuid();
        await _host.CreateChatFolderAsync(chat, "/unused", TestContext.Current.CancellationToken);
        _api.OnExec = async e =>
        {
            await e.WriteStdoutAsync("1\n");
            await e.ExitAsync(0);
        };

        var killed = await _host.KillAllAsync(chat, TestContext.Current.CancellationToken);

        Assert.Equal(1, killed);
        var kill = _api.Execs.Last();
        Assert.Equal(ChatContainer, kill.Container);
        Assert.Equal(ExecRunHost.KillAllScript, kill.Command[5]);
        Assert.Equal(chat.ToString("N"), kill.Command[^1]);
    }

    [Fact]
    public async Task Kill_all_for_a_chat_when_there_is_no_chat_container_asks_nothing_of_the_engine()
    {
        Assert.Equal(0, await _host.KillAllAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));

        Assert.Empty(_api.Execs);
        Assert.DoesNotContain(ChatContainer, _api.Containers());
    }

    // -- Idle chat container -----------------------------------------------------

    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);

    private (ContainerRunHost Host, ManualTimeProvider Clock) IdleHost(TimeSpan? timeout = null)
    {
        var clock = new ManualTimeProvider();
        return (NewHost(Options() with { ChatIdleTimeout = timeout ?? IdleTimeout }, time: clock), clock);
    }

    [Fact]
    public async Task An_idle_chat_container_is_removed_after_the_timeout_and_its_volume_and_network_stay_and_the_next_chat_makes_it_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, clock) = IdleHost();
        var chat = Guid.NewGuid();
        await host.CreateChatFolderAsync(chat, "/unused", ct);

        clock.Advance(IdleTimeout);
        await host.ReapIdleChatAsync(ct);

        Assert.DoesNotContain(ChatContainer, _api.Containers());
        Assert.Contains(ChatContainer, _api.Volumes());
        Assert.Contains(ChatContainer, _api.Networks());
        Assert.Contains(_log.At(Microsoft.Extensions.Logging.LogLevel.Information), m => m.Contains("Removed the chat container", StringComparison.Ordinal));

        Assert.True(await host.DirectoryExistsAsync(ChatFolder(chat), ct));

        Assert.Contains(ChatContainer, _api.Containers());
        Assert.Equal(2, _api.Created.Count(c => c == $"containers/{ChatContainer}"));
        Assert.Equal(1, _api.Created.Count(c => c == $"volumes/{ChatContainer}"));
        Assert.Contains(_log.At(Microsoft.Extensions.Logging.LogLevel.Information), m => m.Contains("is back", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Run_containers_are_never_touched_by_the_idle_removal_whatever_state_their_run_is_in()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, clock) = IdleHost();
        await host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", ct);
        var running = Guid.NewGuid();
        var awaitingHuman = Guid.NewGuid();
        var parked = Guid.NewGuid();
        foreach (var run in new[] { running, awaitingHuman, parked }) SeedRun(run, Instance);
        _api.Stop(Name(parked));
        var execs = _api.Execs.Count;
        var requests = _api.Requests.Count;

        clock.Advance(IdleTimeout * 10);
        await host.ReapIdleChatAsync(ct);

        Assert.DoesNotContain(ChatContainer, _api.Containers());
        foreach (var run in new[] { running, awaitingHuman, parked })
        {
            Assert.Contains(Name(run), _api.Containers());
            Assert.Contains(Name(run), _api.Volumes());
            Assert.DoesNotContain(_api.Requests.Skip(requests), r => r.Contains(Name(run), StringComparison.Ordinal));
        }
        Assert.True(_api.IsStopped(Name(parked)));
        Assert.Equal(execs, _api.Execs.Count);
        Assert.DoesNotContain($"containers/{Name(running)}", _api.Deleted);
    }

    [Fact]
    public async Task The_chat_container_stays_when_the_idle_timeout_is_off()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, clock) = IdleHost(TimeSpan.Zero);
        await host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", ct);

        clock.Advance(TimeSpan.FromDays(30));
        await host.ReapIdleChatAsync(ct);

        Assert.Contains(ChatContainer, _api.Containers());
        Assert.DoesNotContain($"containers/{ChatContainer}", _api.Deleted);
    }

    [Fact]
    public async Task The_sweep_removes_an_idle_chat_container()
    {
        var ct = TestContext.Current.CancellationToken;
        var (host, clock) = IdleHost();
        await host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", ct);
        var sweeper = new RunHostSweeper(new RoutingRunHost(new FakeRunHost(), host), _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()));

        clock.Advance(IdleTimeout);
        await sweeper.SweepAsync(host, ct);

        Assert.DoesNotContain(ChatContainer, _api.Containers());
    }

    [Fact]
    public void The_idle_timeout_is_thirty_minutes_unless_set_and_zero_turns_it_off()
    {
        ContainerRunHostOptions From(string? minutes) => ContainerRunHostOptions.From(name => name switch
        {
            "ILD_API_URL" => "http://ild.example:8080",
            "ILD_CONTAINER_SOCKET" => "/var/run/docker.sock",
            "ILD_CONTAINER_RUNNER_IMAGE" => "img",
            "ILD_CHAT_IDLE_TIMEOUT_MINUTES" => minutes,
            _ => null,
        });

        Assert.Equal(TimeSpan.FromMinutes(30), From(null).ChatIdleTimeout);
        Assert.Equal(TimeSpan.FromMinutes(5), From("5").ChatIdleTimeout);
        Assert.Equal(TimeSpan.Zero, From("0").ChatIdleTimeout);
        Assert.Throws<InvalidOperationException>(() => From("-1"));
        Assert.Throws<InvalidOperationException>(() => From("soon"));
    }

    [Fact]
    public async Task A_recreated_ild_container_is_put_back_on_the_chat_network_at_the_address_the_chat_container_has_for_it()
    {
        _api.SeedIldContainer("ild-main");
        using var host = NewHost(Options(ildContainer: "ild-main"));
        await host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", TestContext.Current.CancellationToken);
        var given = _api.Container(ChatContainer)!["HostConfig"]!["ExtraHosts"]!.AsArray().Single()!.GetValue<string>();

        _api.SeedIldContainer("ild-main");
        using var restarted = NewHost(Options(ildContainer: "ild-main"));
        await restarted.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Equal([ChatContainer], _api.NetworksOf("ild-main"));
        Assert.Equal(given["ild.example:".Length..], _api.Connects[^1]["EndpointConfig"]!["IPAMConfig"]!["IPv4Address"]!.GetValue<string>());
        Assert.Contains(_log.At(Microsoft.Extensions.Logging.LogLevel.Information), m => m.Contains("Reconnected ILD to the network of the chat container", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Kill_all_does_not_start_a_stopped_chat_container()
    {
        await _host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", TestContext.Current.CancellationToken);
        _api.Stop(ChatContainer);
        var created = _api.Created.Count;

        Assert.Equal(0, await _host.KillAllAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));

        Assert.Equal(created, _api.Created.Count);
    }

    // -- Provider sign-in --------------------------------------------------------

    private static string SignInContainerOf(FakeDockerApi api)
        => api.Created.Single(c => c.StartsWith("containers/ild-signin-", StringComparison.Ordinal))["containers/".Length..];

    [Fact]
    public async Task Every_kind_of_container_is_made_with_the_hardening_and_the_network_of_its_kind()
    {
        using var host = NewHost(Options(), [Claude]);
        AnswerInstaller(AgentNodeLine, ClaudeLine);
        // An installer is gone once its work is done, so each container's request is kept the first time it is used.
        var made = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var answer = _api.OnExec;
        _api.OnExec = e =>
        {
            if (_api.Container(e.Container) is { } config) made.TryAdd(e.Container, config.ToJsonString());
            return answer(e);
        };

        await CreateRunAsync(host, _run, MakeBaseRepository());
        await host.CreateChatFolderAsync(Guid.NewGuid(), "/unused", TestContext.Current.CancellationToken);
        await using var signIn = await host.OpenSignInAsync(
            ManagedAgentCatalog.ClaudeCode, "/data/agents/claude/bin/claude", ["setup-token"], 100, 30, TestContext.Current.CancellationToken);

        // The fake engine answers the sign-in's exec on its own task, which may not have run when the terminal is returned.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TestLimits.Wait);
        while (!made.Keys.Any(name => name.StartsWith("ild-signin-", StringComparison.Ordinal)))
            await Task.Delay(10, limit.Token);

        var kinds = made.Keys.Select(name => name switch
        {
            _ when name == Name(_run) => "run",
            ChatContainer => "chat",
            _ when name.StartsWith("ild-tools-", StringComparison.Ordinal) => "installer",
            _ when name.StartsWith("ild-signin-", StringComparison.Ordinal) => "sign-in",
            _ => name,
        }).Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["chat", "installer", "run", "sign-in"], kinds);

        foreach (var (name, json) in made)
        {
            var config = JsonNode.Parse(json)!;
            var hostConfig = config["HostConfig"]!;
            Assert.Equal(["ALL"], hostConfig["CapDrop"]!.AsArray().Select(c => c!.GetValue<string>()));
            Assert.Equal(["no-new-privileges"], hostConfig["SecurityOpt"]!.AsArray().Select(c => c!.GetValue<string>()));
            Assert.Equal("10001:10001", config["User"]!.GetValue<string>());
            Assert.Equal("registry.example/ild-runner:1", config["Image"]!.GetValue<string>());

            // A run, the chat container and an installer are on a network of their own that reaches only ILD; a sign-in
            // is on the engine's default network, to sign in.
            var ownNetwork = !name.StartsWith("ild-signin-", StringComparison.Ordinal);
            Assert.Equal(ownNetwork ? name : null, hostConfig["NetworkMode"]?.GetValue<string>());
            Assert.Equal(ownNetwork, hostConfig["ExtraHosts"] is not null);
        }
    }

    [Fact]
    public async Task The_sign_in_container_has_the_default_network_the_store_read_only_and_nothing_of_a_chat_or_run()
    {
        using var host = NewHost(Options(), [Claude], services: Listing(Listed("terraform")));
        AnswerInstaller(AgentNodeLine, ClaudeLine);
        string? seen = null;
        var answer = _api.OnExec;
        _api.OnExec = e =>
        {
            if (e.Container.StartsWith("ild-signin-", StringComparison.Ordinal)) seen = _api.Container(e.Container)!.ToJsonString();
            return answer(e);
        };

        await using var terminal = await host.OpenSignInAsync(
            ManagedAgentCatalog.ClaudeCode, "/data/agents/claude/bin/claude", ["setup-token"], 100, 30, TestContext.Current.CancellationToken);

        // The fake engine answers the sign-in's exec on its own task, which may not have run when the terminal is returned.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TestLimits.Wait);
        while (Volatile.Read(ref seen) is null)
            await Task.Delay(10, limit.Token);

        var name = SignInContainerOf(_api);
        var config = _api.Container(name)!;
        Assert.Null(config["HostConfig"]!["NetworkMode"]);
        Assert.Null(config["HostConfig"]!["ExtraHosts"]);
        Assert.Equal(["ild-tools-agents:/opt/ild-tools:ro"], config["HostConfig"]!["Binds"]!.AsArray().Select(b => b!.GetValue<string>()));
        Assert.Equal(["ALL"], config["HostConfig"]!["CapDrop"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.Equal(["no-new-privileges"], config["HostConfig"]!["SecurityOpt"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.Equal("10001:10001", config["User"]!.GetValue<string>());
        Assert.Equal("signin", config["Labels"]!["ild/role"]!.GetValue<string>());
        Assert.Null(config["Labels"]![RunPaths.RunLabel]);
        Assert.Empty(_api.Networks());
        Assert.DoesNotContain(_api.Volumes(), v => v != "ild-tools-agents");
        Assert.Contains("DO_NOT_TRACK=1", config["Env"]!.AsArray().Select(v => v!.GetValue<string>()));
        Assert.Contains("PATH=/opt/ild-tools/agents/claude-code/2.1.0/wrap:/tmp/home/.local/bin:/opt/ild-tools/mise/installs/node/24/bin:" + RunToolEnvironment.ImagePath,
            config["Env"]!.AsArray().Select(v => v!.GetValue<string>()));
        Assert.NotNull(seen);

        var exec = _api.Execs.Last();
        Assert.True(exec.Tty);
        Assert.Equal(["claude", "setup-token"], exec.Command.TakeLast(2));
        Assert.Contains("100x30", exec.Resizes);
    }

    [Fact]
    public async Task The_sign_in_container_is_removed_when_the_terminal_is_disposed()
    {
        using var host = NewHost(Options(), [Claude]);
        AnswerInstaller(ClaudeLine);

        var terminal = await host.OpenSignInAsync(ManagedAgentCatalog.ClaudeCode, "claude", [], 80, 24, TestContext.Current.CancellationToken);
        var name = SignInContainerOf(_api);
        Assert.Contains(name, _api.Containers());

        await terminal.DisposeAsync();
        await terminal.DisposeAsync();

        Assert.DoesNotContain(name, _api.Containers());
    }

    [Fact]
    public async Task The_sign_in_container_is_removed_when_it_fails_to_start()
    {
        using var slow = NewHost(Options() with { ReadyTimeout = TimeSpan.FromMilliseconds(100) }, [Claude]);
        AnswerInstaller(ClaudeLine);
        _api.ContainerReadsBeforeRunning = int.MaxValue;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => slow.OpenSignInAsync(ManagedAgentCatalog.ClaudeCode, "claude", [], 80, 24, TestContext.Current.CancellationToken));

        Assert.DoesNotContain(_api.Containers(), c => c.StartsWith("ild-signin-", StringComparison.Ordinal));
    }


    [Fact]
    public async Task The_sweep_removes_sign_in_containers_a_killed_ild_left_but_not_open_ones_or_other_installs()
    {
        _api.SeedSignIn("ild-signin-left", Instance);
        _api.SeedSignInNetwork("ild-signin-left", Instance);
        _api.SeedSignIn("ild-signin-other", "other");
        using var host = NewHost(Options(), [Claude]);
        AnswerInstaller(ClaudeLine);
        await using var open = await host.OpenSignInAsync(ManagedAgentCatalog.ClaudeCode, "claude", [], 80, 24, TestContext.Current.CancellationToken);
        var openName = SignInContainerOf(_api);
        var sweeper = new RunHostSweeper(new RoutingRunHost(new FakeRunHost(), host), _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()));

        await sweeper.SweepAsync(host, TestContext.Current.CancellationToken);

        Assert.DoesNotContain("ild-signin-left", _api.Containers());
        Assert.DoesNotContain("ild-signin-left", _api.Networks());
        Assert.Contains("ild-signin-other", _api.Containers());
        Assert.Contains(openName, _api.Containers());
    }

    [Fact]
    public async Task A_sign_in_container_whose_removal_failed_is_left_for_the_sweep()
    {
        using var host = NewHost(Options(), [Claude]);
        AnswerInstaller(ClaudeLine);
        var terminal = await host.OpenSignInAsync(ManagedAgentCatalog.ClaudeCode, "claude", [], 80, 24, TestContext.Current.CancellationToken);
        var name = SignInContainerOf(_api);

        _api.Down = true;
        await terminal.DisposeAsync();
        _api.Down = false;

        // A sweep that meets the engine failing lists nothing and the next one tries again; a connection the engine closed
        // after refusing a request can fail the first listing, so ask as the sweep does.
        IReadOnlyList<RunLeftover> leftovers = [];
        for (var attempt = 0; attempt < 10 && !leftovers.Any(l => l.Location == name); attempt++)
        {
            if (attempt > 0) await Task.Delay(50, TestContext.Current.CancellationToken);
            leftovers = await host.ListLeftoversAsync(new HashSet<Guid>(), TestContext.Current.CancellationToken);
        }
        Assert.Contains(leftovers, l => l.Location == name);
    }

    // -- Tools listed in Settings ---------------------------------------------------------------------------------------------

    private static RunUserTool Listed(string name)
        => new(name, Guid.NewGuid(), "1.0", [$"/opt/ild-user-tools/{name}/current/bin"], new Dictionary<string, string> { [$"{name.ToUpperInvariant()}_HOME"] = $"/opt/ild-user-tools/{name}/current" });

    private static ExecRunHostServices Listing(params RunUserTool[] tools)
        => new() { InstalledUserTools = _ => Task.FromResult<IReadOnlyList<RunUserTool>>(tools) };

    private static string VolumeOf(RunUserTool tool) => $"ild-tools-user-{tool.Install:N}";

    // The installer that looks whether a tool's zone still holds it answers that one of them does not.
    private void AnswerMissing(RunUserTool gone)
    {
        var inner = _api.OnExec;
        _api.OnExec = async e =>
        {
            if (!e.Command.Contains("check") || !_api.Container(e.Container)!["HostConfig"]!.ToJsonString().Contains(VolumeOf(gone), StringComparison.Ordinal)) { await inner(e); return; }
            await e.ReadStdinToEndAsync();
            await e.ExitAsync(RunToolStore.ZoneEmpty);
        };
    }

    [Fact]
    public async Task A_run_mounts_each_listed_tool_read_only_with_it_on_path_and_starts_without_one_the_store_lost()
    {
        var (terraform, gone) = (Listed("terraform"), Listed("gone"));
        using var host = NewHost(Options(), [Claude], services: Listing(terraform, gone));
        AnswerInstaller(AgentNodeLine, ClaudeLine);
        AnswerMissing(gone);

        await CreateRunAsync(host, _run, MakeBaseRepository());

        var container = _api.Container(Name(_run))!;
        Assert.Contains($"{VolumeOf(terraform)}:/opt/ild-user-tools/terraform:ro", BindsOf(container));
        Assert.DoesNotContain(BindsOf(container), b => b.StartsWith(VolumeOf(gone), StringComparison.Ordinal));
        var env = container["Env"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        Assert.Contains($"/.local/bin:/opt/ild-user-tools/terraform/current/bin:/opt/ild-tools/mise/installs/node/24/bin:", env.Single(e => e.StartsWith("PATH=", StringComparison.Ordinal)));
        Assert.Contains("TERRAFORM_HOME=/opt/ild-user-tools/terraform/current", env);
    }

    [Fact]
    public async Task A_CLI_opened_to_change_its_settings_has_each_listed_tool_read_only_with_it_on_path()
    {
        var terraform = Listed("terraform");
        using var host = NewHost(Options(), [Claude], services: Listing(terraform));
        var setup = new SignInSetup(new Dictionary<string, string>(), [], new Dictionary<string, string?>(), Guid.NewGuid(), NetworkMode.Whitelist);

        await using var terminal = await host.OpenSignInAsync(agent: null, "claude", [], 80, 24, TestContext.Current.CancellationToken, setup);

        var container = _api.Container(SignInContainerOf(_api))!;
        Assert.Contains($"{VolumeOf(terraform)}:/opt/ild-user-tools/terraform:ro", BindsOf(container));
        Assert.Contains("/opt/ild-user-tools/terraform/current/bin", container["Env"]!.AsArray().Select(e => e!.GetValue<string>())
            .Single(e => e.StartsWith("PATH=", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_listed_tool_is_installed_with_only_its_own_new_zone_writable_and_a_failed_install_removes_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var refusals = new InstallerRefusals();
        var tool = Guid.NewGuid();
        using var host = NewHost(Options(), [Claude], services: new() { Refusals = refusals });
        AnswerInstaller(AgentNodeLine);
        var inner = _api.OnExec;
        List<string> binds = [];
        _api.OnExec = async e =>
        {
            if (!e.Command.Contains("usertool")) { await inner(e); return; }
            await e.ReadStdinToEndAsync();
            binds = BindsOf(_api.Container(e.Container)!).ToList();
            refusals.Note($"tool-{tool:N}", "downloads.example", 443);
            // More than ILD keeps of a command's stderr, and then why, followed by what mise adds after it.
            await e.WriteStderrAsync(string.Concat(Enumerable.Repeat("downloading\n", 8_000))
                + "curl: (22) through http://installer:secret@ild.example:3128 failed\n"
                + "mise ERROR Version: 1\nmise ERROR Run with --verbose or MISE_VERBOSE=1 for more information\n");
            await e.ExitAsync(22);
        };

        var result = await ((IUserToolHost)host).InstallAsync(new UserToolRequest(tool, "widget", UserToolKind.ByScript, null, "false", "", false, null), ct);

        Assert.Equal(UserToolOutcome.Failed, result.Outcome);
        Assert.DoesNotContain("secret", result.Log + result.Error);
        Assert.StartsWith("curl: (22) through http://***@ild.example:3128 failed\n", result.Error);
        Assert.Contains("refused downloads.example:443; allow these hosts in the Installers scope", result.Error);
        Assert.EndsWith("for more information", result.Log);
        var volume = binds[0].Split(':')[0];
        Assert.StartsWith("ild-tools-user-", volume);
        // Also where the image has a folder of the runner's, so that the new volume is the runner's.
        Assert.Equal([$"{volume}:/opt/ild-user-tools/widget:rw", $"{volume}:/opt/ild-repo-tools:rw"], binds);
        Assert.DoesNotContain(volume, _api.Volumes());
    }

    [Fact]
    public async Task Pruning_removes_the_zone_of_a_version_no_longer_listed_and_keeps_the_listed_one()
    {
        var listed = Listed("terraform");
        var old = $"ild-tools-user-{Guid.NewGuid():N}";
        using var host = NewHost(Options(), [Claude], services: Listing(listed));
        _api.SeedToolsVolume(old);
        _api.SeedToolsVolume(VolumeOf(listed));
        var prunes = AnswerPrune(p => p.Command.Contains("orphan") ? """{"kind":"zone","path":"/opt/ild-user-tools/orphan","bytes":1}""" : "");

        await host.PruneToolStoreAsync(new HashSet<Guid>(), TestContext.Current.CancellationToken);

        Assert.Single(prunes, p => p.Command.Contains("orphan"));
        Assert.DoesNotContain(old, _api.Volumes());
        Assert.Contains(VolumeOf(listed), _api.Volumes());
    }

    [Fact]
    public async Task A_replaced_version_goes_an_hour_on_once_nothing_mounts_it_with_pruning_off_and_after_a_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = new TestDb();
        var time = new ManualTimeProvider();
        using var database = new ServiceCollection().AddSingleton<IUserToolStore>(new UserToolStore(db.Context, time)).BuildServiceProvider();
        var scopes = database.GetRequiredService<IServiceScopeFactory>();
        var store = database.GetRequiredService<IUserToolStore>();
        var (old, replacement) = (Listed("terraform"), Listed("terraform"));
        await store.AddAsync(new UserTool { Id = Guid.NewGuid(), Name = "terraform", InstallId = old.Install }, ct);
        ContainerRunHost Start() => NewHost(Options() with { ToolchainsUnused = null }, [Claude], time: time, services: new()
        {
            InstalledUserTools = c => UserToolWorker.InstalledAsync(scopes, c),
            RetiredUserTools = new RetiredToolInstalls(scopes),
        });
        AnswerInstaller(AgentNodeLine, ClaudeLine);
        _api.SeedToolsVolume(VolumeOf(old));
        _api.SeedToolsVolume(VolumeOf(replacement));
        using var before = Start();
        var run = await CreateRunAsync(before, _run, MakeBaseRepository());
        var tool = Assert.Single(await store.GetAllAsync(ct));
        await store.ChangeAsync(tool.Id, t => { t.InstallId = replacement.Install; return true; }, ct);

        using var after = Start();
        time.Advance(TimeSpan.FromHours(1));
        await after.RemoveRetiredToolsAsync(ct);
        Assert.Contains(VolumeOf(old), _api.Volumes());

        await after.DeleteAsync(run, ct);
        // Let go only now, so a run being made may still be about to mount it.
        var fresh = Listed("terraform");
        await store.RetireAsync(fresh.Install, "terraform", ct);
        _api.SeedToolsVolume(VolumeOf(fresh));
        await after.RemoveRetiredToolsAsync(ct);
        Assert.DoesNotContain(VolumeOf(old), _api.Volumes());
        Assert.Contains(VolumeOf(replacement), _api.Volumes());
        Assert.Contains(VolumeOf(fresh), _api.Volumes());
        Assert.Equal([fresh.Install], await store.RetiredBeforeAsync(DateTime.MaxValue, ct));
    }

    [Fact]
    public async Task The_chat_container_is_made_again_with_a_newly_listed_tool_only_once_no_chat_work_is_open()
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = new List<RunUserTool>();
        using var host = NewHost(Options(), [Claude], services: new() { InstalledUserTools = _ => Task.FromResult<IReadOnlyList<RunUserTool>>([.. tools]) });
        AnswerInstaller(AgentNodeLine, ClaudeLine);
        var chat = Guid.NewGuid();
        var folder = await host.CreateChatFolderAsync(chat, _scratch, ct);
        var work = host.HoldChat(folder);
        tools.Add(Listed("terraform"));

        await host.ReapIdleChatAsync(ct);
        Assert.DoesNotContain(BindsOf(_api.Container(ChatContainer)!), b => b.Contains("ild-user-tools", StringComparison.Ordinal));

        work.Dispose();
        using var process = await host.StartCommandAsync(RunCommand.Prepared(Command(folder, "git", "status"), chat), ct);
        Assert.Contains($"{VolumeOf(tools[0])}:/opt/ild-user-tools/terraform:ro", BindsOf(_api.Container(ChatContainer)!));
    }

    [Fact]
    public async Task A_chat_launch_in_mode_off_after_the_list_changed_has_the_direct_route_in_the_new_container()
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = new List<RunUserTool>();
        using var host = NewHost(Options(), [Claude], services: new() { InstalledUserTools = _ => Task.FromResult<IReadOnlyList<RunUserTool>>([.. tools]) });
        AnswerInstaller(AgentNodeLine, ClaudeLine);
        var chat = Guid.NewGuid();
        var folder = await host.CreateChatFolderAsync(chat, _scratch, ct);
        tools.Add(Listed("terraform"));

        using var process = await host.StartCommandAsync(RunCommand.Prepared(Command(folder, "git", "status"), chat, networkMode: NetworkMode.Off), ct);

        Assert.Contains($"{VolumeOf(tools[0])}:/opt/ild-user-tools/terraform:ro", BindsOf(_api.Container(ChatContainer)!));
        Assert.Contains(host.OpenNetworkName(new ExecOwner(Guid.Empty, Chat: true)), _api.NetworksOf(ChatContainer));
    }

    [Fact]
    public async Task A_listed_tool_that_cannot_be_checked_does_not_take_it_from_the_chat_container()
    {
        var ct = TestContext.Current.CancellationToken;
        var terraform = Listed("terraform");
        AnswerInstaller(AgentNodeLine, ClaudeLine);
        using (var first = NewHost(Options(), [Claude], services: Listing(terraform)))
            await first.CreateChatFolderAsync(Guid.NewGuid(), _scratch, ct);
        var inner = _api.OnExec;
        _api.OnExec = async e =>
        {
            if (!e.Command.Contains("check")) { await inner(e); return; }
            await e.ReadStdinToEndAsync();
            await e.ExitAsync(1);
        };

        // Another ILD process, which has not checked it yet.
        using var second = NewHost(Options(), [Claude], services: Listing(terraform));
        await second.ReapIdleChatAsync(ct);

        Assert.Contains($"{VolumeOf(terraform)}:/opt/ild-user-tools/terraform:ro", BindsOf(_api.Container(ChatContainer)!));
    }

    // -- Refreshing and pruning the store ---------------------------------------------------------------------------------

    private sealed record PruneRun(string Container, IReadOnlyList<string> Command, string Script);

    // Answers the prune installers with what the script would print and records what each was told; other installers as AnswerInstaller does.
    private List<PruneRun> AnswerPrune(Func<PruneRun, string>? output = null, params string[] installLines)
    {
        var prunes = new List<PruneRun>();
        _api.OnExec = async e =>
        {
            var script = e.WantsStdin ? System.Text.Encoding.UTF8.GetString(await e.ReadStdinToEndAsync()) : "";
            if (e.Container.StartsWith("ild-tools-", StringComparison.Ordinal))
            {
                if (e.Command.Contains("prune"))
                {
                    var run = new PruneRun(e.Container, e.Command, script);
                    lock (prunes) prunes.Add(run);
                    await e.WriteStdoutAsync((output?.Invoke(run) ?? "") + "\n");
                }
                else
                {
                    var root = _api.Container(e.Container)!["Env"]!.AsArray().Select(v => v!.GetValue<string>()).Single(v => v.StartsWith("ILD_TOOLS_ROOT=", StringComparison.Ordinal))["ILD_TOOLS_ROOT=".Length..];
                    await e.WriteStdoutAsync(string.Join('\n', installLines.Where(l => l.Contains($"\"{root}/", StringComparison.Ordinal))) + "\n");
                }
            }
            await e.ExitAsync(0);
        };
        return prunes;
    }

    [Fact]
    public async Task Pruning_tells_each_zones_installer_every_store_path_an_active_runs_environment_names()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = NewHost(Options(), [Claude]);
        var prunes = AnswerPrune(null, AgentNodeLine, NodeLine, ClaudeLine);
        await CreateRunAsync(host, _run, MakeBaseRepository("base", ("package.json", "{}"), (".nvmrc", "v20\n")));
        prunes.Clear();
        _api.SeedToolsVolume($"ild-tools-repo-{Repo:N}");

        await host.PruneToolStoreAsync(new HashSet<Guid> { Repo }, ct);

        Assert.Equal(3, prunes.Count);
        foreach (var prune in prunes)
        {
            Assert.Contains("ILD_KEEP='", prune.Script);
            Assert.Contains("/opt/ild-toolchains/mise/installs/node/20.19.1/bin", prune.Script);
            Assert.Contains("/opt/ild-tools/agents/claude-code/2.1.0/wrap", prune.Script);
            Assert.Contains("/opt/ild-tools/mise/installs/node/24/bin", prune.Script);
            Assert.DoesNotContain("/.local/bin", prune.Script);
            Assert.Contains("unused-days=14", prune.Command);
        }
        Assert.Contains(prunes, p => p.Command.Contains("folders"));
        Assert.DoesNotContain(_api.Containers(), c => c.StartsWith("ild-tools-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_clean_up_by_hand_takes_two_days_in_every_zone_with_pruning_off_and_says_what_it_freed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = NewHost(Options() with { ToolchainsUnused = null }, [Claude]);
        var prunes = AnswerPrune(p => """{"kind":"removed","path":"/opt/old","bytes":1024}""");
        _api.SeedToolsVolume($"ild-tools-repo-{Repo:N}");

        var outcome = await host.CleanUpToolStoreAsync(new HashSet<Guid> { Repo }, TimeSpan.FromDays(2), ct);

        Assert.Equal(3, prunes.Count);
        Assert.All(prunes, p => Assert.Contains("unused-days=2", p.Command));
        Assert.Equal((3, 3072L), (outcome.Removed, outcome.FreedBytes));
        Assert.Empty(outcome.Problems);
    }

    [Fact]
    public async Task An_agent_added_to_a_run_is_kept_by_a_prune_and_nothing_is_pruned_when_it_cannot_be_read()
    {
        var ct = TestContext.Current.CancellationToken;
        var agents = new List<RunAgent>();
        using var host = NewHost(Options(), agents);
        AnswerPrune(null, AgentNodeLine);
        await CreateRunAsync(host, _run, MakeBaseRepository());
        agents.Add(Claude);
        var prunes = AnswerPrune(null, ClaudeLine);
        await host.PrepareAgentAsync(WorkingDirectory, ManagedAgentCatalog.ClaudeCode, null, ct);

        await host.PruneToolStoreAsync(new HashSet<Guid>(), ct);

        Assert.NotEmpty(prunes);
        Assert.All(prunes, p => Assert.Contains("/opt/ild-tools/agents/claude-code/2.1.0/wrap", p.Script));

        prunes.Clear();
        File.WriteAllText(Assert.Single(Directory.GetFiles(Path.Combine(_scratch, "run-agents"))), "{");
        await host.PruneToolStoreAsync(new HashSet<Guid>(), ct);

        Assert.Empty(prunes);
        Assert.Contains(_log.Warnings, w => w.Contains("not pruned", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.PrepareAgentAsync(WorkingDirectory, ManagedAgentCatalog.ClaudeCode, null, ct));
    }

    [Fact]
    public async Task Pruning_names_the_paths_of_stopped_runs_and_of_other_ilds_runs_too()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = NewHost(Options(), [Claude]);
        var prunes = AnswerPrune();
        _api.Seed("containers", "ild-run-" + Guid.NewGuid().ToString("N"), "another-ild", Guid.NewGuid(), running: false);
        var other = _api.Container(_api.Containers().Single(c => c.StartsWith("ild-run-", StringComparison.Ordinal)))!;
        other["Env"] = new System.Text.Json.Nodes.JsonArray("PATH=/opt/ild-toolchains/mise/installs/go/1.22.1/bin:/usr/bin", "DOTNET_ROOT=/opt/ild-repo-tools/abc/mise/installs/dotnet/10.0.1");

        await host.PruneToolStoreAsync(new HashSet<Guid>(), ct);

        Assert.NotEmpty(prunes);
        Assert.All(prunes, p =>
        {
            Assert.Contains("/opt/ild-toolchains/mise/installs/go/1.22.1/bin", p.Script);
            Assert.Contains("/opt/ild-repo-tools/abc/mise/installs/dotnet/10.0.1", p.Script);
        });
    }

    [Fact]
    public async Task Nothing_is_pruned_when_the_paths_in_use_cannot_be_listed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = NewHost(Options(), [Claude]);
        var prunes = AnswerPrune();
        _api.ContainerListStatus = 500;

        await host.PruneToolStoreAsync(new HashSet<Guid>(), ct);

        Assert.Empty(prunes);
        Assert.Contains(_log.Warnings, w => w.Contains("not pruned", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_zone_of_a_repository_ILD_no_longer_has_is_pruned_as_an_orphan_and_its_volume_deleted_once_emptied()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = NewHost(Options(), [Claude]);
        var gone = Guid.NewGuid();
        var volume = $"ild-tools-repo-{gone:N}";
        _api.SeedToolsVolume(volume);
        _api.SeedToolsVolume($"ild-tools-repo-{Repo:N}");
        var prunes = AnswerPrune(p => p.Command.Contains("orphan") ? """{"kind":"zone","path":"/opt/ild-repo-tools","bytes":1024}""" : "");

        await host.PruneToolStoreAsync(new HashSet<Guid> { Repo }, ct);

        Assert.Single(prunes, p => p.Command.Contains("orphan"));
        Assert.Contains($"volumes/{volume}", _api.Deleted);
        Assert.Contains($"ild-tools-repo-{Repo:N}", _api.Volumes());
        Assert.DoesNotContain(volume, _api.Volumes());
    }

    [Fact]
    public async Task The_zone_a_container_still_mounts_is_not_removed_even_when_ILD_no_longer_has_its_repository()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = NewHost(Options(), [Claude]);
        var gone = Guid.NewGuid();
        var volume = $"ild-tools-repo-{gone:N}";
        _api.SeedToolsVolume(volume);
        _api.Seed("containers", "ild-run-" + Guid.NewGuid().ToString("N"), "another-ild", Guid.NewGuid(), running: false);
        _api.Container(_api.Containers().Single(c => c.StartsWith("ild-run-", StringComparison.Ordinal)))!["HostConfig"] =
            new System.Text.Json.Nodes.JsonObject { ["Binds"] = new System.Text.Json.Nodes.JsonArray($"{volume}:/opt/ild-repo-tools:ro") };
        var prunes = AnswerPrune(p => p.Command.Contains("orphan") ? """{"kind":"zone","path":"/opt/ild-repo-tools","bytes":1}""" : "");

        await host.PruneToolStoreAsync(new HashSet<Guid>(), ct);

        Assert.DoesNotContain(prunes, p => p.Command.Contains("orphan"));
        Assert.Contains(volume, _api.Volumes());
    }

    [Fact]
    public async Task The_refresh_interval_reaches_the_installer_and_an_interval_of_hours_expires_the_cache_sooner()
    {
        var clock = new ManualTimeProvider();
        using var host = NewHost(Options() with { ToolchainsRefresh = TimeSpan.FromHours(6) }, [Claude], clock);
        var seen = new List<string>();
        _api.OnExec = async e =>
        {
            if (e.WantsStdin) await e.ReadStdinToEndAsync();
            if (e.Container.StartsWith("ild-tools-", StringComparison.Ordinal))
            {
                lock (seen) seen.AddRange(_api.Container(e.Container)!["Env"]!.AsArray().Select(v => v!.GetValue<string>()).Where(v => v.StartsWith("ILD_TOOLS_REFRESH_SECONDS=", StringComparison.Ordinal)));
                await e.WriteStdoutAsync(AgentNodeLine + "\n" + ClaudeLine + "\n");
            }
            await e.ExitAsync(0);
        };
        var repo = MakeBaseRepository("base", ("README.md", "x"));

        await CreateRunAsync(host, _run, repo);
        clock.Advance(TimeSpan.FromHours(7));
        await CreateRunAsync(host, Guid.NewGuid(), repo);

        Assert.Equal(["ILD_TOOLS_REFRESH_SECONDS=21600", "ILD_TOOLS_REFRESH_SECONDS=21600"], seen);
    }

    [Fact]
    public async Task A_repositorys_tools_get_a_folder_of_their_own_for_each_version_of_the_toolchains_they_are_installed_against()
    {
        using var host = NewHost(Options(), []);
        var installs = AnswerInstaller(NodeLine, PrettierLine(PrettierFolder));
        var repo = MakeBaseRepository("base", ("package.json", "{}"), ("mise.toml", PrettierToml));

        await CreateRunAsync(host, _run, repo);

        // The installer's zone is the folder named for node 20.19.1, which the toolchains installer reported.
        Assert.Equal(3, installs.Count);
        Assert.Contains(BindsOf(_api.Container(Name(_run))!), b => b.StartsWith($"ild-tools-repo-{Repo:N}:", StringComparison.Ordinal));
        Assert.NotEqual(
            RunToolStore.RepositoryFolder([new RunTool("npm:prettier", "3")], false, ["python@3.12.1"]),
            RunToolStore.RepositoryFolder([new RunTool("npm:prettier", "3")], false, ["python@3.12.2"]));
        Assert.Equal(
            RunToolStore.RepositoryFolder([new RunTool("npm:prettier", "3")], false, ["node@20.1.0", "python@3.12.1"]),
            RunToolStore.RepositoryFolder([new RunTool("npm:prettier", "3")], false, ["python@3.12.1", "node@20.1.0"]));
    }

    [Fact]
    public async Task What_a_chats_commands_were_given_is_kept_by_a_prune_though_the_chat_container_does_not_name_it()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = NewHost(Options(), []);
        AnswerInstaller(NodeLine);
        var chat = Guid.NewGuid();
        await host.CreateChatFolderAsync(chat, "/unused", ct);
        await host.AddChatToolsAsync(ChatFolder(chat), MakeBaseRepository("base", ("package.json", "{}"), (".nvmrc", "v20\n")), ct);
        var prunes = AnswerPrune();

        await host.PruneToolStoreAsync(new HashSet<Guid>(), ct);

        Assert.NotEmpty(prunes);
        Assert.All(prunes, p => Assert.Contains("/opt/ild-toolchains/mise/installs/node/20.19.1/bin", p.Script));
    }
}
