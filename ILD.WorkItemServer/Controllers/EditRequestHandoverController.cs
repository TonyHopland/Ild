using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ILD.WorkItemServer.Controllers;

/// <summary>
/// The edit requests this server held before they moved to Ild (ADR-0048), for Ild to take over: read them, store
/// them as requests, then acknowledge them. Outside the work item contract and temporary: item 14/14 of the
/// permissions redesign removes it.
/// </summary>
[ApiController]
[Route("handover/edit-requests")]
public sealed class EditRequestHandoverController(WorkItemServerDbContext db) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var rows = await db.EditRequestHandovers.AsNoTracking().OrderBy(h => h.CreatedAt).ToListAsync(ct);
        return Ok(rows.Select(h => new
        {
            id = h.Id,
            workItemId = h.WorkItemId,
            state = h.State,
            payload = Embedded(h.Payload),
            snapshot = h.Snapshot is null ? (JsonElement?)null : Embedded(h.Snapshot),
            requesterKind = h.RequesterKind,
            requesterId = h.RequesterId,
            runNodeId = h.RunNodeId,
            chatReplySequence = h.ChatReplySequence,
            reason = h.Reason,
            createdAt = h.CreatedAt,
            decidedAt = h.DecidedAt,
            decisionDeliveredAt = h.DecisionDeliveredAt,
        }));
    }

    /// <summary>Deletes the acknowledged rows. One already gone, or never there, is no error.</summary>
    [HttpPost("ack")]
    public async Task<IActionResult> Ack([FromBody] AckEditRequestsRequest request, CancellationToken ct)
    {
        var ids = request.Ids.ToList();
        await db.EditRequestHandovers.Where(h => ids.Contains(h.Id)).ExecuteDeleteAsync(ct);
        return NoContent();
    }

    private static JsonElement Embedded(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}

public sealed class AckEditRequestsRequest
{
    public IReadOnlyList<Guid> Ids { get; set; } = [];
}
