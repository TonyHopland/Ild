using ILD.WorkItemServer.Domain;
using ILD.WorkItemServer.Dtos;
using ILD.WorkItemServer.Services;
using Microsoft.AspNetCore.Mvc;

namespace ILD.WorkItemServer.Controllers;

[ApiController]
[Route("workitems")]
[ClaimRefusalFilter]
public sealed class WorkItemsController : ControllerBase
{
    private readonly IWorkItemService _svc;

    public WorkItemsController(IWorkItemService svc) => _svc = svc;

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<WorkItemDto>>> List(
        [FromQuery] WorkItemStatus? status,
        [FromQuery] string? tags,
        CancellationToken ct)
    {
        var tagList = string.IsNullOrWhiteSpace(tags)
            ? null
            : tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return Ok(await _svc.ListAsync(status, tagList, ct));
    }

    [HttpGet("poll")]
    public async Task<ActionResult<PollResponse>> Poll(
        [FromQuery] string? activeIds,
        CancellationToken ct)
    {
        var ids = ParseIdList(activeIds);
        return Ok(await _svc.PollAsync(ids, ct));
    }

    /// <summary>What a live run may do with its item: see <see cref="HeartbeatItemDto"/>.</summary>
    [HttpPost("heartbeat")]
    public async Task<ActionResult<HeartbeatResponse>> Heartbeat([FromBody] HeartbeatRequest req, CancellationToken ct)
        => Ok(await _svc.HeartbeatAsync(req, ct));

    /// <summary>The items others changed after the history id <paramref name="after"/>, and the id to ask from next time.</summary>
    [HttpGet("changes")]
    public async Task<ActionResult<WorkItemChangesDto>> Changes([FromQuery] long? after, CancellationToken ct)
        => Ok(await _svc.GetChangesAsync(after, ct));

    /// <summary>The title and repository of each item in <c>ids</c> (comma-separated) that exists.</summary>
    [HttpGet("brief")]
    public async Task<ActionResult<IReadOnlyList<WorkItemBriefDto>>> Briefs([FromQuery] string? ids, CancellationToken ct)
        => Ok(await _svc.GetBriefsAsync(ParseIdList(ids), ct));

    [HttpGet("{id}")]
    public async Task<ActionResult<WorkItemDto>> Get(string id, CancellationToken ct)
    {
        var w = await _svc.GetAsync(id, ct);
        return w == null ? NotFound() : Ok(w);
    }

