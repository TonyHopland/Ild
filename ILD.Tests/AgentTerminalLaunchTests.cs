using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace ILD.Tests;

/// <summary>Every adapter's launch for an agent terminal, and what it saves of it (ADR-0055).</summary>
public sealed class AgentTerminalLaunchTests : IDisposable
{
    private const string Worktree = "/fake-worktrees/run";
    private const string OtherWorktree = "/fake-worktrees/run2";
    private const string RealSecret = "REAL-SECRET-0123456789";

    // A real folder: without a run home the adapters write the CLI's settings on this machine.
    private readonly string _home = Directory.CreateTempSubdirectory("ild-terminal-home-").FullName;
    private string Config => _home + "/.claude.json";
    private string Settings => _home + "/.claude/settings.json";
    // Where Copilot and Antigravity keep what is one run's on ILD's own machine.
    private string CopilotRunHome => Path.Combine(AgentIsolation.ScratchRoot, "ild-copilot-home", _run.Id.ToString("N"));
    private string AgyRunHome => Path.Combine(AgentIsolation.ScratchRoot, "ild-agy-home", _run.Id.ToString("N"));

    private readonly TestDb _db = new();
    private readonly ModelGatewayRegistry _gateway = new();
    private readonly FakeRunHost _host = new FakeRunHost().WithDirectory(Worktree);
    // What the fake OpenCode holds: each session's folder and last update.
    private readonly Dictionary<string, (string Directory, long Updated)> _openCodeSessions = new();
    private bool _codexHangs;
    private bool _openCodeMissing;
    private bool _openCodeFull;
    private readonly ServiceProvider _services;
    private readonly LoopRun _run;

    public AgentTerminalLaunchTests()
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        _run = new LoopRun { Id = Guid.NewGuid(), WorkItemId = "1", LoopTemplateVersionId = version.Id };
        _db.Context.AddRange(template, version, _run);
        _db.Context.SaveChanges();

