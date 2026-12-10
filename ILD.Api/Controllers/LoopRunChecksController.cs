using ILD.Api.Services;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

/// <summary>
/// A run's check executions for a person: the history behind the run timeline, each request to run checks (a Check
/// node or an agent's <c>run_checks</c>) with the executions that answered it, each log, and the warnings to see
/// before a merge (flaky tests, a check definition changed in the branch) for the checks as they stand at the worktree's current tree.
/// </summary>
[ApiController]
[Route("api/v1/loopruns/{id}/checks")]
public class LoopRunChecksController(
    IRunChecks checks, ILoopRunStore runs, ICheckExecutionStore executionStore, IEventLogStore events) : ControllerBase
{
    private const int MaxLastLineChars = 300;

    [HttpGet]
    public async Task<IActionResult> Get(string id, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var runId))
            return BadRequest(new { error = "Invalid GUID" });
        if (await runs.GetByIdAsync(runId) is null)
            return NotFound();

        var executions = await checks.ListAsync(runId, ct: ct);
        var byId = executions.ToDictionary(e => e.Id);
        var results = await ResultsAsync(runId, executions, ct);
        var progress = await ProgressAsync(runId, executions, ct);
        var requested = await events.GetByRunIdAfterAsync(runId, 0, long.MaxValue, [EventType.ChecksRequested]);

        // A run whose worktree is gone, or whose config or base branch cannot be read, has its history but no current tree to report on:
        // currentError says so, so that no warnings is never mistaken for nothing to warn about.
        IReadOnlyList<CheckNodeResult> current = [];
        string? currentError = null;
        try { current = await CheckNodeResults.ReadAsync(checks, runId, ct: ct); }
        catch (InvalidOperationException ex) { currentError = ex.Message; }

        return Ok(new
        {
            executions = executions.OrderBy(e => e.StartedAt).Select(e =>
            {
                var result = results.GetValueOrDefault((e.Check, e.TreeHash));
                var tests = result?.Tests.GetValueOrDefault(e.Id) ?? [];
                var (lineCount, lastLine) = progress.GetValueOrDefault(e.Id);
                return new
                {
                    id = e.Id,
                    check = e.Check,
                    treeHash = e.TreeHash,
                    attempt = e.Attempt,
                    state = CheckNodeResults.StatusOf(e),
                    error = e.Error,
                    supersededById = e.SupersededById,
                    startedAt = e.StartedAt,
                    endedAt = e.EndedAt,
                    durationSeconds = e.EndedAt is { } end ? (int)Math.Max(0, (end - e.StartedAt).TotalSeconds) : (int?)null,
                    exitCode = e.ExitCode,
                    reportError = e.ReportError,
                    testCounts = tests.Count == 0 ? null : new
                    {
                        passed = tests.Count(t => t.Outcome == CheckTestOutcome.Passed),
                        failed = tests.Count(t => t.Outcome == CheckTestOutcome.Failed),
                        skipped = tests.Count(t => t.Outcome == CheckTestOutcome.Skipped),
                    },
                    failedTests = tests.Where(t => t.Outcome == CheckTestOutcome.Failed)
                        .Select(t => new { name = t.Name, message = t.Message }),
                    attempts = result?.Summary is { Attempts: > 0 } summary ? summary.Description : null,
                    flakyTests = result is null ? [] : result.Summary.Tests.Where(t => t.Status == CheckTestStatus.Flaky).Select(t => new
                    {
                        name = t.Name,
                        description = t.Description,
                        message = result.Tests.Values.SelectMany(r => r).FirstOrDefault(r => r.Name == t.Name && r.Outcome == CheckTestOutcome.Failed)?.Message,
                    }),
                    lineCount = progress.ContainsKey(e.Id) ? lineCount : (int?)null,
                    lastLine,
                };
            }),
            requests = requested.Select(r => (Event: r, Request: CheckRequest.Parse(r.Data)))
                .Where(r => r.Request is not null)
                .Select(r => new
                {
                    eventId = r.Event.Id,
                    timestamp = r.Event.Timestamp,
                    source = r.Request!.Source,
                    checks = r.Request.Checks.Select(c => new
                    {
                        check = c.Check,
                        treeHash = c.TreeHash,
                        cached = c.Cached,
                        joined = c.Joined,
                        executionIds = c.ExecutionIds.Select(e => Holder(byId, e)).Distinct(),
                    }),
                }),
            currentError,
            warnings = current.SelectMany(c => c.Warnings.Select(w => new { check = c.Check, text = w })),
            definitionWarnings = current.SelectMany(c => c.DefinitionWarnings.Select(w => new { check = c.Check, text = w })),
        });
    }

    /// <param name="tail">The last lines (the default, 200).</param>
    /// <param name="offset">The first line to read, from 1; with <paramref name="limit"/> instead of <paramref name="tail"/>.</param>
    [HttpGet("{executionId}/log")]
    public async Task<IActionResult> GetLog(
        string id, string executionId, [FromServices] CheckReports reports, CancellationToken ct,
        [FromQuery] int? tail = null, [FromQuery] int? offset = null, [FromQuery] int? limit = null)
    {
        if (!Guid.TryParse(id, out var runId) || !Guid.TryParse(executionId, out var execution))
            return BadRequest(new { error = "Invalid GUID" });
        try
        {
            return Ok(await reports.LogAsync(runId, execution, tail, offset, limit, ct));
        }
        catch (CheckRequestException ex)
        {
            return ex.NotFound ? NotFound() : BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>An execution that was not run because its tree already had a result is answered by the execution that holds it.</summary>
    private static Guid Holder(Dictionary<Guid, CheckExecution> byId, Guid id)
    {
        var seen = new HashSet<Guid>();
        while (byId.TryGetValue(id, out var row) && row.SupersededById is { } holder && seen.Add(id))
            id = holder;
        return id;
    }

    private sealed record TreeResults(CheckSummary Summary, Dictionary<Guid, List<CheckTestResult>> Tests);

    /// <summary>The tests of each finished execution, and how the attempts at its tree did, per check and tree.</summary>
    private async Task<Dictionary<(string Check, string Tree), TreeResults>> ResultsAsync(
        Guid runId, IReadOnlyList<CheckExecution> executions, CancellationToken ct)
    {
        var results = new Dictionary<(string, string), TreeResults>();
        var keys = executions
            .Where(e => e.State is CheckExecutionState.Passed or CheckExecutionState.Failed)
            .Select(e => (e.Check, e.TreeHash))
            .Distinct();
        foreach (var (check, tree) in keys)
        {
            var finished = await executionStore.ListWithResultsAsync(runId, check, tree, ct);
            results[(check, tree)] = new TreeResults(
                await checks.GetSummaryAsync(runId, check, tree, ct),
                finished.ToDictionary(e => e.Id, e => e.TestResults));
        }
        return results;
    }

    /// <summary>How far each running execution's log has got: its line count and its last line.</summary>
    private async Task<Dictionary<Guid, (int Lines, string? Last)>> ProgressAsync(
        Guid runId, IReadOnlyList<CheckExecution> executions, CancellationToken ct)
    {
        var progress = new Dictionary<Guid, (int, string?)>();
        foreach (var e in executions.Where(e => e.State == CheckExecutionState.Running))
        {
            var lines = (await checks.ReadLogAsync(runId, e.Id, ct) ?? "")
                .Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            if (lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
            var last = lines.LastOrDefault(l => l.Trim().Length > 0)?.Trim();
            progress[e.Id] = (lines.Count, last is { Length: > MaxLastLineChars } ? last[..MaxLastLineChars] + "…" : last);
        }
        return progress;
    }
}