    [HttpPost]
    public async Task<ActionResult<WorkItemDto>> Create(
        [FromBody] CreateWorkItemRequest req, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Title))
            return BadRequest("Title is required");
        if (WorkItemMapper.ValidateIld(req.Ild) is { } ildError)
            return BadRequest(new { error = ildError });
        if (idempotencyKey is null)
        {
            var dto = await _svc.CreateAsync(req, ct);
            return CreatedAtAction(nameof(Get), new { id = dto.Id }, dto);
        }
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > WorkItem.IdempotencyKeyMaxLength)
            return BadRequest(new { error = $"The Idempotency-Key must be 1 to {WorkItem.IdempotencyKeyMaxLength} characters." });
        var (item, created) = await _svc.CreateOnceAsync(req, idempotencyKey, ct);
        return created ? CreatedAtAction(nameof(Get), new { id = item.Id }, item) : Ok(item);
    }

    [HttpPut("{id}")]
    public async Task<ActionResult<WorkItemDto>> Update(string id, [FromBody] UpdateWorkItemRequest req, CancellationToken ct)
    {
        if (WorkItemMapper.ValidateIld(req.Ild) is { } ildError)
            return BadRequest(new { error = ildError });
        if (req.ExpectedIld != null && req.ExpectNoIld)
            return BadRequest(new { error = "Give an expected ILD block or expect none, not both." });
        try
        {
            var dto = await _svc.UpdateAsync(id, req, ct);
            return dto == null ? NotFound() : Ok(dto);
        }
        catch (Exception ex) when (ex is IldBlockConflictException or WorkItemFieldsConflictException)
        {
            return Conflict(new { error = ex.Message });
        }
        catch (InvalidIldBlockException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>Gives a batch of items the block, permissions, repository address or names they lack and overwrites nothing, leaving no trace in <c>UpdatedAt</c> or the history.</summary>
    [HttpPost("ild/defaults")]
    public async Task<ActionResult<IldDefaultsResponse>> WriteIldDefaults([FromBody] List<IldDefaultDto> defaults, CancellationToken ct)
    {
        foreach (var d in defaults)
            if (WorkItemMapper.ValidateIld(d.Ild) is { } error)
                return BadRequest(new { error });
        return Ok(new IldDefaultsResponse { Written = await _svc.WriteIldDefaultsAsync(defaults, ct) });
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken ct)
        => await _svc.DeleteAsync(id, ct) ? NoContent() : NotFound();

    [HttpPost("{id}/transition")]
    public async Task<ActionResult<TransitionResponse>> Transition(string id, [FromBody] TransitionRequest req, CancellationToken ct)
    {
        var resp = await _svc.TransitionAsync(id, req, ct);
        if (!resp.Success && resp.Reason == "Not found") return NotFound();
        return Ok(resp);
    }

    /// <summary>Takes an item back in place. A refusal is a 200 that says why, as on a transition.</summary>
    [HttpPost("{id}/claim/resume")]
    public async Task<ActionResult<TransitionResponse>> ResumeClaim(string id, [FromBody] ResumeClaimRequest req, CancellationToken ct)
    {
        if (req.Status is not (WorkItemStatus.Running or WorkItemStatus.HumanFeedback or WorkItemStatus.WaitingForIld))
            return BadRequest(new { error = "A claim is resumed as Running, HumanFeedback or WaitingForIld." });
        var resp = await _svc.ResumeClaimAsync(id, req, ct);
        return resp == null ? NotFound() : Ok(resp);
    }

    /// <summary>
    /// Every outcome, an unknown item included, is a 200 carrying it, so a client
    /// can tell "no such item" from a server that has no reorder endpoint.
    /// </summary>
    [HttpPost("{id}/reorder")]
    public async Task<ActionResult<ReorderWorkItemResponse>> Reorder(string id, [FromBody] ReorderWorkItemRequest req, CancellationToken ct)
        => Ok(await _svc.ReorderAsync(id, req, ct));

    [HttpGet("{id}/history")]
    public async Task<ActionResult<IReadOnlyList<WorkItemHistoryEntryDto>>> GetHistory(string id, CancellationToken ct)
    {
        var history = await _svc.GetHistoryAsync(id, ct);
        return history == null ? NotFound() : Ok(history);
    }

    [HttpGet("{id}/dependents")]
    public async Task<ActionResult<IReadOnlyList<WorkItemDependentDto>>> GetDependents(string id, CancellationToken ct)
        => Ok(await _svc.GetDependentsAsync(id, ct));

    [HttpGet("{id}/dependencies")]
    public async Task<ActionResult<IReadOnlyList<string>>> GetDependencies(string id, CancellationToken ct)
    {
        var deps = await _svc.GetDependenciesAsync(id, ct);
        return deps == null ? NotFound() : Ok(deps);
    }

    [HttpPost("{id}/dependencies")]
    public async Task<IActionResult> AddDependency(string id, [FromBody] AddDependencyRequest req, CancellationToken ct)
        => await _svc.AddDependencyAsync(id, req.DependencyId, ct) ? NoContent() : NotFound();

    [HttpDelete("{id}/dependencies/{depId}")]
    public async Task<IActionResult> RemoveDependency(string id, string depId, CancellationToken ct)
        => await _svc.RemoveDependencyAsync(id, depId, ct) ? NoContent() : NotFound();

    [HttpPost("{id}/pull-requests")]
    public async Task<IActionResult> RecordPullRequest(string id, [FromBody] RecordPullRequestRequest req, CancellationToken ct)
    {
        // A failed record is not automatically a missing work item: telling a
        // client 404 when its report merely lost a race would send it looking
        // for a work item that is sitting right there.
        return await _svc.RecordPullRequestAsync(id, req, ct) switch
        {
            RecordPullRequestOutcome.Recorded => NoContent(),
            RecordPullRequestOutcome.InvalidRequest => BadRequest("Url is required"),
            RecordPullRequestOutcome.NotFound => NotFound(),
            _ => Conflict("The work item's pull requests were being written concurrently. Retry."),
        };
    }

    private static IReadOnlyList<string> ParseIdList(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv)) return Array.Empty<string>();
        var parts = csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? Array.Empty<string>() : parts;
    }
}
