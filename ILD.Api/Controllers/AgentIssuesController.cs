using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Controllers;

public class AgentIssuesController : AgentControllerBase
{
    public AgentIssuesController(
        IWorkItemManager workItems,
        ILoopRunStore runs,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
        : base(workItems, runs, sessions, actors)
    {
    }

    // -- Issues (ADR-0046) ----------------------------------------------------
    //
    // Agents read the issue a work item is linked to, list a repository's issues, and suggest a comment for the
    // linked one. A comment is posted at once under Allow, and is a request a person decides under Ask.

    [HttpGet("issue")]
    public async Task<IActionResult> GetIssue(
        [FromServices] IIssueTracker tracker,
        [FromQuery] string? workItemId = null,
        [FromQuery] string? issueUrl = null,
        [FromQuery] string? repositoryId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workItemId) == string.IsNullOrWhiteSpace(issueUrl))
            return BadRequest(new { error = "Give either a workItemId (the issue it is linked to) or an issueUrl with its repositoryId, not both." });

        Guid? repository;
        string url;
        var reach = IssueReach.Repository;
        var ownItem = false;
        if (!string.IsNullOrWhiteSpace(workItemId))
        {
            if (await _workItems.GetWorkItemAsync(workItemId) is not { } workItem) return NotFound();
            if (await CallerMayReadAsync(workItemId) is { } unreachable) return unreachable;
            if (workItem.IssueUrl is not { } linked)
                return Conflict(new { error = $"Work item {workItemId} has no linked issue. Pass an issueUrl and a repositoryId to read an issue that is not linked." });
            (repository, url, reach) = (workItem.IssueRepositoryId, linked, IssueReach.Any);
            ownItem = Caller.RunId is { } runId && await _sessions.RunWorksOnAsync(runId, workItemId);
        }
        else
        {
            if (!Guid.TryParse(repositoryId, out var parsed))
                return BadRequest(new { error = "repositoryId is required with an issueUrl: the issue is read through that repository's providers. Call list_repositories to find it." });
            (repository, url) = (parsed, issueUrl!);
        }

