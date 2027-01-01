using ILD.Data.DTOs;
using System.ComponentModel.DataAnnotations;
using ILD.Api.Contracts;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Stores;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Controllers;

/// <summary>
/// Where the operator hands an AI session outside ILD temporary access (ADR-0037). Every route here is the
/// operator's alone: it falls under the user-only fallback policy, so a grant token cannot create, list or
/// revoke grants, its own included.
/// </summary>
[ApiController]
[Route("api/v1/external-grants")]
public class ExternalGrantsController : ControllerBase
{
    private const int RecentActivity = 50;

    private readonly IExternalAgentGrantService _grants;
    private readonly IWorkItemManager _workItems;
    private readonly AppDbContext _db;

    public ExternalGrantsController(
        IExternalAgentGrantService grants,
        IWorkItemManager workItems,
        AppDbContext db)
    {
        _grants = grants;
        _workItems = workItems;
        _db = db;
    }

    public sealed class CreateGrantRequest
    {
        [Required]
        public string? Name { get; set; }

        /// <summary>How long the grant lasts, in minutes; at most <see cref="IExternalAgentGrantService.MaxLifetime"/>.</summary>
        public int LifetimeMinutes { get; set; }

        /// <summary>What the grant may do; a new grant with none given has everything off.</summary>
        public ActorPermissions? Permissions { get; set; }
    }

    /// <summary>The token is in the response of this call and of no other, ever.</summary>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateGrantRequest request, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var name = (request.Name ?? string.Empty).Trim();
        if (name.Length == 0)
            return BadRequest(new { error = "Give the grant a name, e.g. the AI session it is for." });
        if (name.Length > IExternalAgentGrantService.MaxNameLength)
            return BadRequest(new { error = $"A name may be at most {IExternalAgentGrantService.MaxNameLength} characters." });

        var lifetime = TimeSpan.FromMinutes(request.LifetimeMinutes);
        if (IExternalAgentGrantService.ValidateLifetime(lifetime) is { } problem)
            return BadRequest(new { error = problem });

        if (User.Identity?.Name is not { Length: > 0 } createdBy)
            return Unauthorized();

        var issued = await _grants.CreateAsync(name, lifetime, request.Permissions ?? ActorPermissions.AllOff(), createdBy, ct);
        return CreatedAtAction(nameof(Get), new { id = issued.Grant.Id }, new { grant = View(issued.Grant), token = issued.Token });
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
        => Ok((await _grants.ListAsync(ct)).Select(View));

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        if (await _grants.GetAsync(id, ct) is not { } grant)
            return NotFound();

