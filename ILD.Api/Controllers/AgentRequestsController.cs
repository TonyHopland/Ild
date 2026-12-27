using ILD.Api.Contracts;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

public class AgentRequestsController : AgentControllerBase
{
    public AgentRequestsController(
        IWorkItemManager workItems,
        ILoopRunStore runs,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
        : base(workItems, runs, sessions, actors)
    {
    }

    // -- Requests (ADR-0048) -----------------------------------------------------
    //
    // What a run, a chat or a grant asked, and how it came out. Each caller reads only its own.

    [HttpGet("requests")]
    public async Task<IActionResult> ListOwnRequests(
        [FromServices] IRequestStore requests, [FromQuery] string? workItemId = null, [FromQuery] string? state = null,
        [FromQuery] string? kind = null, CancellationToken cancellationToken = default)
    {
        var (proposer, sessionError) = await ResolveRequestingSessionAsync();
        if (sessionError is not null)
            return sessionError;

        var (requesterKind, requesterId) = RequestAsker.RequesterOf(proposer!);
        return Ok((await requests.ListAsync(new RequestQuery(workItemId, requesterKind, requesterId, state, kind), cancellationToken)).Select(r => RequestView.Of(r)));
    }

    [HttpGet("requests/{requestId:guid}")]
    public async Task<IActionResult> GetOwnRequest(
        Guid requestId, [FromServices] IRequestStore requests, CancellationToken cancellationToken)
    {
        var (proposer, sessionError) = await ResolveRequestingSessionAsync();
        if (sessionError is not null)
            return sessionError;

        var (kind, requesterId) = RequestAsker.RequesterOf(proposer!);
        return await requests.GetAsync(requestId, cancellationToken) is { } found && found.RequesterKind == kind && found.RequesterId == requesterId
            ? Ok(RequestView.Of(found))
            : NotFound();
    }

    /// <summary>The requester takes back its own pending request. Deciding is for people.</summary>
    [HttpPost("requests/{requestId:guid}/withdraw")]
    public async Task<IActionResult> WithdrawOwnRequest(
        Guid requestId, [FromServices] IRequestService requests, CancellationToken cancellationToken)
    {
        var (proposer, sessionError) = await ResolveRequestingSessionAsync();
        if (sessionError is not null)
            return sessionError;

        var (kind, requesterId) = RequestAsker.RequesterOf(proposer!);
        var result = await requests.WithdrawAsync(requestId, kind, requesterId, cancellationToken);
        return result.Outcome switch
        {
            RequestDecisionOutcome.Withdrawn => Ok(RequestView.Of(result.Request!)),
            RequestDecisionOutcome.NotFound => NotFound(),
            RequestDecisionOutcome.CannotWithdraw or RequestDecisionOutcome.StillPending => Conflict(new { error = result.Error }),
            _ => Conflict(new { error = "Only your own pending request can be withdrawn." }),
        };
    }
}
