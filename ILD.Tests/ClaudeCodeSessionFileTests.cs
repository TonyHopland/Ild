using ILD.Core.Services.RunHosts.Local;
using System.Text;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests;

/// <summary>
/// Claude keeps its session files under <c>$HOME/.claude/projects</c>, in the shared
/// credential store the agent can write. ILD restores and saves them only as the
/// agent: a link planted there is replaced or ignored, never followed, and a
/// planted directory never fails the run. The adapter is given its own <c>HOME</c>.
/// </summary>
public sealed class ClaudeCodeSessionFileTests : IAsyncLifetime
{
    private const string SessionId = "claude-sess";

    private readonly string _home = Directory.CreateTempSubdirectory("ild-claude-session-home-").FullName;
    private readonly string _worktree = Directory.CreateTempSubdirectory("ild-claude-session-wt-").FullName;
    private readonly Guid _runId = Guid.NewGuid();
    private readonly TestProcessEnvironment _environment = new();
    private readonly SnapshotSqlRecorder _sql = new();
    private readonly ListLogger<SessionSnapshotMigrationService> _migrationLog = new();
    private SqliteConnection _connection = null!;
    private ServiceProvider _services = null!;

    private string SessionPath => ClaudeCodeAdapter.GetSessionFilePath(
        _worktree, SessionId, _environment)!;