        var activity = await _grants.ListActivityAsync(id, RecentActivity, ct);
        return Ok(new
        {
            grant = View(grant),
            pendingRequests = await PendingRequestsAsync(id, ct),
            activity = activity.Select(a => new { at = a.At, method = a.Method, path = a.Path, statusCode = a.StatusCode, from = a.From }),
        });
    }

    public sealed class RenewGrantRequest
    {
        /// <summary>A new name; the grant keeps its current one when this is null or blank.</summary>
        public string? Name { get; set; }

        public int LifetimeMinutes { get; set; }

        /// <summary>What the grant may do from now on; null leaves its permissions as they are.</summary>
        public ActorPermissions? Permissions { get; set; }
    }

    /// <summary>Replaces the grant's token and lifetime, and its permissions when given. The new token is in the response of this call and of no other.</summary>
    [HttpPost("{id:guid}/renew")]
    public async Task<IActionResult> Renew(Guid id, [FromBody] RenewGrantRequest request, CancellationToken ct)
    {
        var name = request.Name?.Trim();
        if (name is { Length: > IExternalAgentGrantService.MaxNameLength })
            return BadRequest(new { error = $"A name may be at most {IExternalAgentGrantService.MaxNameLength} characters." });

        var lifetime = TimeSpan.FromMinutes(request.LifetimeMinutes);
        if (IExternalAgentGrantService.ValidateLifetime(lifetime) is { } problem)
            return BadRequest(new { error = problem });

        if (User.Identity?.Name is not { Length: > 0 } renewedBy)
            return Unauthorized();

        if (await _grants.RenewAsync(id, lifetime, request.Permissions, name, renewedBy, ct) is not { } issued)
            return NotFound(new { error = "No grant has this id." });
        return Ok(new { grant = View(issued.Grant), token = issued.Token });
    }

    [HttpGet("{id:guid}/permissions")]
    public async Task<IActionResult> GetPermissions(Guid id, CancellationToken ct)
        => await _grants.GetPermissionsAsync(id, ct) is { } view ? Ok(view) : NotFound();

    /// <summary>
    /// Change what a grant may do and on which work items (ADR-0050). Operator-only, so a grant token cannot widen itself. The change is
    /// written with its entry in the grant's audit trail and holds from the grant's next call.
    /// </summary>
    [HttpPut("{id:guid}/permissions")]
    public async Task<IActionResult> UpdatePermissions(Guid id, [FromBody] ActorPermissionsRequest request, CancellationToken ct)
    {
        if (User.Identity?.Name is not { Length: > 0 } changedBy)
            return Unauthorized();

        try
        {
            return await _grants.ChangePermissionsAsync(id, request.Permissions ?? new ActorPermissionsPatch(), request.AddWorkItemIds, request.RemoveWorkItemIds, changedBy, ct) is { } view
                ? Ok(view)
                : NotFound(new { error = "No grant has this id." });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (HttpRequestException ex)
        {
            return StatusCode(503, new { error = "WorkItem Server unreachable", detail = ex.Message });
        }
    }

    [HttpPost("{id:guid}/revoke")]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken ct)
        => await _grants.RevokeAsync(id, ct) ? NoContent() : NotFound(new { error = "No live grant has this id." });

    [HttpPost("revoke-all")]
    public async Task<IActionResult> RevokeAll(CancellationToken ct)
        => Ok(new { revoked = await _grants.RevokeAllAsync(ct) });

    private static object View(ExternalAgentGrant grant)
    {
        var now = DateTime.UtcNow;
        return new
        {
            id = grant.Id,
            name = grant.Name,
            permissions = grant.Permissions,
            createdBy = grant.CreatedBy,
            createdAt = grant.CreatedAt,
            expiresAt = grant.ExpiresAt,
            lastUsedAt = grant.LastUsedAt,
            lastUsedFrom = grant.LastUsedFrom,
            revokedAt = grant.RevokedAt,
            status = IExternalAgentGrantService.StatusOf(grant, now).ToString().ToLowerInvariant(),
        };
    }

    /// <summary>
    /// What the grant proposed that no human has decided yet, of every kind. A grant that ended leaves its pending
    /// proposals here and decidable: nothing about deciding one depends on the grant being live.
    /// </summary>
    private async Task<IReadOnlyList<object>> PendingRequestsAsync(Guid grantId, CancellationToken ct)
    {
        var pending = await (await _db.Requests.AsNoTracking().OfThisServerAsync(_db, ct))
            .Where(r => r.RequesterKind == RequesterKinds.Grant && r.RequesterId == grantId && r.State == RequestStates.Pending)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(ct);

        return pending.Select(r => (object)new
        {
            kind = r.Kind,
            id = r.Id,
            // What the proposal is about: the loop template when there is no work item, else the work item.
            target = TargetOf(r),
            summary = SummaryOf(r),
            rationale = RationaleOf(r),
            createdAt = r.CreatedAt,
        }).ToList();
    }

    private static string? TargetOf(Request r)
        => r.Kind == RequestKinds.LoopTemplate ? RequestPayloads.LoopTemplate.Read(r.Payload).LoopTemplateId.ToString() : r.WorkItemId;

    private static string SummaryOf(Request r) => r.Kind switch
    {
        RequestKinds.IssueComment => $"Comment on the issue of work item {r.WorkItemId}",
        RequestKinds.AnswerRun => $"Answer for work item {r.WorkItemId}",
        RequestKinds.GlobalVariable => $"New value for the global variable {RequestPayloads.GlobalVariable.Read(r.Payload).Name}",
        RequestKinds.LoopTemplate => $"Change to the loop template {RequestPayloads.LoopTemplate.Read(r.Payload).LoopTemplateId}",
        RequestKinds.WorkItemEdit => RequestPayloads.WorkItemEdit.Read(r.Payload).Title ?? $"Edit of work item {r.WorkItemId}",
        RequestKinds.WorkItemDelete => $"Delete work item {r.WorkItemId}: {RequestPayloads.WorkItemDeleteSnapshot.Read(r.Snapshot!).Title}",
        _ => $"{r.Kind} request for work item {r.WorkItemId}",
    };

    private static string? RationaleOf(Request r) => r.Kind switch
    {
        RequestKinds.AnswerRun => RequestPayloads.AnswerRun.Read(r.Payload).Rationale,
        RequestKinds.GlobalVariable => RequestPayloads.GlobalVariable.Read(r.Payload).Rationale,
        RequestKinds.LoopTemplate => RequestPayloads.LoopTemplate.Read(r.Payload).Rationale,
        RequestKinds.WorkItemEdit => RequestPayloads.WorkItemEdit.Read(r.Payload).Rationale,
        RequestKinds.WorkItemDelete => RequestPayloads.WorkItemDelete.Read(r.Payload).Rationale,
        _ => null,
    };
}
