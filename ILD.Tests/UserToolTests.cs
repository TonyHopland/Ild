using ILD.Api.Controllers;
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
        _controller = new StoreToolsController(_store, signal, RunHostSelection.For(local));
    }

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class StubHost : IUserToolHost
    {
        public bool Enabled => true;
        public TimeSpan? Refresh => TimeSpan.FromDays(1);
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

        _host.Answer = _ => Task.FromResult(new UserToolResult(UserToolOutcome.NothingNewer));
        await _controller.Install(failed.Id, Ct);
        await _worker.PassAsync(Ct);

        var same = await StoredAsync();
        Assert.Equal((UserToolState.Installed, null, installed.InstallId), (same.State, same.Error, same.InstallId));
        var view = Assert.Single(await UserToolWorker.InstalledAsync(_services.GetRequiredService<IServiceScopeFactory>(), Ct));
        Assert.Equal(installed.InstallId, view.Install);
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
