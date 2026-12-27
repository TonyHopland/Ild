using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using ILD.McpServer;

namespace ILD.Tests;

/// <summary>The <c>check-shim</c> mode of the MCP server: the wrapper of a program an alias names, answered by ILD or passed to the real program (ADR-0045).</summary>
[UnsupportedOSPlatform("windows")]
public sealed class CheckShimTests : IDisposable
{
    private const string Token = "launch-token";
    private const string ExecutionId = "7a3f0c1e-0000-4000-8000-000000000001";

    private readonly string _shim = Directory.CreateTempSubdirectory("ild-check-shim-").FullName;
    private readonly string _worktree = Directory.CreateTempSubdirectory("ild-check-worktree-").FullName;
    private readonly Passed _exec = new();

    public CheckShimTests()
    {
        Directory.CreateDirectory(Path.Combine(_worktree, "frontend"));
        File.WriteAllText(Path.Combine(_shim, "config.json"), JsonSerializer.Serialize(new
        {
            apiUrl = "http://ild.example:5000",
            apiToken = Token,
            runId = Guid.NewGuid(),
            worktree = _worktree,
            aliases = new object[]
            {
                new { check = "backend", cwd = _worktree, argv = new[] { "dotnet", "test" } },
                new { check = "frontend", cwd = Path.Combine(_worktree, "frontend"), argv = new[] { "vp", "test", "--run" } },
            },
        }));
    }

