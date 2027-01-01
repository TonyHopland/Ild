using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Implementations.PackageFeeds;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>Checks that run against a throwaway copy of a preview profile: a real git repository, preview service and processes.</summary>
public class PreviewCheckTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ild-preview-check-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _worktree;
    private readonly string _outside;
    private readonly TestDb _db = new();
    private readonly List<Guid> _runs = [];
    private readonly ServiceProvider _services;
    private readonly WorktreePreviewService _preview;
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
        services.AddSingleton(NoPackageFeeds.Resolver);
        services.AddSingleton<IProcessRunner, ProcessRunner>();
        PreviewHealthProbeClient.Configure(services.AddHttpClient(PreviewHealthProbeClient.Name));
        services.AddSingleton<IWorktreePreviewService>(sp => new WorktreePreviewService(
            sp.GetRequiredService<IHttpClientFactory>(), new ConfigurationBuilder().Build(), PreviewProxyBase.Disabled,
            NullLogger<WorktreePreviewService>.Instance, new PreviewDataClaims(), new LocalRunHost(sp.GetRequiredService<IProcessRunner>())));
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

    private void WriteConfig(string install = "true", int suggestedPort = 0)
    {
        var web = Web(suggestedPort > 0 ? suggestedPort : PreviewPorts.FindFreePort());
        var probe = $"curl -sf http://127.0.0.1:${{PORT:web}}/src.txt > '{Out("served")}' && echo ${{PORT:WEB}} > '{Out("check.port")}' && echo ${{UNSET:-shell}} ${{PORT:-3000}}";
        var config = new
        {
            preview = new
            {
                defaultProfile = "seeded",
                profiles = new Dictionary<string, object>
                {
                    ["seeded"] = new { selfContained = true, install = new[] { new { command = install } }, services = new[] { web } },
                    ["plain"] = new { services = new[] { web } },
                    ["broken"] = new
                    {
                        selfContained = true,
                        services = new[] { new { name = "db", port = "db", healthUrl = "tcp://127.0.0.1:${PORT}", command = "echo no database here; exit 7" } },
                    },
                },
            },
            checks = new Dictionary<string, object>
            {
                ["probe"] = new { command = probe, preview = "seeded", paths = new[] { "src.txt" } },
                ["failing"] = new { command = $"echo ${{PORT:web}} > '{Out("check.port")}'; exit 3", preview = "seeded" },
                ["hanging"] = new { command = $"echo ${{PORT:web}} > '{Out("check.port")}'; exec sleep 600", preview = "seeded" },
                ["broken"] = new { command = "true", preview = "broken", onDemand = true },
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
            [new DefinedCheck("probe"), new DefinedCheck("failing"), new DefinedCheck("hanging"), new DefinedCheck("broken", OnDemand: true)],
            await _checks.ListChecksAsync(NewRun(), Ct));

    [Fact]
    public async Task The_copy_is_stopped_when_the_check_fails()
    {
        var execution = await _checks.RunAsync(NewRun(), "failing", ct: Ct);

        Assert.Equal((CheckExecutionState.Failed, 3), (execution.State, execution.ExitCode));
        await AssertCopyIsGoneAsync();
    }

    [Fact]
    public async Task The_copy_is_stopped_when_the_check_is_cancelled()
    {
        var run = NewRun();
        var running = _checks.RunAsync(run, "hanging", ct: Ct);
        var clock = Stopwatch.StartNew();
        while (!File.Exists(Out("check.port")) && clock.Elapsed < TestLimits.Wait)
            await Task.Delay(20, Ct);

        await _checks.CancelRunAsync(run);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        await AssertCopyIsGoneAsync();
    }

    [Fact]
    public async Task The_copy_has_its_own_state_and_ports_beside_the_running_preview_of_the_same_profile()
    {
        var suggested = PreviewPorts.FindFreePort();
        WriteConfig(suggestedPort: suggested);
        var normal = await _preview.StartAsync(_worktree, cancellationToken: Ct);
        Assert.Equal("running", normal.State);
        var run = NewRun();

        var execution = await _checks.RunAsync(run, "probe", ct: Ct);

        Assert.Equal(CheckExecutionState.Passed, execution.State);
        Assert.Equal(suggested, int.Parse(Read("worktree.port")));
        Assert.NotEqual(Read("worktree.port"), Read("tree.port"));
        Assert.NotEqual(Read("worktree.state"), Read("tree.state"));
        // The running preview is still the worktree's one preview, untouched.
        Assert.True(await AcceptsAsync(suggested));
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

        // A profile that is not self-contained does get it, and a self-contained service cannot join its runtime.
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

    [Fact]
    public async Task What_an_earlier_process_left_of_a_copy_is_removed_at_startup()
    {
        var run = NewRun();
        var store = _services.CreateScope().ServiceProvider.GetRequiredService<ICheckExecutionStore>();
        await store.QueueAsync(run, "probe", "tree", "definition", Ct);
        var left = Directory.CreateDirectory(Path.Combine(PreviewPaths.StateDirectoryOf(_worktree), "checks", "left")).FullName;

        await new CheckExecutionRecovery(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<CheckExecutionRecovery>.Instance)
            .StartAsync(Ct);

        Assert.False(Directory.Exists(left));
    }

    [Theory]
    [InlineData("""{ "preview": "plain", "command": "true" }""", "not \"selfContained\": true")]
    [InlineData("""{ "preview": "nowhere", "command": "true" }""", "does not define")]
    [InlineData("""{ "preview": "seeded", "command": "x ${PORT:api}" }""", "has no port 'api'")]
    public async Task A_check_that_cannot_have_its_preview_is_a_config_error_that_names_it(string check, string reason)
    {
        var config = $$"""
        {
          "preview": { "profiles": {
            "seeded": { "selfContained": true, "services": [ { "name": "web", "port": "web", "command": "true", "healthUrl": "tcp://127.0.0.1:${PORT}" } ] },
            "plain": { "services": [ { "name": "web", "port": "web", "command": "true", "healthUrl": "http://127.0.0.1:${PORT}" } ] }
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
