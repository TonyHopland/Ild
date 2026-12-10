using System.Text.Json;
using ILD.Api.Controllers;
using ILD.Api.Services;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>What a person's Checks section and approval banner read: the run's executions, and the warnings or why there are none.</summary>
public class LoopRunChecksControllerTests
{
    private static readonly Guid RunId = Guid.NewGuid();
    private const string Tree = "0123456789abcdef";

    private readonly Mock<IRunChecks> _checks = new();
    private readonly Mock<ILoopRunStore> _runs = new();
    private readonly Mock<ICheckExecutionStore> _store = new();
    private readonly Mock<IEventLogStore> _events = new();

    public LoopRunChecksControllerTests()
    {
        _runs.Setup(r => r.GetByIdAsync(RunId)).ReturnsAsync(new LoopRun { Id = RunId });
        _checks.Setup(c => c.ListChecksAsync(RunId, It.IsAny<CancellationToken>())).ReturnsAsync(["unit"]);
        _checks.Setup(c => c.CurrentTreeHashAsync(RunId, "unit", It.IsAny<CancellationToken>())).ReturnsAsync(Tree);
        _checks.Setup(c => c.GetSummaryAsync(RunId, "unit", Tree, It.IsAny<CancellationToken>())).ReturnsAsync(new CheckSummary(0, 0, []));
        _store.Setup(s => s.ListWithResultsAsync(RunId, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _events.Setup(e => e.GetByRunIdAfterAsync(RunId, 0, long.MaxValue, It.IsAny<IReadOnlyCollection<EventType>>())).ReturnsAsync([]);
    }

    private LoopRunChecksController Controller() => new(_checks.Object, _runs.Object, _store.Object, _events.Object, NullLogger<LoopRunChecksController>.Instance);

    private CheckReports Reports() => new(_checks.Object, Mock.Of<IEventLogService>(), NullLogger<CheckReports>.Instance, TimeProvider.System);

    private static JsonElement Json(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private void Executions(params CheckExecution[] rows)
        => _checks.Setup(c => c.ListAsync(RunId, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string? name, CancellationToken _) => (IReadOnlyList<CheckExecution>)rows.Where(r => name is null || r.Check == name).ToList());

    private static CheckExecution Row(CheckExecutionState state, int attempt = 1, string? error = null)
        => new()
        {
            Id = Guid.NewGuid(), Check = "unit", TreeHash = Tree, State = state, Attempt = attempt, Error = error,
            StartedAt = new DateTime(2025, 1, 1, 0, 0, attempt, DateTimeKind.Utc),
            EndedAt = state is CheckExecutionState.Running or CheckExecutionState.Queued ? null : new DateTime(2025, 1, 1, 0, 1, attempt, DateTimeKind.Utc),
        };

    [Fact]
    public async Task Lists_the_executions_oldest_first_with_their_state_and_duration()
    {
        Executions(Row(CheckExecutionState.Failed, 2), Row(CheckExecutionState.Passed, 1), Row(CheckExecutionState.Cancelled, 3, "bad cwd"), Row(CheckExecutionState.Running, 4));

        var body = Json(await Controller().Get(RunId.ToString(), CancellationToken.None));

        var rows = body.GetProperty("executions").EnumerateArray().ToList();
        Assert.Equal([1, 2, 3, 4], rows.Select(r => r.GetProperty("attempt").GetInt32()));
        Assert.Equal(["passed", "failed", "error", "running"], rows.Select(r => r.GetProperty("state").GetString()));
        Assert.Equal(60, rows[0].GetProperty("durationSeconds").GetInt32());
        Assert.Equal(JsonValueKind.Null, rows[3].GetProperty("durationSeconds").ValueKind);
        Assert.Equal("bad cwd", rows[2].GetProperty("error").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("currentError").ValueKind);
    }

    [Fact]
    public async Task Warns_of_flaky_tests_and_a_changed_definition_at_the_current_tree()
    {
        Executions(Row(CheckExecutionState.Passed));
        _checks.Setup(c => c.GetSummaryAsync(RunId, "unit", Tree, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CheckSummary(5, 4, [new CheckTestSummary("Calc.Rounds", CheckTestStatus.Flaky, 5, 1)]));
        _checks.Setup(c => c.DefinitionChangedAsync(RunId, "unit", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var body = Json(await Controller().Get(RunId.ToString(), CancellationToken.None));

        Assert.Equal(
            ["flaky tests: Calc.Rounds (failed 1/5)", "definition changed in this branch"],
            body.GetProperty("warnings").EnumerateArray().Select(w => w.GetProperty("text").GetString()));
        Assert.All(body.GetProperty("warnings").EnumerateArray(), w => Assert.Equal("unit", w.GetProperty("check").GetString()));
    }

    [Fact]
    public async Task Says_why_when_the_current_tree_cannot_be_read_instead_of_listing_no_warnings()
    {
        Executions(Row(CheckExecutionState.Passed));
        _checks.Setup(c => c.ListChecksAsync(RunId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CheckUnavailableException("The run has no worktree to run a check in."));

        var body = Json(await Controller().Get(RunId.ToString(), CancellationToken.None));

        Assert.Equal("The run has no worktree to run a check in.", body.GetProperty("currentError").GetString());
        Assert.Single(body.GetProperty("executions").EnumerateArray());
        Assert.Empty(body.GetProperty("warnings").EnumerateArray());
    }

    [Theory]
    [MemberData(nameof(UnreachableRunChecks.Failures), MemberType = typeof(UnreachableRunChecks))]
    public async Task A_run_whose_files_cannot_be_reached_keeps_its_history_and_says_why(string failure)
    {
        var error = UnreachableRunChecks.Failure(failure);
        var checks = UnreachableRunChecks.Create(error, Row(CheckExecutionState.Passed));
        var controller = new LoopRunChecksController(checks, _runs.Object, _store.Object, _events.Object, NullLogger<LoopRunChecksController>.Instance);

        var body = Json(await controller.Get(RunId.ToString(), CancellationToken.None));

        Assert.Single(body.GetProperty("executions").EnumerateArray());
        Assert.Equal(error.Message, body.GetProperty("currentError").GetString());
        Assert.Empty(body.GetProperty("warnings").EnumerateArray());
    }

    [Fact]
    public async Task A_fault_reading_the_current_tree_is_not_reported_as_the_tree_being_unreadable()
    {
        Executions(Row(CheckExecutionState.Passed));
        _checks.Setup(c => c.ListChecksAsync(RunId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Collection was modified; enumeration operation may not execute."));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Controller().Get(RunId.ToString(), CancellationToken.None));
    }

    [Fact]
    public async Task An_invalid_run_id_is_a_bad_request_and_an_unknown_run_is_not_found()
    {
        Assert.IsType<BadRequestObjectResult>(await Controller().Get("nope", CancellationToken.None));
        Assert.IsType<NotFoundResult>(await Controller().Get(Guid.NewGuid().ToString(), CancellationToken.None));
    }

    [Fact]
    public async Task Reads_the_log_of_an_execution_tail_first_and_pages_back_from_a_line()
    {
        var row = Row(CheckExecutionState.Passed);
        Executions(row);
        _checks.Setup(c => c.ReadLogAsync(RunId, row.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(string.Join('\n', Enumerable.Range(1, 300).Select(i => $"line {i}")));

        var tail = Json(await Controller().GetLog(RunId.ToString(), row.Id.ToString(), Reports(), CancellationToken.None));
        var earlier = Json(await Controller().GetLog(RunId.ToString(), row.Id.ToString(), Reports(), CancellationToken.None, offset: 1, limit: 100));

        Assert.Equal((300, 101, 300), (tail.GetProperty("totalLines").GetInt32(), tail.GetProperty("firstLine").GetInt32(), tail.GetProperty("lastLine").GetInt32()));
        Assert.EndsWith("300: line 300", tail.GetProperty("text").GetString());
        Assert.Equal((1, 100, true), (earlier.GetProperty("firstLine").GetInt32(), earlier.GetProperty("lastLine").GetInt32(), earlier.GetProperty("hasMore").GetBoolean()));
        Assert.StartsWith("1: line 1", earlier.GetProperty("text").GetString());
    }

    [Fact]
    public async Task The_log_of_another_runs_execution_is_not_found_and_bad_ids_are_bad_requests()
    {
        Executions(Row(CheckExecutionState.Passed));
        var other = Guid.NewGuid();

        Assert.IsType<NotFoundResult>(await Controller().GetLog(RunId.ToString(), other.ToString(), Reports(), CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await Controller().GetLog(RunId.ToString(), "nope", Reports(), CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await Controller().GetLog("nope", other.ToString(), Reports(), CancellationToken.None));
    }

    private void Requested(long eventId, CheckRequest request)
        => RequestedData((eventId, JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web))));

    private void RequestedData(params (long EventId, string Data)[] entries)
        => _events.Setup(e => e.GetByRunIdAfterAsync(RunId, 0, long.MaxValue, It.Is<IReadOnlyCollection<EventType>>(t => t.Single() == EventType.ChecksRequested)))
            .ReturnsAsync(entries.Select(entry => new EventLog
            {
                Id = entry.EventId, LoopRunId = RunId, EventType = EventType.ChecksRequested, Timestamp = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Data = entry.Data,
            }).ToList());

    [Fact]
    public async Task A_request_whose_record_cannot_be_read_is_listed_with_the_reason_not_dropped()
    {
        var row = Row(CheckExecutionState.Passed);
        Executions(row);
        var good = new CheckRequest(CheckRequest.Node, [new CheckRequestEntry("unit", Tree, Cached: false, Joined: false, [row.Id])]);
        RequestedData((7, "{not json"), (8, "null"), (9, JsonSerializer.Serialize(good, new JsonSerializerOptions(JsonSerializerDefaults.Web))));

        var requests = Json(await Controller().Get(RunId.ToString(), CancellationToken.None)).GetProperty("requests").EnumerateArray().ToList();

        Assert.Equal([7, 8, 9], requests.Select(r => r.GetProperty("eventId").GetInt64()));
        foreach (var broken in requests.Take(2))
        {
            Assert.StartsWith("The record of this test run could not be read", broken.GetProperty("error").GetString());
            Assert.Equal(JsonValueKind.Null, broken.GetProperty("source").ValueKind);
            Assert.Empty(broken.GetProperty("checks").EnumerateArray());
        }
        Assert.Equal(JsonValueKind.Null, requests[2].GetProperty("error").ValueKind);
        Assert.Equal("node", requests[2].GetProperty("source").GetString());
    }

    [Fact]
    public async Task Lists_each_request_with_its_checks_and_the_executions_that_answered_them()
    {
        var holder = Row(CheckExecutionState.Passed, 1);
        var passedOver = Row(CheckExecutionState.Cancelled, 2);
        passedOver.SupersededById = holder.Id;
        var repeat = Row(CheckExecutionState.Running, 3);
        Executions(holder, passedOver, repeat);
        Requested(42, new CheckRequest(CheckRequest.Agent, [new CheckRequestEntry("unit", Tree, Cached: true, Joined: false, [passedOver.Id, holder.Id, repeat.Id])]));

        var body = Json(await Controller().Get(RunId.ToString(), CancellationToken.None));

        var request = Assert.Single(body.GetProperty("requests").EnumerateArray());
        Assert.Equal(42, request.GetProperty("eventId").GetInt64());
        Assert.Equal("agent", request.GetProperty("source").GetString());
        var check = Assert.Single(request.GetProperty("checks").EnumerateArray());
        Assert.True(check.GetProperty("cached").GetBoolean());
        Assert.Equal([holder.Id, repeat.Id], check.GetProperty("executionIds").EnumerateArray().Select(e => e.GetGuid()));
    }

    [Fact]
    public async Task An_execution_carries_its_test_counts_failures_flaky_tests_and_attempts()
    {
        var first = Row(CheckExecutionState.Passed, 1);
        var second = Row(CheckExecutionState.Failed, 2);
        second.ExitCode = 1;
        second.ReportError = "no report";
        Executions(first, second);
        first.TestResults = [Test("A.Works", CheckTestOutcome.Passed), Test("A.Sometimes", CheckTestOutcome.Passed)];
        second.TestResults =
        [
            Test("A.Works", CheckTestOutcome.Passed), Test("A.Sometimes", CheckTestOutcome.Failed, "expected 1"),
            Test("A.Later", CheckTestOutcome.Skipped),
        ];
        _store.Setup(s => s.ListWithResultsAsync(RunId, "unit", Tree, It.IsAny<CancellationToken>())).ReturnsAsync([first, second]);
        _checks.Setup(c => c.GetSummaryAsync(RunId, "unit", Tree, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CheckSummary(2, 1, [new CheckTestSummary("A.Sometimes", CheckTestStatus.Flaky, 2, 1), new CheckTestSummary("A.Works", CheckTestStatus.Passing, 2, 0)]));

        var body = Json(await Controller().Get(RunId.ToString(), CancellationToken.None));

        var row = body.GetProperty("executions").EnumerateArray().Last();
        var counts = row.GetProperty("testCounts");
        Assert.Equal((1, 1, 1), (counts.GetProperty("passed").GetInt32(), counts.GetProperty("failed").GetInt32(), counts.GetProperty("skipped").GetInt32()));
        var failed = Assert.Single(row.GetProperty("failedTests").EnumerateArray());
        Assert.Equal(("A.Sometimes", "expected 1"), (failed.GetProperty("name").GetString(), failed.GetProperty("message").GetString()));
        var flaky = Assert.Single(row.GetProperty("flakyTests").EnumerateArray());
        Assert.Equal(("A.Sometimes", "failed 1/2", "expected 1"),
            (flaky.GetProperty("name").GetString(), flaky.GetProperty("description").GetString(), flaky.GetProperty("message").GetString()));
        Assert.Equal("passed 1/2", row.GetProperty("attempts").GetString());
        Assert.Equal(2, row.GetProperty("attemptCount").GetInt32());
        Assert.Equal("flaky tests: A.Sometimes (failed 1/2)", Assert.Single(row.GetProperty("warnings").EnumerateArray()).GetString());
        Assert.Equal((1, "no report"), (row.GetProperty("exitCode").GetInt32(), row.GetProperty("reportError").GetString()));
        Assert.Equal(JsonValueKind.Null, row.GetProperty("lineCount").ValueKind);
    }

    [Fact]
    public async Task A_running_execution_says_how_far_its_log_has_got_and_one_without_a_report_has_no_counts()
    {
        var running = Row(CheckExecutionState.Running);
        Executions(running);
        _checks.Setup(c => c.ReadLogAsync(RunId, running.Id, It.IsAny<CancellationToken>())).ReturnsAsync("building\n  ok 1 of 3 \n\n");

        var row = Assert.Single(Json(await Controller().Get(RunId.ToString(), CancellationToken.None)).GetProperty("executions").EnumerateArray());

        Assert.Equal(3, row.GetProperty("lineCount").GetInt32());
        Assert.Equal("ok 1 of 3", row.GetProperty("lastLine").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("testCounts").ValueKind);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("attempts").ValueKind);
        Assert.Equal(0, row.GetProperty("attemptCount").GetInt32());
        Assert.Empty(row.GetProperty("warnings").EnumerateArray());
    }

    [Fact]
    public async Task A_changed_definition_is_a_definition_warning_apart_from_the_flaky_tests()
    {
        Executions(Row(CheckExecutionState.Passed));
        _checks.Setup(c => c.GetSummaryAsync(RunId, "unit", Tree, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CheckSummary(2, 1, [new CheckTestSummary("Calc.Rounds", CheckTestStatus.Flaky, 2, 1)]));
        _checks.Setup(c => c.DefinitionChangedAsync(RunId, "unit", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var body = Json(await Controller().Get(RunId.ToString(), CancellationToken.None));

        var warning = Assert.Single(body.GetProperty("definitionWarnings").EnumerateArray());
        Assert.Equal(("unit", "definition changed in this branch"), (warning.GetProperty("check").GetString(), warning.GetProperty("text").GetString()));
    }

    private static CheckTestResult Test(string name, CheckTestOutcome outcome, string? message = null)
        => new() { Id = Guid.NewGuid(), Name = name, Outcome = outcome, Message = message };
    [Fact]
    public void A_result_warns_of_flaky_tests_a_changed_definition_and_one_that_could_not_be_compared()
    {
        Assert.Empty(new CheckNodeResult("unit", "passed", Tree, "", [], [], false).Warnings);
        Assert.Equal(
            ["flaky tests: a (failed 1/2), b (failed 1/3)", "definition changed in this branch", "definition could not be compared with the base: why"],
            new CheckNodeResult("unit", "passed", Tree, "", [], ["a (failed 1/2)", "b (failed 1/3)"], true, "why").Warnings);
    }
}
