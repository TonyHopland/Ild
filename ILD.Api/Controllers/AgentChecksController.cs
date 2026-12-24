using ILD.Api.Services;
using ILD.Core.Services.Interfaces;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

public class AgentChecksController : AgentControllerBase
{
    public AgentChecksController(
        IWorkItemManager workItems,
        ILoopRunStore runs,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
        : base(workItems, runs, sessions, actors)
    {
    }

    // -- Checks ---------------------------------------------------------------------
    //
    // A run runs, waits for, reads and compares its repository's checks through ILD instead of running the test
    // commands itself: ILD keeps each result by the exact tree it ran at and tells a repeat of it from a new one.
    // Run agents only; waits return within waitSeconds with progress and a cursor, so the agent never sleeps.

    private async Task<IActionResult> ChecksAsync<T>(Func<Guid, Task<T>> action)
    {
        if (RefuseNonRun("use checks") is { } notRun)
            return notRun;
        try
        {
            return Ok(await action(Caller.RunId!.Value));
        }
        catch (CheckRequestException ex)
        {
            return ex.NotFound ? NotFound(new { error = ex.Message }) : BadRequest(new { error = ex.Message });
        }
        catch (CheckUnavailableException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("checks/run")]
    public Task<IActionResult> RunChecks([FromBody] RunChecksRequest? request, [FromServices] CheckReports reports, CancellationToken ct)
        => ChecksAsync(runId => reports.RunAsync(
            runId, request?.Checks, request?.Wait ?? true, request?.WaitSeconds ?? CheckReports.DefaultWaitSeconds, request?.Repeat ?? 0, ct, request?.FromCommand ?? false));

    [HttpGet("checks/wait")]
    public Task<IActionResult> WaitForChecks(
        [FromQuery] string? ids, [FromQuery] string? since, [FromServices] CheckReports reports, CancellationToken ct,
        [FromQuery] int waitSeconds = CheckReports.DefaultWaitSeconds)
        => ChecksAsync(runId =>
        {
            var parsed = new List<Guid>();
            foreach (var id in (ids ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                parsed.Add(Guid.TryParse(id, out var guid) ? guid : throw new CheckRequestException($"'{id}' is not an execution id."));
            return reports.WaitAsync(runId, parsed, since, waitSeconds, ct);
        });

    [HttpGet("checks/executions/{executionId:guid}/log")]
    public Task<IActionResult> GetCheckLog(
        Guid executionId, [FromServices] CheckReports reports, CancellationToken ct,
        [FromQuery] int? tail = null, [FromQuery] int? offset = null, [FromQuery] int? limit = null, [FromQuery] bool raw = false)
        => ChecksAsync(runId => reports.LogAsync(runId, executionId, tail, offset, limit, ct, raw));

    [HttpGet("checks/executions/{executionId:guid}/log/search")]
    public Task<IActionResult> SearchCheckLog(
        Guid executionId, [FromQuery] string? pattern, [FromServices] CheckReports reports, CancellationToken ct,
        [FromQuery] int context = 3, [FromQuery] int maxMatches = 50)
        => ChecksAsync(runId => reports.SearchAsync(runId, executionId, pattern, context, maxMatches, ct));

    [HttpGet("checks/compare")]
    public Task<IActionResult> CompareChecks(
        [FromQuery] string? check, [FromQuery] string? from, [FromQuery] string? to, [FromServices] CheckReports reports, CancellationToken ct)
        => ChecksAsync(runId => reports.CompareAsync(runId, check ?? string.Empty, from ?? string.Empty, to ?? string.Empty, ct));

    [HttpGet("checks/tested")]
    public Task<IActionResult> ListTestedChecks([FromQuery] string? check, [FromServices] CheckReports reports, CancellationToken ct)
        => ChecksAsync(async runId => new { tested = await reports.TestedAsync(runId, check, ct) });
}
