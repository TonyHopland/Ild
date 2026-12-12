using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

/// <summary>
/// The comments agents suggested for the issue a work item is linked to (ADR-0046), which only a human
/// approves or rejects. User-only, like everything outside the agent API.
/// </summary>
[ApiController]
[Route("api/v1/issue-comment-proposals")]
public class IssueCommentProposalsController : ControllerBase
{
    private readonly IIssueCommentProposalService _service;
    private readonly IIssueCommentProposalStore _proposals;

    public IssueCommentProposalsController(IIssueCommentProposalService service, IIssueCommentProposalStore proposals)
    {
        _service = service;
        _proposals = proposals;
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? workItemId, [FromQuery] string? status, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(workItemId))
            return BadRequest(new { error = "workItemId is required." });
        IssueCommentProposalStatus? parsedStatus = null;
        if (!string.IsNullOrEmpty(status))
        {
            if (!Enum.TryParse<IssueCommentProposalStatus>(status, ignoreCase: true, out var s) || !Enum.IsDefined(s))
                return BadRequest(new { error = $"Unknown suggestion status: {status}" });
            parsedStatus = s;
        }

        return Ok((await _proposals.ListForWorkItemAsync(workItemId, parsedStatus, ct)).Select(View));
    }

    /// <summary>Posts the comment exactly as it was proposed; the request carries no text.</summary>
    [HttpPost("{id:guid}/approve")]
    public async Task<IActionResult> Approve(Guid id, CancellationToken ct)
    {
        var result = await _service.ApproveAsync(id, DecidedBy, ct);
        return result.Outcome switch
        {
            IssueCommentDecisionOutcome.Approved => Ok(new { proposal = View(result.Proposal!) }),
            IssueCommentDecisionOutcome.Stale => Conflict(new
            {
                error = $"The comment was not posted: {result.Error} The suggestion is now stale.",
                proposal = View(result.Proposal!),
            }),
            _ => DecisionRefused(result),
        };
    }

    [HttpPost("{id:guid}/reject")]
    public async Task<IActionResult> Reject(Guid id, [FromBody] RejectIssueCommentRequest request, CancellationToken ct)
    {
        var result = await _service.RejectAsync(id, request.Reason, DecidedBy, ct);
        return result.Outcome == IssueCommentDecisionOutcome.Rejected ? Ok(View(result.Proposal!)) : DecisionRefused(result);
    }

    private string DecidedBy => User.Identity?.Name ?? string.Empty;

    private IActionResult DecisionRefused(IssueCommentDecision result)
        => result.Proposal is { } proposal
            ? Conflict(new { error = $"This suggestion was already decided ({proposal.Status}).", proposal = View(proposal) })
            : NotFound(new { error = "No such suggestion." });

    private static object View(IssueCommentProposal p) => new
    {
        id = p.Id,
        workItemId = p.WorkItemId,
        issueUrl = p.IssueUrl,
        body = p.Body,
        status = p.Status.ToString(),
        rejectionReason = p.RejectionReason,
        failureMessage = p.FailureMessage,
        decidedBy = p.DecidedBy,
        postedCommentUrl = p.PostedCommentUrl,
        createdAt = p.CreatedAt,
        decidedAt = p.DecidedAt,
        createdByLoopRunId = p.CreatedByLoopRunId,
        createdByChatSessionId = p.CreatedByChatSessionId,
        createdByExternalGrantId = p.CreatedByExternalGrantId,
    };
}

/// <summary>The optional reason a person gives for rejecting a suggested comment.</summary>
public sealed class RejectIssueCommentRequest
{
    [System.ComponentModel.DataAnnotations.StringLength(2000)]
    public string? Reason { get; set; }
}
