using System.Net;
using System.Text;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts.Tools;

namespace ILD.Tests;

/// <summary>Where runs are in containers: the toolchain store installs the agents, ILD records their versions and starts no process.</summary>
[Collection(ManagedAgentInstallsCollection.Name)]
public sealed class ManagedAgentStoreTests : IDisposable
{
    private readonly string _dataRoot = Directory.CreateTempSubdirectory("ild-agent-store-").FullName;
    private readonly ManagedAgent _agent = ManagedAgentCatalog.Pi;
    private readonly Store _store = new();
    private readonly AgentInstallsUnderWay _installs = new();
    private readonly ManagedAgentService _service;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public ManagedAgentStoreTests() => _service = Service();

    public void Dispose() => Directory.Delete(_dataRoot, recursive: true);

    private ManagedAgentService Service()
        => new(new HttpClient(new Registry()), new NoProcesses(), _dataRoot, installs: _installs, store: _store);

    private sealed class Registry : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.RequestUri!.Host == "registry.npmjs.org" ? """{"version":"2.0.0"}""" : """{"version":"1.6.0"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class NoProcesses : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string fileName, IReadOnlyList<string> args, string? workingDirectory = null, CancellationToken ct = default,
            IReadOnlyDictionary<string, string?>? environmentVariables = null, ProcessRunOptions? options = null)
            => throw new Xunit.Sdk.XunitException($"ILD started {fileName} where the store installs the agents");
    }

    private sealed class Store : IAgentStoreHost
    {
        public bool AgentsFromStore { get; set; } = true;
        public string? Failure;
        public string? Installs;
        public List<(string Version, bool Exact)> Asked { get; } = [];

        public Task<string> InstallAgentAsync(RunAgent agent, bool exact, CancellationToken ct)
        {
            Asked.Add((agent.Version, exact));
            return Failure is null ? Task.FromResult(Installs ?? agent.Version) : Task.FromException<string>(new InvalidOperationException(Failure));
        }
    }

    private ManagedAgentVersions Record(ManagedAgent? agent = null) => ManagedAgentVersions.Read(_dataRoot, agent ?? _agent);

    [Fact]
    public async Task An_update_the_store_cannot_install_keeps_the_selected_version_and_says_why_until_one_works()
    {
        await _service.AutoUpdateAsync(_agent.Key, "1.0.0", _ct);
        _store.Failure = "'pi --version' does not start";

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UpdateAsync(_agent.Key, _ct));

        var failed = await _service.GetStatusAsync(_agent, _ct);
        Assert.Equal("1.0.0", failed.InstalledVersion);
        Assert.Equal("'pi --version' does not start", failed.InstallError);

        _store.Failure = null;
        var updated = await _service.UpdateAsync(_agent.Key, _ct);
        Assert.Equal(("2.0.0", "1.0.0", null), (updated.InstalledVersion, updated.PreviousVersion, updated.InstallError));
    }

    [Fact]
    public async Task Rollback_installs_exactly_the_previous_version_again_and_holds_the_one_it_left()
    {
        await _service.AutoUpdateAsync(_agent.Key, "1.0.0", _ct);
        await _service.AutoUpdateAsync(_agent.Key, "2.0.0", _ct);
        _store.Failure = "offline";
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.RollbackAsync(_agent.Key, ct: _ct));
        Assert.Equal(new ManagedAgentVersions("2.0.0", "1.0.0"), Record());

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UpdateAsync(_agent.Key, _ct));
        _store.Failure = null;
        var status = await _service.RollbackAsync(_agent.Key, ct: _ct);

        Assert.Null(status.InstallError);
        Assert.Equal(("1.0.0", true), _store.Asked[^1]);
        Assert.Equal(("1.0.0", null, "2.0.0"), (status.InstalledVersion, status.PreviousVersion, status.HeldVersion));
        Assert.Equal(AutoUpdateResult.HeldBack, await _service.AutoUpdateAsync(_agent.Key, "2.0.0", _ct));
    }

    // As after an automatic update, with Update then pressed on a page that still offers it.
    [Fact]
    public async Task Installing_the_selected_version_again_keeps_the_one_a_rollback_returns_to()
    {
        await _service.AutoUpdateAsync(_agent.Key, "1.0.0", _ct);
        await _service.AutoUpdateAsync(_agent.Key, "2.0.0", _ct);

        await _service.UpdateAsync(_agent.Key, _ct);

        Assert.Equal(new ManagedAgentVersions("2.0.0", "1.0.0"), Record());
        Assert.Contains((_agent.Key, "1.0.0"), RunAgent.Kept(_dataRoot));
        Assert.Equal("1.0.0", (await _service.RollbackAsync(_agent.Key, ct: _ct)).InstalledVersion);
    }

    [Fact]
    public async Task A_release_agent_is_recorded_at_the_version_the_store_installed()
    {
        _store.Installs = "1.7.0";

        var status = await _service.UpdateAsync(ManagedAgentCatalog.Agy.Key, _ct);

        Assert.Equal(("1.6.0", false), Assert.Single(_store.Asked));
        Assert.Equal("1.7.0", status.InstalledVersion);

        // A run that had to take a newer release records it, unless another version was selected meanwhile.
        var given = Assert.Single(RunAgent.Installed(_dataRoot));
        RunAgent.Moved(_dataRoot, given, "1.8.0");
        RunAgent.Moved(_dataRoot, given, "1.9.0");
        Assert.Equal("1.8.0", Record(ManagedAgentCatalog.Agy).Selected);
    }

    [Fact]
    public async Task An_existing_installation_keeps_its_versions_and_its_old_installs_are_then_removed()
    {
        var current = Guid.NewGuid().ToString("N");
        var previous = Guid.NewGuid().ToString("N");
        foreach (var (id, version) in new[] { (current, "1.1.0"), (previous, "1.0.0") })
        {
            var package = Path.Combine(ManagedAgentInstall.VersionDir(_dataRoot, _agent, id), "node_modules", _agent.NpmPackage!);
            Directory.CreateDirectory(package);
            File.WriteAllText(Path.Combine(package, "package.json"), $$"""{"version":"{{version}}"}""");
        }
        File.WriteAllText(ManagedAgentInstall.PointerFile(_dataRoot, _agent), current);
        File.WriteAllText(ManagedAgentInstall.PreviousFile(_dataRoot, _agent), $$"""{"VersionId":"{{previous}}"}""");
        File.WriteAllText(ManagedAgentInstall.HeldFile(_dataRoot, _agent), """{"Version":"1.2.0"}""");

        await _service.RemoveOldVersionsWhenIdleAsync(_agent.Key, _ct);

        Assert.Equal([ManagedAgentVersions.FileOf(_dataRoot, _agent)], Directory.GetFileSystemEntries(ManagedAgentInstall.AgentRoot(_dataRoot, _agent)));
        var status = await Service().GetStatusAsync(_agent, _ct);
        Assert.Equal(("1.1.0", "1.0.0", "1.2.0"), (status.InstalledVersion, status.PreviousVersion, status.HeldVersion));
        Assert.Empty(_store.Asked);
    }

    // A folder where a file should be cannot be read, whoever the tests run as.
    [Theory]
    [InlineData("old install")]
    [InlineData("record")]
    [InlineData("corrupt record")]
    public async Task Versions_that_cannot_be_read_are_not_taken_for_none_nothing_is_installed_and_nothing_removed(string unreadable)
    {
        var id = Guid.NewGuid().ToString("N");
        var versionDir = ManagedAgentInstall.VersionDir(_dataRoot, _agent, id);
        Directory.CreateDirectory(Path.Combine(versionDir, "node_modules", _agent.NpmPackage!, "package.json"));
        File.WriteAllText(ManagedAgentInstall.PointerFile(_dataRoot, _agent), id);
        if (unreadable == "record") Directory.CreateDirectory(ManagedAgentVersions.FileOf(_dataRoot, _agent));
        if (unreadable == "corrupt record") File.WriteAllText(ManagedAgentVersions.FileOf(_dataRoot, _agent), "{");

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.EnsureInstalledAsync(_agent.Key, _ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UpdateAsync(_agent.Key, _ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.RemoveOldVersionsWhenIdleAsync(_agent.Key, _ct));

        Assert.Contains("cannot read", (await _service.GetStatusAsync(_agent, _ct)).Error);
        Assert.Empty(_store.Asked);
        Assert.True(Directory.Exists(versionDir));
    }

    [Fact]
    public async Task An_old_install_that_does_not_say_its_version_is_kept()
    {
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(ManagedAgentInstall.VersionDir(_dataRoot, _agent, id));
        File.WriteAllText(ManagedAgentInstall.PointerFile(_dataRoot, _agent), id);

        await _service.RemoveOldVersionsWhenIdleAsync(_agent.Key, _ct);

        Assert.True(Directory.Exists(ManagedAgentInstall.VersionDir(_dataRoot, _agent, id)));
        Assert.False(File.Exists(ManagedAgentVersions.FileOf(_dataRoot, _agent)));
    }

    [Fact]
    public async Task With_agents_from_the_runner_image_there_is_nothing_to_install()
    {
        _store.AgentsFromStore = false;

        var status = await _service.EnsureInstalledAsync(_agent.Key, _ct);

        Assert.True(status.FromRunnerImage);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UpdateAsync(_agent.Key, _ct));
        Assert.Empty(_store.Asked);
    }
}
