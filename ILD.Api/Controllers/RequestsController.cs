using ILD.Api.Contracts;
using ILD.Api.Services;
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
    private readonly ILoopRunStore _runs;
    private readonly RequestViewer _viewer;
    private readonly IWorkItemManager _workItems;

    public RequestsController(IRequestService service, IRequestStore requests, ILoopRunStore runs, RequestViewer viewer, IWorkItemManager workItems)
    {
        _workItems = workItems;
        _service = service;
        _requests = requests;
        _runs = runs;
        _viewer = viewer;
    }

    /// <summary>
    /// By work item, by chat, by grant, by the work item whose runs asked, or every pending one; <c>kind</c> narrows any of them.
    /// A loop template request comes without its document, which <see cref="Get"/> has.
    /// With <c>brief</c> a request is only its id, kind, work item and time, which is all the Needs you count reads, and nothing is looked up for it.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? workItemId, [FromQuery] Guid? chatSessionId, [FromQuery] Guid? grantId,
        [FromQuery] string? state, [FromQuery] string? kind, [FromQuery] string? requestedByWorkItemId, CancellationToken ct, [FromQuery] bool brief = false)
    {
        if (chatSessionId is not null && grantId is not null)
            return BadRequest(new { error = "Give a chatSessionId or a grantId, not both." });
        if (state is not null && !new[] { RequestStates.Pending, RequestStates.Approved, RequestStates.Rejected, RequestStates.Stale, RequestStates.Withdrawn }.Contains(state))
            return BadRequest(new { error = $"Unknown request state: {state}" });
        if (workItemId is null && chatSessionId is null && grantId is null && requestedByWorkItemId is null && state != RequestStates.Pending)
            return BadRequest(new { error = "Give a workItemId, a chatSessionId, a grantId, a requestedByWorkItemId or state=pending." });
        if (requestedByWorkItemId is not null && (chatSessionId is not null || grantId is not null))
            return BadRequest(new { error = "Give a requestedByWorkItemId on its own, not with a chat or a grant." });

        var requesterKind = chatSessionId is not null ? RequesterKinds.Chat : grantId is not null ? RequesterKinds.Grant : null;
        var requesterId = chatSessionId ?? grantId;
        IReadOnlyCollection<Guid>? requesterIds = null;
        if (requestedByWorkItemId is not null)
        {
            requesterKind = RequesterKinds.Run;
            requesterIds = (await _runs.GetAllByWorkItemAsync(requestedByWorkItemId)).Select(r => r.Id).ToList();
            if (requesterIds.Count == 0) return Ok(Array.Empty<object>());
        }
        var found = await _requests.ListAsync(new RequestQuery(workItemId, requesterKind, requesterId, state, kind, requesterIds), ct);
        if (state == RequestStates.Pending && requesterKind is null)
            found = await WithoutThoseHeldElsewhereAsync(found);
        if (brief) return Ok(found.Select(r => new { r.Id, r.Kind, r.WorkItemId, r.CreatedAt }));
        return Ok(await _viewer.ViewAsync(found, User.Identity?.Name, includeDocument: false, ct));
    }

    /// <summary>A request on an item another ILD holds cannot be decided here, so it does not wait for anybody meanwhile.</summary>
    private async Task<IReadOnlyList<Request>> WithoutThoseHeldElsewhereAsync(IReadOnlyList<Request> requests)
    {
        if (requests.All(r => r.WorkItemId is null)) return requests;
        try
        {
            var held = await _workItems.ListHeldElsewhereAsync();
            return requests.Where(r => r.WorkItemId is not { } id || !held.Contains(id)).ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return requests;
        }
    }

    /// <summary>One request, with a loop template request's whole document.</summary>
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
        => await _requests.GetAsync(id, ct) is { } found
            ? Ok((await _viewer.ViewAsync([found], User.Identity?.Name, includeDocument: true, ct))[0])
            : NotFound(new { error = "No such request." });

    /// <summary>Approves as asked, or for a request to open a pull request with the title and description the person settled on.</summary>
    [HttpPost("{id:guid}/approve")]
    public async Task<IActionResult> Approve(Guid id, [FromBody] ApproveRequestRequest? request, CancellationToken ct)
        => await DecisionAsync(request is { Title: null, Description: null } or null
            ? await _service.ApproveAsync(id, Decider, ct)
            : await _service.ApproveAsync(id, Decider, new OpenPrEdit(request.Title, request.Description), ct), ct);

    [HttpPost("{id:guid}/reject")]
    public async Task<IActionResult> Reject(Guid id, [FromBody] RejectRequestRequest? request, CancellationToken ct)
    {
        // The reason for not opening a pull request is the run's feedback, which has no limit; the request only keeps a copy.
        if (ILD.Data.Entities.Request.GivenReason(request?.Reason)?.Length > ILD.Data.Entities.Request.MaxReasonLength
            && await _requests.GetAsync(id, ct) is { Kind: not RequestKinds.OpenPr })
            return BadRequest(new { error = $"The reason is longer than {ILD.Data.Entities.Request.MaxReasonLength} characters." });
        return await DecisionAsync(await _service.RejectAsync(id, request?.Reason, Decider, ct), ct);
    }

    private WorkItemActor Decider => WorkItemActor.Human(User.Identity?.Name ?? string.Empty);

    private async Task<object> ViewOfAsync(Request request, CancellationToken ct)
        => (await _viewer.ViewAsync([request], User.Identity?.Name, includeDocument: false, ct))[0];

    private async Task<IActionResult> DecisionAsync(RequestDecision decision, CancellationToken ct) => decision.Outcome switch
    {
        RequestDecisionOutcome.Approved or RequestDecisionOutcome.Rejected => Ok(await ViewOfAsync(decision.Request!, ct)),
        RequestDecisionOutcome.Stale => Conflict(new
        {
            error = $"{decision.Error} The request is closed.",
            request = await ViewOfAsync(decision.Request!, ct),
        }),
        RequestDecisionOutcome.StillPending => Conflict(new
        {
            error = decision.Error,
            code = decision.Code,
            request = await ViewOfAsync(decision.Request!, ct),
        }),
        RequestDecisionOutcome.NotHuman => StatusCode(StatusCodes.Status403Forbidden, new { error = "Only a person decides a request." }),
        RequestDecisionOutcome.NotFound => NotFound(new { error = "No such request." }),
        RequestDecisionOutcome.Invalid => BadRequest(new { error = decision.Error }),
        _ => Conflict(new
        {
            error = $"This request is no longer waiting for an answer ({decision.Request!.State}).",
            request = await ViewOfAsync(decision.Request, ct),
        }),
    };
}
