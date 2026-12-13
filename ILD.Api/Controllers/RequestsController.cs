using ILD.Api.Contracts;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

/// <summary>
/// What AIs asked and a human decides (ADR-0048): one list and one approve/reject for every kind. User-only, like
/// everything outside the agent API; a chat, a grant and a run have their own read routes.
/// </summary>
[ApiController]
[Route("api/v1/requests")]
public class RequestsController : ControllerBase
{
    private readonly IRequestService _service;
    private readonly IRequestStore _requests;

    public RequestsController(IRequestService service, IRequestStore requests)
    {
        _service = service;
        _requests = requests;
    }

    /// <summary>By work item, by chat, by grant, or every pending one; <c>kind</c> narrows any of them.</summary>
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? workItemId, [FromQuery] Guid? chatSessionId, [FromQuery] Guid? grantId,
        [FromQuery] string? state, [FromQuery] string? kind, CancellationToken ct)
    {
        if (chatSessionId is not null && grantId is not null)
            return BadRequest(new { error = "Give a chatSessionId or a grantId, not both." });
        if (state is not null && !new[] { RequestStates.Pending, RequestStates.Approved, RequestStates.Rejected, RequestStates.Stale, RequestStates.Withdrawn }.Contains(state))
            return BadRequest(new { error = $"Unknown request state: {state}" });
        if (workItemId is null && chatSessionId is null && grantId is null && state != RequestStates.Pending)
            return BadRequest(new { error = "Give a workItemId, a chatSessionId, a grantId or state=pending." });

        var requesterKind = chatSessionId is not null ? RequesterKinds.Chat : grantId is not null ? RequesterKinds.Grant : null;
        var requesterId = chatSessionId ?? grantId;
        var found = await _requests.ListAsync(new RequestQuery(workItemId, requesterKind, requesterId, state, kind), ct);
        return Ok(found.Select(RequestView.Of));
    }

    [HttpPost("{id:guid}/approve")]
    public async Task<IActionResult> Approve(Guid id, CancellationToken ct)
        => Decision(await _service.ApproveAsync(id, Decider, ct));

    [HttpPost("{id:guid}/reject")]
    public async Task<IActionResult> Reject(Guid id, [FromBody] RejectRequestRequest? request, CancellationToken ct)
        => Decision(await _service.RejectAsync(id, request?.Reason, Decider, ct));

    private WorkItemActor Decider => WorkItemActor.Human(User.Identity?.Name ?? string.Empty);

    private IActionResult Decision(RequestDecision decision) => decision.Outcome switch
    {
        RequestDecisionOutcome.Approved or RequestDecisionOutcome.Rejected => Ok(RequestView.Of(decision.Request!)),
        RequestDecisionOutcome.Stale => Conflict(new
        {
            error = $"Nothing was done: {decision.Error} The request is now stale.",
            request = RequestView.Of(decision.Request!),
        }),
        RequestDecisionOutcome.StillPending => Conflict(new
        {
            error = $"Not done yet: {decision.Error}",
            request = RequestView.Of(decision.Request!),
        }),
        RequestDecisionOutcome.NotHuman => StatusCode(StatusCodes.Status403Forbidden, new { error = "Only a person decides a request." }),
        RequestDecisionOutcome.NotFound => NotFound(new { error = "No such request." }),
        _ => Conflict(new
        {
            error = $"This request was already decided ({decision.Request!.State}).",
            request = RequestView.Of(decision.Request),
        }),
    };
}
