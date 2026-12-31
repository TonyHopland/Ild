using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Core.Services.RunHosts.Tools;
using ILD.Data.Enums;
using ILD.Tests.Fakes;
using Microsoft.Extensions.Logging;
using Moq;

namespace ILD.Tests;

public sealed class ToolchainStoreTests
{
    private const string AgentNodeLine = """{"kind":"agentnode","spec":"node@24","version":"24.22.2","path":["/opt/ild-tools/mise/installs/node/24/bin"],"env":{}}""";
    private const string NodeLine = """{"kind":"tool","spec":"node@20","version":"20.19.1","path":["/opt/ild-toolchains/mise/installs/node/20.19.1/bin"],"env":{}}""";
    private const string ClaudeLine = """{"kind":"agent","key":"claude-code","version":"2.1.0","path":["/opt/ild-tools/agents/claude-code/2.1.0/wrap"]}""";
    private const string EmptiedZoneLine = """{"kind":"zone","path":"/opt/ild-repo-tools","bytes":1}""";

    private static readonly RunAgent Claude = new(ManagedAgentCatalog.ClaudeCode, "2.1.0");
    private static readonly ToolchainStoreSettings Defaults = new(Enabled: true, Refresh: TimeSpan.FromDays(7), MinReleaseAgeDays: 0, Unused: TimeSpan.FromDays(30));

    private readonly Engine _engine = new();
    private readonly ManualTimeProvider _clock = new();
    private readonly RecordingLogger _log = new();

    // Every command run in an installer, and what each is answered with.
    private readonly List<(ToolInstaller Installer, IReadOnlyList<string> Command)> _runs = [];
    private readonly List<string> _scripts = [];
    private Func<IReadOnlyList<string>, Task<RunHostOutput>> _answer = _ => Answer(AgentNodeLine, ClaudeLine);

    private static Task<RunHostOutput> Answer(params string[] lines) => Task.FromResult(new RunHostOutput(0, string.Join('\n', lines) + "\n", ""));

    private SavedToolSettings _saved = new();

    private ToolchainStore NewStore(ToolchainStoreSettings? settings = null, IStoreHoldings? holdings = null, IRetiredInstalls? retired = null)
        => new(_engine, settings ?? Defaults, (installer, command, script, _) =>
        {
            lock (_runs)
            {
                _runs.Add((installer, command));
                _scripts.Add(new StreamReader(script).ReadToEnd());
            }
            return _answer(command);
        }, _ => [], _clock, refusals: null, _log, retired: retired, holdings: holdings, savedSettings: _ => Task.FromResult(_saved));

    private static Task<RunToolEnvironment?> EnvironmentAsync(ToolchainStore store, params RunTool[] tools)
        => store.EnvironmentAsync("Run 1", new RunToolPlan(tools, tools.Select(t => t.ToString()).ToList()), [Claude], null, agentsZoneAlways: false, TestContext.Current.CancellationToken);

    private Task PruneAsync(ToolchainStore store)
        => store.PruneAsync(new HashSet<Guid>(), () => [], TestContext.Current.CancellationToken);

