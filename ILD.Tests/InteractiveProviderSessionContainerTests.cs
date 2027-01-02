using ILD.Core.Services.RunHosts.Local;
using System.Net.WebSockets;
using System.Text;
using ILD.Api.Services;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Container;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>The provider sign-in terminal with the container run host: the CLI runs in a short-lived container and what it wrote is kept.</summary>
public sealed class InteractiveProviderSessionContainerTests : IAsyncLifetime
{
    private const string Token = "sk-ant-oat01-abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOP";
    private const string Login = """{"claudeAiOauth":{"accessToken":"a","refreshToken":"r"}}""";

    private readonly string _home = Directory.CreateTempSubdirectory("ild-signin-home-").FullName;
    private FakeDockerApi _api = null!;
    private ContainerRunHost _container = null!;

    public ValueTask InitializeAsync()
    {
        _api = FakeDockerApi.Start();
        InstallClaude();
        _container = NewContainerHost("on");
        return ValueTask.CompletedTask;
    }

    private ContainerRunHost NewContainerHost(string toolchains)
        => new(
            ContainerRunHostOptions.From(name => name switch
            {
                "ILD_API_URL" => "http://ild.example:8080",
                "ILD_CONTAINER_SOCKET" => _api.SocketPath,
                "ILD_RUN_TOOLCHAINS" => toolchains,
                "ILD_CONTAINER_RUNNER_IMAGE" => "registry.example/ild-runner:1",
                _ => null,
            }) with { ReadyTimeout = TestLimits.Wait },
            new ProcessRunner())
        {
            ReadyPollInterval = TimeSpan.FromMilliseconds(10),
            // Long enough for the fake engine to answer on a machine busy with the whole suite; only a command it never ends waits it out.
            ExitStatusTimeout = TestLimits.Wait,
            Agents = () => [],
        };

    public async ValueTask DisposeAsync()
    {
        _container.Dispose();
        await _api.DisposeAsync();
        Directory.Delete(_home, recursive: true);
        Directory.Delete(_agents, recursive: true);
    }

    private static AiProvider Claude() => new()
    {
        Id = Guid.NewGuid(),
        Name = "claude",
        Type = "claude-code",
        BaseUrl = "http://localhost",
        Model = "n/a",
        Config = "{}",
    };

    private readonly string _agents = Directory.CreateTempSubdirectory("ild-signin-agents-").FullName;

    private string DataRoot => _agents;

    // The managed CLI the container installs from the store: ILD having selected a version is what lets the sign-in start.
    private void InstallClaude()
        => ManagedAgentVersions.Change(DataRoot, ManagedAgentCatalog.ClaudeCode, _ => new ManagedAgentVersions("2.1.0"));

    private InteractiveProviderSessionService Service(IProviderStore? store = null, RoutingRunHost? host = null)
    {
        var scopes = new ServiceCollection().AddSingleton(store ?? Mock.Of<IProviderStore>()).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new InteractiveProviderSessionService(
            NullLogger<InteractiveProviderSessionService>.Instance, scopes: scopes, host: host ??= new RoutingRunHost(new FakeRunHost(), _container), signIn: host)
        { StoreHome = _home, DataRoot = DataRoot };
    }

    private async Task RunToCloseAsync(InteractiveProviderSessionService service, AiProvider provider)
    {
        var (server, client) = WebSocketPair.Create();
        using var cts = new CancellationTokenSource(TestLimits.Test);
        var runTask = service.RunAsync(server, provider, initialCols: 200, initialRows: 24, cancellationToken: cts.Token);
        var buffer = new byte[4096];
        WebSocketReceiveResult result;
        do { result = await client.ReceiveAsync(buffer, cts.Token); }
        while (result.MessageType != WebSocketMessageType.Close);
        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
        await runTask;
    }

