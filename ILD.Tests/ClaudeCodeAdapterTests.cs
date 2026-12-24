using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Tests.Fakes;
using Microsoft.Extensions.Logging;

namespace ILD.Tests;

[SupportedOSPlatform("linux")]
public class ClaudeCodeAdapterTests
{
    [Fact]
    public async Task ExecuteAsync_succeeds_when_binary_exits_zero()
    {
        var worktreeDir = CreateWorktree();
        try
        {
            var adapter = new ClaudeCodeAdapter();
            var ctx = BuildContext(binaryPath: "/bin/true", worktreePath: worktreeDir);

            var result = await adapter.ExecuteAsync(ctx);

            Assert.True(result.Success);
        }
        finally
        {
            Directory.Delete(worktreeDir, true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_extracts_assistant_text_and_session_id_from_stream_json()
    {
        var worktreeDir = CreateWorktree();
        var scriptPath = Path.Combine(worktreeDir, "fake-claude.sh");
        File.WriteAllText(scriptPath,
            "#!/bin/sh\n" +
            "echo '{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"sess-abc\"}'\n" +
            "echo '{\"type\":\"assistant\",\"session_id\":\"sess-abc\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"Hello, world.\"}]}}'\n" +
            "echo '{\"type\":\"result\",\"session_id\":\"sess-abc\",\"is_error\":false,\"result\":\"Hello, world.\"}'\n");
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        try
        {
            var adapter = new ClaudeCodeAdapter();
            var progress = new System.Collections.Concurrent.ConcurrentBag<string>();
            var ctx = BuildContext(
                binaryPath: scriptPath,
                worktreePath: worktreeDir,
                progressCallback: line =>
                {
                    progress.Add(line);
                    return Task.CompletedTask;
                });

            var result = await adapter.ExecuteAsync(ctx);

            Assert.True(result.Success);
            Assert.Equal("Hello, world.", result.Output);
            Assert.Equal("sess-abc", result.SessionId);
            Assert.Contains("Hello, world.", progress);
        }
        finally
        {
            Directory.Delete(worktreeDir, true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_under_NoTools_launches_with_no_tools_and_no_mcp_servers_and_otherwise_as_before(bool noTools)
    {
        var worktreeDir = CreateWorktree();
        var scriptPath = WriteArgvEcho(worktreeDir);
        var config = JsonSerializer.Serialize(new { binaryPath = scriptPath });

        try
        {
            var context = BuildContext(binaryPath: scriptPath, worktreePath: worktreeDir, config: config);
            context.Provider.Settings = """{ "mcpServers": { "docs": { "command": "docs-mcp" } } } """;
            var result = await new ClaudeCodeAdapter().ExecuteAsync(
                context with
                {
                    ToolAllowlist = ["read", "ild"],
                    AdditionalAllowedDirectories = ["/data/worktrees/wi-99"],
                    NoTools = noTools,
                });

            Assert.True(result.Success, result.Error);
            // Empty lines kept: `--tools ""` is an empty argument.
            var args = result.Output!.Split('\n');
            if (noTools)
            {
                Assert.Equal("", args[Array.IndexOf(args, "--tools") + 1]);
                Assert.Contains("--strict-mcp-config", args);
                Assert.Contains("--no-session-persistence", args);
                Assert.DoesNotContain("--mcp-config", args);
                Assert.DoesNotContain("--add-dir", args);
                Assert.DoesNotContain("--permission-mode", args);
            }
            else
            {
                Assert.DoesNotContain("--tools", args);
                Assert.DoesNotContain("--strict-mcp-config", args);
                Assert.DoesNotContain("--no-session-persistence", args);
                Assert.Contains("--mcp-config", args);
                Assert.Equal(2, args.Count(a => a == "--add-dir"));
                Assert.Equal("bypassPermissions", args[Array.IndexOf(args, "--permission-mode") + 1]);
            }
            Assert.DoesNotContain("test prompt", args);
            Assert.DoesNotContain("--", args);
        }
        finally
        {
            Directory.Delete(worktreeDir, true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_launches_with_the_extra_arguments_after_ilds_flags()
    {
        var worktreeDir = CreateWorktree();
        var scriptPath = WriteArgvEcho(worktreeDir);
        string ConfigWith(string extraArgs) => JsonSerializer.Serialize(new { binaryPath = scriptPath, extraArgs });

        try
        {
            var adapter = new ClaudeCodeAdapter();
            var result = await adapter.ExecuteAsync(BuildContext(
                binaryPath: scriptPath,
                worktreePath: worktreeDir,
                sessionId: "s-1",
                model: "opus",
                config: ConfigWith("--effort high\n--append-system-prompt \"be brief; $(touch pwned) | y\"")));

            Assert.True(result.Success, result.Error);
            var args = result.Output!.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(
                ["--effort", "high", "--append-system-prompt", "be brief; $(touch pwned) | y"],
                args[^4..]);
            var firstExtra = args.Length - 4;
            foreach (var ildFlag in new[] { "--print", "--output-format", "--verbose", "--permission-mode", "--model", "--resume" })
                Assert.InRange(Array.IndexOf(args, ildFlag), 0, firstExtra - 1);
            Assert.False(File.Exists(Path.Combine(worktreeDir, "pwned")));

            // An edited value applies to the next launch of the same adapter.
            var next = await adapter.ExecuteAsync(BuildContext(
                binaryPath: scriptPath, worktreePath: worktreeDir, config: ConfigWith("--effort low")));

            var nextArgs = next.Output!.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(["--effort", "low"], nextArgs[^2..]);
            Assert.DoesNotContain("high", nextArgs);
        }
        finally
        {
            Directory.Delete(worktreeDir, true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_launches_without_extra_arguments_it_cannot_split_and_logs_a_warning_naming_the_provider()
    {
        var worktreeDir = CreateWorktree();
        var scriptPath = WriteArgvEcho(worktreeDir);
        var logger = new RecordingLogger<ClaudeCodeAdapter>();

        try
        {
            var ctx = BuildContext(
                binaryPath: scriptPath,
                worktreePath: worktreeDir,
                config: JsonSerializer.Serialize(new { binaryPath = scriptPath, extraArgs = "--effort \"high" }));
            ctx.Provider.Id = Guid.NewGuid();

            var result = await new ClaudeCodeAdapter(logger).ExecuteAsync(ctx);

            Assert.True(result.Success, result.Error);
            var args = result.Output!.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.DoesNotContain("--effort", args);
            Assert.DoesNotContain("test prompt", args);
            Assert.Contains(logger.Warnings, w => w.Contains(ctx.Provider.Id.ToString()) || w.Contains(ctx.Provider.Name));
        }
        finally
        {
            Directory.Delete(worktreeDir, true);
        }
    }

    /// <summary>A stand-in for the claude binary that prints the argv it was launched with, one token per line.</summary>
    private static string WriteArgvEcho(string worktreeDir)
    {
        var scriptPath = Path.Combine(worktreeDir, "args.sh");
        File.WriteAllText(scriptPath, "#!/bin/sh\nprintf '%s\\n' \"$@\"\n");
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return scriptPath;
    }

    [Fact]
    public async Task ExecuteAsync_delivers_a_prompt_of_500_KB_over_stdin_to_a_real_process()
    {
        var worktreeDir = CreateWorktree();
        var scriptPath = Path.Combine(worktreeDir, "count.sh");
        File.WriteAllText(scriptPath,
            "#!/bin/sh\nn=$(wc -c | tr -d ' ')\n"
            + "echo '{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"s\"}'\n"
            + "echo \"{\\\"type\\\":\\\"assistant\\\",\\\"session_id\\\":\\\"s\\\",\\\"message\\\":{\\\"content\\\":[{\\\"type\\\":\\\"text\\\",\\\"text\\\":\\\"got $n\\\"}]}}\"\n"
            + "echo \"{\\\"type\\\":\\\"result\\\",\\\"session_id\\\":\\\"s\\\",\\\"is_error\\\":false,\\\"result\\\":\\\"got $n\\\"}\"\n");
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        try
        {
            var result = await new ClaudeCodeAdapter().ExecuteAsync(
                BuildContext(binaryPath: scriptPath, worktreePath: worktreeDir, prompt: new string('x', 500_000)));

            Assert.True(result.Success, result.Error);
            Assert.Contains("got 500000", result.Output);
        }
        finally
        {
            Directory.Delete(worktreeDir, true);
        }
    }

    [Fact]
    public void BuildRunProcessStartInfo_emits_expected_arguments()
    {
        var psi = ClaudeCodeAdapter.BuildRunProcessStartInfo(
            binaryPath: "claude",
            worktreePath: "/tmp/wt",
            sessionId: "abc");

        Assert.Equal("/tmp/wt", psi.WorkingDirectory);
        Assert.Equal(new[]
        {
            "--print",
            "--output-format",
            "stream-json",
            "--verbose",
            "--add-dir",
            "/tmp/wt",
            "--permission-mode",
            "bypassPermissions",
            "--resume",
            "abc",
        }, psi.ArgumentList);
    }

    [Fact]
    public void BuildRunProcessStartInfo_passes_the_model_verbatim()
    {
        var psi = ClaudeCodeAdapter.BuildRunProcessStartInfo(
            binaryPath: "claude",
            worktreePath: "/tmp/wt",
            sessionId: null,
            model: "claude-opus-5");

        var args = psi.ArgumentList.ToList();
        Assert.Equal("claude-opus-5", args[args.IndexOf("--model") + 1]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BuildRunProcessStartInfo_omits_model_when_blank(string? model)
    {
        // Blank means "let the CLI pick its own default": the flag has to be
        // absent entirely, never present with an empty value.
        var psi = ClaudeCodeAdapter.BuildRunProcessStartInfo(
            binaryPath: "claude",
            worktreePath: "/tmp/wt",
            sessionId: null,
            model: model);

        Assert.DoesNotContain("--model", psi.ArgumentList);
    }

    [Fact]
    public void ClaudeCode_declares_model_support_as_optional()
    {
        Assert.Equal(AdapterModelSupport.Optional, new ClaudeCodeAdapter().ModelSupport);
    }

    [Fact]
    public void BuildRunProcessStartInfo_omits_resume_when_session_id_is_null()
    {
        var psi = ClaudeCodeAdapter.BuildRunProcessStartInfo(
            binaryPath: "claude",
            worktreePath: "/tmp/wt",
            sessionId: null);

        Assert.DoesNotContain("--resume", psi.ArgumentList);
    }

    [Fact]
    public void BuildRunProcessStartInfo_grants_extra_allowed_directories_as_add_dir()
    {
        // ADR-0011: the Chat Context's open work item active-run worktree is
        // granted via an additional --add-dir without changing the cwd. The
        // worktree itself is already added once and must not be duplicated.
        var psi = ClaudeCodeAdapter.BuildRunProcessStartInfo(
            binaryPath: "claude",
            worktreePath: "/tmp/wt",
            sessionId: null,
            mcpConfigPath: null,
            additionalAllowedDirectories: new[] { "/tmp/wt", "/data/worktrees/wi-99" });

        var args = psi.ArgumentList.ToList();
        // Two --add-dir occurrences: the cwd worktree + the one extra grant.
        Assert.Equal(2, args.Count(a => a == "--add-dir"));
        Assert.Contains("/data/worktrees/wi-99", args);
        // The extra dir is added after the cwd worktree's --add-dir pair.
        var extraIndex = args.IndexOf("/data/worktrees/wi-99");
        Assert.Equal("--add-dir", args[extraIndex - 1]);
    }

    [Fact]
    public void EncodeWorktreePath_replaces_slashes_with_dashes()
    {
        Assert.Equal("-workspaces-Ild", ClaudeCodeAdapter.EncodeWorktreePath("/workspaces/Ild"));
    }

    [Fact]
    public void EncodeWorktreePath_replaces_dots_with_dashes()
    {
        // Claude maps '.' to '-' as well as '/'. A dotted worktree path (the run
        // worktree slug contains them) must encode the same way Claude does, or
        // session snapshot persist/restore silently targets the wrong directory.
        Assert.Equal(
            "-home-ild-wi-22-run-a1-b2",
            ClaudeCodeAdapter.EncodeWorktreePath("/home/ild/wi-22-run-a1.b2"));
    }

    private const string CostSessionId = "sess-cost";

    // A real Claude Code 2.1.x transcript line: one per invocation, restored (last
    // wins) on --resume, which makes the result's total_cost_usd a running total.
    private static string CostState(string sessionId, string total)
        => $"{{\"type\":\"cost-state\",\"sessionId\":\"{sessionId}\",\"totalCostUSD\":{total},\"totalAPIDuration\":11774,\"modelUsage\":{{}}}}";

    [Theory]
    [InlineData("resumed", CostSessionId, CostSessionId, "3.56", 0, "0.06")]
    [InlineData("no-transcript", CostSessionId, CostSessionId, "3.56", 0, "3.56")]
    [InlineData("planted-link", CostSessionId, CostSessionId, "3.56", 0, "3.56")]
    [InlineData("resumed", null, CostSessionId, "3.56", 0, "3.56")]
    [InlineData("resumed", CostSessionId, "sess-other", "3.56", 0, "3.56")]
    [InlineData("resumed", CostSessionId, CostSessionId, "3.00", 0, null)]
    [InlineData("resumed", CostSessionId, CostSessionId, "3.56", 1, null)]
    public async Task ExecuteAsync_records_what_the_invocation_cost_against_the_sessions_restored_total(
        string transcript, string? requestedSessionId, string streamSessionId, string streamTotal, int exitCode, string? expectedCost)
    {
        var home = Directory.CreateTempSubdirectory("ild-claude-cost-home-").FullName;
        var worktreeDir = CreateWorktree();
        var environment = new TestProcessEnvironment { { "HOME", home } };
        var scriptPath = Path.Combine(worktreeDir, "fake-claude.sh");
        File.WriteAllText(scriptPath,
            "#!/bin/sh\n" +
            $"echo '{{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"{streamSessionId}\"}}'\n" +
            $"echo '{{\"type\":\"assistant\",\"session_id\":\"{streamSessionId}\",\"message\":{{\"content\":[{{\"type\":\"text\",\"text\":\"b\"}}]}}}}'\n" +
            $"echo '{{\"type\":\"result\",\"subtype\":\"success\",\"session_id\":\"{streamSessionId}\",\"is_error\":false,\"result\":\"b\",\"total_cost_usd\":{streamTotal},\"usage\":{{\"input_tokens\":100,\"cache_creation_input_tokens\":5,\"cache_read_input_tokens\":50,\"output_tokens\":40}}}}'\n" +
            $"exit {exitCode}\n");
        MakeExecutable(scriptPath);

        var sessionPath = ClaudeCodeAdapter.GetSessionFilePath(
            worktreeDir, CostSessionId, environment)!;
        Directory.CreateDirectory(Path.GetDirectoryName(sessionPath)!);
        var ledger = string.Join('\n',
            "{\"type\":\"user\",\"sessionId\":\"sess-cost\",\"message\":{\"role\":\"user\",\"content\":\"go\"}}",
            CostState(CostSessionId, "2.00"),
            CostState(CostSessionId, "3.50")) + "\n";
        switch (transcript)
        {
            case "resumed":
                File.WriteAllText(sessionPath, ledger);
                break;
            case "planted-link":
                var target = Path.Combine(home, "elsewhere.jsonl");
                File.WriteAllText(target, ledger);
                File.CreateSymbolicLink(sessionPath, target);
                break;
        }

        try
        {
            var adapter = new ClaudeCodeAdapter(environment: environment);
            var result = await adapter.ExecuteAsync(
                BuildContext(binaryPath: scriptPath, worktreePath: worktreeDir, sessionId: requestedSessionId));

            if (exitCode != 0)
            {
                Assert.False(result.Success);
                Assert.Null(result.Usage);
                return;
            }

            Assert.True(result.Success, result.Error);
            Assert.NotNull(result.Usage);
            Assert.Equal(155, result.Usage!.InputTokens);
            Assert.Equal(40, result.Usage.OutputTokens);
            Assert.Equal(expectedCost is null ? null : decimal.Parse(expectedCost, System.Globalization.CultureInfo.InvariantCulture), result.Usage.CostUsd);
        }
        finally
        {
            Directory.Delete(worktreeDir, true);
            Directory.Delete(home, true);
        }
    }

    private static string FixtureStream(string name)
        => Path.Combine(RepositoryFiles.Root, "ILD.Tests", "Fixtures", "claude-streams", name + ".jsonl");

    [Fact]
    public async Task ExecuteAsync_of_a_launch_whose_first_turn_left_a_registered_command_running_answers_with_the_follow_up_turn()
    {
        var worktreeDir = CreateWorktree();
        var scriptPath = Path.Combine(worktreeDir, "fake-claude.sh");
        File.WriteAllText(scriptPath, $"#!/bin/sh\ncat '{FixtureStream("registered-background-command")}'\n");
        MakeExecutable(scriptPath);
        try
        {
            var tasks = new List<IReadOnlyList<RunBackgroundTask>>();
            var ctx = BuildContext(binaryPath: scriptPath, worktreePath: worktreeDir) with
            {
                OnBackgroundTasks = live => { tasks.Add(live); return Task.CompletedTask; },
            };

            var result = await new ClaudeCodeAdapter().ExecuteAsync(ctx);

            Assert.True(result.Success, result.Error);
            Assert.Equal("STARTED\n\nFINISHED", result.Output);
            Assert.Equal("ea9a0b23-4d43-4f85-be44-45fb3a6ceeda", result.SessionId);
            Assert.Equal(122, result.Usage!.OutputTokens);
            Assert.Equal(0.0033050700000000002m, result.Usage.CostUsd);
            Assert.Equal([1, 0], tasks.Select(t => t.Count));
        }
        finally
        {
            Directory.Delete(worktreeDir, true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_succeeds_when_the_CLI_exits_even_though_a_process_it_started_is_still_running()
    {
        var worktreeDir = CreateWorktree();
        var scriptPath = Path.Combine(worktreeDir, "fake-claude.sh");
        File.WriteAllText(scriptPath,
            $"#!/bin/sh\ncat '{FixtureStream("unregistered-leftover-process")}'\nsleep 120 >/dev/null 2>&1 </dev/null &\n");
        MakeExecutable(scriptPath);
        try
        {
            var started = DateTime.UtcNow;
            var result = await new ClaudeCodeAdapter().ExecuteAsync(BuildContext(binaryPath: scriptPath, worktreePath: worktreeDir));

            Assert.True(result.Success, result.Error);
            Assert.Equal("STARTED", result.Output);
            Assert.True(DateTime.UtcNow - started < TestLimits.Wait);
        }
        finally
        {
            Directory.Delete(worktreeDir, true);
        }
    }

    private static string CreateWorktree()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ild-claude-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void MakeExecutable(string scriptPath)
    {
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static AgentExecutionContext BuildContext(
        string binaryPath,
        string worktreePath,
        string prompt = "test prompt",
        string? config = null,
        string? sessionId = null,
        Func<string, Task>? progressCallback = null,
        Action<string>? onSessionId = null,
        string model = "")
    {
        var mergedConfig = config;
        if (string.IsNullOrEmpty(mergedConfig))
            mergedConfig = $"{{\"binaryPath\":\"{binaryPath}\"}}";

        return new AgentExecutionContext(
            Provider: new AiProvider
            {
                Name = "claude-test",
                Type = "claude-code",
                BaseUrl = string.Empty,
                ApiKey = null,
                Model = model,
                Config = mergedConfig,
            },
            Prompt: prompt,
            RunContext: new LoopRunContext(
                Guid.NewGuid(),
                Guid.NewGuid().ToString(),
                "Test Task",
                "Test description",
                worktreePath,
                "main",
                new List<string>(),
                null),
            ExecutionCount: 1,
            Cancel: CancellationToken.None,
            ProgressCallback: progressCallback,
            SessionId: sessionId,
            OnSessionId: onSessionId);
    }
}
