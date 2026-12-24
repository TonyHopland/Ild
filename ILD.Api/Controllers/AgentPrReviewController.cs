using System.Data;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

public class AgentPrReviewController : AgentControllerBase
{
    public AgentPrReviewController(
        IWorkItemManager workItems,
        ILoopRunStore runs,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
        : base(workItems, runs, sessions, actors)
    {
    }

    /// <summary>
    /// The tail of one failing CI check's log for the work item's current run.
    /// The check id comes from the failure reason the PR node handed the agent;
    /// the fetch itself runs here, with the provider credentials the agent does
    /// not hold. A provider with no fetchable log answers 200 with
    /// <c>available:false</c> and a message — it is an answer, not an error. With
    /// <c>pattern</c> it searches the whole log instead (<c>regex</c>, <c>context</c>);
    /// a pattern that is refused answers 400. <c>aroundLine</c> reads
    /// <c>tailLines</c> lines around a 1-based line (a search match) instead of the tail.
    /// </summary>
    [HttpGet("workitems/{id}/ci-log")]
    public async Task<IActionResult> GetCiLog(
        string id,
        [FromServices] IPrCiLogService ciLogs,
        [FromQuery] string checkId,
        [FromQuery] int tailLines = PrCiLogService.DefaultTailLines,
        [FromQuery] int offset = 0,
        [FromQuery] string? pattern = null,
        [FromQuery] bool regex = false,
        [FromQuery] int context = PrCiLogService.DefaultContext,
        [FromQuery] int aroundLine = 0)
    {
        if (await CallerMayReadAsync(id) is { } forbidden)
            return forbidden;

        if (string.IsNullOrWhiteSpace(checkId))
            return BadRequest(new { error = "checkId is required." });

        var workItem = await _workItems.GetWorkItemAsync(id);
        if (workItem == null)
            return NotFound();

        // An empty ?pattern= binds to null, which would silently read the tail.
        if (pattern is not null || Request.Query.ContainsKey("pattern"))
        {
            var search = await ciLogs.SearchAsync(id, checkId, pattern ?? "", regex, context);
            if (search.Refused)
                return BadRequest(new { error = search.Message });
            return Ok(new
            {
                checkId,
                available = search.Available,
                matches = search.Matches,
                totalMatches = search.TotalMatches,
                omitted = search.Omitted,
                totalLines = search.TotalLines,
                message = search.Message,
            });
        }

        var log = aroundLine > 0
            ? await ciLogs.ReadAroundAsync(id, checkId, aroundLine, tailLines)
            : await ciLogs.ReadAsync(id, checkId, tailLines, offset);
        return Ok(new
        {
            checkId,
            available = log.Available,
            text = log.Text,
            lines = log.Lines,
            offset = log.Offset,
            totalLines = log.TotalLines,
            truncated = log.Truncated,
            message = log.Message,
        });
    }

    /// <summary>
    /// The whole review ledger for the work item's current pull request: every
    /// inline comment with its thread and the commit it was written against,
    /// every finding a review body suppressed without surfacing it as a thread,
    /// and each review's verdict. <c>sinceCommit</c> narrows it to what a round
    /// has not already seen. The fetch runs here, with the provider credentials
    /// the agent does not hold.
    /// </summary>
    [HttpGet("workitems/{id}/pr-review")]
    public async Task<IActionResult> GetPrReview(
        string id,
        [FromServices] IPrReviewService reviews,
        [FromQuery] string? sinceCommit = null)
    {
        if (await CallerMayReadAsync(id) is { } forbidden)
            return forbidden;

        var workItem = await _workItems.GetWorkItemAsync(id);
        if (workItem == null)
            return NotFound();

        var ledger = await reviews.ReadAsync(id, sinceCommit, Caller.RunId);
        return Ok(new
        {
            headSha = ledger.HeadSha,
            message = ledger.Message,
            reviews = ledger.Reviews.Select(r => new
            {
                id = r.Id,
                state = r.State,
                // The review own prose. Also delivered as a "body" item, but an
                // agent reading the ledger directly must be able to see it here.
                body = r.Body,
                headSha = r.HeadSha,
                submittedAt = r.SubmittedAt,
                author = r.Author,
                incomplete = r.Incomplete,
            }),
            items = ledger.Items.Select(i => new
            {
                kind = i.Kind,
                commentId = i.CommentId,
                threadId = i.ThreadId,
                reviewId = i.ReviewId,
                path = i.Path,
                line = i.Line,
                body = i.Body,
                author = i.Author,
                commit = i.Commit,
                createdAt = i.CreatedAt,
                resolved = i.Resolved,
                postedByIld = i.PostedByIld,
            }),
        });
    }

    /// <summary>
    /// Answer one review comment on its own thread, so an item that was argued
    /// rather than changed stops coming back on every later review. A refusal —
    /// a comment id this pull request does not hold, a provider that would not
    /// take it — is 200 with a message, as <see cref="GetCiLog"/> is.
    /// </summary>
    [HttpPost("workitems/{id}/pr-review/reply")]
    public async Task<IActionResult> ReplyToPrReview(
        string id,
        [FromServices] IPrReviewService reviews,
        [FromBody] AgentPrReviewReplyRequest request)
    {
        var (forbidden, gate) = await PrWriteGateAsync(id);
        if (forbidden is not null)
            return forbidden;

        if (string.IsNullOrWhiteSpace(request?.CommentId) || string.IsNullOrWhiteSpace(request.Body))
            return BadRequest(new { error = "commentId and body are required." });

        var workItem = await _workItems.GetWorkItemAsync(id);
        if (workItem == null)
            return NotFound();

        var result = await reviews.ReplyAsync(id, request.CommentId, request.Body, Caller.RunId, Caller.ChatSessionId, gate, Caller.GrantId);
        return Ok(new { ok = result.Ok, commentId = result.Id, writeId = result.Id, message = result.Message });
    }

    /// <summary>Mark a review thread resolved once it has been answered or fixed.</summary>
    [HttpPost("workitems/{id}/pr-review/resolve")]
    public async Task<IActionResult> ResolvePrReviewThread(
        string id,
        [FromServices] IPrReviewService reviews,
        [FromBody] AgentPrReviewResolveRequest request)
    {
        var (forbidden, gate) = await PrWriteGateAsync(id);
        if (forbidden is not null)
            return forbidden;

        if (string.IsNullOrWhiteSpace(request?.ThreadId))
            return BadRequest(new { error = "threadId is required." });

        var workItem = await _workItems.GetWorkItemAsync(id);
        if (workItem == null)
            return NotFound();

        var result = await reviews.ResolveAsync(id, request.ThreadId, Caller.RunId, Caller.ChatSessionId, gate, Caller.GrantId);
        return Ok(new { ok = result.Ok, threadId = request.ThreadId, writeId = result.Id, message = result.Message });
    }

    /// <summary>
    /// Say something general on the pull request, tied to no item. This is the
    /// round's own account of itself, and it exists because the PR node no
    /// longer writes one: only the round knows whether it has anything to add
    /// beyond the answers it gave on the threads, so a round with nothing to add
    /// leaves the pull request quiet.
    /// </summary>
    [HttpPost("workitems/{id}/pr-review/comment")]
    public async Task<IActionResult> CommentOnPr(
        string id,
        [FromServices] IPrReviewService reviews,
        [FromBody] AgentPrCommentRequest request)
    {
        var (forbidden, gate) = await PrWriteGateAsync(id);
        if (forbidden is not null)
            return forbidden;

        if (string.IsNullOrWhiteSpace(request?.Body))
            return BadRequest(new { error = "body is required." });

        var workItem = await _workItems.GetWorkItemAsync(id);
        if (workItem == null)
            return NotFound();

        var result = await reviews.CommentAsync(id, request.Body, Caller.RunId, Caller.ChatSessionId, gate, Caller.GrantId);
        return Ok(new { ok = result.Ok, writeId = result.Id, message = result.Message });
    }

    /// <summary>
    /// Queue a report with images for the pull request (<c>publish_pr_artifact</c>). Run agents only, as with the attachments
    /// its images come from. Like a comment it is queued, held under <c>prComments = ask</c>, and sent by the PR node, where the
    /// provider hosts the images.
    /// </summary>
    [HttpPost("workitems/{id}/pr-review/artifact")]
    public async Task<IActionResult> PublishPrArtifact(
        string id,
        [FromServices] IPrReviewService reviews,
        [FromBody] AgentPrArtifactRequest request)
    {
        if (RefuseNonRun("publish a pull request report") is { } notRun)
            return notRun;

        var (forbidden, gate) = await PrWriteGateAsync(id);
        if (forbidden is not null)
            return forbidden;

        if (string.IsNullOrWhiteSpace(request?.Name) || string.IsNullOrWhiteSpace(request.Markdown))
            return BadRequest(new { error = "name and markdown are required." });

        var workItem = await _workItems.GetWorkItemAsync(id);
        if (workItem == null)
            return NotFound();

        var result = await reviews.PublishArtifactAsync(id, request.Name, request.Markdown, Caller.RunId, Caller.ChatSessionId, gate, Caller.GrantId);
        return Ok(new { ok = result.Ok, writeId = result.Id, message = result.Message });
    }

    /// <summary>
    /// Record that this round read an item and chose not to answer it, closing
    /// its thread as well when <c>resolve</c> is set and the forge can. Closing
    /// suppresses nothing that was not already suppressed: the item was recorded
    /// as delivered when it was handed over, and that record is per-head, so a
    /// reviewer restating the point against new code still fires.
    /// </summary>
    [HttpPost("workitems/{id}/pr-review/close")]
    public async Task<IActionResult> ClosePrReviewItem(
        string id,
        [FromServices] IPrReviewService reviews,
        [FromBody] AgentPrReviewCloseRequest request)
    {
        var (forbidden, gate) = await PrWriteGateAsync(id);
        if (forbidden is not null)
            return forbidden;

        if (string.IsNullOrWhiteSpace(request?.CommentId))
            return BadRequest(new { error = "commentId is required." });

        var workItem = await _workItems.GetWorkItemAsync(id);
        if (workItem == null)
            return NotFound();

        var result = await reviews.CloseAsync(id, request.CommentId, request.Resolve, Caller.RunId, Caller.ChatSessionId, gate, Caller.GrantId);
        return Ok(new { ok = result.Ok, commentId = request.CommentId, writeId = result.Id, message = result.Message });
    }

    /// <summary>
    /// The writes the caller has waiting for the PR node on the work item's
    /// current pull request — its own only. Read from the queue alone, so it
    /// answers even when the forge cannot be reached.
    /// </summary>
    [HttpGet("workitems/{id}/pr-review/queue")]
    public async Task<IActionResult> ListQueuedPrWrites(string id, [FromServices] IPrReviewService reviews)
    {
        if (await CallerMayReadAsync(id) is { } forbidden)
            return forbidden;

        var workItem = await _workItems.GetWorkItemAsync(id);
        if (workItem == null)
            return NotFound();

        var view = await reviews.ListQueuedAsync(id, Caller.RunId, Caller.ChatSessionId, Caller.GrantId);
        return Ok(new
        {
            message = view.Message,
            writes = view.Writes.Select(w => new
            {
                id = w.Id,
                kind = w.Kind,
                targetId = w.TargetId,
                itemId = w.Kind == PrQueuedWrite.Artifact ? null : w.ItemId,
                requestId = w.RequestId == PrQueuedWrite.RequestPending ? null : w.RequestId,
                body = w.Body,
                path = w.Path,
                line = w.Line,
                queuedAt = w.QueuedAt,
            }),
        });
    }

    /// <summary>
    /// Take back a write the caller queued, before the PR node sends it. A
    /// write that is not the caller's, or no longer waiting, is a refusal —
    /// 200 with a message, as a refused reply is.
    /// </summary>
    [HttpDelete("workitems/{id}/pr-review/queue/{writeId}")]
    public async Task<IActionResult> WithdrawQueuedPrWrite(
        string id, string writeId, [FromServices] IPrReviewService reviews)
    {
        if (await CallerMayActAsync(id, takingBackOwnWrite: true) is { } forbidden)
            return forbidden;

        var workItem = await _workItems.GetWorkItemAsync(id);
        if (workItem == null)
            return NotFound();

        var result = await reviews.WithdrawAsync(id, writeId, Caller.RunId, Caller.ChatSessionId, Caller.GrantId);
        return Ok(new { ok = result.Ok, writeId, message = result.Message });
    }

    /// <summary>
    /// Whether a pull-request write may be queued: not when Manage runs is off for a chat or a grant, and held for a person's approval
    /// when it asks first or the item is outside its scope; cleared of the item's switch when the policy acts although it says Ask (a chat's override, ADR-0052); otherwise the item's Comment on PR switch decides. A run reaches only its own item.
    /// </summary>
    private async Task<(IActionResult? Refusal, PrWriteGate Gate)> PrWriteGateAsync(string workItemId)
    {
        var item = await _workItems.GetWorkItemAsync(workItemId);
        var decision = item is null ? ActorDecision.NotAnActor : await _actors.DecideAsync(Caller, ActorAction.PrComment, item);
        return decision.Kind switch
        {
            ActorDecisionKind.Refuse => (StatusCode(decision.StatusCode, new { error = decision.Error }), PrWriteGate.BySwitch),
            ActorDecisionKind.NotAnActor => (await CallerMayTouchAsync(workItemId), PrWriteGate.BySwitch),
            ActorDecisionKind.Request => (null, PrWriteGate.AskFirst),
            // The policy only acts over an item that says Ask when the chat's override is on.
            _ => (null, item?.Permissions?.PrComments == RemoteWorkItemPermissionState.Ask ? PrWriteGate.Cleared : PrWriteGate.BySwitch),
        };
    }
}
