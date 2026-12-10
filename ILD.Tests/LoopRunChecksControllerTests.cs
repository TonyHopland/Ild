using System.Text.Json;
using ILD.Api.Controllers;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace ILD.Tests;

/// <summary>What a person's Checks section and approval banner read: the run's executions, and the warnings or why there are none.</summary>
public class LoopRunChecksControllerTests
{
    private static readonly Guid RunId = Guid.NewGuid();
    private const string Tree = "0123456789abcdef";

    private readonly Mock<IRunChecks> _checks = new();
    private readonly Mock<ILoopRunStore> _runs = new();

    public LoopRunChecksControllerTests()
    {
        _runs.Setup(r => r.GetByIdAsync(RunId)).ReturnsAsync(new LoopRun { Id = RunId });
        _checks.Setup(c => c.ListChecksAsync(RunId, It.IsAny<CancellationToken>())).ReturnsAsync(["unit"]);
        _checks.Setup(c => c.CurrentTreeHashAsync(RunId, "unit", It.IsAny<CancellationToken>())).ReturnsAsync(Tree);
        _checks.Setup(c => c.GetSummaryAsync(RunId, "unit", Tree, It.IsAny<CancellationToken>())).ReturnsAsync(new CheckSummary(0, 0, []));
    }

    private LoopRunChecksController Controller() => new(_checks.Object, _runs.Object);

    private static JsonElement Json(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);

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
            .ThrowsAsync(new InvalidOperationException("The run has no worktree to run a check in."));

        var body = Json(await Controller().Get(RunId.ToString(), CancellationToken.None));

        Assert.Equal("The run has no worktree to run a check in.", body.GetProperty("currentError").GetString());
        Assert.Single(body.GetProperty("executions").EnumerateArray());
        Assert.Empty(body.GetProperty("warnings").EnumerateArray());
    }

    [Fact]
    public async Task An_invalid_run_id_is_a_bad_request_and_an_unknown_run_is_not_found()
    {
        Assert.IsType<BadRequestObjectResult>(await Controller().Get("nope", CancellationToken.None));
        Assert.IsType<NotFoundResult>(await Controller().Get(Guid.NewGuid().ToString(), CancellationToken.None));
    }

    [Fact]
    public async Task Reads_the_log_of_an_execution_of_the_run()
    {
        var id = Guid.NewGuid();
        _checks.Setup(c => c.ReadLogAsync(RunId, id, It.IsAny<CancellationToken>())).ReturnsAsync("3 tests passed");

        var body = Json(await Controller().GetLog(RunId.ToString(), id.ToString(), CancellationToken.None));

        Assert.Equal("3 tests passed", body.GetProperty("text").GetString());
    }

    [Fact]
    public async Task The_log_of_another_runs_execution_is_not_found_and_bad_ids_are_bad_requests()
    {
        var other = Guid.NewGuid();
        _checks.Setup(c => c.ReadLogAsync(RunId, other, It.IsAny<CancellationToken>())).ReturnsAsync((string?)null);

        Assert.IsType<NotFoundResult>(await Controller().GetLog(RunId.ToString(), other.ToString(), CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await Controller().GetLog(RunId.ToString(), "nope", CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await Controller().GetLog("nope", other.ToString(), CancellationToken.None));
    }

    [Fact]
    public void A_result_warns_of_flaky_tests_a_changed_definition_and_one_that_could_not_be_compared()
    {
        Assert.Empty(new CheckNodeResult("unit", "passed", Tree, "", [], [], false).Warnings);
        Assert.Equal(
            ["flaky tests: a (failed 1/2), b (failed 1/3)", "definition changed in this branch", "definition could not be compared with the base: why"],
            new CheckNodeResult("unit", "passed", Tree, "", [], ["a (failed 1/2)", "b (failed 1/3)"], true, "why").Warnings);
    }
}