    public void Dispose()
    {
        Directory.Delete(_shim, recursive: true);
        Directory.Delete(_worktree, recursive: true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Passed
    {
        public List<(string Program, string[] Arguments, Dictionary<string, string> Environment)> Calls { get; } = [];

        public int Run(string program, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment)
        {
            Calls.Add((program, [.. arguments], environment.ToDictionary(e => e.Key, e => e.Value)));
            return 99;
        }
    }

    private sealed record Step(string Log, string State, bool Done, int? ExitCode = null, string? Error = null, string? Id = null, string? Tree = null);

    /// <summary>ILD as the shim sees it: each state request moves to the next step, and the log is that step's.</summary>
    private sealed class FakeIld(bool cached, params Step[] steps) : HttpMessageHandler
    {
        private int _step;

        public List<string> Requests { get; } = [];
        public List<string> OutputAtWait { get; } = [];
        public Func<string>? Output { get; set; }
        public string? RunBody { get; private set; }
        public string? Authorization { get; private set; }
        public HttpStatusCode RunStatus { get; init; } = HttpStatusCode.OK;

        /// <summary>The ids whose log was read, in order.</summary>
        public List<string> LogReads { get; } = [];

        /// <summary>How many state requests are answered with this status before the steps are.</summary>
        public int FailWaits { get; set; }

        public HttpStatusCode WaitFailure { get; init; } = HttpStatusCode.ServiceUnavailable;

        /// <summary>The body every state request is answered with in place of the steps, when set.</summary>
        public string? WaitBody { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var target = request.Method + " " + request.RequestUri!.PathAndQuery;
            Requests.Add(target);
            Authorization = request.Headers.Authorization?.ToString();
            var path = request.RequestUri.AbsolutePath;

            if (request.Method == HttpMethod.Post && path == "/api/v1/agent/checks/run")
            {
                RunBody = await request.Content!.ReadAsStringAsync(ct);
                return RunStatus != HttpStatusCode.OK
                    ? Json("{\"error\":\"no\"}", RunStatus)
                    : Json(new { cursor = "", allDone = false, checks = new[] { Report(steps[0], cached) } });
            }

            if (path == "/api/v1/agent/checks/wait")
            {
                OutputAtWait.Add(Output?.Invoke() ?? "");
                if (FailWaits > 0)
                {
                    FailWaits--;
                    return Json("{\"error\":\"down\"}", WaitFailure);
                }
                if (WaitBody is not null)
                    return Json(WaitBody);
                var step = steps[Math.Min(_step++, steps.Length - 1)];
                return Json(new { cursor = "", allDone = step.Done, checks = new[] { Report(step, null) } });
            }

            if (path.StartsWith("/api/v1/agent/checks/executions/") && path.EndsWith("/log"))
            {
                var logId = path["/api/v1/agent/checks/executions/".Length..^"/log".Length];
                LogReads.Add(logId);
                var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
                var offset = int.Parse(query["offset"]!);
                var limit = int.Parse(query["limit"]!);
                Assert.Equal("true", query["raw"]);
                var log = steps[Math.Min(Math.Max(_step - 1, 0), steps.Length - 1)].Log;
                var lines = log.Split('\n').ToList();
                if (lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
                var last = Math.Min(lines.Count, offset + limit - 1);
                return Json(new
                {
                    executionId = logId,
                    totalLines = lines.Count,
                    firstLine = offset,
                    lastLine = last,
                    hasMore = last < lines.Count,
                    text = string.Join('\n', lines.Skip(offset - 1).Take(Math.Max(0, last - offset + 1))),
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static object Report(Step step, bool? cached) => new
        {
            executionId = step.Id ?? ExecutionId,
            check = "backend",
            state = step.State,
            treeHash = step.Tree ?? "abcdef0123456789abcdef",
            cached,
            exitCode = step.ExitCode,
            error = step.Error,
        };

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }

    private (CheckShim Shim, StringWriter Out, StringWriter Error) NewShim(
        FakeIld? ild, string? directory = null, Dictionary<string, string>? environment = null)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        if (ild is not null)
            ild.Output = stdout.ToString;
        var shim = new CheckShim
        {
            Exec = _exec.Run,
            Environment = environment ?? new Dictionary<string, string> { ["PATH"] = $"{_shim}:/usr/bin:/bin" },
            CurrentDirectory = directory ?? _worktree,
            Out = stdout,
            Error = stderr,
            Handler = ild,
            PollSeconds = 1,
            RetryDelay = TimeSpan.Zero,
        };
        return (shim, stdout, stderr);
    }

    private Task<int> RunAsync(CheckShim shim, params string[] commandLine)
        => shim.RunAsync(["check-shim", _shim, .. commandLine], Ct);

    [Fact]
    public async Task A_command_line_that_is_an_alias_runs_the_check_in_ild_and_ends_with_its_exit_code()
    {
        var ild = new FakeIld(false, new Step("restoring\nbuilding\n", "running", false), new Step("restoring\nbuilding\n1 failed\n", "failed", true, 3));
        var (shim, stdout, _) = NewShim(ild);

        var code = await RunAsync(shim, "dotnet", "test");

        Assert.Equal(3, code);
        Assert.Equal("[ild-check] backend @ abcdef012345: running\nrestoring\nbuilding\n1 failed\n", stdout.ToString());
        Assert.Equal("""{"checks":["backend"],"wait":false,"fromCommand":true}""", ild.RunBody);
        Assert.Equal($"Bearer {Token}", ild.Authorization);
        Assert.Empty(_exec.Calls);
    }

    [Fact]
    public async Task The_alias_of_a_check_with_a_directory_matches_only_in_that_directory()
    {
        var ild = new FakeIld(false, new Step("ok\n", "passed", true, 0));
        var (shim, stdout, _) = NewShim(ild, directory: Path.Combine(_worktree, "frontend"));

        Assert.Equal(0, await RunAsync(shim, "vp", "test", "--run"));
        Assert.Contains("[ild-check] frontend", stdout.ToString());
        Assert.Equal("""{"checks":["frontend"],"wait":false,"fromCommand":true}""", ild.RunBody);
        Assert.Empty(_exec.Calls);

        var (elsewhere, _, _) = NewShim(null, directory: _worktree);
        await RunAsync(elsewhere, "vp", "test", "--run");

        var call = Assert.Single(_exec.Calls);
        Assert.Equal("vp", call.Program);
        Assert.Equal(["test", "--run"], call.Arguments);
    }

    [Theory]
    [InlineData("dotnet", "test", "--filter", "Name~Foo")]
    [InlineData("dotnet", "test", "--no-build")]
    [InlineData("dotnet", "build")]
    [InlineData("dotnet")]
    [InlineData("dotnet", "test", "ILD.Tests/ILD.Tests.csproj")]
    public async Task A_command_line_that_is_not_exactly_an_alias_goes_to_the_real_program_and_ILD_is_not_asked(params string[] commandLine)
    {
        var ild = new FakeIld(false, new Step("", "passed", true, 0));
        var (shim, stdout, _) = NewShim(ild);

        var code = await RunAsync(shim, commandLine);

        Assert.Equal(99, code);
        var call = Assert.Single(_exec.Calls);
        Assert.Equal(commandLine[0], call.Program);
        Assert.Equal(commandLine[1..], call.Arguments);
        Assert.Empty(ild.Requests);
        Assert.Empty(stdout.ToString());
    }

    [Theory]
    [InlineData("vp", "test", "--run", "src/a.test.ts")]
    [InlineData("vp", "test", "src/a.test.ts")]
    [InlineData("vp", "check", "--fix")]
    public async Task Files_and_flags_added_to_an_alias_reach_the_real_program_unchanged(params string[] commandLine)
    {
        WriteViteAliases();
        var ild = new FakeIld(true, new Step("", "passed", true, 0));
        var (shim, _, _) = NewShim(ild, directory: Path.Combine(_worktree, "frontend"));

        Assert.Equal(99, await RunAsync(shim, commandLine));

        var call = Assert.Single(_exec.Calls);
        Assert.Equal(commandLine[1..], call.Arguments);
        Assert.Empty(ild.Requests);
    }

    [Theory]
    [InlineData("vp", "test")]
    [InlineData("vp", "check")]
    public async Task A_plain_vite_alias_answers_with_the_cached_result_of_its_check(params string[] commandLine)
    {
        WriteViteAliases();
        var ild = new FakeIld(true, new Step("12 passed\n", "passed", true, 0));
        var (shim, stdout, _) = NewShim(ild, directory: Path.Combine(_worktree, "frontend"));

        Assert.Equal(0, await RunAsync(shim, commandLine));

        Assert.Contains("cached (passed)\n12 passed\n", stdout.ToString());
        Assert.Empty(_exec.Calls);
    }

    [Fact]
    public async Task A_result_ILD_already_holds_is_printed_at_once_without_waiting()
    {
        var ild = new FakeIld(true, new Step("restoring\n12 passed\n", "passed", true, 0));
        var (shim, stdout, _) = NewShim(ild);

        var code = await RunAsync(shim, "dotnet", "test");

        Assert.Equal(0, code);
        Assert.Equal("[ild-check] backend @ abcdef012345: cached (passed)\nrestoring\n12 passed\n", stdout.ToString());
        Assert.Equal(
            [
                "POST /api/v1/agent/checks/run",
                $"GET /api/v1/agent/checks/wait?ids={ExecutionId}&waitSeconds=1",
                $"GET /api/v1/agent/checks/executions/{ExecutionId}/log?offset=1&limit=1000&raw=true",
            ],
            ild.Requests);
    }

    [Fact]
    public async Task A_cached_failure_prints_its_log_and_ends_with_the_stored_exit_code()
    {
        var ild = new FakeIld(true, new Step("boom\n", "failed", true, 5));
        var (shim, stdout, _) = NewShim(ild);

        Assert.Equal(5, await RunAsync(shim, "dotnet", "test"));
        Assert.StartsWith("[ild-check] backend @ abcdef012345: cached (failed)\nboom\n", stdout.ToString());
    }

    [Fact]
    public async Task The_log_is_printed_as_it_arrives_and_a_line_still_being_written_waits_until_it_is_whole()
    {
        var ild = new FakeIld(
            false,
            new Step("one\ntw", "running", false),
            new Step("one\ntwo\nthr", "running", false),
            new Step("one\ntwo\nthree\nfour\n", "passed", true, 0));
        var (shim, stdout, _) = NewShim(ild);

        var code = await RunAsync(shim, "dotnet", "test");

        Assert.Equal(0, code);
        const string header = "[ild-check] backend @ abcdef012345: running\n";
        Assert.Equal([header, header + "one\n", header + "one\ntwo\n"], ild.OutputAtWait);
        Assert.Equal(header + "one\ntwo\nthree\nfour\n", stdout.ToString());
    }

    [Fact]
    public async Task A_check_queued_behind_another_execution_is_followed_under_the_id_ILD_reports_for_it()
    {
        const string holder = "7a3f0c1e-0000-4000-8000-0000000000ff";
        var ild = new FakeIld(
            false,
            new Step("", "queued", false),
            new Step("one\n", "running", false, Id: holder),
            new Step("one\ntwo\n", "passed", true, 0, Id: holder));
        var (shim, stdout, _) = NewShim(ild);

        Assert.Equal(0, await RunAsync(shim, "dotnet", "test"));

        Assert.Equal("[ild-check] backend @ abcdef012345: queued\none\ntwo\n", stdout.ToString());
        Assert.Equal([holder, holder], ild.LogReads.Where(id => id == holder).ToList());
        Assert.DoesNotContain(ExecutionId, ild.LogReads.Skip(1));
    }

    [Fact]
    public async Task A_check_that_runs_again_at_a_changed_tree_is_printed_again_from_its_first_line()
    {
        var ild = new FakeIld(
            false,
            new Step("old one\nold two\n", "running", false),
            new Step("new one\n", "running", false, Tree: "fedcba9876543210fedcba"),
            new Step("new one\nnew two\n", "passed", true, 0, Tree: "fedcba9876543210fedcba"));
        var (shim, stdout, _) = NewShim(ild);

        Assert.Equal(0, await RunAsync(shim, "dotnet", "test"));

        Assert.Equal(
            "[ild-check] backend @ abcdef012345: running\nold one\n"
            + "[ild-check] backend: the tree changed, so the check runs again @ fedcba987654\nnew one\nnew two\n",
            stdout.ToString());
    }

    [Fact]
    public async Task A_request_ILD_does_not_answer_is_tried_again_and_the_check_still_ends_with_its_exit_code()
    {
        var ild = new FakeIld(false, new Step("ok\n", "passed", true, 0)) { FailWaits = 2 };
        var (shim, stdout, _) = NewShim(ild);

        Assert.Equal(0, await RunAsync(shim, "dotnet", "test"));
        Assert.EndsWith("ok\n", stdout.ToString());
        Assert.Equal(3, ild.Requests.Count(r => r.Contains("checks/wait")));
    }

    [Fact]
    public async Task A_command_that_loses_contact_with_ILD_for_good_ends_with_a_code_of_its_own_and_says_the_check_may_still_run()
    {
        var ild = new FakeIld(false, new Step("ok\n", "passed", true, 0)) { FailWaits = 100 };
        var (shim, _, stderr) = NewShim(ild);

        var code = await RunAsync(shim, "dotnet", "test");

        Assert.Equal(CheckShim.LostContact, code);
        Assert.Contains("may still be running", stderr.ToString());
        Assert.Equal(7, ild.Requests.Count(r => r.Contains("checks/wait")));
        Assert.Empty(_exec.Calls);
    }

    [Fact]
    public async Task A_refusal_from_ILD_is_not_retried_and_ends_with_exit_code_1()
    {
        var ild = new FakeIld(false, new Step("", "passed", true, 0)) { FailWaits = 1, WaitFailure = HttpStatusCode.Forbidden };
        var (shim, _, stderr) = NewShim(ild);

        Assert.Equal(1, await RunAsync(shim, "dotnet", "test"));
        Assert.Contains("403", stderr.ToString());
        Assert.Equal(1, ild.Requests.Count(r => r.Contains("checks/wait")));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"allDone\":true,\"checks\":[]}")]
    [InlineData("{\"allDone\":\"yes\",\"checks\":[{}]}")]
    public async Task An_answer_from_ILD_that_cannot_be_read_ends_with_exit_code_1_and_says_so(string body)
    {
        var ild = new FakeIld(false, new Step("", "running", false)) { WaitBody = body };
        var (shim, _, stderr) = NewShim(ild);

        Assert.Equal(1, await RunAsync(shim, "dotnet", "test"));
        Assert.Contains("could not be read", stderr.ToString());
        Assert.Empty(_exec.Calls);
    }

    [Fact]
    public async Task A_log_longer_than_a_page_is_printed_whole()
    {
        var log = string.Concat(Enumerable.Range(1, 2500).Select(n => $"line {n}\n"));
        var ild = new FakeIld(true, new Step(log, "passed", true, 0));
        var (shim, stdout, _) = NewShim(ild);

        await RunAsync(shim, "dotnet", "test");

        Assert.EndsWith(log, stdout.ToString());
        Assert.Equal(3, ild.Requests.Count(r => r.Contains("/log?")));
    }

    [Theory]
    [InlineData("passed", 0, 0)]
    [InlineData("failed", 1, 1)]
    [InlineData("failed", 137, 137)]
    public async Task The_exit_code_of_the_check_is_the_exit_code_of_the_command(string state, int exitCode, int expected)
    {
        var (shim, _, _) = NewShim(new FakeIld(false, new Step("", state, true, exitCode)));

        Assert.Equal(expected, await RunAsync(shim, "dotnet", "test"));
    }

    [Fact]
    public async Task A_check_that_could_not_be_run_ends_with_one_and_says_why()
    {
        var (shim, _, stderr) = NewShim(new FakeIld(false, new Step("", "error", true, null, "cwd is not a directory")));

        Assert.Equal(1, await RunAsync(shim, "dotnet", "test"));
        Assert.Equal("[ild-check] backend could not be run: cwd is not a directory\n", stderr.ToString());
    }

    [Fact]
    public async Task A_cancelled_check_ends_with_one()
    {
        var (shim, _, stderr) = NewShim(new FakeIld(false, new Step("", "cancelled", true)));

        Assert.Equal(1, await RunAsync(shim, "dotnet", "test"));
        Assert.Contains("did not finish: cancelled", stderr.ToString());
    }

    [Fact]
    public async Task When_ILD_cannot_start_the_check_the_real_program_runs_and_the_reason_is_printed()
    {
        var ild = new FakeIld(false, new Step("", "passed", true, 0)) { RunStatus = HttpStatusCode.Unauthorized };
        var (shim, _, stderr) = NewShim(ild);

        Assert.Equal(99, await RunAsync(shim, "dotnet", "test"));
        Assert.Contains("was not started in ILD, so dotnet runs directly", stderr.ToString());
        Assert.Single(_exec.Calls);
    }

    [Fact]
    public async Task The_real_program_is_started_with_the_shims_directory_gone_from_PATH_and_the_shim_switched_off()
    {
        var (shim, _, _) = NewShim(null, environment: new() { ["PATH"] = $"/opt/tools:{_shim}/:/usr/bin", ["KEEP"] = "yes" });

        await RunAsync(shim, "dotnet", "build");

        var call = Assert.Single(_exec.Calls);
        Assert.Equal("/opt/tools:/usr/bin", call.Environment["PATH"]);
        Assert.Equal("off", call.Environment["ILD_CHECK_SHIM"]);
        Assert.Equal("yes", call.Environment["KEEP"]);
    }

    [Fact]
    public async Task The_checks_own_execution_is_never_taken_over_by_the_shim()
    {
        var ild = new FakeIld(false, new Step("", "passed", true, 0));
        var (shim, _, _) = NewShim(ild, environment: new() { ["PATH"] = $"{_shim}:/usr/bin", ["ILD_CHECK_SHIM"] = "off" });

        await RunAsync(shim, "dotnet", "test");

        var call = Assert.Single(_exec.Calls);
        Assert.Equal("dotnet", call.Program);
        Assert.Equal(["test"], call.Arguments);
        Assert.Empty(ild.Requests);
    }

    [Fact]
    public async Task A_shim_without_a_readable_config_runs_the_real_program()
    {
        File.Delete(Path.Combine(_shim, "config.json"));
        var (shim, _, stderr) = NewShim(null);

        Assert.Equal(99, await RunAsync(shim, "dotnet", "test"));
        Assert.Contains("cannot read", stderr.ToString());
    }

    [Fact]
    public async Task A_fix_applied_by_the_real_program_reaches_the_files_of_the_checks_directory()
    {
        WriteViteAliases();
        var frontend = Path.Combine(_worktree, "frontend");
        var source = Path.Combine(frontend, "a.ts");
        File.WriteAllText(source, "unformatted");
        var real = Directory.CreateTempSubdirectory("ild-check-real-").FullName;
        try
        {
            WriteScript(Path.Combine(real, "vp"), "echo \"args=$*\"\n[ \"$2\" = --fix ] && echo formatted > a.ts\n");

            var (code, stdout, stderr) = await StartShimAsync($"{_shim}:{real}", frontend, "vp", "check", "--fix");

            Assert.Equal(0, code);
            Assert.Equal("args=check --fix\n", stdout);
            Assert.Empty(stderr);
            Assert.Equal("formatted\n", File.ReadAllText(source));
        }
        finally
        {
            Directory.Delete(real, recursive: true);
        }
    }

    [Fact]
    public async Task A_program_that_is_not_installed_fails_with_one_line_naming_it_and_run_tools()
    {
        var (code, stdout, stderr) = await StartShimAsync(_shim, _worktree, "ild-absent-tool", "check", "--fix");

        Assert.Equal(127, code);
        Assert.Empty(stdout);
        Assert.Equal(
            "[ild-check] ild-absent-tool is not installed in this run; declare it in run.tools in ild.config.json (read from the base branch)\n",
            stderr);
    }

    [Fact]
    public async Task The_real_program_is_found_after_the_shim_and_runs_in_its_place_with_its_exit_code()
    {
        var real = Directory.CreateTempSubdirectory("ild-check-real-").FullName;
        try
        {
            WriteScript(Path.Combine(real, "mytool"), "echo \"args=$*\"\necho \"off=$ILD_CHECK_SHIM\"\necho \"path=$PATH\"\nexit 7\n");
            WriteScript(Path.Combine(_shim, "mytool"), "echo shim-ran\nexit 1\n");

            var (code, stdout, stderr) = await StartShimAsync(
                $"{_shim}:{real}:{Environment.GetEnvironmentVariable("PATH")}", _worktree, "mytool", "a", "b c");

            Assert.Equal(7, code);
            var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(["args=a b c", "off=off"], lines[..2]);
            Assert.DoesNotContain(_shim, lines[2]);
            Assert.Contains(real, lines[2]);
            Assert.Empty(stderr);
        }
        finally
        {
            Directory.Delete(real, recursive: true);
        }
    }

    [Theory]
    [InlineData("frontend")]
    [InlineData("frontend/src/components")]
    public async Task The_repositorys_own_copy_is_used_from_its_folder_and_from_below_it(string from)
    {
        var copy = WriteCopy(Path.Combine(_worktree, "frontend"), "vp");
        var directory = Directory.CreateDirectory(Path.Combine(_worktree, from)).FullName;
        var (shim, _, _) = NewShim(null, directory: directory);

        await RunAsync(shim, "vp", "check", "--fix");

        var call = Assert.Single(_exec.Calls);
        Assert.Equal(copy, call.Program);
        Assert.Equal(["check", "--fix"], call.Arguments);
        Assert.Equal("/usr/bin:/bin", call.Environment["PATH"]);
        Assert.Equal("off", call.Environment["ILD_CHECK_SHIM"]);
    }

    [Fact]
    public async Task The_nearest_copy_wins_and_the_one_at_the_root_of_the_worktree_is_still_found()
    {
        var root = WriteCopy(_worktree, "vp");
        var nearest = WriteCopy(Path.Combine(_worktree, "frontend"), "vp");

        await RunAsync(NewShim(null, directory: Path.Combine(_worktree, "frontend")).Shim, "vp", "build");
        await RunAsync(NewShim(null, directory: _worktree).Shim, "vp", "build");

        Assert.Equal([nearest, root], _exec.Calls.Select(c => c.Program));
    }

    [Fact]
    public async Task A_copy_above_the_worktree_or_outside_it_is_ignored()
    {
        var parent = Directory.CreateTempSubdirectory("ild-check-above-").FullName;
        try
        {
            var worktree = Directory.CreateDirectory(Path.Combine(parent, "wt")).FullName;
            var sibling = Directory.CreateDirectory(Path.Combine(parent, "wt-other")).FullName;
            WriteCopy(parent, "vp");
            WriteCopy(sibling, "vp");
            File.WriteAllText(Path.Combine(_shim, "config.json"), JsonSerializer.Serialize(new
            {
                apiUrl = "http://ild.example:5000",
                apiToken = Token,
                runId = Guid.NewGuid(),
                worktree,
                aliases = Array.Empty<object>(),
            }));

            await RunAsync(NewShim(null, directory: worktree).Shim, "vp", "build");
            await RunAsync(NewShim(null, directory: sibling).Shim, "vp", "build");

            Assert.Equal(["vp", "vp"], _exec.Calls.Select(c => c.Program));
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    [Fact]
    public async Task A_program_the_repository_has_no_copy_of_is_looked_for_on_PATH()
    {
        WriteCopy(_worktree, "vp");
        var (shim, _, _) = NewShim(null);

        await RunAsync(shim, "dotnet", "build");

        Assert.Equal("dotnet", Assert.Single(_exec.Calls).Program);
    }

    [Theory]
    [InlineData("off")]
    [InlineData(null)]
    public async Task The_repositorys_copy_is_used_when_the_shim_is_off_and_when_ILD_cannot_start_the_check(string? off)
    {
        var copy = WriteCopy(_worktree, "dotnet");
        var environment = new Dictionary<string, string> { ["PATH"] = $"{_shim}:/usr/bin" };
        if (off is not null)
            environment["ILD_CHECK_SHIM"] = off;
        var ild = new FakeIld(false, new Step("", "passed", true, 0)) { RunStatus = HttpStatusCode.Unauthorized };

        await RunAsync(NewShim(ild, environment: environment).Shim, "dotnet", "test");

        Assert.Equal(copy, Assert.Single(_exec.Calls).Program);
    }

    [Fact]
    public async Task An_alias_is_still_answered_by_the_check_when_the_repository_has_its_own_copy()
    {
        WriteViteAliases();
        WriteCopy(Path.Combine(_worktree, "frontend"), "vp");
        var (shim, _, _) = NewShim(new FakeIld(true, new Step("", "passed", true, 0)), directory: Path.Combine(_worktree, "frontend"));

        Assert.Equal(0, await RunAsync(shim, "vp", "test"));
        Assert.Empty(_exec.Calls);
    }

    [Fact]
    public async Task The_shim_never_takes_its_own_wrapper_for_the_repositorys_copy()
    {
        var wrapper = WriteCopy(_worktree, "vp");
        var shimDirectory = Path.GetDirectoryName(wrapper)!;
        File.Copy(Path.Combine(_shim, "config.json"), Path.Combine(shimDirectory, "config.json"));
        var (shim, _, _) = NewShim(null);

        await shim.RunAsync(["check-shim", shimDirectory, "vp", "build"], Ct);

        Assert.Equal("vp", Assert.Single(_exec.Calls).Program);
    }

    [Fact]
    public async Task The_repositorys_copy_runs_in_the_shims_place_with_its_arguments_and_exit_code()
    {
        var real = Directory.CreateTempSubdirectory("ild-check-real-").FullName;
        try
        {
            WriteScript(Path.Combine(real, "vp"), "echo from-path\n");
            var frontend = Path.Combine(_worktree, "frontend");
            var copy = WriteCopy(frontend, "vp");
            WriteScript(copy, "echo \"args=$*\"\necho \"off=$ILD_CHECK_SHIM\"\nexit 7\n");

            var (code, stdout, stderr) = await StartShimAsync($"{_shim}:{real}", frontend, "vp", "test", "--run", "a b.test.tsx");

            Assert.Equal(7, code);
            Assert.Equal("args=test --run a b.test.tsx\noff=off\n", stdout);
            Assert.Empty(stderr);
        }
        finally
        {
            Directory.Delete(real, recursive: true);
        }
    }

    [Fact]
    public async Task A_copy_that_links_to_nothing_is_passed_over_for_the_next_one_and_then_for_PATH()
    {
        var frontend = Path.Combine(_worktree, "frontend");
        var bin = Directory.CreateDirectory(Path.Combine(frontend, "node_modules", ".bin")).FullName;
        File.CreateSymbolicLink(Path.Combine(bin, "vp"), "../vite-plus/bin/vp");

        await RunAsync(NewShim(null, directory: frontend).Shim, "vp", "install");
        var root = WriteCopy(_worktree, "vp");
        await RunAsync(NewShim(null, directory: frontend).Shim, "vp", "install");

        Assert.Equal(["vp", root], _exec.Calls.Select(c => c.Program));
    }

    [Fact]
    public async Task A_copy_that_links_to_a_file_is_used()
    {
        var bin = Directory.CreateDirectory(Path.Combine(_worktree, "node_modules", ".bin")).FullName;
        WriteScript(Path.Combine(_worktree, "node_modules", "cli"), "exit 0\n");
        File.CreateSymbolicLink(Path.Combine(bin, "vp"), "../cli");

        await RunAsync(NewShim(null).Shim, "vp", "build");

        Assert.Equal(Path.Combine(bin, "vp"), Assert.Single(_exec.Calls).Program);
    }

    [Fact]
    public async Task A_copy_that_cannot_be_started_says_to_reinstall_the_dependencies()
    {
        var copy = WriteCopy(_worktree, "vp");
        File.WriteAllText(copy, "#!/nonexistent/interpreter\n");

        var (code, stdout, stderr) = await StartShimAsync(_shim, _worktree, "vp", "build");

        Assert.Equal(127, code);
        Assert.Empty(stdout);
        Assert.Equal($"[ild-check] {copy} could not be started; reinstall the repository's dependencies\n", stderr);
    }

    [Fact]
    public async Task A_config_without_a_worktree_is_read_and_the_program_on_PATH_is_used()
    {
        File.WriteAllText(Path.Combine(_shim, "config.json"), JsonSerializer.Serialize(new
        {
            apiUrl = "http://ild.example:5000",
            apiToken = Token,
            runId = Guid.NewGuid(),
            aliases = Array.Empty<object>(),
        }));
        WriteCopy(_worktree, "vp");
        var (shim, _, stderr) = NewShim(null);

        await RunAsync(shim, "vp", "build");

        Assert.Equal("vp", Assert.Single(_exec.Calls).Program);
        Assert.Empty(stderr.ToString());
    }

    private static string WriteCopy(string folder, string program)
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "node_modules", ".bin")).FullName, program);
        WriteScript(path, "exit 0\n");
        return path;
    }

    private void WriteViteAliases()
    {
        var frontend = Path.Combine(_worktree, "frontend");
        File.WriteAllText(Path.Combine(_shim, "config.json"), JsonSerializer.Serialize(new
        {
            apiUrl = "http://ild.example:5000",
            apiToken = Token,
            runId = Guid.NewGuid(),
            worktree = _worktree,
            aliases = new object[]
            {
                new { check = "frontend", cwd = frontend, argv = new[] { "vp", "test" } },
                new { check = "lint", cwd = frontend, argv = new[] { "vp", "check" } },
            },
        }));
    }

    private static void WriteScript(string path, string body)
    {
        File.WriteAllText(path, "#!/bin/sh\n" + body);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>The shim as its own process, so that the real program can take its place.</summary>
    private async Task<(int Code, string Out, string Error)> StartShimAsync(string path, string directory, params string[] commandLine)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in (string[])[McpServerBinary.RunnableServerDll, "check-shim", _shim, .. commandLine])
            psi.ArgumentList.Add(argument);
        foreach (var name in psi.Environment.Keys.Where(n => n.StartsWith("ILD_", StringComparison.Ordinal)).ToArray())
            psi.Environment.Remove(name);
        psi.Environment["PATH"] = path;

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync(Ct);
        var stderr = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        return (process.ExitCode, await stdout, await stderr);
    }
}