    public async ValueTask InitializeAsync()
    {
        _environment.Set("HOME", _home);

        _connection = new SqliteConnection("Filename=:memory:");
        await _connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddSingleton<ILD.Core.Services.RunHosts.IRunWorkspace>(LocalRunHost.Shared);
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection).AddInterceptors(_sql));
        services.AddScoped<IAdapterSessionSnapshotStore, AdapterSessionSnapshotStore>();
        _services = services.BuildServiceProvider();

        await using var db = CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = $"template-{_runId:N}", RecoveryPolicy = RecoveryPolicy.AutoResume };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        db.LoopTemplates.Add(template);
        db.LoopTemplateVersions.Add(version);
        db.LoopRuns.Add(new LoopRun
        {
            Id = _runId,
            WorkItemId = Guid.NewGuid().ToString(),
            LoopTemplateVersionId = version.Id,
            Status = LoopRunStatus.Running,
            RecoveryPolicy = RecoveryPolicy.AutoResume,
        });
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _connection.DisposeAsync();
        foreach (var dir in new[] { _home, _worktree })
        {
            if (OperatingSystem.IsLinux())
            {
                foreach (var nested in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories))
                {
                    try { File.SetUnixFileMode(nested, File.GetUnixFileMode(nested) | UnixFileMode.UserWrite); } catch { }
                }
            }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Session_files_live_under_the_home_the_claude_child_runs_with()
    {
        var ownProjects = Path.Combine(_home, ".claude", "projects") + Path.DirectorySeparatorChar;

        Assert.StartsWith(ownProjects, ClaudeCodeAdapter.GetSessionFilePath(_worktree, SessionId, _environment));
    }

    [Fact]
    public async Task Restore_replaces_a_planted_link_without_touching_its_target()
    {
        await SeedSnapshotAsync("{\"session_id\":\"claude-sess\",\"type\":\"assistant\",\"text\":\"restored\"}\n");
        var victim = Path.Combine(_home, "orchestrator-owned.txt");
        File.WriteAllText(victim, "victim");
        Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
        File.CreateSymbolicLink(SessionPath, victim);

        await RunAsync();

        Assert.Equal("victim", File.ReadAllText(victim));
        Assert.Null(new FileInfo(SessionPath).LinkTarget);
        Assert.Contains("restored", File.ReadAllText(SessionPath));
    }

    [Fact]
    public async Task Restore_replaces_a_planted_read_only_directory_and_the_run_goes_ahead()
    {
        await SeedSnapshotAsync("{\"session_id\":\"claude-sess\",\"type\":\"assistant\",\"text\":\"restored\"}\n");
        var locked = Directory.CreateDirectory(Path.Combine(SessionPath, "locked")).FullName;
        File.WriteAllText(Path.Combine(locked, "file"), "x");
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        await RunAsync();

        Assert.Contains("restored", File.ReadAllText(SessionPath));
    }

    [Fact]
    public async Task Persist_saves_the_session_file_claude_left()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
        File.WriteAllText(SessionPath, "{\"session_id\":\"claude-sess\",\"type\":\"assistant\",\"text\":\"saved\"}\n");

        await RunAsync();

        Assert.Equal(File.ReadAllBytes(SessionPath), await StoredAsync());
        Assert.Equal("claude-jsonl", (await MetadataAsync())?.Format);
    }

    [Fact]
    public async Task Persist_never_reads_through_a_planted_link()
    {
        var secret = Path.Combine(_home, "orchestrator-secret.txt");
        File.WriteAllText(secret, "{\"secret\":\"do-not-copy\"}\n");
        Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
        File.CreateSymbolicLink(SessionPath, secret);

        await RunAsync();

        Assert.Null(await MetadataAsync());
    }

    [Fact]
    public async Task Each_turn_stores_only_what_the_session_file_gained_and_restore_brings_it_back_byte_identical()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
        File.WriteAllText(SessionPath, "{\"session_id\":\"claude-sess\",\"turn\":1,\"text\":\"café\"}\n");
        await RunAsync();
        var afterFirst = await ChunksAsync();

        File.AppendAllText(SessionPath, "{\"session_id\":\"claude-sess\",\"turn\":2}\n{\"session_id\":\"claude-sess\",\"turn\":2,\"text\":\"more\"}\n");
        await RunAsync();
        var afterSecond = await ChunksAsync();

        Assert.Equal(afterFirst.Count + 1, afterSecond.Count);
        Assert.All(afterFirst.Zip(afterSecond), pair => Assert.Equal(pair.First.Data, pair.Second.Data));
        Assert.Equal(File.ReadAllBytes(SessionPath), await StoredAsync());
        Assert.Equal(new FileInfo(SessionPath).Length, (await MetadataAsync())!.ByteLength);

        var unchanged = await MetadataAsync();
        await RunAsync();
        Assert.Equal(unchanged, await MetadataAsync());

        var original = File.ReadAllBytes(SessionPath);
        File.Delete(SessionPath);
        await RunAsync();
        Assert.Equal(original, File.ReadAllBytes(SessionPath));
        Assert.Equal(original, await StoredAsync());
    }

    [Theory]
    [InlineData("{\"session_id\":\"claude-sess\",\"turn\":1,\"text\":\"REWRITTEN first line\"}\n{\"session_id\":\"claude-sess\",\"turn\":1}\n{\"extra\":\"line making the file longer than before\"}\n")]
    [InlineData("{\"session_id\":\"claude-sess\",\"compacted\":true}\n")]
    public async Task A_rewritten_session_file_replaces_what_was_stored_and_later_turns_append_to_it(string rewritten)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
        File.WriteAllText(SessionPath, "{\"session_id\":\"claude-sess\",\"turn\":1,\"text\":\"original first line\"}\n{\"session_id\":\"claude-sess\",\"turn\":1}\n");
        await RunAsync();

        File.WriteAllText(SessionPath, rewritten);
        await RunAsync();
        Assert.Equal(Encoding.UTF8.GetBytes(rewritten), await StoredAsync());
        var afterRewrite = await ChunksAsync();
        Assert.Equal(0, afterRewrite[0].RawOffset);

        File.AppendAllText(SessionPath, "{\"session_id\":\"claude-sess\",\"turn\":3}\n");
        await RunAsync();
        Assert.Equal(afterRewrite.Count + 1, (await ChunksAsync()).Count);
        Assert.Equal(File.ReadAllBytes(SessionPath), await StoredAsync());
    }

    [Fact]
    public async Task A_turn_on_a_long_session_sends_less_than_a_megabyte_to_the_database()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
        File.WriteAllText(SessionPath, SyntheticTranscript.Lines(SessionId, 6 * 1024 * 1024, seed: 21));
        await RunAsync();

        File.AppendAllText(SessionPath, SyntheticTranscript.Lines(SessionId, 40 * 1024, seed: 22));
        _sql.Clear();
        await RunAsync();

        Assert.True(_sql.ParameterBytes < 1024 * 1024, $"the turn sent {_sql.ParameterBytes} bytes of parameters");
        Assert.Equal(File.ReadAllBytes(SessionPath), await StoredAsync());
    }

    [Fact]
    public async Task A_save_that_loses_a_race_to_another_writer_re_reads_and_still_stores_the_session_file()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
        File.WriteAllText(SessionPath, "{\"session_id\":\"claude-sess\",\"turn\":1}\n");
        await RunAsync();
        File.AppendAllText(SessionPath, "{\"session_id\":\"claude-sess\",\"turn\":2}\n");

        // Another writer lands between this turn's metadata read and its append.
        var raced = 0;
        var racing = new ServiceCollection();
        racing.AddSingleton<ILD.Core.Services.RunHosts.IRunWorkspace>(LocalRunHost.Shared);
        racing.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
        racing.AddScoped<IAdapterSessionSnapshotStore>(sp => new RacingSnapshotStore(
            new AdapterSessionSnapshotStore(sp.GetRequiredService<AppDbContext>()), async () =>
            {
                await AppendFromAnotherWriterAsync();
                Interlocked.Increment(ref raced);
            }));
        await using var racingServices = racing.BuildServiceProvider();

        await RunAsync(services: racingServices);

        Assert.Equal(1, raced);
        Assert.Equal(File.ReadAllBytes(SessionPath), await StoredAsync());
    }

    private async Task AppendFromAnotherWriterAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var stored = (await StoredAsync())!;
        var added = Encoding.UTF8.GetBytes("{\"session_id\":\"claude-sess\",\"writer\":\"another\"}\n");
        var whole = stored.Concat(added).ToArray();
        await using var db = CreateDbContext();
        var result = await new AdapterSessionSnapshotStore(db).AppendAsync(
            Key, SessionSnapshotFormats.ClaudeJsonl, new MemoryStream(added), stored.Length,
            SessionSnapshotFormats.TailHash(whole.AsSpan(Math.Max(0, whole.Length - SessionSnapshotFormats.TailWindow))), ct);
        Assert.Equal(SessionSnapshotAppendResult.Appended, result);
    }

    /// <summary>The real store, with <c>race</c> run once just before the first append reaches it.</summary>
    private sealed class RacingSnapshotStore(IAdapterSessionSnapshotStore inner, Func<Task> race) : IAdapterSessionSnapshotStore
    {
        private Func<Task>? _race = race;

        public async Task<SessionSnapshotAppendResult> AppendAsync(
            SessionSnapshotKey key, string format, Stream newRaw, long expectedByteLength, string newTailHash, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _race, null) is { } race) await race();
            return await inner.AppendAsync(key, format, newRaw, expectedByteLength, newTailHash, cancellationToken);
        }

        public Task<IReadOnlyList<SessionSnapshotMetadata>> ListMetadataForRunAsync(Guid loopRunId, CancellationToken cancellationToken = default)
            => inner.ListMetadataForRunAsync(loopRunId, cancellationToken);
        public Task<SessionSnapshotMetadata?> GetMetadataAsync(SessionSnapshotKey key, CancellationToken cancellationToken = default)
            => inner.GetMetadataAsync(key, cancellationToken);
        public Task ReplaceAsync(SessionSnapshotKey key, string format, Stream fullRaw, CancellationToken cancellationToken = default)
            => inner.ReplaceAsync(key, format, fullRaw, cancellationToken);
        public Task<Stream?> OpenReadAsync(SessionSnapshotKey key, long fromRawOffset = 0, CancellationToken cancellationToken = default)
            => inner.OpenReadAsync(key, fromRawOffset, cancellationToken);
        public Task<SessionSnapshotPage?> ReadTailAsync(SessionSnapshotKey key, int maxEvents, long? beforeRawOffset, CancellationToken cancellationToken = default)
            => inner.ReadTailAsync(key, maxEvents, beforeRawOffset, cancellationToken);
        public Task<SessionSnapshotPage?> ReadHeadAsync(SessionSnapshotKey key, CancellationToken cancellationToken = default)
            => inner.ReadHeadAsync(key, cancellationToken);
        public Task<bool> ForkAsync(SessionSnapshotKey source, SessionSnapshotKey destination, CancellationToken cancellationToken = default)
            => inner.ForkAsync(source, destination, cancellationToken);
        public Task<int> DeleteForRunAsync(Guid loopRunId, CancellationToken cancellationToken = default)
            => inner.DeleteForRunAsync(loopRunId, cancellationToken);
    }

    [Fact]
    public async Task A_save_the_database_refuses_never_fails_the_turn()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
        File.WriteAllText(SessionPath, "{\"session_id\":\"claude-sess\",\"turn\":1}\n");
        await RunAsync();
        File.AppendAllText(SessionPath, "{\"session_id\":\"claude-sess\",\"turn\":2}\n");
        _sql.FailWhen = command => WritesSnapshots(command.CommandText);

        await RunAsync();

        _sql.FailWhen = null;
        Assert.Equal("{\"session_id\":\"claude-sess\",\"turn\":1}\n", Encoding.UTF8.GetString((await StoredAsync())!));
    }

    [Fact]
    public async Task A_restore_that_fails_midway_leaves_no_session_file()
    {
        await SeedSnapshotAsync(SyntheticTranscript.Lines(SessionId, 9 * 1024 * 1024, seed: 23));
        Assert.True((await ChunksAsync()).Count >= 2);
        var dataReads = 0;
        _sql.FailWhen = command => SnapshotSqlRecorder.ReadsChunkData(command.CommandText) && ++dataReads == 2;

        await RunAsync(requireSuccess: false);

        Assert.False(File.Exists(SessionPath));
    }

    [Fact]
    public async Task Content_the_migration_could_not_read_as_a_claude_session_is_kept_but_never_restored()
    {
        const string unreadable = "{\"not\":\"a claude wrapper\"}";
        await using (var db = CreateDbContext())
            await SessionSnapshotTestSupport.SeedLegacyAsync(db, _runId, null, "ClaudeCode", SessionId, unreadable, TestContext.Current.CancellationToken);

        await RunAsync();
        await RunMigrationAsync();

        Assert.False(File.Exists(SessionPath));
        Assert.Equal(Encoding.UTF8.GetBytes(unreadable), await StoredAsync());
        Assert.Equal("raw", (await MetadataAsync())!.Format);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_turn_during_the_deploy_window_ends_with_the_row_converted_to_the_current_file(bool migrationFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        Guid id;
        await using (var db = CreateDbContext())
            id = await SessionSnapshotTestSupport.SeedLegacyAsync(db, _runId, null, "ClaudeCode", SessionId,
                SessionSnapshotTestSupport.LegacyClaudeWrapper(SessionId, "{\"session_id\":\"claude-sess\",\"turn\":1}"), ct);
        Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
        File.WriteAllText(SessionPath, "{\"session_id\":\"claude-sess\",\"turn\":1}\n{\"session_id\":\"claude-sess\",\"turn\":2}\n");

        if (migrationFirst) await RunMigrationAsync();
        await RunAsync();

        Assert.Equal(File.ReadAllBytes(SessionPath), await StoredAsync());
        await using (var db = CreateDbContext())
            Assert.Null(await SessionSnapshotTestSupport.ReadLegacySessionJsonAsync(db, id, ct));

        var chunks = await ChunksAsync();
        var converted = await MetadataAsync();
        await RunMigrationAsync();

        Assert.Equal(converted, await MetadataAsync());
        Assert.DoesNotContain(_migrationLog.Entries, e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning);
        Assert.All(chunks.Zip(await ChunksAsync()), pair => Assert.Equal(pair.First.Data, pair.Second.Data));
        Assert.Equal(File.ReadAllBytes(SessionPath), await StoredAsync());
    }

    [Fact]
    public async Task A_session_longer_than_the_read_limit_is_saved_whole_appended_to_and_restored()
    {
        var host = RangeLimitedRunHost.Over(4096);
        await using var services = ServicesOn(host);
        Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
        File.WriteAllText(SessionPath, SyntheticTranscript.Lines(SessionId, 40 * 1024, seed: 31));

        await RunAsync(services: services, pieceBytes: 4096);
        Assert.Equal(File.ReadAllBytes(SessionPath), await StoredAsync());

        File.AppendAllText(SessionPath, SyntheticTranscript.Lines(SessionId, 20 * 1024, seed: 32));
        await RunAsync(services: services, pieceBytes: 4096);
        var original = File.ReadAllBytes(SessionPath);
        Assert.Equal(original, await StoredAsync());

        File.Delete(SessionPath);
        await RunAsync(services: services, pieceBytes: 4096);
        Assert.Equal(original, File.ReadAllBytes(SessionPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_save_that_fails_on_a_later_piece_keeps_no_partial_copy(bool storedBefore)
    {
        var host = RangeLimitedRunHost.Over(4096);
        await using var services = ServicesOn(host);
        Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
        File.WriteAllText(SessionPath, SyntheticTranscript.Lines(SessionId, 40 * 1024, seed: 33));
        if (storedBefore) await RunAsync(services: services, pieceBytes: 4096);
        var before = await StoredAsync();

        File.AppendAllText(SessionPath, SyntheticTranscript.Lines(SessionId, 40 * 1024, seed: 34));
        var failAt = (before?.Length ?? 0) + 8192;
        // Only the save's third piece starts there: the tail hashes and the earlier-cost read count from other offsets.
        Assert.NotEqual(0, (new FileInfo(SessionPath).Length - failAt) % 4096);
        host.FailRange = offset => offset == failAt;
        host.Ranges.Clear();
        await RunAsync(services: services, pieceBytes: 4096);

        Assert.Contains(host.Ranges, range => range.Offset == failAt);
        Assert.Equal(before, await StoredAsync());
    }

    [Theory]
    [InlineData("none", "0.06")]
    [InlineData("failed", null)]
    [InlineData("short", null)]
    [InlineData("unmeasured", null)]
    public async Task A_turn_on_a_long_session_records_its_own_cost_or_an_unknown_one(string failure, string? expectedCost)
    {
        var host = RangeLimitedRunHost.Over(4096);
        host.FailLength = failure == "unmeasured";
        host.ShortRanges = failure == "short";
        if (failure == "failed") host.FailRange = _ => true;
        await using var services = ServicesOn(host);
        Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
        File.WriteAllText(SessionPath,
            $"{{\"type\":\"cost-state\",\"sessionId\":\"{SessionId}\",\"totalCostUSD\":68.00}}\n"
            + SyntheticTranscript.Lines(SessionId, 40 * 1024, seed: 35));
        var claude = Path.Combine(_worktree, "fake-claude.sh");
        File.WriteAllText(claude,
            "#!/bin/sh\ncat >/dev/null\n"
            + "echo '{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"ok\"}]}}'\n"
            + "echo '{\"type\":\"result\",\"subtype\":\"success\",\"result\":\"ok\",\"session_id\":\"claude-sess\",\"total_cost_usd\":68.06,"
            + "\"usage\":{\"input_tokens\":100,\"output_tokens\":40}}'\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(claude, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var log = new ListLogger<ClaudeCodeAdapter>();

        var result = await RunAsync(services: services, pieceBytes: 4096, binaryPath: claude, logger: log);

        Assert.Equal(expectedCost is null ? null : decimal.Parse(expectedCost, System.Globalization.CultureInfo.InvariantCulture), result.Usage!.CostUsd);
        Assert.Equal(100, result.Usage.InputTokens);
        Assert.Equal(40, result.Usage.OutputTokens);
        Assert.Equal(expectedCost is null, log.Entries.Any(e => e.Message.Contains("cost is recorded as unknown", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stopped_resumed_turn_records_only_what_the_session_file_gained(bool costStateWritten)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
        File.WriteAllText(SessionPath,
            AssistantLine("earlier", 900, 90) + "\n" + CostStateLine(1.00m, input: 1000, output: 200, cacheRead: 0, cacheWrite: 0) + "\n");
        var added = new List<string>
        {
            AssistantLine("m1", 10, 1, cacheRead: 100, cacheWrite: 20),
            AssistantLine("m1", 10, 30, cacheRead: 100, cacheWrite: 20),
            AssistantLine("m2", 5, 7),
        };
        if (costStateWritten) added.Add(CostStateLine(1.25m, input: 1050, output: 260, cacheRead: 100, cacheWrite: 20));
        var claude = Path.Combine(_worktree, "fake-claude.sh");
        File.WriteAllText(claude,
            "#!/bin/sh\ncat >/dev/null\n"
            + $"cat >> '{SessionPath}' <<'LINES'\n{string.Join("\n", added)}\nLINES\n"
            + $"echo '{{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"{SessionId}\"}}'\n"
            + "exec sleep 600\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(claude, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var result = await RunAsync(requireSuccess: false, binaryPath: claude, stop: stop);

        Assert.False(result.Success);
        Assert.Equal(
            costStateWritten
                ? new TokenUsage(170, 60, 0.25m, CacheReadTokens: 100, CacheWriteTokens: 20, Model: "claude-opus-5-6")
                : new TokenUsage(135, 37, null, CacheReadTokens: 100, CacheWriteTokens: 20, Model: "claude-opus-5-6"),
            result.Usage);
    }

    private static string AssistantLine(string id, long input, long output, long cacheRead = 0, long cacheWrite = 0)
        => System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "assistant",
            sessionId = SessionId,
            message = new
            {
                id,
                model = "claude-opus-5-6",
                usage = new { input_tokens = input, output_tokens = output, cache_read_input_tokens = cacheRead, cache_creation_input_tokens = cacheWrite },
            },
        });

    private static string CostStateLine(decimal cost, long input, long output, long cacheRead, long cacheWrite)
        => System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "cost-state",
            sessionId = SessionId,
            totalCostUSD = cost,
            modelUsage = new Dictionary<string, object>
            {
                ["claude-opus-5-6"] = new { inputTokens = input, outputTokens = output, cacheReadInputTokens = cacheRead, cacheCreationInputTokens = cacheWrite, costUSD = cost },
            },
        });

    private ServiceProvider ServicesOn(RangeLimitedRunHost host)
    {
        var services = new ServiceCollection();
        services.AddSingleton(host.Host);
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
        services.AddScoped<IAdapterSessionSnapshotStore, AdapterSessionSnapshotStore>();
        return services.BuildServiceProvider();
    }

    private async Task<NodeExecutionResult> RunAsync(
        bool requireSuccess = true, IServiceProvider? services = null, int? pieceBytes = null, string binaryPath = "/bin/true",
        Microsoft.Extensions.Logging.ILogger<ClaudeCodeAdapter>? logger = null,
        CancellationTokenSource? stop = null)
    {
        var scopes = (services ?? _services).GetRequiredService<IServiceScopeFactory>();
        var adapter = pieceBytes is { } piece
            ? new ClaudeCodeAdapter(scopes, logger, environment: _environment) { SessionPieceBytes = piece }
            : new ClaudeCodeAdapter(scopes, logger, environment: _environment);
        var result = await adapter.ExecuteAsync(new AgentExecutionContext(
            Provider: new AiProvider
            {
                Name = "claude-test",
                Type = "claude-code",
                BaseUrl = string.Empty,
                Model = string.Empty,
                Config = System.Text.Json.JsonSerializer.Serialize(new { binaryPath }),
            },
            Prompt: "test prompt",
            RunContext: new LoopRunContext(_runId, "wi", "t", "d", _worktree, "main", new List<string>(), null),
            ExecutionCount: 1,
            Cancel: stop?.Token ?? CancellationToken.None,
            SessionId: SessionId,
            ManageSession: true,
            OnSessionId: _ => stop?.Cancel()));

        if (requireSuccess) Assert.True(result.Success, result.Error);
        return result;
    }

    private async Task RunMigrationAsync()
    {
        using var service = new SessionSnapshotMigrationService(_services.GetRequiredService<IServiceScopeFactory>(), _migrationLog);
        await service.StartAsync(TestContext.Current.CancellationToken);
        await service.ExecuteTask!;
        await service.StopAsync(TestContext.Current.CancellationToken);
    }

    private SessionSnapshotKey Key => SessionSnapshotKey.ForRun(_runId, "ClaudeCode", SessionId);

    private async Task SeedSnapshotAsync(string jsonl)
    {
        await using var scope = _services.CreateAsyncScope();
        await SessionSnapshotTestSupport.SeedAsync(
            scope.ServiceProvider.GetRequiredService<IAdapterSessionSnapshotStore>(), Key, "claude-jsonl", jsonl, TestContext.Current.CancellationToken);
    }

    private async Task<SessionSnapshotMetadata?> MetadataAsync()
    {
        await using var db = CreateDbContext();
        return await new AdapterSessionSnapshotStore(db).GetMetadataAsync(Key, TestContext.Current.CancellationToken);
    }

    private async Task<byte[]?> StoredAsync()
    {
        await using var db = CreateDbContext();
        return await SessionSnapshotTestSupport.ReadAllAsync(new AdapterSessionSnapshotStore(db), Key, TestContext.Current.CancellationToken);
    }

    private async Task<List<AdapterSessionSnapshotChunk>> ChunksAsync()
    {
        await using var db = CreateDbContext();
        return await db.AdapterSessionSnapshotChunks.AsNoTracking()
            .Where(c => db.AdapterSessionSnapshots.Any(s => s.Id == c.SnapshotId && s.LoopRunId == _runId && s.SessionId == SessionId))
            .OrderBy(c => c.Seq)
            .ToListAsync(TestContext.Current.CancellationToken);
    }

    private static bool WritesSnapshots(string sql)
    {
        var trimmed = sql.TrimStart();
        return sql.Contains("AdapterSessionSnapshot", StringComparison.Ordinal)
            && (trimmed.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase));
    }

    private AppDbContext CreateDbContext()
        => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
}
