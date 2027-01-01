using ILD.Tests.Fakes;
using ILD.Api.Controllers;
using ILD.Api.Services;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace ILD.Tests;

/// <summary>What the agent's check tools answer, over a fake <see cref="IRunChecks"/> whose executions the test moves along.</summary>
public class CheckReportsTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private static readonly Guid RunId = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CheckReports Reports(Fake fake, IEventLogService? events = null)
        => new(fake.Checks.Object, events ?? Mock.Of<IEventLogService>(), NullLogger<CheckReports>.Instance, fake.Clock);

    private sealed class Fake
    {
        public readonly Mock<IRunChecks> Checks = new();
        public readonly FakeTimeProvider Clock = new();
        public readonly List<CheckExecution> Rows = [];
        public readonly Dictionary<Guid, string> Logs = [];
        public readonly Dictionary<Guid, string> Heads = [];
        public TaskCompletionSource Signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Fake(params string[] defined)
        {
            Checks.Setup(c => c.ListChecksAsync(RunId, It.IsAny<CancellationToken>())).ReturnsAsync(defined.Select(name => new DefinedCheck(name)).ToList());
            Checks.Setup(c => c.ListAsync(RunId, It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => Rows.ToList());
            Checks.Setup(c => c.ReadLogAsync(RunId, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, Guid id, CancellationToken _) => Logs.GetValueOrDefault(id));
            Checks.Setup(c => c.ReadLogHeadAsync(RunId, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, Guid id, CancellationToken _) => Heads.GetValueOrDefault(id));
            Checks.Setup(c => c.NextFinishAsync(RunId)).Returns(() => Signal.Task);
            Checks.Setup(c => c.GetSummaryAsync(RunId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CheckSummary(1, 0, [new CheckTestSummary("Suite.Broken", CheckTestStatus.Failing, 1, 1), new CheckTestSummary("Suite.Sometimes", CheckTestStatus.Flaky, 2, 1)]));
        }

        public CheckExecution Add(string check, CheckExecutionState state, string log = "", string tree = "tree1")
        {
            var row = new CheckExecution
            {
                Id = Guid.NewGuid(), LoopRunId = RunId, Check = check, TreeHash = tree, DefinitionHash = "d", State = state,
                StartedAt = Clock.GetUtcNow().UtcDateTime.AddSeconds(-5), Attempt = 1,
                EndedAt = state is CheckExecutionState.Passed or CheckExecutionState.Failed ? Clock.GetUtcNow().UtcDateTime : null,
                ExitCode = state == CheckExecutionState.Failed ? 1 : state == CheckExecutionState.Passed ? 0 : null,
            };
            Rows.Add(row);
            Logs[row.Id] = log;
            return row;
        }

        public void Finish(CheckExecution row, CheckExecutionState state)
        {
            row.State = state;
            row.EndedAt = Clock.GetUtcNow().UtcDateTime;
            row.ExitCode = state == CheckExecutionState.Passed ? 0 : 1;
            var done = Signal;
            Signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            done.SetResult();
        }
    }

    private static string Log(int lines) => string.Join('\n', Enumerable.Range(1, lines).Select(i => $"line {i}")) + "\n";

    [Fact]
    public async Task A_stored_result_comes_back_cached_with_the_attempts_the_tests_and_the_end_of_the_log()
    {
        var fake = new Fake("unit");
        var row = fake.Add("unit", CheckExecutionState.Failed, Log(30));
        fake.Checks.Setup(c => c.StartAsync(RunId, "unit", 0, It.IsAny<CancellationToken>())).ReturnsAsync(new CheckStart([row], "tree1", true, false));

        var result = await Reports(fake).RunAsync(RunId, null, true, 5, 0, Ct);

        var report = Assert.Single(result.Checks);
        Assert.True(report.Cached);
        Assert.Equal(row.Id, report.ExecutionId);
        Assert.Equal("failed", report.State);
        Assert.Equal("tree1", report.TreeHash);
        Assert.Equal(1, report.ExitCode);
        Assert.Equal("passed 0/1", report.Attempts);
        Assert.Equal(["Suite.Broken"], report.FailedTests);
        Assert.Equal(["Suite.Sometimes (failed 1/2)"], report.FlakyTests);
        Assert.Equal(30, report.LineCount);
        Assert.StartsWith("11: line 11", report.Tail);
        Assert.EndsWith("30: line 30", report.Tail);
        Assert.True(result.AllDone);
        Assert.Null(result.Hint);
    }

    [Fact]
    public async Task Run_names_every_check_by_default_validates_the_names_and_hands_repeat_on()
    {
        var fake = new Fake("unit", "lint");
        var unit = fake.Add("unit", CheckExecutionState.Passed);
        var lint = fake.Add("lint", CheckExecutionState.Passed);
        fake.Checks.Setup(c => c.StartAsync(RunId, "unit", 2, It.IsAny<CancellationToken>())).ReturnsAsync(new CheckStart([unit], "t", false, false));
        fake.Checks.Setup(c => c.StartAsync(RunId, "lint", 2, It.IsAny<CancellationToken>())).ReturnsAsync(new CheckStart([lint], "t", false, true));
        var reports = Reports(fake);

        var all = await reports.RunAsync(RunId, ["unit", "lint"], true, 5, 2, Ct);
        var bad = await Assert.ThrowsAsync<CheckRequestException>(() => reports.RunAsync(RunId, ["unit", "nope"], true, 5, 0, Ct));

        Assert.Equal(["unit", "lint"], all.Checks.Select(c => c.Check));
        Assert.Equal([false, false], all.Checks.Select(c => c.Cached == true));
        Assert.Contains("It defines: unit, lint", bad.Message);
        // Nothing is started when one name is wrong, not even the valid one named before it.
        fake.Checks.Verify(c => c.StartAsync(RunId, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        fake.Checks.Invocations.Clear();
        await Assert.ThrowsAsync<CheckRequestException>(() => reports.RunAsync(RunId, ["unit", "nope"], true, 5, 0, Ct));
        fake.Checks.Verify(c => c.StartAsync(RunId, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        await Assert.ThrowsAsync<CheckRequestException>(() => reports.RunAsync(RunId, null, true, 301, 0, Ct));
        await Assert.ThrowsAsync<CheckRequestException>(() => reports.RunAsync(RunId, ["unit"], true, 5, 21, Ct));
    }

    [Fact]
    public async Task All_checks_leaves_an_on_demand_check_out_and_naming_it_runs_it()
    {
        var fake = new Fake();
        fake.Checks.Setup(c => c.ListChecksAsync(RunId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DefinedCheck("unit"), new DefinedCheck("explore", OnDemand: true)]);
        var unit = fake.Add("unit", CheckExecutionState.Passed);
        var explore = fake.Add("explore", CheckExecutionState.Passed);
        fake.Checks.Setup(c => c.StartAsync(RunId, "unit", 0, It.IsAny<CancellationToken>())).ReturnsAsync(new CheckStart([unit], "t", false, false));
        fake.Checks.Setup(c => c.StartAsync(RunId, "explore", 0, It.IsAny<CancellationToken>())).ReturnsAsync(new CheckStart([explore], "t", false, false));
        var reports = Reports(fake);

        var all = await reports.RunAsync(RunId, null, true, 5, 0, Ct);
        var named = await reports.RunAsync(RunId, ["explore"], true, 5, 0, Ct);
        var bad = await Assert.ThrowsAsync<CheckRequestException>(() => reports.RunAsync(RunId, ["nope"], true, 5, 0, Ct));

        Assert.Equal(["unit"], all.Checks.Select(c => c.Check));
        Assert.Equal(["explore"], named.Checks.Select(c => c.Check));
        Assert.Contains("It defines: unit, explore (on demand).", bad.Message);
    }

    [Fact]
    public async Task Repeat_without_check_names_is_refused_and_with_names_repeats_only_those()
    {
        var fake = new Fake("unit", "lint", "slow");
        var unit = fake.Add("unit", CheckExecutionState.Passed);
        fake.Checks.Setup(c => c.StartAsync(RunId, "unit", 3, It.IsAny<CancellationToken>())).ReturnsAsync(new CheckStart([unit], "t", false, false));
        var reports = Reports(fake);

        var refused = await Assert.ThrowsAsync<CheckRequestException>(() => reports.RunAsync(RunId, null, true, 5, 3, Ct));
        await Assert.ThrowsAsync<CheckRequestException>(() => reports.RunAsync(RunId, [], true, 5, 3, Ct));
        fake.Checks.Verify(c => c.StartAsync(RunId, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains("checks: [\"frontend\"]", refused.Message);

        var named = await reports.RunAsync(RunId, ["unit"], true, 5, 3, Ct);

        Assert.Equal(["unit"], named.Checks.Select(c => c.Check));
        fake.Checks.Verify(c => c.StartAsync(RunId, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Without_waiting_run_answers_at_once_with_the_running_execution()
    {
        var fake = new Fake("unit");
        var row = fake.Add("unit", CheckExecutionState.Running, Log(3));
        fake.Checks.Setup(c => c.StartAsync(RunId, "unit", 0, It.IsAny<CancellationToken>())).ReturnsAsync(new CheckStart([row], "tree1", false, false));

        // The clock stands still, so a wait would never end.
        var result = await Reports(fake).RunAsync(RunId, null, wait: false, 30, 0, Ct).WaitAsync(TestLimits.Wait, Ct);

        Assert.False(result.AllDone);
        Assert.Equal("running", Assert.Single(result.Checks).State);
        Assert.Contains("wait_for_checks", result.Hint);
    }

    [Fact]
    public async Task A_wait_that_times_out_returns_within_the_time_with_progress_and_a_cursor()
    {
        var fake = new Fake("unit");
        var row = fake.Add("unit", CheckExecutionState.Running, Log(45));
        var reports = Reports(fake);

        var waiting = reports.WaitAsync(RunId, [row.Id], null, 1, Ct);
        fake.Clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.False(waiting.IsCompleted);
        fake.Clock.Advance(TimeSpan.FromMilliseconds(1));
        var result = await waiting.WaitAsync(TestLimits.Wait, Ct);

        Assert.Equal(1, result.WaitedSeconds);
        Assert.False(result.AllDone);
        Assert.NotEmpty(result.Cursor);
        var progress = Assert.Single(result.Checks);
        Assert.Equal("running", progress.State);
        Assert.Equal(45, progress.LineCount);
        Assert.Equal(6, progress.ElapsedSeconds);
        Assert.Equal(20, progress.Tail.Split('\n').Length);
        Assert.EndsWith("45: line 45", progress.Tail);
        Assert.Contains("again", result.Hint);
        Assert.Null(progress.FailedTests);
    }

    [Fact]
    public async Task An_execution_that_could_not_be_run_is_reported_as_an_error_with_the_reason()
    {
        var fake = new Fake("unit");
        var row = fake.Add("unit", CheckExecutionState.Cancelled);
        row.Error = "Check 'unit' has cwd 'x', which is not a directory in the worktree.";

        var result = await Reports(fake).WaitAsync(RunId, [row.Id], null, 0, Ct);

        var report = Assert.Single(result.Checks);
        Assert.Equal("error", report.State);
        Assert.Contains("not a directory", report.Error);
        Assert.Null(report.ReportError);
        Assert.Contains("could not be run", report.Note);
        Assert.True(result.AllDone);
    }

    [Fact]
    public async Task An_execution_superseded_by_a_result_is_reported_as_the_execution_that_holds_it()
    {
        var fake = new Fake("unit");
        var holder = fake.Add("unit", CheckExecutionState.Passed, Log(2));
        var superseded = fake.Add("unit", CheckExecutionState.Cancelled);
        superseded.SupersededById = holder.Id;

        var result = await Reports(fake).WaitAsync(RunId, [superseded.Id], null, 0, Ct);

        var report = Assert.Single(result.Checks);
        Assert.Equal((holder.Id, "passed"), (report.ExecutionId, report.State));
        Assert.True(result.AllDone);
    }

    [Fact]
    public async Task A_wait_with_zero_seconds_answers_at_once()
    {
        var fake = new Fake("unit");
        var row = fake.Add("unit", CheckExecutionState.Queued);
        var result = await Reports(fake).WaitAsync(RunId, [row.Id], null, 0, Ct).WaitAsync(TestLimits.Wait, Ct);

        Assert.Equal(0, result.WaitedSeconds);
        Assert.Equal("queued", Assert.Single(result.Checks).State);
    }

    [Fact]
    public async Task A_wait_returns_early_when_a_check_finishes_and_the_cursor_keeps_it_from_being_reported_again()
    {
        var fake = new Fake("unit", "lint");
        var unit = fake.Add("unit", CheckExecutionState.Running);
        var lint = fake.Add("lint", CheckExecutionState.Running);
        var reports = Reports(fake);

        // The clock stands still, so no recheck runs: only the finish signal can wake the wait.
        var waiting = reports.WaitAsync(RunId, [unit.Id, lint.Id], null, 120, Ct);
        Assert.False(waiting.IsCompleted);
        fake.Finish(unit, CheckExecutionState.Passed);
        var first = await waiting.WaitAsync(TestLimits.Wait, Ct);

        Assert.False(first.AllDone);
        Assert.Equal(["passed", "running"], first.Checks.Select(c => c.State));

        var second = reports.WaitAsync(RunId, [unit.Id, lint.Id], first.Cursor, 120, Ct);
        Assert.False(second.IsCompleted);
        fake.Finish(lint, CheckExecutionState.Failed);
        var last = await second.WaitAsync(TestLimits.Wait, Ct);
        Assert.True(last.AllDone);
        Assert.Equal(lint.Id, Assert.Single(last.Checks).ExecutionId);

        var nothing = await reports.WaitAsync(RunId, [unit.Id, lint.Id], last.Cursor, 120, Ct);
        Assert.True(nothing.AllDone);
        Assert.Empty(nothing.Checks);
    }

    [Fact]
    public async Task A_wait_names_an_execution_that_is_gone_and_refuses_a_bad_cursor_or_wait()
    {
        var fake = new Fake("unit");
        var reports = Reports(fake);

        var gone = await reports.WaitAsync(RunId, [Guid.NewGuid()], null, 0, Ct);

        Assert.Equal("unknown", Assert.Single(gone.Checks).State);
        Assert.True(gone.AllDone);
        await Assert.ThrowsAsync<CheckRequestException>(() => reports.WaitAsync(RunId, [Guid.NewGuid()], "garbage!", 0, Ct));
        await Assert.ThrowsAsync<CheckRequestException>(() => reports.WaitAsync(RunId, [Guid.NewGuid()], null, 301, Ct));
        await Assert.ThrowsAsync<CheckRequestException>(() => reports.WaitAsync(RunId, [], null, 0, Ct));
    }

    [Fact]
    public async Task A_raw_log_is_read_from_the_stable_head_of_a_running_check_as_whole_unnumbered_lines()
    {
        var fake = new Fake("unit");
        var row = fake.Add("unit", CheckExecutionState.Running, Log(250));
        fake.Heads[row.Id] = Log(5);
        var reports = Reports(fake);

        var raw = await reports.LogAsync(RunId, row.Id, null, 4, 10, Ct, raw: true);

        Assert.Equal(("line 4\nline 5", 4, 5, false, 5), (raw.Text, raw.FirstLine, raw.LastLine, raw.HasMore, raw.TotalLines));
    }

    [Fact]
    public async Task The_log_is_paged_and_tailed_by_line_number_while_the_check_is_running()
    {
        var fake = new Fake("unit");
        var row = fake.Add("unit", CheckExecutionState.Running, Log(250));
        var reports = Reports(fake);

        var tail = await reports.LogAsync(RunId, row.Id, 3, null, null, Ct);
        var page = await reports.LogAsync(RunId, row.Id, null, 10, 5, Ct);
        var defaults = await reports.LogAsync(RunId, row.Id, null, null, null, Ct);

        Assert.Equal("running", tail.State);
        Assert.Equal(250, tail.TotalLines);
        Assert.Equal("248: line 248\n249: line 249\n250: line 250", tail.Text);
        Assert.False(tail.HasMore);
        Assert.Equal(("10: line 10\n11: line 11\n12: line 12\n13: line 13\n14: line 14", 10, 14, true), (page.Text, page.FirstLine, page.LastLine, page.HasMore));
        Assert.Equal((51, 250), (defaults.FirstLine, defaults.LastLine));

        // The log grows while the check runs; the next read sees the new lines.
        fake.Logs[row.Id] = Log(260);
        Assert.Equal(260, (await reports.LogAsync(RunId, row.Id, 1, null, null, Ct)).LastLine);
        await Assert.ThrowsAsync<CheckRequestException>(() => reports.LogAsync(RunId, row.Id, 5, 1, null, Ct));
        await Assert.ThrowsAsync<CheckRequestException>(() => reports.LogAsync(RunId, row.Id, null, 0, null, Ct));
        var missing = await Assert.ThrowsAsync<CheckRequestException>(() => reports.LogAsync(RunId, Guid.NewGuid(), null, null, null, Ct));
        Assert.True(missing.NotFound);
    }

    [Fact]
    public async Task A_log_with_no_output_yet_is_an_empty_page()
    {
        var fake = new Fake("unit");
        var row = fake.Add("unit", CheckExecutionState.Queued);
        fake.Logs.Remove(row.Id);

        var page = await Reports(fake).LogAsync(RunId, row.Id, null, null, null, Ct);

        Assert.Equal((0, ""), (page.TotalLines, page.Text));
    }

    [Fact]
    public async Task Searching_a_running_log_gives_the_matches_with_context_and_a_cap()
    {
        var fake = new Fake("unit");
        var row = fake.Add("unit", CheckExecutionState.Running, "a\nb\nerror: one\nc\nd\ne\nf\nerror: two\ng\nerror: three\n");
        var reports = Reports(fake);

        var search = await reports.SearchAsync(RunId, row.Id, "error: (one|two)", 1, 50, Ct);
        var capped = await reports.SearchAsync(RunId, row.Id, "^error", 0, 2, Ct);

        Assert.Equal(2, search.Matches);
        Assert.False(search.Truncated);
        Assert.Equal([3, 8], search.Found.Select(m => m.Line));
        Assert.Equal("  2: b\n> 3: error: one\n  4: c", search.Found[0].Context);
        Assert.Equal((3, 2, true), (capped.Matches, capped.Found.Count, capped.Truncated));
        Assert.Equal("> 3: error: one", capped.Found[0].Context);
        await Assert.ThrowsAsync<CheckRequestException>(() => reports.SearchAsync(RunId, row.Id, "(", 1, 50, Ct));
        await Assert.ThrowsAsync<CheckRequestException>(() => reports.SearchAsync(RunId, row.Id, "", 1, 50, Ct));
        await Assert.ThrowsAsync<CheckRequestException>(() => reports.SearchAsync(RunId, row.Id, "a", 21, 50, Ct));
        await Assert.ThrowsAsync<CheckRequestException>(() => reports.SearchAsync(RunId, row.Id, "a", 1, 0, Ct));
    }

    [Fact]
    public async Task The_log_and_a_search_name_a_check_that_could_not_be_run_an_error_as_the_wait_does()
    {
        var fake = new Fake("unit");
        var row = fake.Add("unit", CheckExecutionState.Cancelled, "error: no such directory\n");
        row.Error = "Check 'unit' has cwd 'x', which is not a directory in the worktree.";
        var reports = Reports(fake);

        Assert.Equal("error", Assert.Single((await reports.WaitAsync(RunId, [row.Id], null, 0, Ct)).Checks).State);
        Assert.Equal("error", (await reports.LogAsync(RunId, row.Id, null, null, null, Ct)).State);
        Assert.Equal("error", (await reports.SearchAsync(RunId, row.Id, "error", 0, 5, Ct)).State);
    }

    [Fact]
    public async Task A_pattern_that_backtracks_for_ever_is_cut_off()
    {
        var fake = new Fake("unit");
        var row = fake.Add("unit", CheckExecutionState.Passed, new string('a', 40) + "!\n");

        var error = await Assert.ThrowsAsync<CheckRequestException>(() => Reports(fake).SearchAsync(RunId, row.Id, "^(a+)+$", 0, 5, Ct));

        Assert.Contains("too long", error.Message);
    }

    [Fact]
    public async Task Compare_resolves_current_and_base_and_names_a_base_that_was_never_tested()
    {
        var fake = new Fake("unit");
        fake.Checks.Setup(c => c.CurrentTreeHashAsync(RunId, "unit", It.IsAny<CancellationToken>())).ReturnsAsync("cur");
        fake.Checks.Setup(c => c.BaseTreeHashAsync(RunId, "unit", It.IsAny<CancellationToken>())).ReturnsAsync("bas");
        var comparison = new CheckComparison(["A"], ["B"], ["C"], ["D"]);
        fake.Checks.Setup(c => c.CompareAsync(RunId, "unit", "bas", "cur", It.IsAny<CancellationToken>())).ReturnsAsync(comparison);
        fake.Checks.Setup(c => c.CompareAsync(RunId, "unit", "other", "cur", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CheckNotTestedException("unit", "other"));
        var reports = Reports(fake);

        var result = await reports.CompareAsync(RunId, "UNIT", "base", "current", Ct);
        var untested = await Assert.ThrowsAsync<CheckRequestException>(() => reports.CompareAsync(RunId, "unit", "other", "current", Ct));
        var unknown = await Assert.ThrowsAsync<CheckRequestException>(() => reports.CompareAsync(RunId, "nope", "base", "current", Ct));

        Assert.Equal(("unit", "bas", "cur"), (result.Check, result.From.TreeHash, result.To.TreeHash));
        Assert.Equal(comparison, result.Comparison);
        Assert.Contains("no finished execution at tree other", untested.Message);
        Assert.Contains("list_tested_checks", untested.Message);
        Assert.Contains("It defines: unit", unknown.Message);
    }

    [Fact]
    public async Task A_base_that_was_not_tested_says_ild_does_not_check_it_out()
    {
        var fake = new Fake("unit");
        fake.Checks.Setup(c => c.CurrentTreeHashAsync(RunId, "unit", It.IsAny<CancellationToken>())).ReturnsAsync("cur");
        fake.Checks.Setup(c => c.BaseTreeHashAsync(RunId, "unit", It.IsAny<CancellationToken>())).ReturnsAsync("bas");
        fake.Checks.Setup(c => c.CompareAsync(RunId, "unit", "bas", "cur", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CheckNotTestedException("unit", "bas"));

        var error = await Assert.ThrowsAsync<CheckRequestException>(() => Reports(fake).CompareAsync(RunId, "unit", "base", "current", Ct));

        Assert.Contains("does not check out the base", error.Message);
    }

    [Fact]
    public async Task A_base_branch_the_worktree_lacks_is_reported_as_a_refusal()
    {
        var fake = new Fake("unit");
        fake.Checks.Setup(c => c.BaseTreeHashAsync(RunId, "unit", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CheckUnavailableException("fatal: Not a valid object name origin/main"));

        var error = await Assert.ThrowsAsync<CheckRequestException>(() => Reports(fake).CompareAsync(RunId, "unit", "base", "current", Ct));

        Assert.Contains("Could not resolve \"base\"", error.Message);
    }

    [Fact]
    public async Task A_fault_resolving_a_tree_is_not_reported_as_a_refusal()
    {
        var fake = new Fake("unit");
        fake.Checks.Setup(c => c.BaseTreeHashAsync(RunId, "unit", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Sequence contains no elements"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Reports(fake).CompareAsync(RunId, "unit", "base", "current", Ct));

        Assert.Equal("Sequence contains no elements", error.Message);
    }

    // -- The routes -------------------------------------------------------------

    private AgentControllers Controller(System.Security.Claims.ClaimsPrincipal? user)
    {
        var db = _db;
        var workItems = new Mock<IWorkItemManager>();
        var controller = new AgentControllers(
            workItems.Object,
            new Mock<ILoopTemplateManager>().Object,
            db.LoopRuns,
            db.Context,
            new Mock<IWorkItemPreview>().Object,
            AgentSessions.Resolver(db, workItems.Object),
            AgentSessions.Actors(db, workItems.Object));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = user ?? new System.Security.Claims.ClaimsPrincipal() },
        };
        return controller;
    }

    private static System.Security.Claims.ClaimsPrincipal Run()
        => ILD.Tests.Integration.AgentTokenTestExtensions.AgentPrincipal(AgentTokenSource.Run, RunId);

    [Fact]
    public async Task Every_checks_route_is_refused_to_anything_but_a_run_without_touching_the_checks()
    {
        var fake = new Fake("unit");
        var reports = Reports(fake);
        var id = Guid.NewGuid();
        foreach (var user in new[]
        {
            null,
            ILD.Tests.Integration.AgentTokenTestExtensions.AgentPrincipal(AgentTokenSource.Chat, Guid.NewGuid()),
        })
        {
            var controller = Controller(user);

            foreach (var result in new[]
            {
                await controller.Checks.RunChecks(null, reports, Ct),
                await controller.Checks.WaitForChecks(id.ToString(), null, reports, Ct),
                await controller.Checks.GetCheckLog(id, reports, Ct),
                await controller.Checks.SearchCheckLog(id, "x", reports, Ct),
                await controller.Checks.CompareChecks("unit", "base", "current", reports, Ct),
                await controller.Checks.ListTestedChecks(null, reports, Ct),
            })
                Assert.Equal(403, Assert.IsType<ObjectResult>(result).StatusCode);
        }
        Assert.Empty(fake.Checks.Invocations);
    }

    [Fact]
    public async Task A_run_gets_a_400_for_an_unknown_check_a_bad_wait_or_a_bad_id_and_a_404_for_an_execution_it_has_no_record_of()
    {
        var fake = new Fake("unit");
        var reports = Reports(fake);
        var controller = Controller(Run());

        var unknown = Assert.IsType<BadRequestObjectResult>(await controller.Checks.RunChecks(new RunChecksRequest(["nope"], null, null, null), reports, Ct));
        Assert.Contains("unit", unknown.Value!.ToString());
        Assert.IsType<BadRequestObjectResult>(await controller.Checks.WaitForChecks(Guid.NewGuid().ToString(), null, reports, Ct, waitSeconds: 301));
        Assert.IsType<BadRequestObjectResult>(await controller.Checks.WaitForChecks("not-a-guid", null, reports, Ct));
        Assert.IsType<BadRequestObjectResult>(await controller.Checks.SearchCheckLog(Guid.NewGuid(), "(", reports, Ct));
        Assert.IsType<NotFoundObjectResult>(await controller.Checks.GetCheckLog(Guid.NewGuid(), reports, Ct));
        Assert.IsType<BadRequestObjectResult>(await controller.Checks.CompareChecks("unit", "base", null, reports, Ct));
    }

    [Fact]
    public async Task A_wait_of_the_longest_length_is_accepted_and_the_default_wait_is_long_enough_for_a_slow_check()
    {
        Assert.Equal(300, CheckReports.MaxWaitSeconds);
        Assert.Equal(240, CheckReports.DefaultWaitSeconds);
        var controller = Controller(Run());

        Assert.IsNotType<BadRequestObjectResult>(await controller.Checks.WaitForChecks(Guid.NewGuid().ToString(), null, Reports(new Fake("unit")), Ct, waitSeconds: 0));
        Assert.IsNotType<BadRequestObjectResult>(await controller.Checks.WaitForChecks(Guid.NewGuid().ToString(), null, Reports(new Fake("unit")), Ct, waitSeconds: 300));
    }

    [Fact]
    public async Task A_run_is_answered_with_the_reports_of_its_own_checks()
    {
        var fake = new Fake("unit");
        var row = fake.Add("unit", CheckExecutionState.Passed, Log(2));
        fake.Checks.Setup(c => c.StartAsync(RunId, "unit", 0, It.IsAny<CancellationToken>())).ReturnsAsync(new CheckStart([row], "tree1", true, false));
        fake.Checks.Setup(c => c.ListTestedAsync(RunId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CheckTestedTree("unit", "tree1", ["current"], row.Id, CheckExecutionState.Passed, 1, 1, DateTime.UtcNow)]);
        var reports = Reports(fake);
        var controller = Controller(Run());

        var ran = Assert.IsType<CheckWaitResult>(Assert.IsType<OkObjectResult>(await controller.Checks.RunChecks(null, reports, Ct)).Value);
        var waited = Assert.IsType<CheckWaitResult>(Assert.IsType<OkObjectResult>(await controller.Checks.WaitForChecks(row.Id.ToString(), null, reports, Ct, 0)).Value);
        var log = Assert.IsType<CheckLogPage>(Assert.IsType<OkObjectResult>(await controller.Checks.GetCheckLog(row.Id, reports, Ct, tail: 1)).Value);
        Assert.IsType<OkObjectResult>(await controller.Checks.ListTestedChecks(null, reports, Ct));

        Assert.Equal(row.Id, Assert.Single(ran.Checks).ExecutionId);
        Assert.Equal("passed", Assert.Single(waited.Checks).State);
        Assert.Equal("2: line 2", log.Text);
    }

    [Fact]
    public async Task Run_records_one_request_with_every_check_its_repeats_and_whether_a_stored_result_answered()
    {
        var fake = new Fake("unit", "lint");
        var stored = fake.Add("unit", CheckExecutionState.Passed);
        var lint = fake.Add("lint", CheckExecutionState.Passed);
        var again = fake.Add("lint", CheckExecutionState.Passed);
        fake.Checks.Setup(c => c.StartAsync(RunId, "unit", 1, It.IsAny<CancellationToken>())).ReturnsAsync(new CheckStart([stored], "tree1", true, false));
        fake.Checks.Setup(c => c.StartAsync(RunId, "lint", 1, It.IsAny<CancellationToken>())).ReturnsAsync(new CheckStart([lint, again], "tree1", false, false));
        var events = new Mock<IEventLogService>();

        await Reports(fake, events.Object).RunAsync(RunId, ["unit", "lint"], true, 5, 1, Ct);

        var call = Assert.Single(events.Invocations);
        Assert.Equal((RunId, EventType.ChecksRequested), ((Guid)call.Arguments[0]!, (EventType)call.Arguments[1]!));
        var request = CheckRequest.Parse((string)call.Arguments[2]!)!;
        Assert.Equal(CheckRequest.Agent, request.Source);
        Assert.Equal([("unit", true), ("lint", false)], request.Checks.Select(c => (c.Check, c.Cached)));
        Assert.Equal([stored.Id], request.Checks[0].ExecutionIds);
        Assert.Equal([lint.Id, again.Id], request.Checks[1].ExecutionIds);
    }

    [Fact]
    public async Task A_run_the_check_shim_asks_for_is_recorded_as_a_test_command()
    {
        var fake = new Fake("unit");
        var stored = fake.Add("unit", CheckExecutionState.Passed);
        fake.Checks.Setup(c => c.StartAsync(RunId, "unit", 0, It.IsAny<CancellationToken>())).ReturnsAsync(new CheckStart([stored], "tree1", true, false));
        var events = new Mock<IEventLogService>();

        await Reports(fake, events.Object).RunAsync(RunId, ["unit"], false, 5, 0, Ct, fromCommand: true);

        var call = Assert.Single(events.Invocations);
        Assert.Equal(CheckRequest.Command, CheckRequest.Parse((string)call.Arguments[2]!).Source);
    }

    [Fact]
    public void An_execution_passed_over_stands_for_the_end_of_its_holders_and_a_missing_or_circular_holder_stops_there()
    {
        var fake = new Fake("unit");
        var holder = fake.Add("unit", CheckExecutionState.Passed);
        var middle = fake.Add("unit", CheckExecutionState.Cancelled);
        var last = fake.Add("unit", CheckExecutionState.Cancelled);
        middle.SupersededById = holder.Id;
        last.SupersededById = middle.Id;
        var orphan = fake.Add("unit", CheckExecutionState.Cancelled);
        orphan.SupersededById = Guid.NewGuid();
        var rows = fake.Rows.ToDictionary(r => r.Id);

        Assert.Same(holder, CheckReports.Superseding(last, rows));
        Assert.Same(orphan, CheckReports.Superseding(orphan, rows));
        holder.SupersededById = last.Id;
        Assert.Same(holder, CheckReports.Superseding(last, rows));
    }

    [Fact]
    public async Task A_run_whose_names_are_wrong_records_nothing()
    {
        var fake = new Fake("unit");
        var events = new Mock<IEventLogService>();

        await Assert.ThrowsAsync<CheckRequestException>(() => Reports(fake, events.Object).RunAsync(RunId, ["nope"], true, 5, 0, Ct));

        Assert.Empty(events.Invocations);
    }
}