        var caFile = Path.Combine(_home, "gateway.pem");
        File.WriteAllText(caFile, "certificate");
        using var key = ECDsa.Create();
        var certificate = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        var services = new ServiceCollection();
        services.AddSingleton<IModelGatewayRegistry>(_gateway);
        services.AddSingleton<IRunHost>(_host);
        services.AddSingleton<IRunWorkspace>(_host);
        services.AddSingleton<IRunFiles>(_host);
        services.AddSingleton(new GatewayTlsEndpoint(8442, certificate, caFile));
        services.AddSingleton<IAdapterSessionSnapshotStore>(new AdapterSessionSnapshotStore(_db.Context));
        _services = services.BuildServiceProvider();
        _host.Script = Script;
    }

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    // The commands an adapter runs beside the terminal.
    private FakeCommandScript Script(RunCommand command)
    {
        var args = command.Start.ArgumentList.ToList();
        if (args is ["debug", "models", ..])
            return _codexHangs ? FakeCommandScript.Hangs() : FakeCommandScript.Prints("""{"models":[{"slug":"old","upgrade":{"model":"new"}},{"slug":"new","upgrade":null}]}""");
        if (args is ["session", "list", ..])
            return FakeCommandScript.Prints(JsonSerializer.Serialize(
                _openCodeSessions.Select(s => new { id = s.Key, directory = s.Value.Directory, updated = s.Value.Updated })));
        if (args is ["session", "export", _, var id])
            return _openCodeMissing ? FakeCommandScript.Exits(127)
                : _openCodeSessions.ContainsKey(id) ? FakeCommandScript.Prints("{\"messages\":[]}") : FakeCommandScript.Exits(1);
        if (args is ["session", "import", ..] && _openCodeFull)
            throw new RunFileDoesNotFitException("No space left on device");
        return FakeCommandScript.Exits(0);
    }

    private IProcessEnvironment Environment() => new TestProcessEnvironment { { "HOME", _home }, { "ILD_API_URL", "http://127.0.0.1:8080" } };

    private IAgentAdapter Adapter(string type = "claude-code")
    {
        var scopes = _services.GetRequiredService<IServiceScopeFactory>();
        return type switch
        {
            "claude-code" => new ClaudeCodeAdapter(scopes, environment: Environment()),
            "codex" => new CodexAdapter(scopes, environment: Environment()),
            "copilot" => new CopilotAdapter(scopes, environment: Environment()),
            "opencode" => new OpenCodeAdapter(scopes, environment: Environment()),
            "pi" => new PiAdapter(scopes, environment: Environment()),
            "agy" => new AgyAdapter(scopes, environment: Environment()),
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };
    }

    private AgentExecutionContext Context(string session, bool continued, string type = "claude-code", string keyPrefix = "sk-ant-api03-") => new(
        new AiProvider
        {
            Id = Guid.NewGuid(), Name = "p", Type = type, Model = "opus", ApiKey = keyPrefix + RealSecret,
            BaseUrl = type is "pi" or "opencode" ? "https://models.example/v1" : "",
        },
        string.Empty, new LoopRunContext(_run.Id, "1", "t", "", Worktree, "b", [], null), 0, CancellationToken.None,
        SessionId: session, IncomingSessionId: continued ? session : null, ManageSession: true, AgentApiToken: "agent-token");

    private static string NewId(string type) => type == "opencode" ? "ses_" + Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString();

    private string PiSessionFile(string id) => Path.Combine(AgentIsolation.ScratchRoot, "ild-pi-sessions", _run.Id.ToString("N"), $"2026_{id}.jsonl");

    // Puts a session of the folder where the CLI keeps them, or lets the one there gain something.
    private void WriteSession(string type, string id, string folder, int turns = 1)
    {
        var more = string.Concat(Enumerable.Repeat("{}\n", turns));
        var run = _run.Id.ToString("N");
        switch (type)
        {
            case "claude-code":
                _host.WithFile($"{_home}/.claude/projects/{folder.Replace('/', '-')}/{id}.jsonl", more);
                break;
            case "codex":
                _host.WithFile(
                    Path.Combine(AgentIsolation.ScratchRoot, "ild-codex-home", run, "sessions", $"rollout-2026-01-01T00-00-00-{id}.jsonl"),
                    JsonSerializer.Serialize(new { type = "session_meta", payload = new { id, cwd = folder } }) + "\n" + more);
                break;
            case "copilot":
                _host.WithFile(
                    $"{CopilotRunHome}/session-state/{id}/events.jsonl",
                    JsonSerializer.Serialize(new { type = "session.start", data = new { context = new { cwd = folder } } }) + "\n" + more);
                break;
            case "opencode":
                _openCodeSessions[id] = (folder, turns);
                break;
            case "pi":
                _host.WithFile(
                    PiSessionFile(id),
                    JsonSerializer.Serialize(new { type = "session", id, cwd = folder }) + "\n" + more);
                break;
            case "agy":
                _host.WithDirectory($"{AgyRunHome}/.gemini/antigravity-cli/brain/{id}");
                _host.WithFile(
                    AgyAdapter.ConversationPath(AgyRunHome, id),
                    Encoding.UTF8.GetString(AgyAdapter.LengthPrefixed("file://" + folder)) + more);
                break;
        }
    }

    [Theory]
    [InlineData("claude-code", "--permission-mode bypassPermissions", "--print --output-format", "--session-id {id}|--model opus")]
    [InlineData("codex", "--dangerously-bypass-approvals-and-sandbox --no-daemon notice.model_migrations={\"old\"=\"new\"}", "exec --json --add-dir -", "-m opus")]
    [InlineData("copilot", "--allow-all --no-auto-update", "-p --no-color", "--session-id={id}|--model opus")]
    [InlineData("opencode", "--standalone --auto", "run --model --format", "--auto")]
    [InlineData("pi", "--no-approve --session-id", "--mode", "--session-id {id}|--model opus")]
    [InlineData("agy", "--dangerously-skip-permissions --no-server --settings", "-p --output-format --disable-slash-commands", "--model opus")]
    public async Task The_launch_opens_the_terminal_UI_with_ILDs_tools_a_placeholder_and_no_real_credential(string type, string has, string lacks, string picks)
    {
        // A run with a home of its own, as in a container: ILD's home holds the logins, which the launch must not carry over.
        _host.RunHome = $"/fake-homes/{_run.Id:N}";
        Plant(".claude/.credentials.json", """{"claudeAiOauth":{"accessToken":"SECRET"}}""".Replace("SECRET", RealSecret));
        Plant(".codex/auth.json", """{"tokens":{"access_token":"SECRET","refresh_token":"SECRET"}}""".Replace("SECRET", RealSecret));
        Plant(".copilot/config.json", """{"lastLoggedInUser":{"host":"h","login":"l"},"authTokens":{"h:l":{"token":"SECRET"}}}""".Replace("SECRET", RealSecret));
        // As a step before this one leaves it.
        var leftLogin = $"{_host.RunHome}/.codex/auth.json";
        _host.WithFile(leftLogin, "{}");
        var session = NewId(type);

        var agent = await Adapter(type).OpenInteractiveAsync(Context(session, continued: false, type));

        var arguments = agent.Command.Start.ArgumentList.ToList();
        Assert.All(has.Split(' '), flag => Assert.Contains(flag, arguments));
        Assert.All(lacks.Split(' '), flag => Assert.DoesNotContain(flag, arguments));
        Assert.All(picks.Replace("{id}", session).Split('|'), pick => Assert.Contains(pick, string.Join(' ', arguments)));
        Assert.False(agent.Command.Start.RedirectStandardInput);
        Assert.False(agent.Command.Start.RedirectStandardOutput);
        var written = _host.Contents()
            .Concat(_host.WrittenStreams.Select(w => Encoding.UTF8.GetString(w.Content)))
            .Concat(agent.Command.Files.Where(File.Exists).Select(File.ReadAllText));
        var given = string.Join('\n', arguments.Concat(agent.Command.Environment!.Values).Concat(written));
        Assert.DoesNotContain(RealSecret, given);
        // The ILD tools' server is told which run it serves.
        Assert.Contains("ILD_LOOP_RUN_ID", given);
        // The terminal UI of Codex would use a login an earlier step left.
        Assert.Equal(type != "codex", await _host.FileExistsAsync(leftLogin, TestContext.Current.CancellationToken));
        var placeholder = System.Text.RegularExpressions.Regex.Matches(given, "(gho_)?ildgw_[A-Za-z0-9_-]+").Select(m => m.Value).First();
        Assert.Equal(GatewayTokenState.Active, _gateway.Lookup(placeholder, out _));

        await agent.DisposeAsync();

        Assert.Equal(GatewayTokenState.Ended, _gateway.Lookup(placeholder, out _));
    }

    private void Plant(string file, string content)
    {
        var path = Path.Combine(_home, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Theory]
    [InlineData("claude-code")]
    [InlineData("codex")]
    [InlineData("copilot")]
    [InlineData("opencode")]
    [InlineData("pi")]
    [InlineData("agy")]
    public async Task A_session_that_is_not_there_to_continue_refuses_the_open(string type)
    {
        var id = NewId(type);

        Assert.False(await Adapter(type).HasSessionAsync(Context("s", continued: false, type).Provider, _run.Id, Worktree, id, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<AgentTerminalRefusedException>(() => Adapter(type).OpenInteractiveAsync(Context(id, continued: true, type)));
    }

    [Theory]
    [InlineData("claude-code", "--resume {id}")]
    [InlineData("codex", "resume {id}")]
    [InlineData("copilot", "--resume={id}")]
    [InlineData("opencode", "--session {id}")]
    [InlineData("pi", "--session {path}")]
    [InlineData("agy", "--conversation {id}")]
    public async Task A_continued_session_is_saved_with_those_the_terminal_started_in_this_worktree(string type, string resume)
    {
        var (loop, untouched, started, elsewhere) = (NewId(type), NewId(type), NewId(type), NewId(type));
        WriteSession(type, loop, Worktree);
        WriteSession(type, untouched, Worktree);
        var adapter = Adapter(type);
        // Also one no step got to save, as a halted one's.
        Assert.True(await adapter.HasSessionAsync(Context("s", continued: false, type).Provider, _run.Id, Worktree, loop, TestContext.Current.CancellationToken));

        await using var agent = await adapter.OpenInteractiveAsync(Context(loop, continued: true, type));

        var launched = string.Join(' ', agent.Command.Start.ArgumentList);
        Assert.Contains(resume.Replace("{id}", loop).Replace("{path}", PiSessionFile(loop)), launched);
        Assert.False(await adapter.HasSessionAsync(Context("s", continued: false, type).Provider, _run.Id, Worktree, "../" + loop, TestContext.Current.CancellationToken));
        // Claude Code's subagents write below the session that started them, and are no sessions of their own.
        if (type == "claude-code") _host.WithFile($"{_home}/.claude/projects/-fake-worktrees-run/{loop}/subagents/agent-1.jsonl", "{}\n");
        WriteSession(type, loop, Worktree, turns: 2);
        WriteSession(type, started, Worktree);
        // Pi's sessions are in a folder of the run's own, so it has none of another worktree's to leave alone.
        if (type != "pi") WriteSession(type, elsewhere, OtherWorktree);
        await agent.SaveSessionsAsync(TestContext.Current.CancellationToken);

        var saved = await new AdapterSessionSnapshotStore(_db.Fresh()).ListMetadataForRunAsync(_run.Id, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { loop, started }.Order(), saved.Select(s => s.SessionId).Order());
        Assert.True(await adapter.HasSessionAsync(Context("s", continued: false, type).Provider, _run.Id, Worktree, started, TestContext.Current.CancellationToken));

        // Only what changed since it was stored is stored again.
        await _db.Fresh().AdapterSessionSnapshots.ExecuteDeleteAsync(TestContext.Current.CancellationToken);
        await agent.SaveSessionsAsync(TestContext.Current.CancellationToken);
        Assert.Empty(await new AdapterSessionSnapshotStore(_db.Fresh()).ListMetadataForRunAsync(_run.Id, TestContext.Current.CancellationToken));
        WriteSession(type, started, Worktree, turns: 3);
        await agent.SaveSessionsAsync(TestContext.Current.CancellationToken);
        saved = await new AdapterSessionSnapshotStore(_db.Fresh()).ListMetadataForRunAsync(_run.Id, TestContext.Current.CancellationToken);
        Assert.Equal([started], saved.Select(s => s.SessionId));
    }

    [Fact]
    public async Task A_Claude_terminal_counts_only_what_it_added_and_a_later_step_does_not_count_it_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var (loop, started) = (NewId("claude-code"), NewId("claude-code"));
        string PathOf(string id) => $"{_home}/.claude/projects/-fake-worktrees-run/{id}.jsonl";
        var earlier = DateTimeOffset.UtcNow.AddHours(-1);
        var held = Message("m1", earlier, input: 100, output: 10) + CostState(loop, 1.00m, input: 100, output: 10);
        _host.WithFile(PathOf(loop), held);
        await using var agent = await Adapter().OpenInteractiveAsync(Context(loop, continued: true));
        Assert.Empty(await agent.SaveSessionsAsync(ct));

        // The second line is still being written, so only the first is read.
        var added = held + Message("m2", DateTimeOffset.UtcNow.AddSeconds(1), input: 200, output: 20);
        _host.WithFile(PathOf(loop), added + "{\"type\":\"assis");
        var open = Assert.Single(await agent.SaveSessionsAsync(ct)).Used;
        Assert.Equal((200L, 20L, (decimal?)null), (open.InputTokens, open.OutputTokens, open.CostUsd));

        added += CostState(loop, 1.50m, input: 350, output: 35);
        _host.WithFile(PathOf(loop), added);
        // A session started in the terminal, which holds a copy of an earlier message as a fork does.
        _host.WithFile(PathOf(started), Message("m1", earlier, input: 100, output: 10) + Message("m3", DateTimeOffset.UtcNow.AddSeconds(2), input: 7, output: 3));
        var used = (await agent.SaveSessionsAsync(ct)).ToDictionary(u => u.SessionId, u => u.Used);
        Assert.Equal((250L, 25L, 0.50m), (used[loop].InputTokens, used[loop].OutputTokens, used[loop].CostUsd));
        Assert.Equal((7L, 3L), (used[started].InputTokens, used[started].OutputTokens));

        // The loop then resumes the session: Claude counts on from the totals it recorded.
        var before = await AdapterUsageParser.ParseClaudeSessionTotalsBeforeAsync(added.Split('\n').Reverse().ToAsyncEnumerable(), loop);
        var step = AdapterUsageParser.ParseClaude(
            """{"type":"result","total_cost_usd":1.7,"modelUsage":{"opus":{"inputTokens":390,"outputTokens":39,"cacheReadInputTokens":0,"cacheCreationInputTokens":0,"costUSD":1.7}}}""", before)!;
        Assert.Equal((40L, 4L, 0.20m), (step.InputTokens, step.OutputTokens, step.CostUsd));

    }

    private static string Message(string id, DateTimeOffset at, long input, long output) => JsonSerializer.Serialize(new
    {
        type = "assistant", timestamp = at.ToString("O"),
        message = new { id, model = "opus", usage = new { input_tokens = input, output_tokens = output } },
    }) + "\n";

    private static string CostState(string sessionId, decimal cost, long input, long output) => JsonSerializer.Serialize(new
    {
        type = "cost-state", sessionId, totalCostUSD = cost,
        modelUsage = new { opus = new { inputTokens = input, outputTokens = output, cacheReadInputTokens = 0, cacheCreationInputTokens = 0, costUSD = cost } },
    }) + "\n";

    [Fact]
    public async Task A_Codex_fork_whose_parent_is_gone_is_not_counted_and_that_is_logged()
    {
        var ct = TestContext.Current.CancellationToken;
        var logger = new RecordingLogger<CodexAdapter>();
        var adapter = new CodexAdapter(
            _services.GetRequiredService<IServiceScopeFactory>(), logger, Environment());
        var id = NewId("codex");
        await using var agent = await adapter.OpenInteractiveAsync(Context(id, continued: false, "codex"));
        WriteSession("codex", id, Worktree);
        var rollout = Path.Combine(
            AgentIsolation.ScratchRoot, "ild-codex-home", _run.Id.ToString("N"), "sessions", $"rollout-2026-01-01T00-00-00-{id}.jsonl");
        _host.WithFile(rollout, JsonSerializer.Serialize(
            new { type = "session_meta", payload = new { id, cwd = Worktree, forked_from_id = NewId("codex") } }) + "\n");

        Assert.Empty(await agent.SaveSessionsAsync(ct));

        Assert.Contains(logger.Warnings, m => m.Contains("forked from is not there"));
    }

    // A fork copies the message of the session it came from, which that session's total takes in.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_message_a_Claude_fork_copied_counts_once_whichever_session_is_read_first(bool forkFirst)
    {
        var terminal = new AdapterUsageParser.TerminalEntries(DateTimeOffset.UtcNow.AddMinutes(-1));
        var original = new AdapterUsageParser.ClaudeTally(terminal, "original", ClaudeSessionTotals.None);
        var fork = new AdapterUsageParser.ClaudeTally(terminal, "fork", ClaudeSessionTotals.None);
        var message = Message("m", DateTimeOffset.UtcNow, input: 200, output: 20);
        (AdapterUsageParser.SessionTally Tally, string Lines)[] files =
            [(original, message + CostState("original", 1m, input: 200, output: 20)), (fork, message)];
        foreach (var (tally, lines) in forkFirst ? files.Reverse() : files)
            foreach (var line in lines.Split('\n'))
                tally.AddLine(line);

        Assert.Equal((200L, 0L), (original.Used!.InputTokens, fork.Used!.InputTokens));
    }

    [Fact]
    public async Task A_read_that_fails_partway_loses_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var line = """{"type":"usage","id":"a","timestamp":"2999-01-01T00:00:00Z","usage":{"input":10,"output":1}}""" + "\n";
        _host.WithFile("/s.jsonl", line + line.Replace("\"a\"", "\"b\""));
        var terminal = new AdapterUsageParser.TerminalEntries(DateTimeOffset.UtcNow);
        var reader = new TerminalSessionReader();
        Task<AdapterUsageParser.SessionTally> Read() => reader.ReadAsync(
            _host, line.Length, "s", "/s.jsonl", 0, () => Task.FromResult<AdapterUsageParser.SessionTally>(new AdapterUsageParser.PiTally(terminal)), ct);
        // The second piece read forward fails, once the first line has been added.
        var reads = 0;
        _host.OnReadRange = (_, offset) => { if (offset == line.Length && ++reads == 2) throw new IOException("gone"); };

        await Assert.ThrowsAsync<IOException>(Read);

        Assert.Equal(20, (await Read()).Used!.InputTokens);
    }

    [Fact]
    public async Task A_Copilot_session_is_restored_from_the_store()
    {
        var id = NewId("copilot");
        await new AdapterSessionSnapshotStore(_db.Context).ReplaceAsync(
            new SessionSnapshotKey(_run.Id, null, Adapter("copilot").Name, id), SessionSnapshotFormats.CopilotJsonl,
            new MemoryStream("{\"restored\":true}\n"u8.ToArray()), TestContext.Current.CancellationToken);

        await using var agent = await Adapter("copilot").OpenInteractiveAsync(Context(id, continued: true, "copilot"));

        Assert.Equal("{\"restored\":true}\n", _host.ReadText($"{CopilotRunHome}/session-state/{id}/events.jsonl"));
    }

    [Fact]
    public async Task An_Antigravity_conversation_is_saved_when_written_though_no_longer_and_not_while_its_log_holds_turns()
    {
        var (grown, logged) = (NewId("agy"), NewId("agy"));
        WriteSession("agy", grown, Worktree);
        WriteSession("agy", logged, Worktree);
        // Read a few bytes at a time, so the worktree's name lies across pieces.
        var adapter = new AgyAdapter(_services.GetRequiredService<IServiceScopeFactory>(), environment: Environment()) { SessionPieceBytes = 7 };
        await using var agent = await adapter.OpenInteractiveAsync(Context(NewId("agy"), continued: false, "agy"));

        WriteSession("agy", grown, Worktree);
        WriteSession("agy", logged, Worktree);
        _host.WithFile(AgyAdapter.ConversationPath(AgyRunHome, logged) + "-wal", "turns");
        await agent.SaveSessionsAsync(TestContext.Current.CancellationToken);

        var saved = await new AdapterSessionSnapshotStore(_db.Fresh()).ListMetadataForRunAsync(_run.Id, TestContext.Current.CancellationToken);
        Assert.Equal([grown], saved.Select(s => s.SessionId));

        // What was skipped is tried again, though not written since.
        await _host.DeleteAsync([AgyAdapter.ConversationPath(AgyRunHome, logged) + "-wal"], TestContext.Current.CancellationToken);
        await agent.SaveSessionsAsync(TestContext.Current.CancellationToken);
        saved = await new AdapterSessionSnapshotStore(_db.Fresh()).ListMetadataForRunAsync(_run.Id, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { grown, logged }.Order(), saved.Select(s => s.SessionId).Order());
    }

    [Fact]
    public async Task A_session_that_cannot_be_saved_leaves_the_others_to_save_and_is_tried_again()
    {
        var turn = new FailingSaveTurn();

        Assert.Single((await turn.SaveInteractiveSessionsAsync(TestContext.Current.CancellationToken)).Failures);
        Assert.Single((await turn.SaveInteractiveSessionsAsync(TestContext.Current.CancellationToken)).Failures);

        Assert.Equal(["a", "b", "a"], turn.Tried);
    }

    private sealed class FailingSaveTurn : CliAgentTurn
    {
        public List<string> Tried { get; } = [];
        public override string BinaryPath => "cli";
        public override Task<AgentLaunch> LaunchAsync() => throw new NotSupportedException();
        public override Task ReadStdoutAsync(StreamReader stdout) => throw new NotSupportedException();
        public override StreamResult ParseStream() => throw new NotSupportedException();

        protected override Task<IReadOnlyDictionary<string, long?>> SessionStampsAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyDictionary<string, long?>>(new Dictionary<string, long?> { ["a"] = 1, ["b"] = 1 });

        protected override Task<bool> SaveInteractiveSessionAsync(string sessionId, CancellationToken ct)
        {
            Tried.Add(sessionId);
            return sessionId == "a" ? throw new IOException("too large") : Task.FromResult(true);
        }
    }

    [Fact]
    public async Task A_Codex_model_list_that_hangs_is_killed_and_does_not_keep_the_terminal_from_opening()
    {
        _codexHangs = true;
        var adapter = new CodexAdapter(_services.GetRequiredService<IServiceScopeFactory>(), environment: Environment())
        {
            ModelListTimeout = TimeSpan.FromMilliseconds(100),
        };

        await using var agent = await adapter.OpenInteractiveAsync(Context(NewId("codex"), continued: false, "codex"));

        Assert.True(Assert.Single(_host.StartedProcesses).HasExited);
        Assert.DoesNotContain(agent.Command.Start.ArgumentList, a => a.StartsWith("notice.model_migrations", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, "install or update OpenCode")]
    [InlineData(false, "could not be restored")]
    public async Task Continuing_an_OpenCode_session_that_cannot_open_says_why(bool missing, string why)
    {
        var id = NewId("opencode");
        await new AdapterSessionSnapshotStore(_db.Context).ReplaceAsync(
            new SessionSnapshotKey(_run.Id, null, Adapter("opencode").Name, id), SessionSnapshotFormats.OpenCodeJson,
            new MemoryStream("{}"u8.ToArray()), TestContext.Current.CancellationToken);
        _openCodeMissing = missing;
        _openCodeFull = !missing;

        var refused = await Assert.ThrowsAsync<AgentTerminalRefusedException>(
            () => Adapter("opencode").OpenInteractiveAsync(Context(id, continued: true, "opencode")));

        Assert.Contains(why, refused.Message);
    }

    [Theory]
    [InlineData("copilot", ".copilot/mcp-config.json")]
    [InlineData("copilot", ".copilot/config.json")]
    [InlineData("agy", ".gemini/config/mcp_config.json")]
    [InlineData("agy", ".gemini/antigravity-cli/settings.json")]
    public async Task On_ILDs_own_machine_a_launch_leaves_the_users_own_settings_as_they_were(string type, string file)
    {
        const string mine = """{"mine":true}""";
        Plant(file, mine);

        await (await Adapter(type).OpenInteractiveAsync(Context(NewId(type), continued: false, type))).DisposeAsync();

        Assert.Equal(mine, File.ReadAllText(Path.Combine(_home, file)));
    }

    [Theory]
    [InlineData("sk-ant-api03-", "ANTHROPIC_API_KEY")]
    [InlineData("sk-ant-oat01-", "CLAUDE_CODE_OAUTH_TOKEN")]
    public async Task Claude_Codes_first_run_prompts_are_answered_and_the_placeholders_approval_is_taken_back(string keyPrefix, string variable)
    {
        File.WriteAllText(Config, """{"theme":"dark","projects":{"/other":{"hasTrustDialogAccepted":false}}}""");

        var agent = await Adapter().OpenInteractiveAsync(Context("s-new", continued: false, keyPrefix: keyPrefix));

        var placeholder = agent.Command.Environment![variable]!;
        Assert.Equal(GatewayTokenState.Active, _gateway.Lookup(placeholder, out _));
        Assert.Equal("http://127.0.0.1:8080/gateway/anthropic", agent.Command.Environment["ANTHROPIC_BASE_URL"]);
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

        await (await Adapter().OpenInteractiveAsync(Context("s", continued: false, keyPrefix: "sk-ant-oat01-"))).DisposeAsync();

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
        await (await Adapter().OpenInteractiveAsync(Context("s2", continued: false, keyPrefix: "sk-ant-oat01-"))).DisposeAsync();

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

    [Theory]
    [InlineData("{ broken")]
    // A person's comments would be lost by writing the file.
    [InlineData("// mine\n{}")]
    public async Task A_configuration_file_that_cannot_be_read_refuses_the_open_and_is_left_alone(string written)
    {
        File.WriteAllText(Config, written);

        var refused = await Assert.ThrowsAsync<AgentTerminalRefusedException>(() => Adapter().OpenInteractiveAsync(Context("s", continued: false)));

        Assert.Contains(Config, refused.Message);
        Assert.Equal(written, File.ReadAllText(Config));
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
        var agent = await adapter.OpenInteractiveAsync(Context("s", continued: false) with { RunContext = new LoopRunContext(_run.Id, "1", "t", "", Path.GetTempPath(), "b", [], null) });
        lease.Verify(l => l.Dispose(), Times.Never);
        await agent.DisposeAsync();
        lease.Verify(l => l.Dispose(), Times.Once);
    }
}
