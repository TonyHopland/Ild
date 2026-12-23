using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using System.Text.Json;

namespace ILD.Tests;

public sealed class ClaudeCodeAgentTerminalTests : IDisposable
{
    private const string Home = "/fake-home";
    private const string Worktree = "/fake-worktrees/run";
    private const string RealSecret = "REAL-SECRET-0123456789";
    private const string Projects = Home + "/.claude/projects/-fake-worktrees-run/";

    private readonly TestDb _db = new();
    private readonly ModelGatewayRegistry _gateway = new();
    private readonly FakeRunHost _host = new FakeRunHost().WithDirectory(Worktree);
    private readonly ServiceProvider _services;
    private readonly LoopRun _run;

    public ClaudeCodeAgentTerminalTests()
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        _run = new LoopRun { Id = Guid.NewGuid(), WorkItemId = "1", LoopTemplateVersionId = version.Id };
        _db.Context.AddRange(template, version, _run);
        _db.Context.SaveChanges();

        var services = new ServiceCollection();
        services.AddSingleton<IModelGatewayRegistry>(_gateway);
        services.AddSingleton<IRunHost>(_host);
        services.AddSingleton<IRunWorkspace>(_host);
        services.AddSingleton<IRunFiles>(_host);
        services.AddSingleton<IAdapterSessionSnapshotStore>(new AdapterSessionSnapshotStore(_db.Context));
        _services = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
    }

    private ClaudeCodeAdapter Adapter() => new(
        _services.GetRequiredService<IServiceScopeFactory>(), environment: new TestProcessEnvironment { { "HOME", Home }, { "ILD_API_URL", "http://127.0.0.1:8080" } });

    private AgentExecutionContext Context(string session, bool continued, string keyPrefix = "sk-ant-api03-") => new(
        new AiProvider { Id = Guid.NewGuid(), Name = "p", Type = "claude-code", BaseUrl = "", Model = "opus", ApiKey = keyPrefix + RealSecret },
        string.Empty, new LoopRunContext(_run.Id, "1", "t", "", Worktree, "b", [], null), 0, CancellationToken.None,
        SessionId: session, IncomingSessionId: continued ? session : null, ManageSession: true, AgentApiToken: "agent-token");

    [Theory]
    [InlineData("sk-ant-api03-", "ANTHROPIC_API_KEY")]
    [InlineData("sk-ant-oat01-", "CLAUDE_CODE_OAUTH_TOKEN")]
    public async Task The_launch_holds_a_placeholder_and_no_real_credential_and_skips_the_first_run_prompts(string keyPrefix, string variable)
    {
        _host.WithFile(Home + "/.claude.json", """{"theme":"dark","projects":{"/other":{"hasTrustDialogAccepted":false}}}""");

        var agent = await Adapter().OpenInteractiveAsync(Context("s-new", continued: false, keyPrefix));

        var arguments = agent.Command.Start.ArgumentList.ToList();
        Assert.Equal("s-new", arguments[arguments.IndexOf("--session-id") + 1]);
        Assert.Equal("bypassPermissions", arguments[arguments.IndexOf("--permission-mode") + 1]);
        Assert.Equal("opus", arguments[arguments.IndexOf("--model") + 1]);
        Assert.DoesNotContain("--print", arguments);
        Assert.DoesNotContain("--output-format", arguments);
        var placeholder = agent.Command.Environment![variable]!;
        Assert.Equal(GatewayTokenState.Active, _gateway.Lookup(placeholder, out _));
        Assert.Equal("http://127.0.0.1:8080/gateway/anthropic", agent.Command.Environment["ANTHROPIC_BASE_URL"]);
        var written = new[] { Home + "/.claude.json", Home + "/.claude/settings.json" }.Select(path => _host.ReadText(path)!)
            .Concat(agent.Command.Files.Select(File.ReadAllText));
        Assert.DoesNotContain(RealSecret, string.Join('\n', arguments.Concat(agent.Command.Environment.Values).Concat(written)));

        var config = JsonDocument.Parse(_host.ReadText(Home + "/.claude.json")!).RootElement;
        Assert.Equal("dark", config.GetProperty("theme").GetString());
        Assert.True(config.GetProperty("hasCompletedOnboarding").GetBoolean());
        Assert.True(config.GetProperty("projects").GetProperty(Worktree).GetProperty("hasTrustDialogAccepted").GetBoolean());
        Assert.False(config.GetProperty("projects").GetProperty("/other").GetProperty("hasTrustDialogAccepted").GetBoolean());
        // Only an API key is asked about.
        if (variable == "ANTHROPIC_API_KEY")
            Assert.Equal(placeholder[^20..], config.GetProperty("customApiKeyResponses").GetProperty("approved")[0].GetString());
        Assert.Contains("skipDangerousModePermissionPrompt", _host.ReadText(Home + "/.claude/settings.json"));

        await agent.DisposeAsync();
        Assert.Equal(GatewayTokenState.Ended, _gateway.Lookup(placeholder, out _));
    }

    [Fact]
    public async Task A_configuration_file_that_cannot_be_read_refuses_the_open_and_is_left_alone()
    {
        _host.WithFile(Home + "/.claude.json", "{ broken");

        var refused = await Assert.ThrowsAsync<AgentTerminalRefusedException>(() => Adapter().OpenInteractiveAsync(Context("s", continued: false)));

        Assert.Contains(Home + "/.claude.json", refused.Message);
        Assert.Equal("{ broken", _host.ReadText(Home + "/.claude.json"));
    }

    [Fact]
    public async Task Closing_saves_the_session_and_those_the_CLI_started_in_it_and_leaves_the_others_alone()
    {
        _host.WithFile(Projects + "s-loop.jsonl", "{\"a\":1}\n").WithFile(Projects + "s-other.jsonl", "{\"b\":1}\n");
        var adapter = Adapter();
        await using var agent = await adapter.OpenInteractiveAsync(Context("s-loop", continued: true));
        var arguments = agent.Command.Start.ArgumentList.ToList();
        Assert.Equal("s-loop", arguments[arguments.IndexOf("--resume") + 1]);

        _host.WithFile(Projects + "s-cleared.jsonl", "{\"c\":1}\n").WithFile(Projects + "s-cleared/subagents/agent-1.jsonl", "{}\n");
        await agent.SaveSessionsAsync(TestContext.Current.CancellationToken);

        var saved = await new AdapterSessionSnapshotStore(_db.Fresh()).ListMetadataForRunAsync(_run.Id, TestContext.Current.CancellationToken);
        Assert.Equal(["s-cleared", "s-loop"], saved.Select(s => s.SessionId).Order());
        Assert.True(await adapter.HasSessionAsync(_run.Id, Worktree, "s-cleared", TestContext.Current.CancellationToken));
        Assert.False(await adapter.HasSessionAsync(_run.Id, Worktree, "../s-loop", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_registrys_leasing_adapter_passes_the_agent_terminal_through()
    {
        var usage = new Mock<IManagedAgentUsage>();
        var lease = new Mock<IDisposable>();
        usage.Setup(u => u.Acquire("claude-code")).Returns(lease.Object);
        var services = new ServiceCollection().AddSingleton(usage.Object);
        using var provider = services.BuildServiceProvider();
        var registry = new AgentAdapterRegistry(provider, [new ClaudeCodeAdapter()]);

        var adapter = registry.ResolveForProvider(new AiProvider { Type = "claude-code" })();
        Assert.Null(adapter.InteractiveUnavailableReason);
        var agent = await adapter.OpenInteractiveAsync(Context("s", continued: false) with { RunContext = new LoopRunContext(_run.Id, "1", "t", "", Path.GetTempPath(), "b", [], null) });
        lease.Verify(l => l.Dispose(), Times.Never);
        await agent.DisposeAsync();
        lease.Verify(l => l.Dispose(), Times.Once);
    }
}
