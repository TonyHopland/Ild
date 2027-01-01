using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Implementations.PackageFeeds;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>Checks that run against a throwaway copy of a preview profile: a real git repository, preview service and processes.</summary>
[Collection(PreviewPortsCollection.Name)]
public class PreviewCheckTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ild-preview-check-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _worktree;
    private readonly string _outside;
    private readonly TestDb _db = new();
    private readonly List<Guid> _runs = [];
    // One the system would hand out, which the preview never chooses itself.
    private readonly int _suggested = SystemPort();
    private readonly Guid _repository = Guid.NewGuid();
    private readonly ServiceProvider _services;
    private readonly WorktreePreviewService _preview;
    private LocalRunHost _host = null!;
    private readonly RunChecks _checks;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public PreviewCheckTests()
    {
        _worktree = Path.Combine(_root, "worktree");
        _outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(_worktree);
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_worktree, "src.txt"), "committed\n");
        File.WriteAllText(Path.Combine(_worktree, ".gitignore"), "*.log\n");
        WriteConfig();
        Git("init", "--quiet", "-b", "main");
        Git("add", "-A");
        Git("-c", "user.name=t", "-c", "user.email=t@t", "commit", "--quiet", "-m", "initial");

        var services = new ServiceCollection();
        services.AddScoped(_ => _db.OnOwnConnection());
        services.AddScoped<ILoopRunStore, LoopRunStore>();
        services.AddScoped<ICheckExecutionStore, CheckExecutionStore>();
        services.AddSingleton(new Mock<IWorkItemManager>().Object);
        var providers = new Mock<IProviderStore>();
        providers.Setup(s => s.GetRepositoryByIdAsync(_repository)).ReturnsAsync(new Repository { Id = _repository, PreviewEnv = "SECRET=from-the-env" });
        services.AddSingleton(providers.Object);
        services.AddSingleton(NoPackageFeeds.Resolver);
        services.AddSingleton<IProcessRunner, ProcessRunner>();
        PreviewHealthProbeClient.Configure(services.AddHttpClient(PreviewHealthProbeClient.Name));
        services.AddSingleton<IWorktreePreviewService>(sp => new WorktreePreviewService(
            sp.GetRequiredService<IHttpClientFactory>(), new ConfigurationBuilder().Build(), PreviewProxyBase.Disabled,
            NullLogger<WorktreePreviewService>.Instance, new PreviewDataClaims(), _host = new LocalRunHost(sp.GetRequiredService<IProcessRunner>())));
        _services = services.BuildServiceProvider();
        _preview = (WorktreePreviewService)_services.GetRequiredService<IWorktreePreviewService>();
        _checks = new RunChecks(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RunChecks>.Instance);
    }

    public void Dispose()
    {
        _services.Dispose();
        foreach (var run in _runs) CheckLogFiles.DeleteForRun(run);
        _db.Dispose();
        foreach (var directory in new[] { PreviewPaths.StateDirectoryOf(_worktree), _root })
            try { Directory.Delete(directory, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    private string Out(string name) => Path.Combine(_outside, name);

    private string Read(string name) => File.ReadAllText(Out(name)).Trim();

    // Each start of the service leaves its pid, state directory, port and SECRET in files named for the directory it ran in.
    private object Web(int suggestedPort) => new
    {
        name = "web",
        port = "web",
        suggestedPort,
        healthUrl = "tcp://127.0.0.1:${PORT}",
        command = $"d='{_outside}'/$(basename \"$PWD\"); echo $$ > $d.pid; echo '${{STATE_DIR}}' > $d.state; echo ${{PORT}} > $d.port; echo \"$SECRET\" > $d.secret; exec python3 -m http.server ${{PORT}} --bind 127.0.0.1",
    };

    private static int SystemPort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    // A check that says it has started, then waits until the test lets it go.
    private string Gated() => $"echo ${{PORT:web}} > '{Out("check.port")}'; while [ ! -f '{Out("go")}' ]; do sleep 0.05; done";

    private static object Broken(string script) => new
    {
        selfContained = true,
        services = new[] { new { name = "db", port = "db", healthUrl = "tcp://127.0.0.1:${PORT}", command = script } },
    };

    private void WriteConfig(string install = "true", int suggestedPort = 0)
    {
        var web = Web(suggestedPort > 0 ? suggestedPort : _suggested);
        var probe = $"curl -sf http://127.0.0.1:${{PORT:web}}/src.txt > '{Out("served")}' && echo ${{PORT:WEB}} > '{Out("check.port")}' && echo ${{UNSET:-shell}} ${{PORT:-3000}}";
        var config = new
        {
            preview = new
            {
                defaultProfile = "seeded",
                profiles = new Dictionary<string, object>
                {
                    ["seeded"] = new { selfContained = true, volumes = new[] { "db" }, install = new[] { new { command = install } }, services = new[] { web } },
                    ["plain"] = new { services = new[] { web } },
                    ["broken"] = Broken($"echo ${{PORT}} > '{Out("broken.port")}'; echo no database here; exit 7"),
                    ["unseedable"] = new
                    {
                        selfContained = true,
                        services = new[] { web },
                        afterStart = new[] { new { command = "echo the seed broke; exit 4" } },
                    },
                    ["uninstallable"] = new
                    {
                        selfContained = true,
                        install = new[] { new { command = "echo the install broke; exit 4" } },
                        services = new[] { web },
                    },
                },
            },
            checks = new Dictionary<string, object>
            {
                ["probe"] = new { command = probe, preview = "seeded", paths = new[] { "src.txt" } },
                ["failing"] = new { command = $"echo ${{PORT:web}} > '{Out("check.port")}'; exit 3", preview = "seeded" },
                ["hanging"] = new { command = $"echo ${{PORT:web}} > '{Out("check.port")}'; exec sleep 600", preview = "seeded" },
                ["broken"] = new { command = "true", preview = "broken", onDemand = true },
                ["uninstallable"] = new { command = "true", preview = "uninstallable" },
                ["unseedable"] = new { command = "true", preview = "unseedable", onDemand = true },
                ["gated"] = new { command = Gated(), preview = "seeded", paths = new[] { "src.txt" } },
                ["watching"] = new
                {
                    command = $"echo ${{PORT:web}} > '{Out("check.port")}'; while curl -sf http://127.0.0.1:${{PORT:web}}/src.txt > /dev/null; do sleep 0.05; done; exit 1",
                    preview = "seeded",
                },
            },
        };
        File.WriteAllText(Path.Combine(_worktree, PreviewConfigLoader.ConfigFileName), JsonSerializer.Serialize(config));
    }

    private void Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _worktree, RedirectStandardError = true };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
    }

    private Guid NewRun()
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = "WI-" + Guid.NewGuid().ToString("N"),
            LoopTemplateVersionId = version.Id,
            Status = LoopRunStatus.Running,
            RecoveryPolicy = RecoveryPolicy.AutoResume,
            WorktreePath = _worktree,
            RepositoryId = _repository,
        };
        _db.Context.LoopTemplates.Add(template);
        _db.Context.LoopTemplateVersions.Add(version);
        _db.Context.LoopRuns.Add(run);
        _db.Context.SaveChanges();
        _runs.Add(run.Id);
        return run.Id;
    }

    private static async Task<bool> AcceptsAsync(int port)
    {
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync("127.0.0.1", port, Ct);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TestLimits.Wait, "gave up waiting");
            await Task.Delay(20, Ct);
        }
    }

    private bool Written(string name) => File.Exists(Out(name)) && new FileInfo(Out(name)).Length > 0;

    private string CopiesDirectory => Path.Combine(PreviewPaths.StateDirectoryOf(_worktree), "checks");

    // The copy's checkout is the directory "tree", so its service writes tree.*.
    private async Task AssertCopyIsGoneAsync()
    {
        Assert.False(await AcceptsAsync(int.Parse(Read("tree.port"))), "the copy's service still listens");
        Assert.False(Directory.Exists(Path.GetDirectoryName(Read("tree.state"))), "the copy's files are still there");
    }

    [Fact]
    public async Task A_check_runs_against_a_copy_of_the_uncommitted_tree_that_is_gone_afterwards()
    {
        File.WriteAllText(Path.Combine(_worktree, "src.txt"), "uncommitted\n");
        var run = NewRun();

        var execution = await _checks.RunAsync(run, "probe", ct: Ct);

        var log = await _checks.ReadLogAsync(run, execution.Id, Ct);
        Assert.True(execution.State == CheckExecutionState.Passed, log);
        Assert.Equal("uncommitted", Read("served"));
        Assert.Equal(Read("tree.port"), Read("check.port"));
        // The repository's .env is not the copy's, and the suggested port is the worktree preview's to take.
        Assert.Equal("", File.ReadAllText(Out("tree.secret")).Trim());
        Assert.NotEqual(_suggested, int.Parse(Read("tree.port")));
        // A shell form is the shell's.
        Assert.Contains("shell 3000", log);
        await AssertCopyIsGoneAsync();
        // The check's result for this tree is stored, so nothing starts again.
        File.Delete(Out("tree.port"));
        Assert.Equal(execution.Id, (await _checks.RunAsync(run, "probe", ct: Ct)).Id);
        Assert.False(File.Exists(Out("tree.port")));
    }

    [Fact]
    public async Task The_config_says_which_checks_are_on_demand()
        => Assert.Equal(
            [
                new DefinedCheck("probe"), new DefinedCheck("failing"), new DefinedCheck("hanging"), new DefinedCheck("broken", OnDemand: true),
                new DefinedCheck("uninstallable"), new DefinedCheck("unseedable", true), new DefinedCheck("gated"), new DefinedCheck("watching"),
            ],
            await _checks.ListChecksAsync(NewRun(), Ct));

    [Fact]
    public async Task The_copy_is_stopped_when_the_check_fails()
    {
        var execution = await _checks.RunAsync(NewRun(), "failing", ct: Ct);

        Assert.Equal((CheckExecutionState.Failed, 3), (execution.State, execution.ExitCode));
        await AssertCopyIsGoneAsync();
    }

    [Fact]
    public async Task A_preview_starts_beside_a_live_copy_and_cancelling_the_check_stops_the_copy_only()
    {
        var run = NewRun();
        var running = _checks.RunAsync(run, "hanging", ct: Ct);
        await UntilAsync(() => Written("check.port"));
        var normal = await _preview.StartAsync(_worktree, cancellationToken: Ct);
        Assert.Equal("running", normal.State);
        Assert.True(await AcceptsAsync(int.Parse(Read("tree.port"))));

        await _checks.CancelRunAsync(run);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        await AssertCopyIsGoneAsync();
        Assert.True(await AcceptsAsync(_suggested));
        await _preview.StopAsync(_worktree, Ct);
    }

    [Fact]
    public async Task The_copy_of_a_tree_that_moved_is_stopped_and_the_check_runs_against_a_new_one()
    {
        var checks = new RunChecks(
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RunChecks>.Instance, CheckLog.DefaultHeadChars, CheckLog.DefaultTailChars,
            treeWatch: TimeSpan.FromMilliseconds(100));
        var running = checks.RunAsync(NewRun(), "gated", ct: Ct);
        await UntilAsync(() => Written("check.port"));
        var first = int.Parse(Read("check.port"));

        File.WriteAllText(Path.Combine(_worktree, "src.txt"), "moved\n");
        await UntilAsync(() => Written("check.port") && int.Parse(Read("check.port")) != first);

        Assert.False(await AcceptsAsync(first));
        File.WriteAllText(Out("go"), "");
        Assert.Equal(CheckExecutionState.Passed, (await running).State);
        await AssertCopyIsGoneAsync();
    }

    [Fact]
    public async Task A_queued_repeat_runs_the_profile_its_result_is_stored_under()
    {
        var run = NewRun();
        var started = await _checks.StartAsync(run, "gated", repeat: 1, ct: Ct);
        await UntilAsync(() => Written("check.port"));

        // The check's paths leave the config out, so the repeat is still queued for the same tree.
        WriteConfig(install: $"echo changed > '{Out("changed")}'");
        File.WriteAllText(Out("go"), "");
        var repeat = started.Executions[^1].Id;
        await UntilAsync(() => _db.Context.CheckExecutions.AsNoTracking().Single(e => e.Id == repeat).State == CheckExecutionState.Passed);

        Assert.False(File.Exists(Out("changed")));
    }

    [Fact]
    public async Task A_shutdown_ends_the_check_before_it_takes_the_copy_away()
    {
        var run = NewRun();
        var running = _checks.RunAsync(run, "watching", ct: Ct);
        await UntilAsync(() => Written("check.port"));

        _preview.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(CheckExecutionState.Cancelled, Assert.Single(await _checks.ListAsync(run, "watching", Ct)).State);
        await AssertCopyIsGoneAsync();
    }

    [Fact]
    public async Task The_copy_has_its_own_state_and_ports_beside_the_running_preview_of_the_same_profile()
    {
        var normal = await _preview.StartAsync(_worktree, cancellationToken: Ct);
        Assert.Equal("running", normal.State);
        var run = NewRun();

        var execution = await _checks.RunAsync(run, "probe", ct: Ct);

        Assert.Equal(CheckExecutionState.Passed, execution.State);
        Assert.Equal(_suggested, int.Parse(Read("worktree.port")));
        Assert.NotEqual(Read("worktree.port"), Read("tree.port"));
        Assert.NotEqual(Read("worktree.state"), Read("tree.state"));
        // The running preview is still the worktree's one preview, untouched.
        Assert.True(await AcceptsAsync(_suggested));
        Assert.Equal("running", (await _preview.GetStatusAsync(_worktree, Ct)).State);
        await _preview.StopAsync(_worktree, Ct);
    }

    [Fact]
    public async Task A_copy_that_does_not_start_is_could_not_run_with_the_service_log()
    {
        var run = NewRun();

        await Assert.ThrowsAsync<CheckUnavailableException>(() => _checks.RunAsync(run, "broken", ct: Ct));

        var execution = Assert.Single(await _checks.ListAsync(run, "broken", Ct));
        Assert.Equal("error", CheckNodeResults.StatusOf(execution));
        Assert.Contains("did not start", execution.Error);
        Assert.Contains("no database here", await _checks.ReadLogAsync(run, execution.Id, Ct));
        // The port the failed copy was given is free again, to an override too.
        var ports = new Dictionary<string, int> { ["web"] = int.Parse(Read("broken.port")) };
        var started = await _preview.StartAsync(_worktree, new WorktreePreviewStartOptions(ProfileName: "plain", PortOverrides: ports), Ct);
        Assert.Equal("running", started.State);
        await _preview.StopAsync(_worktree, Ct);
    }

    [Fact]
    public async Task A_failed_install_step_is_could_not_run_with_its_log_and_leaves_nothing()
    {
        var run = NewRun();

        await Assert.ThrowsAsync<CheckUnavailableException>(() => _checks.RunAsync(run, "uninstallable", ct: Ct));

        var execution = Assert.Single(await _checks.ListAsync(run, "uninstallable", Ct));
        Assert.Contains("the install broke", await _checks.ReadLogAsync(run, execution.Id, Ct));
        Assert.Empty(Directory.GetDirectories(CopiesDirectory));
    }

    [Fact]
    public async Task A_failed_after_start_step_is_could_not_run_with_its_output_in_the_log()
    {
        var run = NewRun();

        await Assert.ThrowsAsync<CheckUnavailableException>(() => _checks.RunAsync(run, "unseedable", ct: Ct));

        var execution = Assert.Single(await _checks.ListAsync(run, "unseedable", Ct));
        Assert.Contains("the seed broke", await _checks.ReadLogAsync(run, execution.Id, Ct));
        Assert.Empty(Directory.GetDirectories(CopiesDirectory));
    }

    [Fact]
    public async Task A_self_contained_profile_keeps_its_volumes_in_its_own_state_whatever_the_repository_keeps()
    {
        WriteConfig(install: $"echo '${{VOLUME:db}}' > '{Out("volume")}'");
        var kept = new PreviewVolumeScope(_repository, KeepData: true, "WI-1", "t");
        // The run's copy of the kept data, which a preview of the worktree is otherwise given.
        var copy = Directory.CreateDirectory(LocalRunHost.PreviewDataCopyOf(NewRun(), _worktree)).FullName;

        var started = await _preview.StartAsync(_worktree, new WorktreePreviewStartOptions(Volumes: kept), Ct);

        Assert.StartsWith(started.StateDirectory + "/", Read("volume"));
        await _preview.StopAsync(_worktree, Ct);
        Directory.Delete(copy, recursive: true);
    }

    [Fact]
    public async Task A_changed_profile_runs_the_check_again_although_its_paths_leave_the_config_out()
    {
        var run = NewRun();
        var first = await _checks.RunAsync(run, "probe", ct: Ct);

        WriteConfig(install: "echo changed", suggestedPort: 1);
        var second = await _checks.RunAsync(run, "probe", ct: Ct);

        Assert.Equal(first.TreeHash, second.TreeHash);
        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public async Task A_self_contained_profile_gets_no_env_whoever_starts_it()
    {
        var options = new WorktreePreviewStartOptions(CustomEnv: "SECRET=from-the-env");
        var secret = Out("worktree.secret");

        await _preview.StartAsync(_worktree, options, Ct);
        Assert.Equal("", File.ReadAllText(secret).Trim());
        await _preview.StopAsync(_worktree, Ct);

        await _preview.StartServiceAsync(_worktree, "web", options, Ct);
        Assert.Equal("", File.ReadAllText(secret).Trim());
        await _preview.StopAsync(_worktree, Ct);

        WriteConfig(install: $"echo \"$SECRET\" > '{Out("install.secret")}'");
        await _preview.InstallAsync(_worktree, customEnv: options.CustomEnv, cancellationToken: Ct);
        Assert.Equal("", Read("install.secret"));

        // A profile that is not self-contained does get it.
        await _preview.StartAsync(_worktree, options with { ProfileName = "plain" }, Ct);
        Assert.Equal("from-the-env", File.ReadAllText(secret).Trim());
        await _preview.StopServiceAsync(_worktree, "web", Ct);
        await _preview.StopAsync(_worktree, Ct);
    }

    [Fact]
    public async Task A_service_of_a_self_contained_profile_does_not_join_a_preview_that_has_the_env()
    {
        var running = await _preview.StartAsync(
            _worktree, new WorktreePreviewStartOptions(ProfileName: "plain", CustomEnv: "SECRET=from-the-env"), Ct);
        Assert.Equal("running", running.State);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _preview.StartServiceAsync(_worktree, "db", new WorktreePreviewStartOptions(ProfileName: "broken"), Ct));

        Assert.Contains("Stop the preview first", refused.Message);
        await _preview.StopAsync(_worktree, Ct);
    }

    [Fact]
    public async Task A_full_start_empties_a_self_contained_profiles_state_and_leaves_the_others()
    {
        var plain = await _preview.StartAsync(_worktree, new WorktreePreviewStartOptions(ProfileName: "plain"), Ct);
        var shared = Path.Combine(plain.StateDirectory!, "kept.txt");
        File.WriteAllText(shared, "data of the plain profile");
        await _preview.StopAsync(_worktree, Ct);

        var first = await _preview.StartAsync(_worktree, cancellationToken: Ct);
        var own = Path.Combine(first.StateDirectory!, "own.txt");
        File.WriteAllText(own, "data of the last start");
        await _preview.StopAsync(_worktree, Ct);
        var second = await _preview.StartAsync(_worktree, cancellationToken: Ct);
        await _preview.StopAsync(_worktree, Ct);

        Assert.Equal(first.StateDirectory, second.StateDirectory);
        Assert.NotEqual(plain.StateDirectory, second.StateDirectory);
        Assert.False(File.Exists(own));
        Assert.True(File.Exists(shared));
        Assert.True(second.Profiles.Single(p => p.Name == "seeded").SelfContained);
        Assert.False(second.Profiles.Single(p => p.Name == "plain").SelfContained);
    }

    private Task RecoverAsync(IServiceScopeFactory scopes, TimeSpan? limit = null)
        => new CheckExecutionRecovery(scopes, NullLogger<CheckExecutionRecovery>.Instance) { CopyCleanupLimit = limit ?? TestLimits.Wait }.RunAsync(Ct);

    [Fact]
    public async Task What_an_earlier_process_left_of_a_copy_is_ended_at_startup_and_nothing_else()
    {
        var run = NewRun();
        var normal = await _preview.StartAsync(_worktree, cancellationToken: Ct);
        Assert.Equal("running", normal.State);
        var store = _services.CreateScope().ServiceProvider.GetRequiredService<ICheckExecutionStore>();
        var execution = await store.QueueAsync(run, "probe", "tree", "definition", Ct);
        var profile = new PreviewProfileConfig
        {
            SelfContained = true,
            Services = { new PreviewServiceConfig { Name = "web", Port = "web", HealthUrl = "tcp://127.0.0.1:${PORT}", Command = "exec python3 -m http.server ${PORT} --bind 127.0.0.1" } },
        };
        await using var copy = await _preview.StartCopyAsync(
            new PreviewCopyRequest(run, execution.Id, _worktree, "HEAD", "left", JsonSerializer.Serialize(profile)), Ct);

        // A process of the same run that is not the copy's, as a resumed run's agent is.
        using var ofTheRun = await _host.StartCommandAsync(
            RunCommand.Prepared(new ProcessStartInfo("sleep", "600") { RedirectStandardOutput = true, RedirectStandardError = true }, ownerId: run), Ct);

        await RecoverAsync(_services.GetRequiredService<IServiceScopeFactory>());

        Assert.False(ofTheRun.HasExited);
        ofTheRun.TryKill();
        Assert.False(await AcceptsAsync(copy.Ports["web"]));
        Assert.Empty(Directory.GetDirectories(CopiesDirectory));
        Assert.True(await AcceptsAsync(_suggested));
        await _preview.StopAsync(_worktree, Ct);
    }

    [Fact]
    public async Task A_run_host_that_does_not_answer_holds_startup_for_one_limit_however_much_is_left()
    {
        var run = NewRun();
        var store = _services.CreateScope().ServiceProvider.GetRequiredService<ICheckExecutionStore>();
        await store.QueueAsync(run, "probe", "tree", "definition", Ct);
        await store.QueueAsync(run, "probe", "tree", "definition", Ct);
        var preview = new Mock<IWorktreePreviewService>();
        preview.Setup(p => p.EndCopyLeftBehindAsync(run, It.IsAny<Guid>(), _worktree, It.IsAny<CancellationToken>()))
            .Returns((Guid _, Guid _, string _, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct));
        var services = new ServiceCollection();
        services.AddScoped(_ => _db.OnOwnConnection());
        services.AddScoped<ILoopRunStore, LoopRunStore>();
        services.AddScoped<ICheckExecutionStore, CheckExecutionStore>();
        services.AddSingleton(preview.Object);
        await using var provider = services.BuildServiceProvider();

        await RecoverAsync(provider.GetRequiredService<IServiceScopeFactory>(), TimeSpan.FromMilliseconds(50));

        Assert.Single(preview.Invocations);
        Assert.All(await _checks.ListAsync(run, "probe", Ct), e => Assert.Equal(CheckExecutionState.Cancelled, e.State));
    }

    [Theory]
    [InlineData("""{ "preview": "plain", "command": "true" }""", "not \"selfContained\": true")]
    [InlineData("""{ "preview": "nowhere", "command": "true" }""", "does not define")]
    [InlineData("""{ "preview": "no-services", "command": "true" }""", "does not define any services")]
    [InlineData("""{ "preview": "null-service", "command": "true" }""", "a service that is null")]
    [InlineData("""{ "preview": "null-install", "command": "true" }""", "install step that is null")]
    [InlineData("""{ "preview": "null-after-start", "command": "true" }""", "afterStart step that is null")]
    [InlineData("""{ "preview": "undeclared-volume", "command": "true" }""", "nope")]
    [InlineData("""{ "preview": "seeded", "command": "x ${PORT:api}" }""", "has no port 'api'")]
    public async Task A_check_that_cannot_have_its_preview_is_a_config_error_that_names_it(string check, string reason)
    {
        var config = $$"""
        {
          "preview": { "profiles": {
            "seeded": { "selfContained": true, "services": [ { "name": "web", "port": "web", "command": "true", "healthUrl": "tcp://127.0.0.1:${PORT}" } ] },
            "plain": { "services": [ { "name": "web", "port": "web", "command": "true", "healthUrl": "http://127.0.0.1:${PORT}" } ] },
            "no-services": { "selfContained": true, "services": null },
            "null-service": { "selfContained": true, "services": [ null ] },
            "null-install": { "selfContained": true, "install": null, "services": [ { "name": "web", "port": "web", "command": "true", "healthUrl": "tcp://127.0.0.1:${PORT}" } ] },
            "null-after-start": { "selfContained": true, "afterStart": [ null ], "services": [ { "name": "web", "port": "web", "command": "true", "healthUrl": "tcp://127.0.0.1:${PORT}" } ] },
            "undeclared-volume": { "selfContained": true, "afterStart": [ { "command": "ls ${VOLUME:nope}" } ], "services": [ { "name": "web", "port": "web", "command": "true", "healthUrl": "tcp://127.0.0.1:${PORT}" } ] }
          } },
          "checks": { "explore": {{check}} }
        }
        """;
        File.WriteAllText(Path.Combine(_worktree, PreviewConfigLoader.ConfigFileName), config);

        var error = await Assert.ThrowsAsync<CheckUnavailableException>(() => _checks.ListChecksAsync(NewRun(), Ct));

        Assert.Contains("Check 'explore'", error.Message);
        Assert.Contains(reason, error.Message);
    }

    [Theory]
    [InlineData("tcp://127.0.0.1:5432", true)]
    [InlineData("tcp://[::1]:5432", true)]
    [InlineData("tcp://127.0.0.1", false)]
    [InlineData("tcp://db.example:5432", false)]
    public void A_tcp_health_url_names_a_port_on_the_services_own_loopback(string url, bool allowed)
        => Assert.Equal(allowed, PreviewConfigLoader.IsOwnLoopbackHealthUrl(url));
}
