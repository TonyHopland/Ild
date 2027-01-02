using ILD.Core.Services.RunHosts.Tools;
using System.Net;
using System.Text;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests;

[Collection(ManagedAgentInstallsCollection.Name)]
public class ManagedAgentServiceTests : IDisposable
{
    private readonly string _dataRoot;
    private readonly ManagedAgent _agent = ManagedAgentCatalog.Pi;

    public ManagedAgentServiceTests()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), "ild-managed-agent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dataRoot, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>Simulates npm + the agent's <c>--version</c> without spawning real processes.</summary>
    private sealed class FakeRunner : IProcessRunner
    {
        public string BinaryName = "pi";
        public string? InstalledVersion;
        // When set, a successful install flips InstalledVersion to this, so
        // `--version` reports "not installed" until an install actually runs.
        public string? VersionAfterInstall;
        public bool InstallSucceeds = true;
        public bool ProduceBinary = true;
        // The version the installed package says it is; null leaves it saying none.
        public string? PackageVersion;
        // The --prefix dir's package.json as npm would read it when the install
        // starts. Null if there was none.
        public string? PackageJsonDuringInstall;
        public List<IReadOnlyList<string>> Calls { get; } = new();

        // Concurrency instrumentation: when InstallGate is set, an install
        // parks on it so a test can observe how many installs run at once.
        public TaskCompletionSource? InstallGate;
        public TaskCompletionSource InstallEntered { get; } = new();
        private int _concurrent;
        private int _maxConcurrent;
        public int MaxConcurrentInstalls => Volatile.Read(ref _maxConcurrent);

        public async Task<ProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> args,
            string? workingDirectory = null,
            CancellationToken ct = default,
            IReadOnlyDictionary<string, string?>? environmentVariables = null,
            ProcessRunOptions? options = null)
        {
            lock (Calls) Calls.Add([fileName, .. args]);

            if (args.Count > 0 && args[0] == "install")
            {
                var current = Interlocked.Increment(ref _concurrent);
                InterlockedMax(ref _maxConcurrent, current);
                InstallEntered.TrySetResult();
                try
                {
                    if (InstallGate is not null)
                        await InstallGate.Task;

                    var prefix = ArgValue(args, "--prefix")!;
                    var packageJson = Path.Combine(prefix, "package.json");
                    if (File.Exists(packageJson))
                        PackageJsonDuringInstall = File.ReadAllText(packageJson);
                    if (InstallSucceeds && ProduceBinary)
                    {
                        var binDir = Path.Combine(prefix, "node_modules", ".bin");
                        Directory.CreateDirectory(binDir);
                        var binary = Path.Combine(binDir, BinaryName);
                        File.WriteAllText(binary, "#!/bin/sh\n");
                        if (PackageVersion is not null)
                        {
                            var package = Path.Combine(prefix, "node_modules", ManagedAgentCatalog.Pi.NpmPackage!);
                            Directory.CreateDirectory(package);
                            File.WriteAllText(Path.Combine(package, "package.json"), $$"""{"version":"{{PackageVersion}}"}""");
                        }
                    }
                    if (InstallSucceeds && VersionAfterInstall is not null)
                        InstalledVersion = VersionAfterInstall;
                    return InstallSucceeds
                        ? new ProcessResult(0, "added 1 package", "")
                        : new ProcessResult(1, "", "npm ERR! 404 not found");
                }
                finally
                {
                    Interlocked.Decrement(ref _concurrent);
                }
            }

            if (args.Count > 0 && args[0] == "--version")
            {
                return InstalledVersion is null
                    ? new ProcessResult(127, "", "command not found")
                    : new ProcessResult(0, InstalledVersion + "\n", "");
            }

            return new ProcessResult(0, "", "");
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int snapshot;
            while ((snapshot = Volatile.Read(ref target)) < value
                && Interlocked.CompareExchange(ref target, value, snapshot) != snapshot)
            {
                // retry on lost race
            }
        }

        private static string? ArgValue(IReadOnlyList<string> args, string name)
        {
            var idx = args.ToList().IndexOf(name);
            return idx >= 0 && idx + 1 < args.Count ? args[idx + 1] : null;
        }
    }

    private sealed class RegistryHandler : HttpMessageHandler
    {
        public string? Version = "1.0.0";
        public HttpStatusCode Status = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Status != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(Status));

            var json = $"{{\"version\":\"{Version}\"}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }

    private ManagedAgentService CreateService(FakeRunner runner, RegistryHandler handler, AgentInstallsUnderWay? installs = null)
        => new(new HttpClient(handler), runner, _dataRoot, logger: null, installs: installs);

    [Fact]
    public void A_run_is_given_no_agent_older_than_ILD_can_launch()
    {
        var agent = ManagedAgentCatalog.OpenCode;
        var package = Path.Combine(ManagedAgentInstall.VersionDir(_dataRoot, agent, "old"), "node_modules", agent.NpmPackage!);
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "package.json"), """{"version":"1.9.0"}""");
        File.WriteAllText(ManagedAgentInstall.PointerFile(_dataRoot, agent), "old");

        Assert.Empty(RunAgent.Installed(_dataRoot));
    }

    [Fact]
    public async Task GetStatus_reports_update_available_when_installed_is_behind()
    {
        var runner = new FakeRunner { InstalledVersion = "0.80.1" };
        var handler = new RegistryHandler { Version = "0.80.2" };
        var service = CreateService(runner, handler);

        var status = await service.GetStatusAsync(_agent, TestContext.Current.CancellationToken);

        Assert.Equal("0.80.1", status.InstalledVersion);
        Assert.Equal("0.80.2", status.LatestVersion);
        Assert.True(status.UpdateAvailable);
        Assert.Null(status.Error);
    }

    [Fact]
    public async Task GetStatus_reports_no_update_when_up_to_date()
    {
        var runner = new FakeRunner { InstalledVersion = "0.80.2" };
        var handler = new RegistryHandler { Version = "0.80.2" };
        var service = CreateService(runner, handler);

        var status = await service.GetStatusAsync(_agent, TestContext.Current.CancellationToken);

        Assert.False(status.UpdateAvailable);
    }

    [Fact]
    public async Task GetStatus_surfaces_error_when_registry_unreachable()
    {
        var runner = new FakeRunner { InstalledVersion = "0.80.1" };
        var handler = new RegistryHandler { Status = HttpStatusCode.ServiceUnavailable };
        var service = CreateService(runner, handler);

        var status = await service.GetStatusAsync(_agent, TestContext.Current.CancellationToken);

        Assert.Null(status.LatestVersion);
        Assert.False(status.UpdateAvailable);
        Assert.NotNull(status.Error);
    }

    [Fact]
    public async Task GetStatus_offers_install_when_nothing_is_installed()
    {
        // Fresh deployment: --version fails (nothing on /data or PATH), but the
        // registry has a version, so the install must be actionable.
        var runner = new FakeRunner { InstalledVersion = null };
        var handler = new RegistryHandler { Version = "0.80.2" };
        var service = CreateService(runner, handler);

        var status = await service.GetStatusAsync(_agent, TestContext.Current.CancellationToken);

        Assert.Null(status.InstalledVersion);
        Assert.Equal("0.80.2", status.LatestVersion);
        Assert.True(status.UpdateAvailable);
    }

    [Fact]
    public async Task GetStatus_not_actionable_when_not_installed_and_registry_unreachable()
    {
        var runner = new FakeRunner { InstalledVersion = null };
        var handler = new RegistryHandler { Status = HttpStatusCode.ServiceUnavailable };
        var service = CreateService(runner, handler);

        var status = await service.GetStatusAsync(_agent, TestContext.Current.CancellationToken);

        Assert.Null(status.InstalledVersion);
        Assert.Null(status.LatestVersion);
        Assert.False(status.UpdateAvailable);
        Assert.NotNull(status.Error);
    }

    [Fact]
    public async Task Update_installs_to_data_and_makes_it_the_active_binary()
    {
        var runner = new FakeRunner { InstalledVersion = "0.80.2" };
        var handler = new RegistryHandler { Version = "0.80.2" };
        var service = CreateService(runner, handler);

        var status = await service.UpdateAsync(_agent.Key, TestContext.Current.CancellationToken);

        var active = ManagedAgentInstall.CurrentBinaryPath(_dataRoot, _agent);
        Assert.NotNull(active);
        Assert.True(File.Exists(active));
        Assert.StartsWith(ManagedAgentInstall.VersionsRoot(_dataRoot, _agent), active);
        Assert.Equal("0.80.2", status.InstalledVersion);
        // npm was asked to install the latest published version.
        Assert.Contains(runner.Calls, c => c.Contains("install") && c.Any(a => a.Contains("@latest")));
    }

    [Fact]
    public async Task Install_approves_install_scripts_for_the_agent_package_only()
    {
        // npm 12 skips dependency install scripts unless the project's package.json
        // allows them, and still exits 0, so an agent CLI that needs its
        // postinstall would install "successfully" and then not run.
        var runner = new FakeRunner { VersionAfterInstall = "0.80.2" };
        var handler = new RegistryHandler { Version = "0.80.2" };
        var service = CreateService(runner, handler);

        await service.UpdateAsync(_agent.Key, TestContext.Current.CancellationToken);

        Assert.NotNull(runner.PackageJsonDuringInstall);
        using var doc = JsonDocument.Parse(runner.PackageJsonDuringInstall);
        Assert.True(doc.RootElement.TryGetProperty("allowScripts", out var allowScripts));
        Assert.Equal(JsonValueKind.Object, allowScripts.ValueKind);
        var entry = Assert.Single(allowScripts.EnumerateObject());
        Assert.Equal(_agent.NpmPackage, entry.Name);
        Assert.Equal(JsonValueKind.True, entry.Value.ValueKind);

        var install = Assert.Single(runner.Calls, c => c.Count > 1 && c[1] == "install");
        Assert.DoesNotContain(install, a => a.Contains("allow-all-scripts"));
    }

    [Fact]
    public async Task Update_keeps_current_and_previous_then_prunes_older()
    {
        var runner = new FakeRunner { InstalledVersion = "0.80.1" };
        var handler = new RegistryHandler { Version = "0.80.2" };
        var service = CreateService(runner, handler);
        var versionsRoot = ManagedAgentInstall.VersionsRoot(_dataRoot, _agent);

        await service.UpdateAsync(_agent.Key, TestContext.Current.CancellationToken); // v1 (no previous)
        Assert.Single(Directory.GetDirectories(versionsRoot));

        await service.UpdateAsync(_agent.Key, TestContext.Current.CancellationToken); // v2 keeps v1 as previous
        Assert.Equal(2, Directory.GetDirectories(versionsRoot).Length);

        await service.UpdateAsync(_agent.Key, TestContext.Current.CancellationToken); // v3 keeps v2; v1 pruned
        Assert.Equal(2, Directory.GetDirectories(versionsRoot).Length);
    }

    [Fact]
    public async Task Update_preserves_the_previous_version_for_in_flight_runs()
    {
        var runner = new FakeRunner { InstalledVersion = "0.80.1" };
        var handler = new RegistryHandler { Version = "0.80.2" };
        var service = CreateService(runner, handler);

        await service.UpdateAsync(_agent.Key, TestContext.Current.CancellationToken);
        var previousBinary = ManagedAgentInstall.CurrentBinaryPath(_dataRoot, _agent);
        Assert.NotNull(previousBinary);

        await service.UpdateAsync(_agent.Key, TestContext.Current.CancellationToken);

        // The new version is active, but the version a run was launched against
        // before the swap is still on disk, so that run can keep require()-ing.
        var currentBinary = ManagedAgentInstall.CurrentBinaryPath(_dataRoot, _agent);
        Assert.NotNull(currentBinary);
        Assert.NotEqual(previousBinary, currentBinary);
        Assert.True(File.Exists(previousBinary));
    }

    [Fact]
    public async Task Installing_the_active_version_again_keeps_the_one_a_rollback_returns_to()
    {
        var runner = new FakeRunner { InstalledVersion = "1.0.0", PackageVersion = "1.0.0" };
        var service = CreateService(runner, new RegistryHandler());
        var ct = TestContext.Current.CancellationToken;
        await service.UpdateAsync(_agent.Key, ct);
        var first = ManagedAgentInstall.CurrentBinaryPath(_dataRoot, _agent);
        runner.PackageVersion = "2.0.0";
        await service.UpdateAsync(_agent.Key, ct);

        var again = await service.UpdateAsync(_agent.Key, ct);
        await service.RemoveOldVersionsWhenIdleAsync(_agent.Key, ct);

        Assert.Equal("1.0.0", again.PreviousVersion);
        Assert.True(File.Exists(first));
        await service.RollbackAsync(_agent.Key, ct: ct);
        Assert.Equal(first, ManagedAgentInstall.CurrentBinaryPath(_dataRoot, _agent));
    }

    [Fact]
    public async Task Update_failure_leaves_previous_version_intact()
    {
        var runner = new FakeRunner { InstalledVersion = "0.80.1" };
        var handler = new RegistryHandler { Version = "0.80.2" };
        var service = CreateService(runner, handler);

        // First update succeeds and becomes the live version.
        await service.UpdateAsync(_agent.Key, TestContext.Current.CancellationToken);
        var liveBefore = ManagedAgentInstall.CurrentBinaryPath(_dataRoot, _agent);
        var pointerBefore = File.ReadAllText(ManagedAgentInstall.PointerFile(_dataRoot, _agent));

        // Second update fails mid-install.
        runner.InstallSucceeds = false;
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.UpdateAsync(_agent.Key, TestContext.Current.CancellationToken));

        // The previously-active version is untouched, and the failed staging dir is gone.
        Assert.Equal(liveBefore, ManagedAgentInstall.CurrentBinaryPath(_dataRoot, _agent));
        Assert.True(File.Exists(liveBefore));
        Assert.Equal(pointerBefore, File.ReadAllText(ManagedAgentInstall.PointerFile(_dataRoot, _agent)));
        Assert.Single(Directory.GetDirectories(ManagedAgentInstall.VersionsRoot(_dataRoot, _agent)));
    }

    [Fact]
    public async Task Update_fails_when_install_omits_the_binary()
    {
        var runner = new FakeRunner { ProduceBinary = false };
        var handler = new RegistryHandler { Version = "0.80.2" };
        var service = CreateService(runner, handler);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.UpdateAsync(_agent.Key, TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(ManagedAgentInstall.VersionsRoot(_dataRoot, _agent))
            && Directory.GetDirectories(ManagedAgentInstall.VersionsRoot(_dataRoot, _agent)).Length > 0);
    }

    [Fact]
    public async Task Update_rejects_unknown_agent_key()
    {
        var service = CreateService(new FakeRunner(), new RegistryHandler());
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => service.UpdateAsync("does-not-exist", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Concurrent_updates_of_the_same_agent_are_serialized_across_instances()
    {
        // Two separate instances stand in for the transient typed-client
        // instances two racing requests would get. A genuinely-shared (static)
        // lock must stop both installs running at once — otherwise one prune
        // could delete the other's just-swapped version dir.
        var gateA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runnerA = new FakeRunner { InstalledVersion = "0.80.2", InstallGate = gateA };
        var runnerB = new FakeRunner { InstalledVersion = "0.80.2" };
        var serviceA = CreateService(runnerA, new RegistryHandler { Version = "0.80.2" });
        var serviceB = CreateService(runnerB, new RegistryHandler { Version = "0.80.2" });

        var taskA = serviceA.UpdateAsync(_agent.Key, TestContext.Current.CancellationToken);
        var taskB = serviceB.UpdateAsync(_agent.Key, TestContext.Current.CancellationToken);

        // A is inside its install (holding the shared lock).
        await runnerA.InstallEntered.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        // B must not have started installing — it is parked on the lock.
        Assert.False(runnerB.InstallEntered.Task.IsCompleted);

        gateA.SetResult();
        await Task.WhenAll(taskA, taskB).WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        Assert.True(runnerB.InstallEntered.Task.IsCompleted);
        // Serialized, not interleaved: B installed after A, so the end state is
        // B's install active with A's kept as the previous (current + previous).
        Assert.Equal(2, Directory.GetDirectories(ManagedAgentInstall.VersionsRoot(_dataRoot, _agent)).Length);
        Assert.NotNull(ManagedAgentInstall.CurrentBinaryPath(_dataRoot, _agent));
    }

    [Fact]
    public async Task An_OpenCode_1_install_counts_as_not_installed_and_is_offered_the_install()
    {
        var runner = new FakeRunner { BinaryName = "opencode", InstalledVersion = "1.19.6" };
        var service = CreateService(runner, new RegistryHandler { Version = "2.5.1" });

        var status = await service.GetStatusAsync(ManagedAgentCatalog.OpenCode, TestContext.Current.CancellationToken);

        Assert.Null(status.InstalledVersion);
        Assert.Equal("2.5.1", status.LatestVersion);
        Assert.True(status.UpdateAvailable);
    }

    [Fact]
    public async Task EnsureInstalled_replaces_an_OpenCode_1_install_with_the_current_package()
    {
        var runner = new FakeRunner { BinaryName = "opencode", InstalledVersion = "1.19.6", VersionAfterInstall = "2.5.1" };
        var service = CreateService(runner, new RegistryHandler { Version = "2.5.1" });

        var status = await service.EnsureInstalledAsync(ManagedAgentCatalog.OpenCode.Key, TestContext.Current.CancellationToken);

        Assert.Equal("2.5.1", status.InstalledVersion);
        Assert.Contains(runner.Calls, c => c.Contains("install") && c.Contains("@opencode/cli@latest"));
    }

    [Fact]
    public async Task A_previous_install_of_the_old_OpenCode_package_cannot_be_rolled_back_to()
    {
        var agent = ManagedAgentCatalog.OpenCode;
        var oldPackage = "opencode" + "-ai";
        var oldId = Guid.NewGuid().ToString("N");
        var currentId = Guid.NewGuid().ToString("N");
        foreach (var id in new[] { oldId, currentId })
        {
            var bin = Path.Combine(ManagedAgentInstall.VersionDir(_dataRoot, agent, id), "node_modules", ".bin");
            Directory.CreateDirectory(bin);
            File.WriteAllText(Path.Combine(bin, agent.BinaryName), "#!/bin/sh\n");
        }
        var oldPackageDir = Path.Combine(ManagedAgentInstall.VersionDir(_dataRoot, agent, oldId), "node_modules", oldPackage);
        Directory.CreateDirectory(oldPackageDir);
        File.WriteAllText(Path.Combine(oldPackageDir, "package.json"), "{\"version\":\"1.19.6\"}");
        File.WriteAllText(ManagedAgentInstall.PointerFile(_dataRoot, agent), currentId);
        File.WriteAllText(ManagedAgentInstall.PreviousFile(_dataRoot, agent), JsonSerializer.Serialize(new { VersionId = oldId }));
        var service = CreateService(new FakeRunner { BinaryName = "opencode", InstalledVersion = "2.5.1" }, new RegistryHandler { Version = "2.5.1" });

        var status = await service.GetStatusAsync(agent, TestContext.Current.CancellationToken);

        Assert.Null(status.PreviousVersion);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.RollbackAsync(agent.Key, ct: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task An_OpenCode_2_install_is_kept()
    {
        var runner = new FakeRunner { BinaryName = "opencode", InstalledVersion = "2.0.0" };
        var service = CreateService(runner, new RegistryHandler { Version = "2.0.0" });

        var status = await service.EnsureInstalledAsync(ManagedAgentCatalog.OpenCode.Key, TestContext.Current.CancellationToken);

        Assert.Equal("2.0.0", status.InstalledVersion);
        Assert.DoesNotContain(runner.Calls, c => c.Contains("install"));
    }

    [Fact]
    public async Task EnsureInstalled_installs_when_missing()
    {
        // Nothing installed yet → ensure must install it.
        var runner = new FakeRunner { InstalledVersion = null, VersionAfterInstall = "0.80.2" };
        var service = CreateService(runner, new RegistryHandler { Version = "0.80.2" });

        var status = await service.EnsureInstalledAsync(_agent.Key, TestContext.Current.CancellationToken);

        var active = ManagedAgentInstall.CurrentBinaryPath(_dataRoot, _agent);
        Assert.NotNull(active);
        Assert.True(File.Exists(active));
        Assert.Equal("0.80.2", status.InstalledVersion);
        Assert.Contains(runner.Calls, c => c.Contains("install"));
    }

    [Fact]
    public async Task EnsureInstalled_is_a_noop_when_already_installed_even_if_behind()
    {
        // Present but behind: ensure must NOT install/update — updating an
        // existing agent stays a user-triggered action under Settings → Tools.
        var runner = new FakeRunner { InstalledVersion = "0.80.1" };
        var service = CreateService(runner, new RegistryHandler { Version = "0.80.2" });

        var status = await service.EnsureInstalledAsync(_agent.Key, TestContext.Current.CancellationToken);

        Assert.Equal("0.80.1", status.InstalledVersion);
        Assert.True(status.UpdateAvailable); // surfaced, but not acted on
        Assert.DoesNotContain(runner.Calls, c => c.Contains("install"));
        Assert.False(Directory.Exists(ManagedAgentInstall.VersionsRoot(_dataRoot, _agent)));
    }

    [Fact]
    public async Task A_failed_install_is_reported_until_the_next_attempt_which_is_reported_while_it_runs()
    {
        var ct = TestContext.Current.CancellationToken;
        var installs = new AgentInstallsUnderWay();
        var runner = new FakeRunner { InstallSucceeds = false, VersionAfterInstall = "0.80.2" };
        var service = CreateService(runner, new RegistryHandler { Version = "0.80.2" }, installs);
        using var scan = installs.Expect(null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.EnsureInstalledAsync(_agent.Key, ct));

        var failed = await service.GetStatusAsync(_agent, ct);
        runner.InstallSucceeds = true;
        runner.InstallGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var update = service.UpdateAsync(_agent.Key, ct);
        var running = await service.GetStatusAsync(_agent, ct);
        runner.InstallGate.SetResult();
        var installed = await update;

        Assert.Contains("npm install", failed.InstallError);
        Assert.False(failed.Installing);
        Assert.True(running.Installing);
        Assert.Null(running.InstallError);
        Assert.False(installed.Installing);
    }

    [Fact]
    public async Task An_install_that_leaves_a_CLI_without_a_version_is_reported_as_failed()
    {
        var service = CreateService(new FakeRunner(), new RegistryHandler(), new AgentInstallsUnderWay());

        var status = await service.EnsureInstalledAsync(_agent.Key, TestContext.Current.CancellationToken);

        Assert.Null(status.InstalledVersion);
        Assert.Contains("gave no version", status.InstallError);
    }

    [Fact]
    public async Task EnsureInstalled_rejects_unknown_agent_key()
    {
        var service = CreateService(new FakeRunner(), new RegistryHandler());
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => service.EnsureInstalledAsync("does-not-exist", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Service_resolves_from_DI_as_a_typed_http_client()
    {
        // The service has a second public ctor (the test seam); make sure the
        // typed-client factory still selects the DI ctor and constructs it.
        var services = new ServiceCollection();
        services.AddSingleton<IProcessRunner>(new FakeRunner());
        services.AddHttpClient<IManagedAgentService, ManagedAgentService>();
        using var provider = services.BuildServiceProvider();

        var resolved = provider.GetRequiredService<IManagedAgentService>();

        Assert.IsType<ManagedAgentService>(resolved);
    }

    [Fact]
    public void Catalog_manages_pi_opencode_claude_code_copilot_codex_and_agy()
    {
        Assert.Equal(
            ["pi", "opencode", "claude-code", "copilot", "codex", "agy"],
            ManagedAgentCatalog.All.Select(a => a.Key).ToArray());

        var claude = ManagedAgentCatalog.Find("claude-code");
        Assert.NotNull(claude);
        Assert.Equal("@anthropic-ai/claude-code", claude!.NpmPackage);
        Assert.Equal("claude", claude.BinaryName);
        Assert.Equal("claude", claude.Command);

        var copilot = ManagedAgentCatalog.Find("copilot");
        Assert.NotNull(copilot);
        Assert.Equal("@github/copilot", copilot!.NpmPackage);
        Assert.Equal("copilot", copilot.BinaryName);
        Assert.Equal("copilot", copilot.Command);

        var codex = ManagedAgentCatalog.Find("codex");
        Assert.NotNull(codex);
        Assert.Equal("@openai/codex", codex!.NpmPackage);
        Assert.Equal("codex", codex.BinaryName);
        Assert.Equal("codex", codex.Command);

        var agy = ManagedAgentCatalog.Find("agy");
        Assert.NotNull(agy);
        Assert.Null(agy!.NpmPackage);
        Assert.NotNull(agy.Release);
        Assert.Equal("agy", agy.BinaryName);
        Assert.Equal("agy", agy.Command);
    }

    [Fact]
    public async Task GetStatuses_covers_every_managed_agent()
    {
        var runner = new FakeRunner { InstalledVersion = "1.0.0" };
        var service = CreateService(runner, new RegistryHandler { Version = "1.0.0" });

        var statuses = await service.GetStatusesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            ManagedAgentCatalog.All.Select(a => a.Key).OrderBy(k => k).ToArray(),
            statuses.Select(s => s.Key).OrderBy(k => k).ToArray());
    }

    [Fact]
    public async Task Update_installs_claude_code_to_data()
    {
        var claude = ManagedAgentCatalog.ClaudeCode;
        var runner = new FakeRunner { BinaryName = claude.BinaryName, InstalledVersion = "2.1.187" };
        var service = CreateService(runner, new RegistryHandler { Version = "2.1.187" });

        await service.UpdateAsync(claude.Key, TestContext.Current.CancellationToken);

        var active = ManagedAgentInstall.CurrentBinaryPath(_dataRoot, claude);
        Assert.NotNull(active);
        Assert.True(File.Exists(active));
        Assert.Contains(runner.Calls, c => c.Any(a => a.Contains("@anthropic-ai/claude-code@latest")));
    }

    [Fact]
    public async Task Installed_data_version_is_preferred_over_baked_in_copy()
    {
        var runner = new FakeRunner { InstalledVersion = "0.80.2" };
        var handler = new RegistryHandler { Version = "0.80.2" };
        var service = CreateService(runner, handler);

        // No /data install yet → resolves to the bare command on PATH.
        Assert.Equal(_agent.Command, ManagedAgentInstall.ResolveCommand(_agent, _dataRoot));

        await service.UpdateAsync(_agent.Key, TestContext.Current.CancellationToken);

        // After install → resolves to the /data binary.
        var resolved = ManagedAgentInstall.ResolveCommand(_agent, _dataRoot);
        Assert.NotEqual(_agent.Command, resolved);
        Assert.StartsWith(ManagedAgentInstall.AgentRoot(_dataRoot, _agent), resolved);
    }

    [Theory]
    [InlineData("1.2.3", "1.2.4", true)]
    [InlineData("1.2.3", "2.0.0", true)]
    [InlineData("1.2.3", "1.2.3", false)]
    [InlineData("1.2.4", "1.2.3", false)]
    [InlineData("0.80.10", "0.80.9", false)] // numeric, not lexicographic
    public void IsNewer_compares_semver_numerically(string installed, string latest, bool expected)
    {
        Assert.Equal(expected, ManagedAgentService.IsNewer(latest, installed));
    }

    [Theory]
    [InlineData("0.80.2\n", "0.80.2")]
    [InlineData("pi 0.80.2 (build abc)", "0.80.2")]
    [InlineData("no version here", null)]
    public void ParseVersion_extracts_leading_semver(string input, string? expected)
    {
        Assert.Equal(expected, ManagedAgentService.ParseVersion(input));
    }
}