    // The CLI prints the token and exits; the container holds a Claude login and nothing else.
    private void AnswerClaude()
    {
        _api.OnExec = async e =>
        {
            if (e.WantsStdin && !e.Tty) await e.ReadStdinToEndAsync();
            if (e.Tty)
            {
                await e.WriteStdoutAsync($"Your token:\r\n{Token}\r\n");
                await e.ExitAsync(0);
                return;
            }
            if (e.Command.TakeLast(3).First() == ".claude/.credentials.json")
                await e.WriteStdoutAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(Login)));
            await e.ExitAsync(e.Command.TakeLast(3).First() == ".claude/.credentials.json" ? 0 : 3);
        };
    }

    [Fact]
    public async Task A_provider_with_a_custom_binary_path_is_refused_and_no_sign_in_container_is_opened()
    {
        var provider = Claude();
        provider.Config = """{"binaryPath":"/opt/claude/bin/claude"}""";
        var (server, client) = WebSocketPair.Create();
        using var cts = new CancellationTokenSource(TestLimits.Test);
        var runTask = Service().RunAsync(server, provider, initialCols: 200, initialRows: 24, cancellationToken: cts.Token);
        var text = new StringBuilder();
        var buffer = new byte[4096];
        WebSocketReceiveResult result;
        do
        {
            result = await client.ReceiveAsync(buffer, cts.Token);
            text.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
        }
        while (result.MessageType != WebSocketMessageType.Close);
        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);
        await runTask;

        Assert.Contains("custom CLI path", text.ToString() + result.CloseStatusDescription);
        Assert.DoesNotContain(_api.Created, c => c.StartsWith("containers/ild-signin-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_login_is_kept_the_claude_token_becomes_the_key_and_the_container_is_removed()
    {
        AnswerClaude();
        var provider = Claude();
        var stored = new AiProvider { Id = provider.Id, Name = provider.Name, Type = provider.Type, BaseUrl = "x", Model = "n/a" };
        var store = new Mock<IProviderStore>();
        store.Setup(s => s.GetAiProviderByIdAsync(provider.Id)).ReturnsAsync(stored);

        await RunToCloseAsync(Service(store.Object), provider);

        Assert.Equal(Login, File.ReadAllText(Path.Combine(_home, ".claude", ".credentials.json")));
        Assert.Equal(Token, stored.ApiKey);
        store.Verify(s => s.UpdateAiProviderAsync(stored), Times.Once);
        Assert.Equal(["setup-token"], _api.Execs.First(e => e.Tty).Command.TakeLast(1));
        Assert.DoesNotContain(_api.Containers(), c => c.StartsWith("ild-signin-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_container_is_removed_when_the_terminal_cannot_be_kept()
    {
        _api.OnExec = async e =>
        {
            if (e.WantsStdin && !e.Tty) await e.ReadStdinToEndAsync();
            if (!e.Tty) await e.WriteStderrAsync("base64: boom");
            await e.ExitAsync(e.Tty ? 0 : 1);
        };

        await RunToCloseAsync(Service(), Claude());

        Assert.Empty(Directory.GetFiles(_home, "*", SearchOption.AllDirectories));
        Assert.DoesNotContain(_api.Containers(), c => c.StartsWith("ild-signin-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_container_is_removed_when_the_bridge_throws()
    {
        AnswerClaude();
        var (server, client) = WebSocketPair.Create();
        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "gone", CancellationToken.None);
        server.Dispose();

        await Record.ExceptionAsync(() => Service().RunAsync(server, Claude(), 80, 24, TestContext.Current.CancellationToken));

        Assert.DoesNotContain(_api.Containers(), c => c.StartsWith("ild-signin-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_agents_from_the_runner_image_a_sign_in_needs_no_version_of_ILDs()
    {
        ManagedAgentVersions.Change(DataRoot, ManagedAgentCatalog.ClaudeCode, _ => new ManagedAgentVersions());
        using var container = NewContainerHost("off");
        AnswerClaude();

        await RunToCloseAsync(Service(host: new RoutingRunHost(new FakeRunHost(), container)), Claude());

        Assert.Contains(_api.Created, c => c.StartsWith("containers/ild-signin-", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, "isn't installed")]
    [InlineData("{", "cannot read which versions of Claude Code")]
    public async Task A_managed_agent_ild_cannot_use_gets_the_reason_and_no_container(string? record, string reason)
    {
        var file = ManagedAgentVersions.FileOf(DataRoot, ManagedAgentCatalog.ClaudeCode);
        File.WriteAllText(file, record ?? "{}");
        var provider = Claude();
        var (server, client) = WebSocketPair.Create();
        using var cts = new CancellationTokenSource(TestLimits.Test);
        var runTask = Service().RunAsync(server, provider, 80, 24, cts.Token);
        var buffer = new byte[4096];
        var text = new StringBuilder();
        WebSocketReceiveResult result;
        do
        {
            result = await client.ReceiveAsync(buffer, cts.Token);
            text.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
        }
        while (result.MessageType != WebSocketMessageType.Close);
        await runTask;

        Assert.Contains(reason, text.ToString());
        Assert.Empty(_api.Created);
    }
}
