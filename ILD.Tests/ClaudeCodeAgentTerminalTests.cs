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
    private const string Worktree = "/fake-worktrees/run";
    private const string RealSecret = "REAL-SECRET-0123456789";

    // A real folder: without a run home the adapter writes the CLI's settings on this machine.
    private readonly string _home = Directory.CreateTempSubdirectory("ild-claude-home-").FullName;
    private string Projects => _home + "/.claude/projects/-fake-worktrees-run/";
    private string Config => _home + "/.claude.json";
    private string Settings => _home + "/.claude/settings.json";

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
        Directory.Delete(_home, recursive: true);
    }

    private ClaudeCodeAdapter Adapter() => new(
        _services.GetRequiredService<IServiceScopeFactory>(), environment: new TestProcessEnvironment { { "HOME", _home }, { "ILD_API_URL", "http://127.0.0.1:8080" } });

    private AgentExecutionContext Context(string session, bool continued, string keyPrefix = "sk-ant-api03-") => new(
        new AiProvider { Id = Guid.NewGuid(), Name = "p", Type = "claude-code", BaseUrl = "", Model = "opus", ApiKey = keyPrefix + RealSecret },
        string.Empty, new LoopRunContext(_run.Id, "1", "t", "", Worktree, "b", [], null), 0, CancellationToken.None,
        SessionId: session, IncomingSessionId: continued ? session : null, ManageSession: true, AgentApiToken: "agent-token");

    [Theory]
    [InlineData("sk-ant-api03-", "ANTHROPIC_API_KEY")]
    [InlineData("sk-ant-oat01-", "CLAUDE_CODE_OAUTH_TOKEN")]
    public async Task The_launch_holds_a_placeholder_and_no_real_credential_and_skips_the_first_run_prompts(string keyPrefix, string variable)
    {
        File.WriteAllText(Config, """{"theme":"dark","projects":{"/other":{"hasTrustDialogAccepted":false}}}""");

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
        var written = new[] { Config, Settings }.Select(File.ReadAllText)
            .Concat(agent.Command.Files.Select(File.ReadAllText));
        Assert.DoesNotContain(RealSecret, string.Join('\n', arguments.Concat(agent.Command.Environment.Values).Concat(written)));

        var config = JsonDocument.Parse(File.ReadAllText(Config)).RootElement;
        Assert.Equal("dark", config.GetProperty("theme").GetString());
        Assert.True(config.GetProperty("hasCompletedOnboarding").GetBoolean());
        Assert.True(config.GetProperty("projects").GetProperty(Worktree).GetProperty("hasTrustDialogAccepted").GetBoolean());
        Assert.False(config.GetProperty("projects").GetProperty("/other").GetProperty("hasTrustDialogAccepted").GetBoolean());
        // Only an API key is asked about.
        if (variable == "ANTHROPIC_API_KEY")
            Assert.Equal(placeholder[^20..], config.GetProperty("customApiKeyResponses").GetProperty("approved")[0].GetString());
        Assert.Contains("skipDangerousModePermissionPrompt", File.ReadAllText(Settings));

        await agent.DisposeAsync();
        Assert.Equal(GatewayTokenState.Ended, _gateway.Lookup(placeholder, out _));
        Assert.DoesNotContain(placeholder[^20..], File.ReadAllText(Config));
    }

    [Fact]
    public async Task On_ILDs_own_machine_linked_settings_stay_links_and_are_only_written_when_they_change()
    {
        var kept = Directory.CreateDirectory(Path.Combine(_home, "dotfiles", "claude")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(_home, ".claude"), kept);
        // A link relative to the linked folder's real place, not to the path it is reached by.
        var shared = Path.Combine(Directory.CreateDirectory(Path.Combine(_home, "dotfiles", "shared")).FullName, "settings.json");
        File.WriteAllText(shared, """{"model":"mine","hook":"a && b 'é' <c>"}""");
        File.CreateSymbolicLink(Path.Combine(kept, "settings.json"), "../shared/settings.json");
        // A link whose own target passes through a linked folder, to a link relative to where that folder really is.
        var config = Path.Combine(Directory.CreateDirectory(Path.Combine(_home, "dots", "shared")).FullName, "claude.json");
        File.WriteAllText(config, """{"theme":"dark"}""");
        var cfg = Directory.CreateDirectory(Path.Combine(_home, "dots", "cfg")).FullName;
        File.CreateSymbolicLink(Path.Combine(cfg, "claude.json"), "../shared/claude.json");
        Directory.CreateSymbolicLink(Path.Combine(_home, "cfg"), cfg);
        var first = Path.Combine(_home, "cfg", "claude.json");
        File.CreateSymbolicLink(Config, first);

        await (await Adapter().OpenInteractiveAsync(Context("s", continued: false, "sk-ant-oat01-"))).DisposeAsync();

        Assert.Equal(kept, new DirectoryInfo(Path.Combine(_home, ".claude")).LinkTarget);
        Assert.Equal(first, new FileInfo(Config).LinkTarget);
        Assert.False(Directory.Exists(Path.Combine(_home, "shared")));
        Assert.Contains("\"theme\": \"dark\"", File.ReadAllText(config));
        Assert.Contains("hasCompletedOnboarding", File.ReadAllText(config));
        Assert.Equal("../shared/settings.json", new FileInfo(Path.Combine(kept, "settings.json")).LinkTarget);
        var settings = File.ReadAllText(shared);
        Assert.Contains("\"model\": \"mine\"", settings);
        // What the user wrote stays as they wrote it, not as \u escapes.
        Assert.Contains("a && b 'é' <c>", settings);
        Assert.Contains("skipDangerousModePermissionPrompt", settings);
        Assert.False(Directory.Exists(Path.Combine(_home, "shared")));

        var written = File.GetLastWriteTimeUtc(config).AddDays(-1);
        File.SetLastWriteTimeUtc(config, written);
        await (await Adapter().OpenInteractiveAsync(Context("s2", continued: false, "sk-ant-oat01-"))).DisposeAsync();

        Assert.Equal(written, File.GetLastWriteTimeUtc(config));
    }

    [Fact]
    public async Task Restoring_a_session_on_ILDs_own_machine_refuses_rather_than_removes_a_link_in_the_way()
    {
        var link = Path.Combine(_home, ".claude");
        Directory.CreateSymbolicLink(link, Path.Combine(_home, "unmounted"));
        await new AdapterSessionSnapshotStore(_db.Context).ReplaceAsync(
            new SessionSnapshotKey(_run.Id, null, Adapter().Name, "s"), SessionSnapshotFormats.ClaudeJsonl,
            new MemoryStream("{}\n"u8.ToArray()), TestContext.Current.CancellationToken);

        var refused = await Assert.ThrowsAsync<AgentTerminalRefusedException>(() => Adapter().OpenInteractiveAsync(Context("s", continued: true)));

        Assert.Contains("without replacing", refused.Message);
        Assert.Equal(Path.Combine(_home, "unmounted"), new DirectoryInfo(link).LinkTarget);
    }

    [Theory]
    [InlineData(".claude")]
    [InlineData(".claude.json")]
    [InlineData(".claude/settings.json")]
    public async Task In_a_runs_own_home_a_linked_file_or_folder_refuses_the_open(string linked)
    {
        _host.RunHome = _home;
        _host.Links[Path.Combine(_home, linked)] = "/elsewhere";

        var refused = await Assert.ThrowsAsync<AgentTerminalRefusedException>(
            () => Adapter().OpenInteractiveAsync(Context("s-new", continued: false)));

        Assert.Contains("through a link", refused.Message);
        var unwritten = linked == ".claude.json" ? linked : ".claude/settings.json";
        Assert.False(await _host.FileExistsAsync(Path.Combine(_home, unwritten), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_configuration_file_that_cannot_be_read_refuses_the_open_and_is_left_alone()
    {
        File.WriteAllText(Config, "{ broken");

        var refused = await Assert.ThrowsAsync<AgentTerminalRefusedException>(() => Adapter().OpenInteractiveAsync(Context("s", continued: false)));

        Assert.Contains(Config, refused.Message);
        Assert.Equal("{ broken", File.ReadAllText(Config));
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
