using System.Data;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Controllers;

public class AgentLoopRunsController : AgentControllerBase
{
    private readonly AppDbContext _db;

    public AgentLoopRunsController(
        IWorkItemManager workItems,
        ILoopRunStore runs,
        AppDbContext db,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
        : base(workItems, runs, sessions, actors)
    {
        _db = db;
    }

    /// <summary>
    /// The analytics dashboard's per-template rows for the same filters, each with
    /// per-node figures from the runs that still exist (<c>runsWithNodeDetail</c>
    /// of them; deleted runs keep no per-node history). A finished run is kept for
    /// the run retention period and then deleted; its worktree goes when it ends,
    /// unless it is pinned.
    /// </summary>
    [HttpGet("analytics/templates")]
    public async Task<IActionResult> GetTemplateAnalytics(
        [FromServices] IRunAnalyticsService analytics,
        [FromQuery] string? from = null,
        [FromQuery] string? to = null,
        [FromQuery] string? provider = null,
        [FromQuery] string? templateId = null,
        CancellationToken cancellationToken = default)
    {
        if (ParseRunFilters(from, to, templateId, out var fromDate, out var toDate, out var templateGuid) is { } invalid)
            return invalid;

        var query = new AnalyticsQuery(fromDate, toDate, string.IsNullOrWhiteSpace(provider) ? null : provider);
        var rows = await analytics.GetTemplateAnalyticsAsync(query, templateGuid, cancellationToken);
        return Ok(new
        {
            from = query.From,
            to = query.To,
            provider = query.Provider,
            templateId = templateGuid,
            templates = rows.Select(r => new
            {
                templateId = r.Totals.TemplateId,
                templateName = r.Totals.TemplateName,
                totalRuns = r.Totals.TotalRuns,
                completedRuns = r.Totals.CompletedRuns,
                failedRuns = r.Totals.FailedRuns,
                cancelledRuns = r.Totals.CancelledRuns,
                successRate = r.Totals.SuccessRate,
                avgNodeSeconds = r.Totals.AvgNodeSeconds,
                onFailureRoutings = r.Totals.OnFailureRoutings,
                rejectRoutings = r.Totals.RejectRoutings,
                avgFeedbackSeconds = r.Totals.AvgHumanFeedbackSeconds,
                totalInputTokens = r.Totals.TotalInputTokens,
                totalOutputTokens = r.Totals.TotalOutputTokens,
                totalCostUsd = r.Totals.TotalCostUsd,
                runsWithNodeDetail = r.RunsWithNodeDetail,
                nodes = r.Nodes,
            }),
        });
    }

    /// <summary>
    /// Loop runs, newest first by start (creation for a run not yet started).
    /// <paramref name="from"/>/<paramref name="to"/> are inclusive UTC days on that
    /// same start, as on the analytics dashboard.
    /// </summary>
    [HttpGet("loop-runs")]
    public async Task<IActionResult> ListLoopRuns(
        [FromQuery] string? workItemId = null,
        [FromQuery] string? from = null,
        [FromQuery] string? to = null,
        [FromQuery] string? templateId = null,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 100)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;
        if (!string.IsNullOrEmpty(workItemId))
        {
            if (await CallerMayReadAsync(workItemId) is { } forbidden)
                return forbidden;
        }
        else if (Caller.GrantId is not null && await _actors.PermissionsOfAsync(Caller) is not { Scope: ActorScope.All })
            return StatusCode(403, new { error = "A grant whose scope is not all lists the runs of one work item: give workItemId." });
        if (ParseRunFilters(from, to, templateId, out var fromDate, out var toDate, out var templateGuid) is { } invalid)
            return invalid;

        var query = _db.LoopRuns.AsNoTracking();
        if (!string.IsNullOrEmpty(workItemId))
            query = (await query.OfThisServerAsync(_db)).Where(r => r.WorkItemId == workItemId);
        if (templateGuid is Guid template)
            query = query.Where(r => r.LoopTemplateVersion.LoopTemplateId == template);
        if (fromDate is DateOnly fromDay)
        {
            var start = fromDay.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            query = query.Where(r => (r.StartedAt ?? r.CreatedAt) >= start);
        }
        if (toDate is DateOnly toDay && toDay < DateOnly.MaxValue)
        {
            var end = toDay.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            query = query.Where(r => (r.StartedAt ?? r.CreatedAt) < end);
        }

        // One snapshot, so each row's cost totals come from the same moment as the row.
        await using var snapshot = await _db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        var runs = await query
            .OrderByDescending(r => r.StartedAt ?? r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .Skip(skip).Take(take)
            .Select(r => new
            {
                r.Id,
                r.WorkItemId,
                r.Status,
                r.StartedAt,
                r.CompletedAt,
                TemplateId = r.LoopTemplateVersion.LoopTemplateId,
                TemplateName = r.LoopTemplateVersion.LoopTemplate.Name,
                TemplateVersion = r.LoopTemplateVersion.VersionNumber,
            })
            .ToListAsync();

        var costs = await AggregateRunCostsAsync(runs.Select(r => r.Id).ToList());
        await snapshot.CommitAsync();
        return Ok(runs.Select(r =>
        {
            costs.TryGetValue(r.Id, out var cost);
            return new
            {
                id = r.Id,
                workItemId = r.WorkItemId,
                status = r.Status.ToString(),
                startedAt = r.StartedAt,
                completedAt = r.CompletedAt,
                costUsd = cost?.CostUsd,
                inputTokens = cost?.InputTokens ?? 0,
                outputTokens = cost?.OutputTokens ?? 0,
                templateId = r.TemplateId,
                templateName = r.TemplateName,
                templateVersion = r.TemplateVersion,
            };
        }));
    }

    /// <summary>
    /// One run's path through its template, its human feedback, its counters and its
    /// pull request's last stored review state, as a bounded summary. Read from what
    /// is stored; nothing is fetched from the forge.
    /// </summary>
    [HttpGet("loop-runs/{id}")]
    public async Task<IActionResult> GetLoopRun(
        string id, [FromServices] ILoopRunDigestService digests, CancellationToken cancellationToken,
        [FromQuery] bool fullText = false)
    {
        if (!Guid.TryParse(id, out var runId))
            return BadRequest(new { error = $"Invalid run id '{id}'; expected a GUID." });

        var run = await _runs.GetByIdAsync(runId);
        if (run is not null && await CallerMayReadAsync(run.WorkItemId) is { } forbidden)
            return forbidden;

        var digest = await digests.GetAsync(runId, fullText, cancellationToken);
        return digest == null ? NotFound(new { error = $"Loop run not found: {runId}" }) : Ok(digest);
    }

    /// <summary>The run filters shared by the run list and template analytics, or the 400 naming the malformed one.</summary>
    private IActionResult? ParseRunFilters(
        string? from, string? to, string? templateId,
        out DateOnly? fromDate, out DateOnly? toDate, out Guid? templateGuid)
    {
        toDate = null;
        templateGuid = null;
        if (!AnalyticsController.TryParseDate(from, out fromDate))
            return BadRequest(new { error = "Invalid 'from' date; expected yyyy-MM-dd." });
        if (!AnalyticsController.TryParseDate(to, out toDate))
            return BadRequest(new { error = "Invalid 'to' date; expected yyyy-MM-dd." });
        if (string.IsNullOrWhiteSpace(templateId))
            return null;
        if (!Guid.TryParse(templateId, out var parsed))
            return BadRequest(new { error = "Invalid 'templateId'; expected a loop template GUID." });
        templateGuid = parsed;
        return null;
    }

    private sealed record RunCost(decimal? CostUsd, long InputTokens, long OutputTokens);

    /// <summary>
    /// Roll up per-run token/cost totals from <c>LoopRunNode</c> and
    /// <c>AgentTerminalUsage</c> rows for the given run ids. Backs the read-only run cost visibility the
    /// chat agent gets (ADR-0011). Cost is null for a run where neither a node
    /// nor an agent terminal reported one (e.g. subscription-auth providers).
    /// </summary>
    private async Task<Dictionary<Guid, RunCost>> AggregateRunCostsAsync(IReadOnlyList<Guid> runIds)
    {
        if (runIds.Count == 0) return new Dictionary<Guid, RunCost>();

        var rows = await _db.LoopRunNodes.AsNoTracking()
            .Where(n => runIds.Contains(n.LoopRunId))
            .GroupBy(n => n.LoopRunId)
            .Select(g => new
            {
                RunId = g.Key,
                CostUsd = g.Sum(n => n.CostUsd),
                InputTokens = g.Sum(n => n.InputTokens ?? 0),
                OutputTokens = g.Sum(n => n.OutputTokens ?? 0),
            })
            .ToListAsync();

        var totals = rows.ToDictionary(r => r.RunId, r => new RunCost(r.CostUsd, r.InputTokens, r.OutputTokens));
        var terminal = await _db.AgentTerminalUsages.AsNoTracking()
            .Where(u => runIds.Contains(u.LoopRunId))
            .GroupBy(u => u.LoopRunId)
            .Select(g => new
            {
                RunId = g.Key,
                CostUsd = g.Sum(u => u.CostUsd),
                InputTokens = g.Sum(u => u.InputTokens),
                OutputTokens = g.Sum(u => u.OutputTokens),
                Costs = g.Count(u => u.CostUsd != null),
            })
            .ToListAsync();
        foreach (var used in terminal)
        {
            var steps = totals.GetValueOrDefault(used.RunId) ?? new RunCost(null, 0, 0);
            totals[used.RunId] = new RunCost(
                used.Costs == 0 ? steps.CostUsd : (steps.CostUsd ?? 0m) + used.CostUsd,
                steps.InputTokens + used.InputTokens,
                steps.OutputTokens + used.OutputTokens);
        }
        return totals;
    }
}
