using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Interfaces;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

/// <summary>
/// A run's check executions for a person: the history behind the run timeline, each log, and the warnings to see
/// before a merge (flaky tests, a check definition changed in the branch) for the checks as they stand at the worktree's current tree.
/// </summary>
[ApiController]
[Route("api/v1/loopruns/{id}/checks")]
public class LoopRunChecksController(IRunChecks checks, ILoopRunStore runs) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(string id, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var runId))
            return BadRequest(new { error = "Invalid GUID" });
        if (await runs.GetByIdAsync(runId) is null)
            return NotFound();

        var executions = await checks.ListAsync(runId, ct: ct);
        // A run whose worktree is gone, or whose config or base branch cannot be read, has its history but no current tree to report on:
        // currentError says so, so that no warnings is never mistaken for nothing to warn about.
        IReadOnlyList<CheckNodeResult> current = [];
        string? currentError = null;
        try { current = await CheckNodeResults.ReadAsync(checks, runId, ct: ct); }
        catch (InvalidOperationException ex) { currentError = ex.Message; }

        return Ok(new
        {
            executions = executions.OrderBy(e => e.StartedAt).Select(e => new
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
            }),
            currentError,
            current = current.Select(c => new
            {
                check = c.Check,
                status = c.Status,
                treeHash = c.TreeHash,
                attempts = c.Attempts,
                failedTests = c.FailedTests,
                flakyTests = c.FlakyTests,
                definitionChanged = c.DefinitionChanged,
            }),
            warnings = current.SelectMany(c => c.Warnings.Select(w => new { check = c.Check, text = w })),
        });
    }

    [HttpGet("{executionId}/log")]
    public async Task<IActionResult> GetLog(string id, string executionId, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var runId) || !Guid.TryParse(executionId, out var execution))
            return BadRequest(new { error = "Invalid GUID" });
        var text = await checks.ReadLogAsync(runId, execution, ct);
        return text is null ? NotFound() : Ok(new { executionId = execution, text });
    }
}
