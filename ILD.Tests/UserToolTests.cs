using System.Text.Json;
using ILD.Api.Controllers;
using ILD.Data;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Local;
using ILD.Core.Services.RunHosts.Tools;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Microsoft.AspNetCore.Mvc;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Core.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Tests;

/// <summary>The list of tools in Settings: what its API takes, and what the worker records of each install.</summary>
public sealed class UserToolTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly ManualTimeProvider _time = new();
    private readonly StubHost _host = new();
    private readonly ServiceProvider _services;
    private readonly UserToolStore _store;
    private readonly UserToolWorker _worker;
    private readonly StoreToolsController _controller;

    public UserToolTests()
    {
        _store = new UserToolStore(_db.Context);
        _services = new ServiceCollection().AddSingleton<IUserToolStore>(_store).BuildServiceProvider();
        var signal = new UserToolSignal();
        _worker = new UserToolWorker(_host, _services.GetRequiredService<IServiceScopeFactory>(), signal, _time, NullLogger<UserToolWorker>.Instance);
        var local = new LocalRunHost(new ProcessRunner(), _services);
        _controller = NewController(_db.Context, signal, RunHostSelection.For(local));
    }

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
    }

    private StoreToolsController NewController(AppDbContext context, UserToolSignal signal, RunHostSelection runHost)
        => new(new UserToolStore(context), signal, runHost, new StoreHoldingStore(context), _db.Providers, _time,
            new StoreCleanUp(runHost.Sweep, _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()), _time, CancellationToken.None),
            new ToolSettings(_host.Environment, new AgentUpdateOptions(), _ => null), _db.Settings);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class StubHost : IUserToolHost
    {
        public bool Enabled => true;
        public ToolchainStoreSettings Environment { get; } = new(true, TimeSpan.FromDays(1), 7, TimeSpan.FromDays(14));
        public SavedToolSettings Saved { get; set; } = new();
        public Task<TimeSpan?> RefreshAsync(CancellationToken ct) => Task.FromResult(Environment.ListedToolsRefresh(Saved));
        public List<UserToolRequest> Asked { get; } = [];
        public Func<UserToolRequest, Task<UserToolResult>> Answer { get; set; } = r => Task.FromResult(Installed(r, "1.0"));
        public bool Holds { get; set; } = true;

        public static UserToolResult Installed(UserToolRequest request, string version)
            => new(UserToolOutcome.Installed, new RunUserTool(request.Name, Guid.NewGuid(), version, ["/bin"], new Dictionary<string, string>()));

        public Task<UserToolResult> InstallAsync(UserToolRequest request, CancellationToken ct)
        {
            Asked.Add(request);
            return Answer(request);
        }

        public Task<bool> CheckAsync(RunUserTool tool, CancellationToken ct) => Task.FromResult(Holds);
    }

    private async Task<UserTool> AddAsync(string spec = "terraform")
    {
        Assert.IsType<CreatedAtActionResult>(await _controller.Create(new() { Kind = UserToolKind.ByName, Spec = spec }, Ct));
        return Assert.Single(await _store.GetAllAsync(Ct));
    }

    private async Task<UserTool> StoredAsync() => Assert.Single(await _store.GetAllAsync(Ct));

    private async Task<JsonElement> ShownAsync()
    {
        var context = _db.Fresh();
        var result = Assert.IsType<OkObjectResult>(await NewController(context, new UserToolSignal(), RunHostSelection.For(new LocalRunHost(new ProcessRunner(), _services))).GetAll(Ct));
        return JsonSerializer.SerializeToElement(result.Value, JsonSerializerOptions.Web);
    }

    [Fact]
    public async Task Nothing_read_yet_shows_no_time_and_empty_groups()
    {
        var shown = await ShownAsync();

        Assert.Equal(JsonValueKind.Null, shown.GetProperty("readAt").ValueKind);
        Assert.Equal(0, shown.GetProperty("languages").GetArrayLength() + shown.GetProperty("repositoryTools").GetArrayLength() + shown.GetProperty("agents").GetArrayLength());
    }

    [Fact]
    public async Task What_was_saved_is_shown_in_its_groups_after_a_restart_with_when_each_row_goes()
    {
        var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "git", Url = "https://git.example.com" };
        var widgets = new Repository { Id = Guid.NewGuid(), Name = "widgets", RemoteProviderId = provider.Id, CloneUrl = "https://git.example.com/a/widgets.git" };
        _db.Context.AddRange(provider, widgets);
        await _db.Context.SaveChangesAsync(Ct);
        var tool = await AddAsync();
        await _worker.PassAsync(Ct);
        var install = (await StoredAsync()).InstallId!.Value;

        var now = _time.GetUtcNow();
        HeldItem Item(string type, string name, string version, long? bytes, double daysAgo = 0, bool named = true)
            => new(type, name, version, $"/{name}/{version}", now - TimeSpan.FromDays(daysAgo), named, bytes);
        var elsewhere = Guid.NewGuid();
        var replaced = Guid.NewGuid();
        await _store.RetireAsync(replaced, "terraform", Ct);
        var saved = new SavedStoreHoldings(new ServiceCollection().AddSingleton<IStoreHoldingStore>(new StoreHoldingStore(_db.Context)).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
        await saved.WriteAsync(
        [
            new HeldStore("toolchains", now - TimeSpan.FromHours(3), [Item("tool", "node", "24.1.0", 100), Item("tool", "node", "24.0.0", 10, 5, named: false)], 1),
            new HeldStore("agents", now, [Item("agent", "claude-code", "2.1.0", 200), Item("agent", "agy", "1.0.0-linux_arm64", 20, 3), Item("tool", "node", "24.2.0", 50)], 0),
            new HeldStore($"repo/{widgets.Id:N}/new", now, [Item("tool", "npm:prettier", "3.6.0", 5)], 0),
            new HeldStore($"repo/{widgets.Id:N}/old", now, [Item("tool", "npm:prettier", "3.0.0", null, 2)], 0),
            new HeldStore($"repo/{elsewhere:N}/x", now, [Item("tool", "cargo:just", "1.0.0", 2)], 0),
            new HeldStore($"repo/{elsewhere:N}/y", now, [Item("tool", "cargo:just", "0.9.0", 0, 10)], 0),
            new HeldStore($"user/{install:N}", now - TimeSpan.FromDays(21), [Item("usertool", "", "", 1000)], 0),
            new HeldStore($"user/{replaced:N}", now, [Item("usertool", "", "", 300)], 0),
        ], [], Ct);

        var shown = await ShownAsync();

        Assert.Equal(14, shown.GetProperty("settings").GetProperty("unusedDays").GetInt32());
        string[] Rows(string group) => [.. shown.GetProperty(group).EnumerateArray().Select(i =>
            $"{i.GetProperty("name").GetString()} {i.GetProperty("version").GetString()} {i.GetProperty("repository").GetString() ?? "-"} {(i.GetProperty("replaced").GetBoolean() ? "replaced" : "used")} "
            // Days from now until the daily clean-up removes it, and until one started by hand does.
            + $"{Days(i, "removedAt")}/{Days(i, "cleanUpFrom")}")];
        double Days(JsonElement row, string time) => (row.GetProperty(time).GetDateTimeOffset() - now).TotalDays;
        // Named: the unused period from its last use. Named by nothing, or an agent: two days. A repository ILD lacks: from the zone's newest use.
        Assert.Equal(["node 24.1.0 - used 14/2", "node 24.0.0 - replaced -3/-3"], Rows("languages"));
        Assert.Equal(["Antigravity CLI 1.0.0 - replaced -1/-1", "Claude Code 2.1.0 - used 2/2", "Node (runs the agents) 24.2.0 - used 14/2"], Rows("agents"));
        Assert.Equal(["cargo:just 1.0.0 - used 14/2", "cargo:just 0.9.0 - replaced 14/2", "npm:prettier 3.6.0 widgets used 14/2", "npm:prettier 3.0.0 widgets replaced 12/0"], Rows("repositoryTools"));
        // Without a last use: a version no manifest names has only its folder's date.
        Assert.Equal(JsonValueKind.Null, shown.GetProperty("languages")[1].GetProperty("askedAt").ValueKind);
        Assert.Equal(1000, shown.GetProperty("tools")[0].GetProperty("bytes").GetInt64());
        var older = shown.GetProperty("tools")[0].GetProperty("older");
        Assert.Equal((1, 300), (older.GetProperty("count").GetInt32(), older.GetProperty("bytes").GetInt64()));
        Assert.Equal(1688, shown.GetProperty("totalBytes").GetInt64());
        Assert.True(shown.GetProperty("totalIncomplete").GetBoolean());
        Assert.Equal(now - TimeSpan.FromHours(3), shown.GetProperty("readAt").GetDateTimeOffset());

        await _db.Settings.UpsertAsync(AppSettingKeys.ToolsUnusedDays, "0", Ct);
        var never = (await ShownAsync()).GetProperty("repositoryTools")[3];
        Assert.Equal((JsonValueKind.Null, now), (never.GetProperty("removedAt").ValueKind, never.GetProperty("cleanUpFrom").GetDateTimeOffset()));
    }

    [Theory]
    [InlineData("npm:@example/cli@2", "npm-example-cli")]
    [InlineData("android-sdk", "android-sdk")]
    public async Task A_tool_listed_by_name_is_named_by_its_spec(string spec, string name)
        => Assert.Equal(name, (await AddAsync(spec)).Name);

    [Theory]
    [InlineData(UserToolKind.ByName, null, "rm -rf /", null)]
    [InlineData(UserToolKind.ByScript, "../x", null, "bin")]
    [InlineData(UserToolKind.ByScript, "x", null, "../bin")]
    public async Task An_entry_that_would_leave_its_own_folder_is_refused(UserToolKind kind, string? name, string? spec, string? bin)
    {
        var result = await _controller.Create(new() { Kind = kind, Name = name, Spec = spec, Script = "true", BinFolder = bin }, Ct);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(await _store.GetAllAsync(Ct));
    }

    [Fact]
    public async Task The_installed_version_stays_in_use_through_a_failed_update_and_a_look_that_finds_nothing_newer()
    {
        await AddAsync();
        await _worker.PassAsync(Ct);
        var installed = await StoredAsync();
        Assert.Equal((UserToolState.Installed, "1.0"), (installed.State, installed.Version));

        // Looked at again a day later, and not before.
        _host.Answer = _ => Task.FromResult(new UserToolResult(UserToolOutcome.Failed, Error: "no route", Log: "log"));
        await _worker.PassAsync(Ct);
        Assert.Single(_host.Asked);
        _time.Advance(TimeSpan.FromDays(1));
        await _worker.PassAsync(Ct);

        var failed = await StoredAsync();
        Assert.Equal((UserToolState.Failed, "no route", installed.InstallId), (failed.State, failed.Error, failed.InstallId));
        Assert.True(_host.Asked[^1].Installed);
        Assert.False(_host.Asked[^1].ByHand);

        _host.Answer = _ => Task.FromResult(new UserToolResult(UserToolOutcome.NothingNewer));
        await _controller.Install(failed.Id, Ct);
        await _worker.PassAsync(Ct);
        Assert.True(_host.Asked[^1].ByHand);

        var same = await StoredAsync();
        Assert.Equal((UserToolState.Installed, null, installed.InstallId), (same.State, same.Error, same.InstallId));
        var view = Assert.Single(await UserToolWorker.InstalledAsync(_services.GetRequiredService<IServiceScopeFactory>(), Ct));
        Assert.Equal(installed.InstallId, view.Install);
    }

    [Fact]
    public async Task With_automatic_updates_off_a_newer_version_is_looked_for_only_when_asked()
    {
        var tool = await AddAsync();
        await _worker.PassAsync(Ct);
        _host.Saved = new SavedToolSettings(ToolsAutoUpdate: false);
        _time.Advance(TimeSpan.FromDays(30));

        await _worker.PassAsync(Ct);
        Assert.Single(_host.Asked);

        await _controller.Install(tool.Id, Ct);
        await _worker.PassAsync(Ct);
        Assert.Equal(2, _host.Asked.Count);
    }

    [Theory]
    [InlineData("dotnet@10", "10.0.100", "/opt/dotnet/bin", true)]
    [InlineData("dotnet@10", "10.0.100", "/opt/nuget-credprovider/2.0.5/10.0.100", false)]
    [InlineData("dotnet@8", "8.0.404", "/opt/dotnet/bin", false)]
    public async Task Update_now_says_when_a_listed_dotnet_sdk_still_waits_for_its_credential_provider(string spec, string version, string path, bool lacks)
    {
        var tool = await AddAsync(spec);
        _host.Answer = r => Task.FromResult(new UserToolResult(UserToolOutcome.Installed,
            new RunUserTool(r.Name, Guid.NewGuid(), version, [path], new Dictionary<string, string>())));
        await _worker.PassAsync(Ct);
        await _controller.Install(tool.Id, Ct);
        await _worker.PassAsync(Ct);

        Assert.Equal(lacks, _host.Asked[^1].LacksCredentialProvider);
    }

    [Fact]
    public async Task An_edit_while_installing_discards_that_result_and_installs_afresh()
    {
        var tool = await AddAsync();
        await _worker.PassAsync(Ct);
        _host.Answer = async request =>
        {
            Assert.IsType<OkObjectResult>(await _controller.Update(tool.Id, new() { Spec = "terraform@1" }, Ct));
            return StubHost.Installed(request, "2.0");
        };
        await _controller.Install(tool.Id, Ct);
        await _worker.PassAsync(Ct);

        var overtaken = await StoredAsync();
        Assert.Equal((UserToolState.Queued, "1.0"), (overtaken.State, overtaken.Version));
        // The result nothing took is let go; the version still in use is not.
        Assert.NotEqual(overtaken.InstallId, Assert.Single(await _store.RetiredBeforeAsync(DateTime.MaxValue, Ct)));

        _host.Answer = request => Task.FromResult(StubHost.Installed(request, "1.9"));
        await _worker.PassAsync(Ct);

        Assert.False(_host.Asked[^1].Installed);
        Assert.Equal("1.9", (await StoredAsync()).Version);
    }

    [Fact]
    public async Task An_install_a_stopped_ild_left_is_queued_again_and_a_zone_the_store_lost_is_installed_again()
    {
        var tool = await AddAsync();
        await _store.ChangeAsync(tool.Id, t => { t.State = UserToolState.Installing; return true; }, Ct);

        await _worker.PassAsync(Ct);
        var first = (await StoredAsync()).InstallId;
        _host.Holds = false;
        await _worker.PassAsync(Ct);

        Assert.Equal(2, _host.Asked.Count);
        Assert.False(_host.Asked[^1].Installed);
        Assert.NotEqual(first, (await StoredAsync()).InstallId);
    }
}
