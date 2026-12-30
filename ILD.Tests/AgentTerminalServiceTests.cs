using System.Diagnostics;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using ILD.Api.Services;
using ILD.Core.Services;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.PackageFeeds;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Porta.Pty;

namespace ILD.Tests;

public sealed class AgentTerminalServiceTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly AgentTerminalHolds _holds = new();
    private readonly AiProviderConcurrencyTracker _concurrency = new();
    private readonly FakeRunHost _host = new();
    private readonly Mock<IAgentAdapter> _adapter = new();
    private readonly Mock<IAgentAdapterRegistry> _registry = new();
    private readonly ExitablePty _pty = new();
    private readonly ServiceProvider _services;
    private readonly AiAgent _agent;
    private readonly LoopRun _run;
    private int _released;
    private int _saved;
    private IReadOnlyList<SessionUsage> _used = [];
    private Func<Task> _onSave = () => Task.CompletedTask;
    private IAgentTokenService? _tokens;

    public AgentTerminalServiceTests()
    {
        var provider = new AiProvider { Id = Guid.NewGuid(), Name = "p", Type = "claude-code", BaseUrl = "", Model = "m", Parallelism = 1 };
        _agent = new AiAgent { Id = Guid.NewGuid(), AiProviderId = provider.Id, Name = "a" };
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        _run = new LoopRun { Id = Guid.NewGuid(), WorkItemId = "1", LoopTemplateVersionId = version.Id, Status = LoopRunStatus.WaitingHuman, WorktreePath = "/w" };
        _db.Context.AddRange(provider, _agent, template, version, _run);
        _db.Context.SaveChanges();
        _host.WithDirectory("/w");

        _adapter.Setup(a => a.OpenInteractiveAsync(It.IsAny<AgentExecutionContext>())).ReturnsAsync(() => new InteractiveAgent(
            RunCommand.Agent(new ProcessStartInfo("claude"), _run.Id, null, NetworkMode.Monitor, null),
            "Install it.", async _ => { _saved++; await _onSave(); return _used; }, () => { _released++; return ValueTask.CompletedTask; }));
        _host.AgentTerminals = _ => new AgentTerminal(_pty, () => { _pty.Exit(0); return Task.CompletedTask; });

        var registry = _registry;
        registry.Setup(r => r.ResolveForProvider(It.IsAny<AiProvider>())).Returns(() => _adapter.Object);
        registry.Setup(r => r.GetTraits(It.IsAny<string?>())).Returns(AgentAdapterTraits.None);
        var workItems = new Mock<IWorkItemManager>();
        workItems.Setup(w => w.GetWorkItemAsync("1")).ReturnsAsync(new WorkItemView { Id = "1" });

        var services = new ServiceCollection();
        services.AddSingleton<ILoopRunStore>(_db.LoopRuns);
        services.AddSingleton<IRunFiles>(_host);
        services.AddSingleton<IProviderStore>(_db.Providers);
        services.AddSingleton(registry.Object);
        services.AddSingleton(workItems.Object);
        services.AddSingleton<IPackageFeedResolver>(new PackageFeedResolver(_db.PackageFeeds, NullLogger<PackageFeedResolver>.Instance));
        services.AddSingleton<IAgentTokenService>(_ => _tokens ?? new AgentTokenService(_db.Context));
        services.AddSingleton<ILoopTemplateStore>(_db.LoopTemplates);
        services.AddSingleton<IAdapterSessionSnapshotStore>(new AdapterSessionSnapshotStore(_db.Context));
        _services = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
    }

    private AgentTerminalService Service()
    {
        var engine = new Mock<ILoopEngine>();
        engine.Setup(e => e.GetActiveRunIdsAsync()).ReturnsAsync([]);
        return new AgentTerminalService(
            _services.GetRequiredService<IServiceScopeFactory>(), _holds, _concurrency, new AiUsageLeases(), engine.Object, _host,
            ShutdownState.NeverStopping, MaintenanceState.Never, NullLogger<AgentTerminalService>.Instance);
    }

    private AiSlot Slot => AiSlot.For(_db.Context.AiAgents.Include(a => a.AiProvider).Single(a => a.Id == _agent.Id));

    [Theory]
    [InlineData("the CLI exits")]
    [InlineData("the connection is lost")]
    [InlineData("the run is stopped")]
    [InlineData("the CLI does not start")]
    [InlineData("the provider is not signed in")]
    [InlineData("the run is stopped during setup")]
    public async Task Every_way_out_revokes_the_token_releases_the_slot_and_lets_the_run_advance(string way)
    {
        if (way == "the CLI does not start")
            _host.AgentTerminals = _ => throw new IOException("no such file");
        if (way == "the provider is not signed in")
            _adapter.Setup(a => a.OpenInteractiveAsync(It.IsAny<AgentExecutionContext>())).ThrowsAsync(new AgentTerminalRefusedException("Sign in first."));
        var settingUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (way == "the run is stopped during setup")
            _adapter.Setup(a => a.OpenInteractiveAsync(It.IsAny<AgentExecutionContext>())).Returns(async (AgentExecutionContext ctx) =>
            {
                settingUp.SetResult();
                await Task.Delay(Timeout.Infinite, ctx.Cancel);
                throw new InvalidOperationException("the setup was not cancelled");
            });
        using var cts = new CancellationTokenSource(TestLimits.Wait);
        var (server, client) = Browser();

        var terminal = Service().RunAsync(server, _run.Id, _agent.Id, null, 80, 24, cts.Token);
        if (way is "the CLI exits" or "the connection is lost" or "the run is stopped")
        {
            await _pty.Read.WaitAsync(cts.Token);
            // While it is open the run cannot advance and the slot is taken.
            Assert.Null(_holds.TryAdvance(_run.Id));
            Assert.False(_concurrency.HasCapacity(Slot));
            if (way == "the CLI exits") _pty.Exit(0);
            else if (way == "the connection is lost") client.Abort();
            else await _holds.EndAsync(_run.Id, TestLimits.Test).WaitAsync(cts.Token);
        }
        else if (way == "the run is stopped during setup")
        {
            await settingUp.Task.WaitAsync(cts.Token);
            await _holds.EndAsync(_run.Id, TestLimits.Test).WaitAsync(cts.Token);
        }
        await terminal.WaitAsync(cts.Token);

        var token = Assert.Single(await _db.Fresh().AgentTokens.ToListAsync(cts.Token));
        Assert.Equal(_run.Id, token.SourceId);
        Assert.NotNull(token.RevokedAt);
        Assert.True(_concurrency.HasCapacity(Slot));
        using var advancing = _holds.TryAdvance(_run.Id);
        Assert.NotNull(advancing);
        Assert.Equal(way is "the provider is not signed in" or "the run is stopped during setup" ? 0 : 1, _released);
        // What the CLI wrote is saved once it has ended, however it ended.
        Assert.Equal(way is "the CLI exits" or "the connection is lost" or "the run is stopped" ? 1 : 0, _saved);
    }

    [Fact]
    public async Task What_the_CLI_says_was_used_is_recorded_for_the_run_and_the_opened_agent()
    {
        _used = [new SessionUsage("s", new TokenUsage(10, 2, 0.5m))];
        var (server, _) = Browser();

        var terminal = Service().RunAsync(server, _run.Id, _agent.Id, null, 80, 24, TestContext.Current.CancellationToken);
        await _pty.Read.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        _pty.Exit(0);
        await terminal.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        var row = Assert.Single(await _db.Fresh().AgentTerminalUsages.ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal((_run.Id, "a", "s", 10L, 2L, 0.5m), (row.LoopRunId, row.AgentName, row.SessionId, row.InputTokens, row.OutputTokens, row.CostUsd));
    }

    [Fact]
    public async Task A_later_record_updates_the_day_and_after_midnight_only_the_rest_is_the_new_days()
    {
        var terminal = Guid.NewGuid();
        var evening = new DateTime(2026, 6, 1, 23, 59, 0, DateTimeKind.Utc);
        Task Record(long input, decimal? cost, DateTime now) => _db.LoopRuns.RecordAgentTerminalUsageAsync(
            _run.Id, terminal, "a", [("s", new TokenUsage(input, 0, cost))], now, TestContext.Current.CancellationToken);

        await Record(10, null, evening.AddMinutes(-1));
        await Record(30, 0.3m, evening);
        await Record(70, 0.7m, evening.AddMinutes(2));

        var rows = await _db.LoopRuns.GetAgentTerminalUsageAsync(_run.Id);
        Assert.Equal(
            [(evening.Date, 30L, 0.3m), (evening.Date.AddDays(1), 40L, 0.4m)],
            rows.OrderBy(r => r.Day).Select(r => (r.Day, r.InputTokens, r.CostUsd!.Value)));
    }

    [Fact]
    public async Task A_token_that_cannot_be_revoked_still_gives_the_slot_back()
    {
        var tokens = new Mock<IAgentTokenService>();
        tokens.Setup(t => t.IssueAsync(It.IsAny<AgentTokenSource>(), It.IsAny<Guid>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssuedAgentToken(Guid.NewGuid(), "t"));
        tokens.Setup(t => t.RevokeAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("database gone"));
        _tokens = tokens.Object;
        _host.AgentTerminals = _ => throw new IOException("no such file");
        var (server, _) = WebSocketPair.Create();

        await Service().RunAsync(server, _run.Id, _agent.Id, null, 80, 24, TestContext.Current.CancellationToken);

        Assert.True(_concurrency.HasCapacity(Slot));
    }

    [Theory]
    [InlineData("the run's last step ran on it")]
    [InlineData("the step is configured for it")]
    [InlineData("no step ran, so the default")]
    public async Task The_picker_offers_the_runs_sessions_of_the_same_CLI_and_preselects_an_agent(string preselects)
    {
        var other = new AiAgent { Id = Guid.NewGuid(), AiProviderId = _agent.AiProviderId, Name = "z", IsDefault = true };
        var stub = new AiProvider { Id = Guid.NewGuid(), Name = "q", Type = "pi", BaseUrl = "", Model = "m" };
        var unopenable = new AiAgent { Id = Guid.NewGuid(), AiProviderId = stub.Id, Name = "stub" };
        var node = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = _run.LoopTemplateVersionId, NodeType = NodeType.AI, Label = "code", Config = """{"aiProviderTag":"coder"}""" };
        _db.Context.AddRange(other, stub, unopenable, node,
            new AiAgentTag { Id = Guid.NewGuid(), AiAgentId = _agent.Id, Name = "coder", NormalizedName = AiAgentTag.Normalize("coder") });
        if (preselects != "no step ran, so the default")
            _db.Context.Add(new LoopRunNode
            {
                Id = Guid.NewGuid(), LoopRunId = _run.Id, LoopNodeId = node.Id,
                AiProvider = preselects == "the run's last step ran on it" ? _agent.Name : null,
            });
        _run.CurrentAiSessionId = "loop";
        _db.Context.SaveChanges();
        var snapshots = _services.GetRequiredService<IAdapterSessionSnapshotStore>();
        foreach (var (cli, session) in new[] { ("claude", "loop"), ("claude", "terminal"), ("codex", "another-clis") })
            await snapshots.ReplaceAsync(new SessionSnapshotKey(_run.Id, null, cli, session), "jsonl", new MemoryStream([1]), TestContext.Current.CancellationToken);
        _adapter.Setup(a => a.Name).Returns("claude");
        _adapter.Setup(a => a.HasSessionAsync(It.IsAny<AiProvider>(), _run.Id, "/w", It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _registry.Setup(r => r.ResolveForProvider(It.Is<AiProvider>(p => p.Type == "pi"))).Throws(new InvalidOperationException("No adapter."));

        var options = await Service().GetOptionsAsync(_run, TestContext.Current.CancellationToken);

        Assert.Equal(preselects == "no step ran, so the default" ? other.Id : _agent.Id, options.PreselectedAgentId);
        Assert.Equal(["loop:run", "terminal:terminal"], options.Agents.Single(a => a.Id == _agent.Id).Sessions.Select(s => $"{s.Id}:{s.Kind}"));
        var stubbed = options.Agents.Single(a => a.Id == unopenable.Id);
        Assert.Equal(("No adapter.", 0), (stubbed.UnavailableReason, stubbed.Sessions.Count));
    }

    [Fact]
    public async Task The_picker_offers_every_session_of_the_loop_by_its_name()
    {
        var ct = TestContext.Current.CancellationToken;
        var node = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = _run.LoopTemplateVersionId, NodeType = NodeType.AI, Label = "Summarize", Config = "{}" };
        _db.Context.AddRange(node, new LoopRunNode { Id = Guid.NewGuid(), LoopRunId = _run.Id, LoopNodeId = node.Id, AiSessionId = "unnamed" });
        _db.Context.SaveChanges();
        foreach (var name in new[] { "planner", "developer", "reviewer" })
            await _db.LoopRuns.UpsertSessionBindingAsync(_run.Id, nameof(NodeType.AI), name, $"{name}-session");
        var snapshots = _services.GetRequiredService<IAdapterSessionSnapshotStore>();
        foreach (var session in new[] { "planner-session", "developer-session", "reviewer-session", "unnamed", "terminal" })
            await snapshots.ReplaceAsync(new SessionSnapshotKey(_run.Id, null, "claude", session), "jsonl", new MemoryStream([1]), ct);
        _adapter.Setup(a => a.Name).Returns("claude");

        var options = await Service().GetOptionsAsync(_run, ct);

        Assert.Equal(
            ["developer-session:run:developer", "planner-session:run:planner", "reviewer-session:run:reviewer", "terminal:terminal:", "unnamed:run:Summarize"],
            Assert.Single(options.Agents).Sessions.Select(s => $"{s.Id}:{s.Kind}:{s.Name}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_picker_says_which_agent_each_session_ran_with_last()
    {
        var ct = TestContext.Current.CancellationToken;
        var other = new AiAgent { Id = Guid.NewGuid(), AiProviderId = _agent.AiProviderId, Name = "b" };
        var node = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = _run.LoopTemplateVersionId, NodeType = NodeType.AI, Label = "Plan", Config = "{}" };
        _db.Context.AddRange(other, node, new LoopRunNode { Id = Guid.NewGuid(), LoopRunId = _run.Id, LoopNodeId = node.Id, AiSessionId = "loop", AiProvider = _agent.Name });
        _db.Context.SaveChanges();
        var snapshots = _services.GetRequiredService<IAdapterSessionSnapshotStore>();
        Task Save(string session) => snapshots.ReplaceAsync(new SessionSnapshotKey(_run.Id, null, "claude", session), "jsonl", new MemoryStream([1]), ct);
        await Save("loop");
        await Save("unrecorded");
        _adapter.Setup(a => a.Name).Returns("claude");
        _adapter.Setup(a => a.HasSessionAsync(It.IsAny<AiProvider>(), _run.Id, "/w", "loop", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        async Task<string[]> LastAgents() => (await Service().GetOptionsAsync(_run, ct)).Agents[0].Sessions
            .Select(s => $"{s.Id}:{s.LastAgent}").Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(["loop:a", "unrecorded:"], await LastAgents());

        // The CLI reports no usage, and also saves a session under an id of its own.
        _onSave = () => Save("own-id");
        var (server, _) = Browser();
        var terminal = Service().RunAsync(server, _run.Id, other.Id, "loop", 80, 24, ct);
        await _pty.Read.WaitAsync(TestLimits.Wait, ct);
        _pty.Exit(0);
        await terminal.WaitAsync(TestLimits.Wait, ct);

        Assert.Equal(["loop:b", "own-id:b", "unrecorded:"], await LastAgents());
        Assert.Empty(await _db.LoopRuns.GetAgentTerminalUsageAsync(_run.Id));
    }

    [Theory]
    [InlineData("at its parallel limit")]
    [InlineData("already open")]
    [InlineData("no worktree any more")]
    public async Task Opening_is_refused_while_a_limit_is_full_or_a_terminal_is_open(string refusal)
    {
        using var taken = refusal == "already open" ? _holds.TryOpen(_run.Id) : null;
        if (refusal == "at its parallel limit") _concurrency.TryEnter(Slot);
        // Removed between the request being checked and the run being claimed.
        if (refusal == "no worktree any more") _run.WorktreePath = "/gone";
        _db.Context.SaveChanges();
        var (server, client) = WebSocketPair.Create();

        // Refused at once; a terminal that opens instead would stay open.
        await Service().RunAsync(server, _run.Id, _agent.Id, null, 80, 24, TestContext.Current.CancellationToken)
            .WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        var buffer = new byte[1024];
        var said = await client.ReceiveAsync(buffer, TestContext.Current.CancellationToken);
        Assert.Contains(refusal, Encoding.UTF8.GetString(buffer, 0, said.Count));
        Assert.Empty(await _db.Fresh().AgentTokens.ToListAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>A socket pair whose client answers the server's close frame, which the bridge waits for.</summary>
    private static (WebSocket Server, WebSocket Client) Browser()
    {
        var (server, client) = WebSocketPair.Create();
        _ = Task.Run(async () =>
        {
            var buffer = new byte[4096];
            while ((await client.ReceiveAsync(buffer, CancellationToken.None)).MessageType != WebSocketMessageType.Close) { }
            await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        });
        return (server, client);
    }

    /// <summary>A terminal whose child runs until <see cref="Exit"/>.</summary>
    private sealed class ExitablePty : IPtyConnection
    {
        private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _read = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ExitablePty() => ReaderStream = new UntilExit(this);

        /// <summary>Completes once the terminal's output is being read.</summary>
        public Task Read => _read.Task;
        public Stream ReaderStream { get; }
        public Stream WriterStream { get; } = Stream.Null;
        public bool SupportsCancellableRead => true;
        public int Pid => 0;
        public int ExitCode => _exited.Task.IsCompleted ? _exited.Task.Result : 0;
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;

        public void Exit(int code)
        {
            if (!_exited.TrySetResult(code)) return;
            // Porta.Pty constructs these itself; its constructor is internal.
            ProcessExited?.Invoke(this, (PtyExitedEventArgs)Activator.CreateInstance(
                typeof(PtyExitedEventArgs), BindingFlags.Instance | BindingFlags.NonPublic, null, [code], null)!);
        }

        public void Kill() => Exit(137);
        public void Resize(int cols, int rows) { }
        public bool WaitForExit(int milliseconds) => _exited.Task.IsCompleted;
        public void Dispose() { }

        private sealed class UntilExit(ExitablePty pty) : MemoryStream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                pty._read.TrySetResult();
                await pty._exited.Task.WaitAsync(cancellationToken);
                return 0;
            }
        }
    }
}
