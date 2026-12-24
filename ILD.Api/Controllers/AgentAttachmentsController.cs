using System.Data;
using ILD.Api.Contracts;
using ILD.Api.Filters;
using ILD.Core.Services.Attachments;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

public class AgentAttachmentsController : AgentControllerBase
{
    public AgentAttachmentsController(
        IWorkItemManager workItems,
        ILoopRunStore runs,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
        : base(workItems, runs, sessions, actors)
    {
    }

    /// <summary>
    /// The bytes of one attachment an agent saw on <c>get_workitem</c>. Any caller that may reach the item reads it;
    /// only a run may add or remove one (<see cref="UploadWorkItemAttachments"/>, <see cref="DeleteWorkItemAttachment"/>).
    /// </summary>
    [HttpGet("workitems/{id}/attachments/{attachmentId:guid}")]
    public async Task<IActionResult> GetWorkItemAttachment(string id, Guid attachmentId, CancellationToken cancellationToken)
    {
        if (await CallerMayReadAsync(id) is { } forbidden)
            return forbidden;

        try
        {
            var attachment = await _workItems.GetAttachmentAsync(id, attachmentId, cancellationToken);
            // Served as an attachment so an uploaded page cannot run on ILD's
            // origin; nosniff comes from the security-headers middleware.
            return attachment == null
                ? NotFound()
                : File(attachment.Value.Content, attachment.Value.ContentType, attachment.Value.FileName);
        }
        catch (HttpRequestException ex)
        {
            // The same shape this surface answers every other WorkItem-server
            // outage with, so an agent can tell a missing file from an
            // unreachable one.
            return WorkItemServerUnreachable(ex);
        }
    }

    /// <summary>
    /// A run agent attaches files to its work item, or to one its run created, so a screenshot reaches the human. The
    /// item's history names the run's agent as the actor. A chat, a grant and a user are refused: attachments an agent
    /// writes are a run's alone (ADR-0044).
    /// </summary>
    [HttpPost("workitems/{id}/attachments")]
    [RaiseAttachmentBodyLimit]
    public async Task<IActionResult> UploadWorkItemAttachments(
        string id,
        [FromServices] AttachmentLimits attachmentLimits,
        [FromServices] IAgentAttachmentStore agentAttachments,
        CancellationToken cancellationToken)
    {
        if (RefuseNonRun() is { } notRun)
            return notRun;
        if (await CallerMayChangeAttachmentsAsync(id) is { } forbidden)
            return forbidden;

        var (uploads, refusal) = await AttachmentUploadForm.ReadAsync(Request, attachmentLimits, cancellationToken);
        if (refusal is not null)
            return refusal;
        if (await _sessions.ActorAsync(Caller) is not { } actor)
            return Unauthorized();

        try
        {
            var result = await _workItems.AddAttachmentsAsync(actor, id, uploads!, cancellationToken);
            if (result.Outcome == AttachmentUploadOutcome.Created)
                await agentAttachments.RecordAsync(id, result.Created.Select(a => a.Id), Caller.RunId!.Value, cancellationToken);
            return AttachmentHttpResult.ToActionResult(result);
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    /// <summary>
    /// A run agent removes an attachment an agent uploaded, whichever run it was: a re-run replaces a stale screenshot
    /// instead of filling the item's size limit. One a human uploaded is refused.
    /// </summary>
    [HttpDelete("workitems/{id}/attachments/{attachmentId:guid}")]
    public async Task<IActionResult> DeleteWorkItemAttachment(
        string id,
        Guid attachmentId,
        [FromServices] IAgentAttachmentStore agentAttachments,
        CancellationToken cancellationToken)
    {
        if (RefuseNonRun() is { } notRun)
            return notRun;
        if (await CallerMayChangeAttachmentsAsync(id) is { } forbidden)
            return forbidden;
        if (!await agentAttachments.IsAgentUploadedAsync(id, attachmentId, cancellationToken))
            return StatusCode(403, new { error = "This attachment was uploaded by a human, or does not exist; agents may only delete attachments an agent uploaded." });
        if (await _sessions.ActorAsync(Caller) is not { } actor)
            return Unauthorized();

        try
        {
            return await _workItems.DeleteAttachmentAsync(actor, id, attachmentId, cancellationToken) ? NoContent() : NotFound();
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    /// <summary>A run reaches its own item and the ones it created; an attachment change on one it created is an edit of that item, so it is refused when the run's own item asks before follow-up work items.</summary>
    private async Task<IActionResult?> CallerMayChangeAttachmentsAsync(string workItemId)
    {
        try
        {
            if (await CallerMayTouchAsync(workItemId) is { } forbidden)
                return forbidden;
            return await _workItems.GetWorkItemAsync(workItemId) is { } item && _sessions.Owns(Caller, item)
                ? await RefuseActThatCannotBeAskedForAsync(item, "adding or removing an attachment")
                : null;
        }
        // A timeout is an outage too; a caller that went away is not.
        catch (Exception ex) when (ex is HttpRequestException
            || (ex is TaskCanceledException && HttpContext?.RequestAborted.IsCancellationRequested != true))
        {
            return WorkItemServerUnreachable(ex);
        }
    }
}