    [Fact]
    public async Task Warming_does_not_try_a_set_of_agents_that_failed_again_until_it_changes()
    {
        var store = NewStore();
        var agent = Claude;
        _answer = _ => Task.FromResult(new RunHostOutput(1, "", ""));
        Task WarmAsync() => store.WarmAsync(() => [agent], TestContext.Current.CancellationToken);

        await WarmAsync();
        await WarmAsync();
        Assert.Single(_runs);

        agent = Claude with { Version = "2.2.0" };
        await WarmAsync();
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task Warming_installs_nothing_when_runs_get_no_toolchains_from_the_store()
    {
        var store = NewStore(Defaults with { Enabled = false });

        await store.WarmAsync(() => [Claude], TestContext.Current.CancellationToken);

        Assert.Empty(_runs);
    }

    [Fact]
    public async Task What_is_saved_in_Settings_holds_at_the_next_use_without_a_restart()
    {
        var store = NewStore(Defaults with { Unused = null, MinReleaseAgeDays = 7 });
        await PruneAsync(store);
        Assert.Empty(_runs);

        _saved = new SavedToolSettings(UnusedDays: 5, LanguagesWaitDays: 3, ToolsWaitDays: 4);
        await PruneAsync(store);
        Assert.Contains("unused-days=5", _runs[0].Command);

        await EnvironmentAsync(store);
        Assert.Contains("ILD_TOOLS_MIN_RELEASE_AGE_DAYS=3", _runs[^1].Installer.Environment);

        // A listed tool has a wait of its own.
        await store.InstallUserToolAsync(
            new UserToolRequest(Guid.NewGuid(), "widget", UserToolKind.ByScript, null, "true", "", Installed: false, null), TestContext.Current.CancellationToken);
        Assert.Contains("ILD_TOOLS_MIN_RELEASE_AGE_DAYS=4", _runs[^1].Installer.Environment);

        // Unless a person asked for it.
        await store.InstallUserToolAsync(
            new UserToolRequest(Guid.NewGuid(), "widget", UserToolKind.ByScript, null, "true", "", Installed: true, "1.0", ByHand: true), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(_runs[^1].Installer.Environment, e => e.StartsWith("ILD_TOOLS_MIN_RELEASE_AGE_DAYS=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_a_zone_gave_is_given_again_without_an_installer()
    {
        var store = NewStore();
        _answer = _ => Answer(NodeLine, ClaudeLine);

        var first = await EnvironmentAsync(store, new RunTool("node", "20"));
        var second = await EnvironmentAsync(store, new RunTool("node", "20"));

        Assert.Equal(2, _runs.Count);
        Assert.Equal(first!.Path, second!.Path);
        Assert.Equal([RunToolZone.Agents, RunToolZone.Toolchains], second.Zones.Select(z => z.Zone).Order());
    }

    [Fact]
    public async Task Installations_run_one_at_a_time()
    {
        var store = NewStore();
        var first = new TaskCompletionSource<RunHostOutput>(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = _ => first.Task;

        var agents = store.AddAgentAsync("Run 1", Claude, TestContext.Current.CancellationToken);
        var newer = store.AddAgentAsync("Run 2", Claude with { Version = "2.2.0" }, TestContext.Current.CancellationToken);

        // The first installer has not ended, so the second is not yet made.
        Assert.Single(_runs);
        _answer = _ => Answer(AgentNodeLine, ClaudeLine);
        first.SetResult(await Answer(AgentNodeLine, ClaudeLine));
        await Task.WhenAll(agents, newer).WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        Assert.Equal(2, _runs.Count);
    }

    [Theory]
    [InlineData(true)]
    // Refresh and pruning both off: another ILD that shares the store may prune it.
    [InlineData(false)]
    public async Task A_zone_asked_for_again_after_a_day_is_installed_into_again(bool refreshAndPrune)
    {
        var store = NewStore(refreshAndPrune ? Defaults : Defaults with { Refresh = null, Unused = null });

        await EnvironmentAsync(store);
        _clock.Advance(TimeSpan.FromHours(23));
        await EnvironmentAsync(store);
        Assert.Single(_runs);

        _clock.Advance(TimeSpan.FromHours(2));
        await EnvironmentAsync(store);
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task A_zone_whose_dotnet_sdk_lacks_the_credential_provider_is_installed_into_again_after_minutes()
    {
        var store = NewStore();
        _answer = command => command.Contains("tool=dotnet@10")
            ? Answer("""{"kind":"tool","spec":"dotnet@10","version":"10.0.100","path":[],"env":{}}""")
            : Answer(AgentNodeLine, ClaudeLine);

        await EnvironmentAsync(store, new RunTool("dotnet", "10"));
        var first = _runs.Count;
        _clock.Advance(TimeSpan.FromMinutes(6));
        await EnvironmentAsync(store, new RunTool("dotnet", "10"));

        // The toolchain zone's installer runs again; the agents' zone, which lacks nothing, does not.
        Assert.Equal(first + 1, _runs.Count);
    }

    [Fact]
    public async Task A_listed_tool_that_lacks_the_provider_is_asked_for_as_such_and_the_installers_notes_are_logged()
    {
        var store = NewStore();
        _answer = _ => Task.FromResult(new RunHostOutput(RunToolStore.NothingNewer, "", "ild: the provider could not be had\n"));

        var result = await store.InstallUserToolAsync(
            new UserToolRequest(Guid.NewGuid(), "dotnet", UserToolKind.ByName, "dotnet@10", null, "", Installed: true, "10.0.100", LacksCredentialProvider: true),
            TestContext.Current.CancellationToken);

        Assert.Equal(UserToolOutcome.NothingNewer, result.Outcome);
        Assert.Contains("ILD_TOOL_LACKS_PROVIDER=1", _runs[^1].Installer.Environment);
        Assert.Contains(_log.Warnings, w => w.Contains("the provider could not be had", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refresh_that_fails_in_the_installer_is_logged_and_the_zone_still_gives_what_it_has()
    {
        var store = NewStore();
        _answer = async _ => (await Answer(AgentNodeLine, ClaudeLine)) with { StdErr = "ild: could not check what node@24 resolves to now; keeping 24.22.2\n" };

        var environment = await EnvironmentAsync(store);

        Assert.Contains("/opt/ild-tools/agents/claude-code/2.1.0/wrap", environment!.Path);
        Assert.Contains(_log.Warnings, w => w.Contains("could not check what node@24 resolves to now; keeping 24.22.2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refreshed_toolchain_is_logged_with_both_versions()
    {
        var store = NewStore();
        _answer = _ => Answer("""{"kind":"refreshed","spec":"node@24","from":"24.1.0","to":"24.2.0"}""", AgentNodeLine, ClaudeLine);

        await EnvironmentAsync(store);

        Assert.Contains(_log.At(LogLevel.Information), l => l.Contains("moved node@24 from 24.1.0 to 24.2.0; runs already started keep 24.1.0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_zone_that_is_not_yet_idle_is_left_with_its_volume()
    {
        _engine.RepositoryZones = [Guid.NewGuid()];
        _answer = _ => Answer();

        await PruneAsync(NewStore());

        Assert.Contains(_runs, r => r.Command.Contains("orphan"));
        Assert.Empty(_engine.Deleted);
    }

    [Fact]
    public async Task Pruning_is_off_with_the_setting_and_logs_what_it_removed_otherwise()
    {
        _answer = _ => Answer("""{"kind":"removed","path":"/opt/ild-toolchains/mise/installs/node/20.1.0","bytes":2097152}""");
        var off = NewStore(Defaults with { Unused = null });
        await PruneAsync(off);
        Assert.Empty(_runs);

        var on = NewStore();
        await PruneAsync(on);

        Assert.Contains(_log.At(LogLevel.Information), l => l.Contains("Removed /opt/ild-toolchains/mise/installs/node/20.1.0 from the toolchain store (2Mi)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_clean_up_by_hand_waits_for_a_prune_under_way()
    {
        var release = new TaskCompletionSource<RunHostOutput>(TaskCreationOptions.RunContinuationsAsynchronously);
        _answer = _ => release.Task;
        var store = NewStore();
        var daily = PruneAsync(store);

        var byHand = store.CleanUpAsync(TimeSpan.FromDays(2), new HashSet<Guid>(), () => [], TestContext.Current.CancellationToken);

        Assert.DoesNotContain(_runs, r => r.Command.Contains("unused-days=2"));
        release.SetResult(new RunHostOutput(0, "", "ild: a store is being installed into\n"));
        await daily;
        Assert.Equal(["a store is being installed into"], (await byHand).Problems);
        Assert.Contains(_runs, r => r.Command.Contains("unused-days=2"));
    }

    [Fact]
    public async Task An_engines_timeout_on_one_zone_keeps_what_was_freed_and_says_what_failed()
    {
        _engine.RepositoryZones = [Guid.NewGuid()];
        _answer = command => command.Contains("orphan")
            ? Task.FromException<RunHostOutput>(new TaskCanceledException("the engine did not answer"))
            : Answer("""{"kind":"removed","path":"/opt/ild-tools/old","bytes":1024}""");

        var outcome = await NewStore().CleanUpAsync(TimeSpan.FromDays(2), new HashSet<Guid>(), () => [], TestContext.Current.CancellationToken);

        Assert.True(outcome.FreedBytes > 0);
        Assert.Contains("the engine did not answer", Assert.Single(outcome.Problems));
    }

    [Fact]
    public async Task A_clean_up_names_what_it_removed_without_paths_or_ids()
    {
        var (live, other) = (Guid.NewGuid(), Guid.NewGuid());
        _engine.RepositoryZones = [live, Guid.NewGuid()];
        // Two repositories with the same specs have the same folder, each in a zone of its own.
        const string folder = "/opt/ild-repo-tools/0123456789abcdef";
        static HeldStore Saved(Guid repository, string version)
            => new($"repo/{repository:N}/0123456789abcdef", default, [new HeldItem("tool", "npm:prettier", version, $"{folder}/mise/installs/npm-prettier/3", null, true, 1)], 0, false);
        var holdings = new Holdings();
        await holdings.WriteAsync([Saved(other, "3.6.0"), Saved(live, "3.5.0")], [], TestContext.Current.CancellationToken);
        static string Line(string path) => $$"""{"kind":"removed","path":"{{path}}","bytes":1}""";
        _answer = command => command.Contains("orphan")
            ? Answer(Line("/opt/ild-repo-tools/54389fa862bf4653"))
            : command.Contains("folders") ? Answer(Line(folder))
            : Answer(
                Line("/opt/ild-toolchains/cache/mise"), Line("/opt/ild-toolchains/manifests/dotnet@10.json"),
                Line("/opt/ild-toolchains/mise/installs/dotnet/10.0.100"), Line("/opt/ild-toolchains/nuget-credprovider/2.0.5/10.0.100"),
                Line("/opt/ild-tools/agents/pi/1.11.0"));

        var outcome = await NewStore(holdings: holdings).CleanUpAsync(TimeSpan.FromDays(2), new HashSet<Guid> { live }, () => [], TestContext.Current.CancellationToken);

        Assert.Equal(
            ["dotnet 10.0.100", "NuGet credential provider", "Pi 1.11.0", "npm:prettier 3.5.0", "tools of a removed repository", "download caches"],
            outcome.RemovedNames);
    }

    [Fact]
    public async Task A_failure_deleting_an_emptied_zone_is_logged_and_the_pass_goes_on()
    {
        _engine.RepositoryZones = [Guid.NewGuid(), Guid.NewGuid()];
        _engine.DeleteFails = true;
        _answer = command => command.Contains("orphan") ? Answer(EmptiedZoneLine) : Answer();

        await PruneAsync(NewStore());

        Assert.Equal(2, _runs.Count(r => r.Command.Contains("orphan")));
        Assert.Equal(2, _log.Warnings.Count(w => w.Contains("Could not delete the toolchain store zone", StringComparison.Ordinal)));
    }

    private static string HeldLine(string dir, long? bytes) => $$"""{"kind":"held","dir":"{{dir}}","items":[{"type":"tool","name":"node","version":"1.0.0","path":"{{dir}}/node","asked":1,"named":true,"bytes":{{bytes?.ToString() ?? "null"}}}],"other":{{bytes?.ToString() ?? "null"}}}""";

    private const string HeldEnd = """{"kind":"held-end"}""";

    [Fact]
    public async Task Saving_what_the_store_holds_never_fails_the_install()
    {
        _answer = _ => Answer(AgentNodeLine, ClaudeLine, HeldLine("/opt/ild-tools", 1), HeldEnd);

        var environment = await EnvironmentAsync(NewStore(holdings: new Holdings { Fails = true }));

        Assert.NotNull(environment);
        Assert.Contains(_log.Warnings, w => w.Contains("Could not save what the toolchain store holds", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_an_install_did_not_measure_keeps_the_size_saved_before()
    {
        var holdings = new Holdings();
        var store = NewStore(holdings: holdings);
        var repository = Guid.NewGuid();
        RunTool[] tools = [new("npm:prettier", "3")];
        var folder = RunToolStore.RepositoryFolder(tools, ignoreScripts: false, []);
        Task InstallAsync() => store.EnvironmentAsync("Run 1", new RunToolPlan(tools, ["npm:prettier@3"]), [], repository, agentsZoneAlways: false, TestContext.Current.CancellationToken);
        _answer = _ => Answer(HeldLine(folder, 42), HeldEnd);
        await InstallAsync();
        Assert.Contains("ILD_TOOLS_HELD=1", _runs[^1].Installer.Environment);
        Assert.StartsWith("ILD_TOOLS_SIZED=''\n", _scripts[^1]);

        _clock.Advance(TimeSpan.FromDays(2));
        _answer = _ => Answer(HeldLine(folder, null), HeldEnd);
        await InstallAsync();

        // Told what has a size, the items and the caches, so that a run does not wait for them to be measured again.
        Assert.StartsWith($"ILD_TOOLS_SIZED='{folder}/node\n{folder}'\n", _scripts[^1]);
        var saved = Assert.Single(holdings.Saved);
        Assert.Equal($"repo/{repository:N}/{folder.Split('/')[^1]}", saved.Key);
        Assert.Equal((42, 42), (Assert.Single(saved.Value.Items).Bytes, saved.Value.OtherBytes));
    }

    [Fact]
    public async Task With_no_replaced_version_due_looking_for_one_starts_no_installer()
    {
        // Where removing one takes an installer (Kubernetes).
        _engine.ZonesAreOneMount = true;
        var retired = new Mock<IRetiredInstalls>();
        retired.Setup(r => r.RetiredBeforeAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        await NewStore(retired: retired.Object).RemoveRetiredInstallsAsync(TestContext.Current.CancellationToken);

        retired.VerifyAll();
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task An_installed_tool_with_no_saved_size_is_measured_once_when_the_worker_checks_it()
    {
        var holdings = new Holdings();
        var store = NewStore(Defaults with { Unused = null }, holdings: holdings);
        var tool = new RunUserTool("chrome", Guid.NewGuid(), "1", [], new Dictionary<string, string>());
        var dir = tool.Mount.MountPath;
        _answer = _ => Answer($$"""{"kind":"held","dir":"{{dir}}","items":[{"type":"usertool","name":"","version":"","path":"{{dir}}","bytes":9}],"other":0}""", HeldEnd);
        Task<bool> CheckAsync(bool measure) => store.CheckUserToolAsync(tool, TestContext.Current.CancellationToken, measure);

        // What a run asks measures nothing.
        Assert.True(await CheckAsync(measure: false));
        Assert.DoesNotContain("ILD_TOOLS_HELD=1", _runs[^1].Installer.Environment);

        Assert.True(await CheckAsync(measure: true));
        Assert.Contains("ILD_TOOLS_HELD=1", _runs[^1].Installer.Environment);
        Assert.Equal(9, Assert.Single(holdings.Saved[$"user/{tool.Install:N}"].Items).Bytes);

        Assert.True(await CheckAsync(measure: true));
        Assert.Equal(2, _runs.Count);
    }

    [Theory]
    // A volume for each zone (Docker, Podman), and one claim that holds them all (Kubernetes).
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_prune_saves_what_each_zone_holds_and_drops_the_zones_that_are_gone(bool oneMount)
    {
        Guid other = Guid.NewGuid(), gone = Guid.NewGuid();
        var holdings = new Holdings();
        holdings.Saved[$"repo/{gone:N}/aaaa"] = new HeldStore($"repo/{gone:N}/aaaa", _clock.GetUtcNow(), [], 0);
        _engine.ZonesAreOneMount = oneMount;
        _engine.RepositoryZones = [other];
        _answer = command => command.Contains("zones") ? Answer(HeldLine($"/opt/ild-repo-tools/{other:N}/bbbb", 7), HeldEnd)
            : command.Contains("orphan") ? Answer(HeldLine("/opt/ild-repo-tools/bbbb", 7), HeldEnd)
            : Answer(HeldEnd);

        await PruneAsync(NewStore(holdings: holdings));

        Assert.Equal([$"repo/{other:N}/bbbb"], holdings.Saved.Keys.Where(k => k.StartsWith("repo/", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(1, 500, true)]
    [InlineData(1, 501, false)]
    [InlineData(201, 1, false)]
    public void A_list_cut_to_its_bounds_is_not_complete_and_says_where(int stores, int items, bool complete)
    {
        var line = $$"""{"kind":"held","dir":"/d","items":[{{string.Join(',', Enumerable.Repeat("{}", items))}}]}""";

        var held = RunToolStore.ParseHeld(string.Join('\n', Enumerable.Repeat(line, stores).Append(HeldEnd)));

        Assert.Equal(complete, held.Complete);
        Assert.Equal(!complete, held.Stores.Any(s => s.Cut));
    }

    private sealed class Holdings : IStoreHoldings
    {
        public Dictionary<string, HeldStore> Saved { get; } = [];
        public bool Fails { get; init; }

        public Task<IReadOnlyList<HeldStore>> ReadAsync(CancellationToken ct)
            => Fails ? throw new InvalidOperationException("no database") : Task.FromResult<IReadOnlyList<HeldStore>>([.. Saved.Values]);

        public Task WriteAsync(IReadOnlyList<HeldStore> save, IReadOnlyList<string> remove, CancellationToken ct)
        {
            foreach (var store in save) Saved[store.Key] = store;
            foreach (var key in remove) Saved.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed class Engine : IToolchainStoreEngine
    {
        public bool ZonesAreOneMount { get; set; }
        public IReadOnlyList<Guid> RepositoryZones { get; set; } = [];
        public List<Guid> Deleted { get; } = [];
        public bool DeleteFails { get; set; }

        public Task StartInstallerAsync(string name, Guid id, ToolInstaller installer, CancellationToken ct) => throw new NotSupportedException();
        public string ZoneName(RunToolMount zone) => zone.Zone.ToString();
        public Task<IReadOnlyList<string>> ActivePathsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<Guid>> ListZonesAsync(RunToolZone zone, CancellationToken ct) => Task.FromResult(RepositoryZones);

        public Task DeleteZoneAsync(RunToolMount zone, CancellationToken ct)
        {
            if (DeleteFails) throw new InvalidOperationException("in use");
            Deleted.Add(zone.Id);
            return Task.CompletedTask;
        }
    }
}