        var read = await tracker.GetAsync(repository, url, reach, ownItem ? null : await RunRepositoryIdAsync(), cancellationToken);
        if (!read.Ok) return UnprocessableEntity(new { error = read.Error });
        var issue = read.Value!;
        return Ok(new
        {
            number = issue.Number,
            title = issue.Title,
            description = issue.Description,
            state = issue.State,
            labels = issue.Labels,
            author = issue.Author,
            createdAt = issue.CreatedAt,
            updatedAt = issue.UpdatedAt,
            url = issue.Url,
            comments = issue.Comments.Select(c => new { id = c.Id, author = c.Author, createdAt = c.CreatedAt, body = c.Body, url = c.Url }),
        });
    }

    [HttpGet("issues")]
    public async Task<IActionResult> ListIssues(
        [FromServices] IIssueTracker tracker,
        [FromQuery] string? repositoryId = null,
        [FromQuery] string? scope = null,
        [FromQuery] string state = "open",
        [FromQuery] string[]? labels = null,
        [FromQuery] string? text = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 30,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(repositoryId, out var repository))
            return BadRequest(new { error = "repositoryId is required. Call list_repositories to find it." });
        if (!new[] { "open", "closed", "all" }.Contains(state, StringComparer.OrdinalIgnoreCase))
            return BadRequest(new { error = "state must be open, closed or all." });
        if (page < 1) page = 1;
        pageSize = Math.Clamp(pageSize, 1, 100);

        var listed = await tracker.ListAsync(
            repository,
            scope,
            new RemoteIssueQuery(
                state.ToLowerInvariant(), (labels ?? []).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).ToList(),
                text, page, pageSize),
            await RunRepositoryIdAsync(),
            cancellationToken);
        if (!listed.Ok) return UnprocessableEntity(new { error = listed.Error });
        return Ok(new
        {
            page,
            hasMore = listed.Value!.HasMore,
            issues = listed.Value.Issues.Select(i => new
            {
                number = i.Number,
                title = i.Title,
                state = i.State,
                labels = i.Labels,
                author = i.Author,
                updatedAt = i.UpdatedAt,
                url = i.Url,
                commentCount = i.CommentCount,
            }),
        });
    }

    /// <summary>
    /// Comment on the issue the work item is linked to. Under Allow the comment is posted at once; under Ask it becomes a
    /// request a person approves or rejects (ADR-0047, ADR-0048).
    /// </summary>
    [HttpPost("workitems/{id}/issue-comments")]
    public async Task<IActionResult> CommentOnIssue(
        string id,
        [FromBody] AgentIssueCommentRequest request,
        [FromServices] IRequestAsker requests,
        [FromServices] IIssueTracker tracker,
        CancellationToken cancellationToken)
    {
        var (proposer, sessionError) = await ResolveRequestingSessionAsync();
        if (sessionError is not null)
            return sessionError;

        var known = await _workItems.GetWorkItemAsync(id);
        var decision = known is null ? ActorDecision.NotAnActor : await _actors.DecideAsync(Caller, ActorAction.IssueComment, known);
        if (decision.Kind == ActorDecisionKind.Refuse)
            return StatusCode(decision.StatusCode, new { error = decision.Error });
        // A chat or a grant is held to its scope by its decision; a run reaches only its own item.
        if (decision.Kind == ActorDecisionKind.NotAnActor && await CallerMayTouchAsync(id) is { } unreachable)
            return unreachable;

        // A loop run speaks only for the issue of the work item it is running; a chat or a grant, for any, as its scope says.
        if (proposer!.RunId is { } runId && !await _sessions.RunWorksOnAsync(runId, id))
            return StatusCode(403, new { error = "A loop run may comment only on the issue of its own work item." });

        // Checked as it will be stored: the save drops NUL characters.
        var body = AppDbContext.WithoutNul(request.Body ?? string.Empty).Trim();
        if (body.Length == 0)
            return BadRequest(new { error = "Give the comment's text." });
        if (body.Length > MaxIssueCommentLength)
            return BadRequest(new { error = $"The comment is {body.Length:N0} / {MaxIssueCommentLength:N0} characters; shorten it and send it again." });

        if (await _workItems.GetWorkItemAsync(id) is not { } workItem)
            return NotFound();
        if (workItem.IssueUrl is not { } issueUrl)
            return Conflict(new { error = $"Work item {id} has no linked issue, so there is nothing to comment on." });

        if (await tracker.UnreachableReasonAsync(workItem.IssueRepositoryId, issueUrl) is { } unreadable)
            return UnprocessableEntity(new { error = unreadable });

        var post = decision.Kind == ActorDecisionKind.NotAnActor ? workItem.Permissions?.IssueComments == RemoteWorkItemPermissionState.Allow : decision.Kind == ActorDecisionKind.Act;
        if (post)
        {
            var posted = await tracker.CommentAsync(workItem.IssueRepositoryId, issueUrl, body, cancellationToken);
            return posted.Ok
                ? Ok(new { posted = true, workItemId = id, issueUrl, url = posted.Url })
                : UnprocessableEntity(new { error = posted.Message ?? "The provider refused the comment." });
        }

        var created = await requests.AskAsync(
            RequestKinds.IssueComment, id, $"{RequestKinds.IssueComment}:{id}",
            new RequestPayloads.IssueComment(issueUrl, body).ToJson(), snapshot: null, proposer, cancellationToken);
        return created.Request is { } stored
            ? StatusCode(StatusCodes.Status202Accepted, new
            {
                requestId = stored.Id,
                workItemId = id,
                issueUrl,
                state = stored.State,
                note = "request created: nothing was posted, a person approves or rejects this comment.",
            })
            : TooManyRequests(id);
    }

    /// <summary>The repository a calling run is held to, or null for a caller that is not a run. A run whose repository cannot be told reaches no provider.</summary>
    private async Task<Guid?> RunRepositoryIdAsync()
    {
        if (Caller.RunId is not { } runId) return null;
        if (await _runs.GetByIdAsync(runId) is not { } run || await _workItems.GetWorkItemAsync(run.WorkItemId) is not { } own)
            return Guid.Empty;
        return own.IssueRepositoryId ?? Guid.Empty;
    }

    private const int MaxIssueCommentLength = 8192;
}
