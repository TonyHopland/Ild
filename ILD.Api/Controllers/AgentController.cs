using System.Data;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Api.Authentication;
using ILD.Api.Configuration;
using ILD.Api.Contracts;
using ILD.Api.Filters;
using ILD.Api.Services;
using ILD.Core.Services.Attachments;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.Implementations.PackageFeeds;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Core.Services.RunHosts;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Controllers;

/// <summary>
/// Read-only / restricted API surface intended for the ILD MCP server.
///
/// Who is calling comes from the caller's token, never from anything it sends: ILD issues one token per run and per
/// chat launch, revokes it when the launch ends, and carries the run or chat id on the principal as a claim. A
/// <c>X-ILD-Run-Id</c> or <c>X-ILD-Chat-Session-Id</c> header naming another run or chat is refused (403), and a user
/// has neither. A run's token reaches only its own run's work item and the items that run created for the worktree,
/// preview, pull request, conversation and attachment routes; a chat's token, driven by the operator, reaches any work
/// item but is bound to its own chat and cannot act as a run.
///
/// The MCP server lets agents inside loop runs:
///  - list work items (with filters, including by originating run),
///  - list loop templates and repositories so they can pick valid ids,
///  - list loop runs so users can identify and batch-delete items
///    spawned by a specific run if an agent goes rogue,
///  - create new work items into Backlog with an optional set of
///    dependencies, stamped with the originating loop-run id,
///  - edit or delete work items the caller's own session created, and add
///    or remove their dependencies — the item's <c>CreatedByLoopRunId</c>
///    (or <c>CreatedByChatSessionId</c>) must match the caller's session,
///  - change ANY work item, through the one route for the action: <c>PUT workitems/{id}</c> and the dependency routes edit
///    the item at once when the caller's permissions say so, and otherwise become a work item edit request (ADR-0022, ADR-0048)
///    a human approves or rejects on the human-only <c>RequestsController</c>; off refuses. A run edits at once only items it created, and asks first
///    when its own item's Create follow-up work items is Ask. No route here can decide a request, and the caller reads back what became of its own,
///  - read the global variables and set a whole new value for one (<c>PUT global-variables/{name}</c>, ADR-0027): always a
///    request a person decides, whatever the actor's switches say,
///  - change a saved loop template, as a whole document or an Edit List, against its latest version (<c>PUT loop-templates/{nameOrId}</c>,
///    ADR-0028): always a request a person decides, whatever the actor's switches say,
///  - read what the caller may do (<c>GET permissions</c>, ADR-0050): its permissions and, for a work item, what each means for it now,
///  - serve an external-agent grant (ADR-0037) as a session of its own: it creates, edits and asks like a run or chat, acts on (preview,
///    pull request writes) and reads (conversation, review, CI, attachments, loop runs) the items it created and the ones in its scope, and a worktree
///    only inside scope selected or all (ADR-0050). It has no run or chat, so the loop-variable,
///    current-loop and chat-clone routes refuse it,
///  - read and write per-run loop variables (scoped by the run's token) so one node can hand off state to a later node — the values
///    are also exposed to templates as <c>{{Var.&lt;name&gt;}}</c>,
///  - attach files to their work item as a run (a screenshot for the human) and remove the ones an agent attached, never a
///    human's (ADR-0044); a chat, a grant and a user cannot,
///  - pull commits pushed to their own run branch, which needs the
///    orchestrator's repository token the agent uid cannot reach (ADR-0014).
///  - in a chat a schedule started, have the orchestrator clone or update a
///    repository the schedule allows into the chat's scratch folder, with
///    credentials that never reach the clone (ADR-0014).
///
/// Crucially, this controller deliberately does NOT expose transitions
/// (other than into the work queue) or link-pr. Agents are not
/// allowed to move work items out of Backlog; that gate is human-only,
/// with one exception that drives work: an external-agent grant or a chat whose manage runs permission is allow
/// (ADR-0051) may start work items, queue them, reorder them within their status, answer human feedback, merge a pull request,
/// and pause, resume or stop a run (stop is the operator's Abandon, which moves the item to Backlog). With the permission on
/// ask the call becomes a request a person decides; off refuses it; outside its scope an act is asked for. Changing a global variable or a loop template is always a request. A run may only answer, and its answer is always a request. Run agents never
/// start, queue, reorder, merge, pause, resume or stop. Neither a chat nor a grant may answer or resume a run halted on the AI step limit (ADR-0018).
/// </summary>
[ApiController]
[Route("api/v1/agent")]
// An opt-out from the user-only fallback policy: this is the whole surface
// agents may reach: ILD's own, and external-agent grants. The UI calls it too, hence agent *or* user.
[Authorize(Policy = IldAuthentication.AgentSurfacePolicy)]
public class AgentController : ControllerBase, IAsyncActionFilter
{
    // What the MCP server used to send. The caller's run or chat comes from its token; a header that names another is refused.
    private const string RunIdHeader = "X-ILD-Run-Id";
    private const string ChatSessionIdHeader = "X-ILD-Chat-Session-Id";

    /// <summary>
    /// An agent's token names its run or chat, so a header naming a different one (or a run header from a chat, or the
    /// reverse) is a forgery attempt and is refused. A header that agrees changes nothing, and a user's are ignored.
    /// </summary>
    [NonAction]
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (User.IsInRole(IldAuthentication.ExternalAgentRole))
            context.Result = RefuseGrantSessionHeaders();
        else if (User.IsInRole(IldAuthentication.AgentRole)
            && (HeaderDisagrees(RunIdHeader, AgentTokenSource.Run) || HeaderDisagrees(ChatSessionIdHeader, AgentTokenSource.Chat)))
            context.Result = StatusCode(403, new { error = "The run or chat id sent does not belong to this agent token." });

        if (context.Result is null)
            await next();
    }

    /// <summary>A grant is its own session: a header naming a run or a chat is refused, never honoured.</summary>
    private IActionResult? RefuseGrantSessionHeaders()
        => HasHeader(RunIdHeader) || HasHeader(ChatSessionIdHeader)
            ? StatusCode(403, new { error = "An external-agent grant is its own session and cannot act as a run or a chat; remove the X-ILD-Run-Id and X-ILD-Chat-Session-Id headers." })
            : null;

    private bool HasHeader(string header)
        => Request.Headers.TryGetValue(header, out var sent) && !string.IsNullOrWhiteSpace(sent.ToString());

    private bool HeaderDisagrees(string header, AgentTokenSource source)
        => Request.Headers.TryGetValue(header, out var sent)
           && !string.IsNullOrWhiteSpace(sent.ToString())
           && !(Caller.SessionClaim(source) is { } own && Guid.TryParse(sent.ToString(), out var named) && named == own);

    private readonly IWorkItemManager _workItems;
    private readonly ILoopTemplateManager _templates;
    private readonly ILoopRunStore _runs;
    private readonly AppDbContext _db;
    private readonly IWorkItemPreview _preview;
    private readonly IChatLoopScratchpad _loopScratchpad;
    private readonly IChatNotifier _chatNotifier;
    private readonly IAgentSessionResolver _sessions;
    private readonly IActorPolicy _actors;

    public AgentController(
        IWorkItemManager workItems,
        ILoopTemplateManager templates,
        ILoopRunStore runs,
        AppDbContext db,
        IWorkItemPreview preview,
        IChatLoopScratchpad loopScratchpad,
        IChatNotifier chatNotifier,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
    {
        _workItems = workItems;
        _templates = templates;
        _runs = runs;
        _db = db;
        _preview = preview;
        _loopScratchpad = loopScratchpad;
        _chatNotifier = chatNotifier;
        _sessions = sessions;
        _actors = actors;
    }

    /// <summary>
    /// Resolve a work item and its current worktree path for the preview surface,
    /// mirroring the human <c>WorkItemsController</c> gate: 404 when the item is
    /// unknown, 400 when it has no active worktree. The agent reads the open work
    /// item id from its Chat Context and passes it explicitly (consistent with
    /// <c>get_workitem</c>).
    /// </summary>
    private async Task<(WorkItemView? WorkItem, IActionResult? Error)> GetPreviewableWorkItemAsync(string id)
    {
        var workItem = await _workItems.GetWorkItemAsync(id);
        if (workItem == null)
            return (null, NotFound());
        if (string.IsNullOrWhiteSpace(workItem.WorktreePath))
            return (null, BadRequest(new { error = "Work item does not currently have an active worktree." }));
        return (workItem, null);
    }

    // Single-line description preview length for the lightweight list (~160
    // chars per the triage design): enough to recognise an item, far short of
    // its full body.
    private const int DescriptionPreviewLength = 160;

    // Upper bound on the number of dependency ids returned per row. blockedByCount
    // stays exact; only the id array is capped so a pathological item with hundreds
    // of dependencies can't bloat the (per-page) list payload.
    private const int MaxBlockedByIds = 50;

    /// <summary>
    /// What an AI handed a grant link reads first. Open to everyone and secret-free: it names the surface and how to
    /// authenticate to it, and the operator's token is what opens the rest.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("_about")]
    public IActionResult About([FromServices] IConfiguration configuration, [FromServices] TrustedProxies proxies)
    {
        var baseUrl = PublicUrl.For(Request, configuration, proxies);
        return Ok(new
        {
            name = "ILD agent API",
            description = "ILD coordinates coding agents over a backlog of work items. A grant gives an AI session outside ILD temporary access to the same tools ILD's own agents use. It ends when it expires or the operator revokes it.",
            authentication = "Send the grant token on every request as the header 'Authorization: Bearer <token>'. A token in a query string is refused. Without a valid token every route except this one answers 401.",
            rest = new
            {
                baseUrl = $"{baseUrl}/api/v1/agent",
                routes = new[]
                {
                    "GET workitems, GET workitems/{id}, GET workitems/summary",
                    "GET workitems/changes?ids=745,746&since=<cursor>&waitSeconds=<n> (waits for a change instead of polling; grants only)",
                    "POST workitems (creates into the Backlog), PUT workitems/{id} (edits an item; with the edit work items permission allowed and the item inside your scope the edit is made, otherwise it becomes a request a person decides) and DELETE workitems/{id} (only items this grant created)",
                    "POST workitems/{id}/dependencies, DELETE workitems/{id}/dependencies/{dependsOnId} (the same as an edit: made at once or a request a person decides)",
                    "GET permissions[?workItemId=] (what you may do: your permissions and, for an item, what each action comes to for you now), GET requests?kind=, GET requests/{requestId}, POST requests/{requestId}/withdraw (what became of your own requests, and taking one back)",
                    "GET repositories, GET loop-templates, GET loop-runs, GET global-variables",
                    "PUT global-variables/{name} {value, rationale} (whole new value), PUT loop-templates/{nameOrId} {baseVersion, document or edits, rationale} (both always a request a person decides, whatever your permissions), POST workitems/{id}/issue-comments {body} (made at once when manage runs and the item's issue comment permission allow it inside your scope, otherwise a request a person decides; refused when manage runs is off)",
                    "GET loop-runs/{id}[?fullText=true] (a run's path, feedback and pull request; fullText=true returns feedback texts uncut; the pull request carries ci, headSha and failedChecks with their checkId)",
                    "Items this grant created or that are in its scope (scope selected adds the selected items, all adds every item): GET workitems/{id}?includeConversation=true, GET workitems/{id}/pr-review, GET workitems/{id}/ci-log?checkId=[&pattern=&regex=&context=|&aroundLine=]",
                    "Manage runs permission: POST workitems/{id}/start (starts a Ready item), POST workitems/{id}/queue (moves an item into the work queue), POST workitems/{id}/reorder (places an item above or below another; same status)",
                    "Manage runs permission: POST workitems/{id}/human-feedback/input, /respond, /reject, /edge (answer a human-feedback stop; body {runId, input}, /edge also {name}; your answers never refill the run's AI step budget, so a run only you answer parks on \"Max AI Steps Reached\" at the limit, a stop only the operator can continue)",
                    "Manage runs permission, and the item's own merge permission: POST workitems/{id}/pr/merge (merges the pull request of an item parked on its PR node; optional body {deleteBranch}, default true; refused with 409 and the reason unless CI passed, with no changes requested or conflict; returns {workItem, branchDeleted, warning})",
                    "Manage runs permission: POST workitems/{id}/runs/pause, /runs/resume, /runs/stop (body {runId}, the item's current run; returns the work item; 409 when runId is not the current run, the run has ended, it is already paused, or (resume) is not paused or waits for a human answer, or the run reached the AI step limit). Stop is the operator's Abandon: the item goes back to Backlog, the run ends but is kept, its worktree, local branch and AI session data are removed unless the run is pinned, and the remote branch and pull request stay",
                },
            },
            requestFields = new
            {
                createWorkItem = "POST workitems: title (required, 1-512 chars), description, repositoryId (required; from GET repositories), tags (a list of strings; the tags pick the loop template that runs the item), dependencies (work item ids), branchNameOverride, baseBranchOverride, loopTemplateId, createdByLoopRunId (ignored for a grant).",
                updateWorkItem = "PUT workitems/{id}: title, description, tags (replaces the list; picks the loop template), branchNameOverride, baseBranchOverride, useExistingBranch.",
                reorderWorkItem = "POST workitems/{id}/reorder: aboveId and/or belowId (at least one: the id of the work item this one goes directly after / directly before). With aboveId the item lands directly after that card in the whole board order, otherwise directly before belowId. The item keeps its status; a request that would change it is refused.",
                waitForChanges = "GET workitems/changes: ids (required: 1-50 work item ids, comma separated), since (the cursor of the last answer; leave out the first time, when every item is reported), waitSeconds (0-300, default 50: how long to wait for a change). It answers {cursor, changed: [{id, status, currentRunId, runStatus, isPaused, parkedNode: {id, label, type} | null, deleted}]} as soon as an item's status, current run, run status, pause or parked node differs from the cursor, or with changed: [] once waitSeconds pass. Always send the cursor of the last answer next, so a change made between two calls is reported at once. If a proxy cuts the connection before the wait ends, lower waitSeconds; the cursor is unaffected. A wait counts once against the request budget. A grant may have 5 waits open at once; a sixth answers 429, so put all the ids in one call. The item is re-read every 5 seconds, so a change made outside a notification is answered within about 5 seconds; an edit to an item (its title, say) also counts as a change.",
                runControl = "POST workitems/{id}/runs/pause, /resume and /stop: runId (required: the item's current run).",
                humanFeedback = "runId (required: the run the item is parked on), input (optional text), name (the output name, /edge only).",
            },
            mcp = new
            {
                url = $"{baseUrl}{ILD.Api.Mcp.ExternalAgentMcp.Path}",
                transport = "Streamable HTTP, stateless",
                authentication = "The same Authorization: Bearer header.",
            },
            rules = new[]
            {
                "You are your own session. One tool does one thing, whatever the answer is: with the permission allowed it acts, with it set to ask it creates a request a person decides and answers that it is waiting, with it off it is refused with the reason. Call GET permissions (the get_permissions tool) to see which, for you and for a work item.",
                "You have no loop run or chat: loop variables, the current loop and chat clones are not available. Transitions other than into the work queue, the move to Backlog that stopping a run makes, and linking a pull request stay with the operator.",
                "The operator gives you three permissions, each off, ask or allow: create new work items, edit work items and manage runs (queue, start, reorder, pause, resume, stop, answer, merge, comment on the pull request and the issue, pull the branch, the preview and its config), and a scope of own, selected or all work items. Off refuses with 403 and asks for nothing. Changing a global variable or a loop template is always a request, whatever the three say. Pulling the branch and the preview cannot be asked for: they are refused when manage runs is off, and a grant does them only inside its scope. Ask makes your call a request a person decides and answers 202 with { requestId }; follow it with GET requests/{id}. Allow acts at once. A tool is listed only while its permission is not off. A work item outside your scope is asked for instead of acted on. A change holds from your next call. Your scope also decides what you read beyond the backlog and work items, which every grant reads: another item's conversation, preview, pull request review, CI log and attachments are read for the items you created and the items in your scope, and an item's worktree for the items in your scope when it is selected or all, never when it is own.",
                "Order: priority is the item's place in the board order and the lowest priority runs first; the scheduler starts the top-most Ready item. GET workitems?orderBy=priority returns items in that run order. Queueing keeps an item's place and a new item lands above every other one, so items queued in creation order run newest first; use reorder to set the order.",
                "A grant allowed to manage runs acts on any work item inside its scope, and its starts, queue moves, answers, merges and stops appear in the item's history under this grant's name. A reorder is not a history entry; it is only audited in the grant's activity. A pause or resume is not in the item's history either: it is an event of the run, under the grant's name, and in the grant's activity.",
                "An ILD chat may carry an operator-set override that lets it merge and comment on an item whose own permission says ask, while manage runs is allow and the item is in scope; a grant never does, and nobody but the operator changes it.",
                "Every request is audited under the grant, and each grant has a request budget per minute (429 when it is spent).",
            },
        });
    }

    /// <summary>
    /// What the caller may do, read afresh: a chat's or a grant's three actor permissions and its scope, a run's own work item's five
    /// permissions, and, for a <paramref name="workItemId"/>, that item's permissions and what each action on it comes to for the caller right now:
    /// act, ask (a request a person decides) or refused (ADR-0050).
    /// </summary>
    [HttpGet("permissions")]
    public async Task<IActionResult> GetPermissions(
        [FromServices] IPermissionsDescriber describer, [FromQuery] string? workItemId = null, CancellationToken cancellationToken = default)
    {
        try
        {
            WorkItemView? item = null;
            if (!string.IsNullOrWhiteSpace(workItemId) && (item = await _workItems.GetWorkItemAsync(workItemId)) is null)
                return NotFound(new { error = $"Work item not found: {workItemId}" });
            return await describer.DescribeAsync(Caller, item, cancellationToken) is { } report
                ? Ok(report)
                : BadRequest(new { error = "Only a run, a chat or an external-agent grant has permissions." });
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    [HttpGet("workitems")]
    public async Task<IActionResult> ListWorkItems(
        [FromQuery] string? status = null,
        [FromQuery] string? repositoryId = null,
        [FromQuery] string? createdByLoopRunId = null,
        [FromQuery] string[]? tags = null,
        [FromQuery] string? orderBy = null,
        [FromQuery] bool actionableOnly = false,
        [FromQuery] bool includeDescription = false,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 100)
    {
        // Refused rather than ignored, so an old caller is not handed every item as if it had filtered them.
        if (Request.Query.ContainsKey("priority"))
            return BadRequest(new { error = "The priority filter is gone: priority is now the item's place in the board order. Use orderBy=priority to list items in board order." });
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;

        RemoteWorkItemStatus[]? statusFilter = null;
        if (!string.IsNullOrEmpty(status) && Enum.TryParse<RemoteWorkItemStatus>(status, true, out var s))
            statusFilter = [s];
        Guid? repoFilter = null;
        if (!string.IsNullOrEmpty(repositoryId) && Guid.TryParse(repositoryId, out var repoGuid))
            repoFilter = repoGuid;
        Guid? runFilter = null;
        if (!string.IsNullOrEmpty(createdByLoopRunId) && Guid.TryParse(createdByLoopRunId, out var runGuid))
            runFilter = runGuid;
        var orderByValue = WorkItemOrderBy.UpdatedAt;
        if (!string.IsNullOrEmpty(orderBy) && Enum.TryParse<WorkItemOrderBy>(orderBy, true, out var ob))
            orderByValue = ob;
        var tagFilter = tags?.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();

        try
        {
            var items = await _workItems.ListSummariesAsync(new WorkItemListQuery
            {
                Statuses = statusFilter,
                Tags = tagFilter is { Count: > 0 } ? tagFilter : null,
                RepositoryId = repoFilter,
                CreatedByLoopRunId = runFilter,
                ActionableOnly = actionableOnly,
                OrderBy = orderByValue,
                Skip = skip,
                Take = take,
            });
            return Ok(items.Select(w => new
            {
                id = w.Id,
                title = w.Title,
                status = w.Status.ToString(),
                priority = w.Priority,
                tags = w.Tags,
                blockedBy = w.BlockedBy.Take(MaxBlockedByIds),
                blockedByCount = w.BlockedBy.Count,
                blocksCount = w.BlocksCount,
                actionable = w.IsActionable,
                repositoryId = w.RepositoryId == Guid.Empty ? null : w.RepositoryId,
                issueUrl = w.IssueUrl,
                createdByLoopRunId = w.CreatedByLoopRunId,
                createdByChatSessionId = w.CreatedByChatSessionId,
                createdByExternalGrantId = w.CreatedByExternalGrantId,
                createdAt = w.CreatedAt,
                updatedAt = w.UpdatedAt,
                descriptionPreview = BuildDescriptionPreview(w.Description),
                // Full body is omitted by default (the point of the lightweight
                // list); opt back in with includeDescription for callers that
                // still want it, preserving backward compatibility.
                description = includeDescription ? w.Description : null,
            }));
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode(503, new { error = ex.Message });
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    [HttpGet("workitems/summary")]
    public async Task<IActionResult> GetBacklogSummary([FromQuery] string? repositoryId = null)
    {
        Guid? repoFilter = null;
        if (!string.IsNullOrEmpty(repositoryId) && Guid.TryParse(repositoryId, out var repoGuid))
            repoFilter = repoGuid;

        try
        {
            var summary = await _workItems.GetBacklogSummaryAsync(repoFilter);
            return Ok(new
            {
                total = summary.Total,
                countsByStatus = summary.CountsByStatus,
                blocked = summary.Blocked,
                actionable = summary.Actionable,
            });
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode(503, new { error = ex.Message });
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    /// <summary>
    /// Collapse a work item body to a single-line preview of at most
    /// <see cref="DescriptionPreviewLength"/> characters (whitespace runs
    /// flattened to single spaces, truncated with an ellipsis). Returns null for
    /// an empty body so the list stays bodiless when there is nothing to show.
    /// </summary>
    private static string? BuildDescriptionPreview(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return null;
        var singleLine = System.Text.RegularExpressions.Regex.Replace(description, @"\s+", " ").Trim();
        return singleLine.Length <= DescriptionPreviewLength
            ? singleLine
            : singleLine[..DescriptionPreviewLength].TrimEnd() + "…";
    }

    /// <summary>
    /// Long poll for an outside session: answers as soon as one of the named work items differs from the cursor
    /// (status, current run, run status, pause, or the node a run is parked at), or empty after the wait. Grants only.
    /// The wait costs one request against the grant's budget and is audited as one.
    /// </summary>
    [HttpGet("workitems/changes")]
    public async Task<IActionResult> WaitForWorkItemChanges(
        [FromQuery] string? ids,
        [FromQuery] string? since,
        [FromServices] WorkItemChangeWatcher watcher,
        [FromServices] IWorkItemChangeFeed changeSignal,
        [FromQuery] int waitSeconds = WorkItemChangeWatcher.DefaultWaitSeconds)
    {
        if (!User.IsInRole(IldAuthentication.ExternalAgentRole))
            return StatusCode(403, new { error = "Only an external-agent grant can wait for work item changes." });

        var watched = (ids ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).ToList();
        if (watched.Count is 0 or > WorkItemChangeWatcher.MaxIds)
            return BadRequest(new { error = $"ids must name 1 to {WorkItemChangeWatcher.MaxIds} work items, comma separated." });
        if (waitSeconds is < 0 or > WorkItemChangeWatcher.MaxWaitSeconds)
            return BadRequest(new { error = $"waitSeconds must be between 0 and {WorkItemChangeWatcher.MaxWaitSeconds}." });

        // Each open wait re-reads its items every few seconds, so a grant may hold only a few.
        using var openWait = changeSignal.TryOpenWait(User.FindFirstValue(IldAuthentication.SessionIdClaim) ?? string.Empty, WorkItemChangeWatcher.MaxOpenWaitsPerGrant);
        if (openWait is null)
            return StatusCode(429, new { error = $"This grant already has {WorkItemChangeWatcher.MaxOpenWaitsPerGrant} waits open; wait for one to answer, or put all the ids in one call." });

        try
        {
            var grantId = Guid.TryParse(User.FindFirstValue(IldAuthentication.SessionIdClaim), out var grant) ? grant : Guid.Empty;
            var result = await watcher.WaitAsync(watched, grantId, since, TimeSpan.FromSeconds(waitSeconds), HttpContext.RequestAborted);
            return Ok(new { cursor = result.Cursor, changed = result.Changed });
        }
        catch (InvalidWatchCursorException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    [HttpGet("workitems/{id}")]
    public async Task<IActionResult> GetWorkItem(
        string id,
        [FromServices] IRunConversationService conversations,
        [FromQuery] bool includeConversation = false,
        [FromQuery] bool includeHistory = false)
    {
        if (includeConversation && await CallerMayReadAsync(id) is { } forbidden)
            return forbidden;

        var wi = await _workItems.GetWorkItemAsync(id);
        if (wi == null)
        {
            // A deleted item's history outlives it, and says who deleted it.
            if (includeHistory && await _workItems.GetHistoryAsync(id) is { } deletedHistory)
                return NotFound(new { error = $"Work item {id} has been deleted.", history = deletedHistory });
            return NotFound();
        }
        var deps = await _workItems.GetDependenciesAsync(id);
        // Reverse edges: the items that depend on this one ("blocks"). Resolved
        // here, one item at a time, so the lightweight list never pays for it.
        var blocks = await _workItems.GetDependentsAsync(id);
        var item = new
        {
            id = wi.Id,
            title = wi.Title,
            description = wi.Description,
            status = wi.Status.ToString(),
            priority = wi.Priority,
            tags = wi.Tags,
            repositoryId = wi.RepositoryId == Guid.Empty ? null : (Guid?)wi.RepositoryId,
            // The repository the current run's worktree and branch belong to,
            // which re-pointing the item for its next run does not move.
            runRepositoryId = wi.RunRepositoryId == Guid.Empty ? null : wi.RunRepositoryId,
            issueUrl = wi.IssueUrl,
            permissions = wi.Permissions,
            createdByLoopRunId = wi.CreatedByLoopRunId,
            createdByChatSessionId = wi.CreatedByChatSessionId,
            createdByExternalGrantId = wi.CreatedByExternalGrantId,
            // An agent that may set the custom branch name has to be able to
            // read back what stuck — the API normalises it and the value it
            // holds is what the item's next run will check out.
            branchNameOverride = wi.BranchNameOverride,
            baseBranchOverride = wi.BaseBranchOverride,
            useExistingBranch = wi.UseExistingBranch,
            createdAt = wi.CreatedAt,
            updatedAt = wi.UpdatedAt,
            // Where a run parked on a person can be answered: only the outputs that lead somewhere, and where each leads.
            awaitingAnswer = await AwaitingAnswerAsync(wi),
            dependencies = deps.Select(d => new { id = d.Id, title = d.Title, status = d.Status.ToString() }),
            blocks = blocks.Select(b => new { id = b.Id, title = b.Title, status = b.Status.ToString() }),
            // Metadata only. The bytes come from get_workitem_attachment, one
            // file at a time, so an item with a screenshot on it stays readable.
            // uploadedByAgent says whether delete_workitem_attachment may remove it.
            attachments = wi.Attachments.Select(a => new
            {
                id = a.Id,
                fileName = a.FileName,
                contentType = a.ContentType,
                sizeBytes = a.SizeBytes,
                uploadedByAgent = wi.AgentUploadedAttachmentIds.Contains(a.Id),
            }),
        };
        if (!includeConversation && !includeHistory) return Ok(item);

        var body = JsonSerializer.SerializeToNode(item, JsonSerializerOptions.Web)!.AsObject();
        if (includeConversation)
        {
            // The latest run's conversation, the largest field and rarely needed for
            // planning, so it is only there when asked for.
            var page = wi.LatestLoopRunId is { } runId ? await conversations.GetPageAsync(runId) : null;
            body["conversation"] = page is null
                ? null
                : JsonSerializer.SerializeToNode(new { runId = wi.LatestLoopRunId, messages = page.Messages }, JsonSerializerOptions.Web);
        }
        // How the item got to where it is, for an agent picking up or proposing an
        // edit to an item it did not create. Asked for, like the conversation.
        if (includeHistory)
            body["history"] = JsonSerializer.SerializeToNode(await _workItems.GetHistoryAsync(id), JsonSerializerOptions.Web);
        return Ok(body);
    }


    /// <summary>The waiting run's node and the connected outputs an answer can take there, or null when the item is not parked on a person.</summary>
    private async Task<object?> AwaitingAnswerAsync(WorkItemView wi)
    {
        if (wi.Status != RemoteWorkItemStatus.HumanFeedback || wi.CurrentLoopRunId is not { } runId
            || await _runs.GetByIdAsync(runId) is not { Status: LoopRunStatus.WaitingHuman, CurrentNodeId: { } nodeId } run)
            return null;
        var nodes = await _runs.GetNodesForVersionAsync(run.LoopTemplateVersionId);
        if (nodes.FirstOrDefault(n => n.Id == nodeId) is not { } node || node.NodeType is not (NodeType.Human or NodeType.PR))
            return null;
        var offered = wi.HumanFeedbackActions?.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var edges = await _runs.GetEdgesForNodeIdsAsync([nodeId]);
        var outputs = (run.HumanFeedbackReason == HumanFeedbackReasons.OpenPrAwaitingApproval ? ParkedNode.OpenPrAnswers(nodeId, edges, nodes) : ParkedNode.Answers(nodeId, edges, nodes))
            .Where(a => offered is not { Length: > 0 } || offered.Contains(a.Output))
            .Select(a => new { name = a.Output, leadsTo = a.LeadsTo });
        return new { runId, nodeLabel = node.Label, outputs };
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

    private IActionResult? RefuseNonRun(string action = "add or remove attachments")
        => Caller.RunId is null
            ? StatusCode(403, new { error = $"Only a run agent may {action}; a chat, a grant and a user cannot." })
            : null;

    // -- Checks ---------------------------------------------------------------------
    //
    // A run runs, waits for, reads and compares its repository's checks through ILD instead of running the test
    // commands itself: ILD keeps each result by the exact tree it ran at and tells a repeat of it from a new one.
    // Run agents only; waits return within waitSeconds with progress and a cursor, so the agent never sleeps.

    private async Task<IActionResult> ChecksAsync<T>(Func<Guid, Task<T>> action)
    {
        if (RefuseNonRun("use checks") is { } notRun)
            return notRun;
        try
        {
            return Ok(await action(Caller.RunId!.Value));
        }
        catch (CheckRequestException ex)
        {
            return ex.NotFound ? NotFound(new { error = ex.Message }) : BadRequest(new { error = ex.Message });
        }
        catch (CheckUnavailableException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("checks/run")]
    public Task<IActionResult> RunChecks([FromBody] RunChecksRequest? request, [FromServices] CheckReports reports, CancellationToken ct)
        => ChecksAsync(runId => reports.RunAsync(
            runId, request?.Checks, request?.Wait ?? true, request?.WaitSeconds ?? CheckReports.DefaultWaitSeconds, request?.Repeat ?? 0, ct, request?.FromCommand ?? false));

    [HttpGet("checks/wait")]
    public Task<IActionResult> WaitForChecks(
        [FromQuery] string? ids, [FromQuery] string? since, [FromServices] CheckReports reports, CancellationToken ct,
        [FromQuery] int waitSeconds = CheckReports.DefaultWaitSeconds)
        => ChecksAsync(runId =>
        {
            var parsed = new List<Guid>();
            foreach (var id in (ids ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                parsed.Add(Guid.TryParse(id, out var guid) ? guid : throw new CheckRequestException($"'{id}' is not an execution id."));
            return reports.WaitAsync(runId, parsed, since, waitSeconds, ct);
        });

    [HttpGet("checks/executions/{executionId:guid}/log")]
    public Task<IActionResult> GetCheckLog(
        Guid executionId, [FromServices] CheckReports reports, CancellationToken ct,
        [FromQuery] int? tail = null, [FromQuery] int? offset = null, [FromQuery] int? limit = null, [FromQuery] bool raw = false)
        => ChecksAsync(runId => reports.LogAsync(runId, executionId, tail, offset, limit, ct, raw));

    [HttpGet("checks/executions/{executionId:guid}/log/search")]
    public Task<IActionResult> SearchCheckLog(
        Guid executionId, [FromQuery] string? pattern, [FromServices] CheckReports reports, CancellationToken ct,
        [FromQuery] int context = 3, [FromQuery] int maxMatches = 50)
        => ChecksAsync(runId => reports.SearchAsync(runId, executionId, pattern, context, maxMatches, ct));

    [HttpGet("checks/compare")]
    public Task<IActionResult> CompareChecks(
        [FromQuery] string? check, [FromQuery] string? from, [FromQuery] string? to, [FromServices] CheckReports reports, CancellationToken ct)
        => ChecksAsync(runId => reports.CompareAsync(runId, check ?? string.Empty, from ?? string.Empty, to ?? string.Empty, ct));

    [HttpGet("checks/tested")]
    public Task<IActionResult> ListTestedChecks([FromQuery] string? check, [FromServices] CheckReports reports, CancellationToken ct)
        => ChecksAsync(async runId => new { tested = await reports.TestedAsync(runId, check, ct) });

    // -- Branch sync (ADR-0014) ------------------------------------------------
    //
    // The orchestrator holds the repository token and the agent can reach
    // neither it nor the askpass helper, so an agent that needs commits pushed to
    // its run branch after the run started cannot `git pull` them itself. It asks
    // here instead: the orchestrator does the authenticated fetch and the local
    // rebase, and nothing about the credential crosses the uid boundary. This is
    // not a status transition — the work item stays exactly where it is — so it
    // does not breach the human-only gate the class summary describes.

    [HttpPost("workitems/{id}/pull-branch")]
    public async Task<IActionResult> PullBranch(string id, CancellationToken cancellationToken)
    {
        if (await CallerMayActAsync(id) is { } forbidden)
            return forbidden;

        var (_, error) = await GetPreviewableWorkItemAsync(id);
        if (error != null) return error;

        return PullBranchHttpResult.ToActionResult(
            await _workItems.PullBranchAsync(id, cancellationToken));
    }

    // Read-only views of a work item's worktree, uncommitted changes included. A fixed set of git commands and one
    // bounded file read, run through IWorktreeInspector (ADR-0038). A grant reads one only inside scope selected or all (ADR-0050),
    // and a chat or the operator reads any item's.

    [HttpGet("workitems/{id}/worktree/status")]
    public Task<IActionResult> GetWorktreeStatus(string id, [FromServices] IWorktreeInspector inspector, CancellationToken ct)
        => ReadWorktreeAsync(id, () => inspector.GetStatusAsync(id, ct));

    [HttpGet("workitems/{id}/worktree/diff")]
    public Task<IActionResult> GetWorktreeDiff(
        string id, [FromServices] IWorktreeInspector inspector, CancellationToken ct,
        [FromQuery] string? path = null, [FromQuery] bool statOnly = false)
        => ReadWorktreeAsync(id, () => inspector.GetDiffAsync(id, path, statOnly, ct));

    [HttpGet("workitems/{id}/worktree/file")]
    public Task<IActionResult> GetWorktreeFile(
        string id, [FromQuery] string path, [FromServices] IWorktreeInspector inspector, CancellationToken ct)
        => ReadWorktreeAsync(id, () => inspector.ReadFileAsync(id, path, ct));

    [HttpGet("workitems/{id}/worktree/search")]
    public Task<IActionResult> SearchWorktree(
        string id, [FromQuery] string pattern, [FromServices] IWorktreeInspector inspector, CancellationToken ct,
        [FromQuery] bool regex = false, [FromQuery] string? path = null)
        => ReadWorktreeAsync(id, () => inspector.SearchAsync(id, pattern, regex, path, ct));

    [HttpGet("workitems/{id}/worktree/log")]
    public Task<IActionResult> GetWorktreeLog(
        string id, [FromServices] IWorktreeInspector inspector, CancellationToken ct, [FromQuery] int limit = 20)
        => ReadWorktreeAsync(id, () => inspector.GetLogAsync(id, limit, ct));

    [HttpGet("workitems/{id}/worktree/commits/{sha}")]
    public Task<IActionResult> GetWorktreeCommit(string id, string sha, [FromServices] IWorktreeInspector inspector, CancellationToken ct)
        => ReadWorktreeAsync(id, () => inspector.GetCommitAsync(id, sha, ct));

    private async Task<IActionResult> ReadWorktreeAsync(string id, Func<Task<WorktreeReadResult>> read)
    {
        if (await CallerMayReadAsync(id, ActorRead.Worktree) is { } forbidden)
            return forbidden;

        var result = await read();
        return result.Outcome switch
        {
            WorktreeReadOutcome.Ok => Ok(new { text = result.Text, truncated = result.Truncated, omittedBytes = result.OmittedBytes }),
            WorktreeReadOutcome.WorkItemNotFound or WorktreeReadOutcome.NotFound => NotFound(new { error = result.Message }),
            WorktreeReadOutcome.NoWorktree => Conflict(new { error = result.Message }),
            WorktreeReadOutcome.Invalid => BadRequest(new { error = result.Message }),
            _ => StatusCode(500, new { error = result.Message }),
        };
    }

    /// <summary>The work items the calling chat follows (ADR-0043).</summary>
    [HttpGet("chat/follows")]
    public async Task<IActionResult> ListChatFollows([FromServices] IChatFollowService follows, CancellationToken cancellationToken)
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error is not null) return error;
        return Ok(new { items = await follows.ListAsync(chatSessionId, cancellationToken) });
    }

    /// <summary>
    /// Follow a work item: the chat is woken, as a turn of its own, when the item changes (ADR-0043 says which changes). Only an item
    /// the chat's scope covers can be followed; the follow ends when the item is done or the scope stops covering it.
    /// </summary>
    [HttpPost("chat/follows")]
    public async Task<IActionResult> FollowWorkItem([FromBody] FollowWorkItemRequest request, [FromServices] IChatFollowService follows, CancellationToken cancellationToken)
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error is not null) return error;
        ChatFollowResult result;
        try
        {
            result = await follows.FollowAsync(chatSessionId, request.WorkItemId ?? string.Empty, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
        return result.Outcome switch
        {
            ChatFollowOutcome.Followed => Ok(new { followed = true }),
            ChatFollowOutcome.ChatNotFound or ChatFollowOutcome.ItemNotFound => NotFound(new { error = result.Error }),
            ChatFollowOutcome.NotCovered => StatusCode(403, new { error = result.Error }),
            _ => Conflict(new { error = result.Error }),
        };
    }

    /// <summary>Stop following a work item.</summary>
    [HttpDelete("chat/follows/{workItemId}")]
    public async Task<IActionResult> UnfollowWorkItem(string workItemId, [FromServices] IChatFollowService follows, CancellationToken cancellationToken)
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error is not null) return error;
        return await follows.UnfollowAsync(chatSessionId, workItemId, cancellationToken)
            ? Ok(new { followed = false })
            : NotFound(new { error = "This chat does not follow that work item." });
    }

    /// <summary>
    /// Clone a repository into the calling chat's <c>repos/</c> folder,
    /// or update the clone made there before, if the chat was started with the
    /// Repositories permission or its schedule allows it. The git
    /// work outlives a cancelled request, so a caller that timed out calls again
    /// and finds it done.
    /// </summary>
    [HttpPost("chat/repositories/{repositoryId}/clone")]
    public async Task<IActionResult> CloneRepositoryIntoChat(
        string repositoryId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] AgentChatRepositoryCloneRequest? request,
        [FromServices] IChatRepositoryCloner cloner,
        CancellationToken cancellationToken)
    {
        if (Caller.ChatSessionId is not { } chatSessionId)
            return BadRequest(new { error = "A chat-session id is required. Only an agent launched for a chat has one." });

        return ChatRepositoryCloneHttpResult.ToActionResult(
            await cloner.CloneAsync(chatSessionId, repositoryId, request?.Branch, cancellationToken));
    }

    /// <summary>
    /// Fills <see cref="WorktreePreviewServiceResponse.AgentUrl"/> with the address
    /// that works where the caller runs. A run on this work item shares the preview's
    /// network namespace, so it gets the loopback address (a browser there resolves
    /// <c>*.localhost</c> to itself, not to ILD); a chat, or a run on another work item, gets the
    /// agents' hostname (<see cref="AgentPreviewUrl"/>). Works on a copy: the service hands out a shared snapshot.
    /// </summary>
    private async Task<WorktreePreviewResponse> ForCallerAsync(string workItemId, WorktreePreviewResponse response)
    {
        var runId = Caller.RunId;
        var ownRun = runId is Guid id && await _sessions.RunWorksOnAsync(id, workItemId);

        var proxyBase = HttpContext?.RequestServices?.GetService<PreviewProxyBase>() ?? PreviewProxyBase.Disabled;
        var egress = HttpContext?.RequestServices?.GetService<EgressProxyOptions>() ?? EgressProxyOptions.Disabled;
        var copy = response.Clone();
        foreach (var service in copy.Services)
            service.AgentUrl = ownRun ? service.LocalUrl ?? service.PublicUrl : AgentPreviewUrl(service.PublicUrl, proxyBase, egress);
        return copy;
    }

    private async Task<IActionResult> ForCallerAsync(string workItemId, Task<PreviewResult<WorktreePreviewResponse>> preview)
        => (await (await preview).MapAsync(response => ForCallerAsync(workItemId, response))).ToActionResult();

    /// <summary>
    /// The address an agent outside the work item's run opens <paramref name="publicUrl"/> at. A preview the proxy
    /// serves is given by its agents' hostname (<c>http://wi-12.preview.ild/</c>), which the agent's egress proxy hands
    /// to ILD: the public one is often <c>*.localhost</c>, which in a chat's or run's container is that container. Any
    /// other public URL, and any when there is no egress proxy to carry the agents' hostname, is given as it is.
    /// </summary>
    internal static string? AgentPreviewUrl(string? publicUrl, PreviewProxyBase proxyBase, EgressProxyOptions egress)
        => egress.Enabled && Uri.TryCreate(publicUrl, UriKind.Absolute, out var uri) && proxyBase.TryGetHostLabel(uri.Host, out var label)
            ? PreviewProxyBase.BuildAgentUrl(label)
            : publicUrl;

    // -- Worktree preview controls (ADR-0011) ----------------------------------
    //
    // These mirror the human WorkItemsController preview surface so the chat agent
    // can drive a work item's preview. Each takes an explicit work item id (read
    // from the Chat Context). They fold under the `ild` grant. Like the human
    // controller, every mutating endpoint broadcasts PreviewStateChanged so an open
    // Preview tab live-updates when an agent starts or stops the preview.

    [HttpGet("workitems/{id}/preview")]
    public async Task<IActionResult> GetPreview(string id)
    {
        if (await CallerMayReadAsync(id) is { } forbidden)
            return forbidden;

        return await ForCallerAsync(id, _preview.GetStatusAsync(id));
    }

    [HttpPost("workitems/{id}/preview/start")]
    public async Task<IActionResult> StartPreview(string id, [FromBody] WorktreePreviewStartRequest? request)
    {
        if (await CallerMayActAsync(id) is { } forbidden)
            return forbidden;

        return await ForCallerAsync(id, _preview.StartAsync(id, request, HttpContext.RequestAborted));
    }

    [HttpPost("workitems/{id}/preview/stop")]
    public async Task<IActionResult> StopPreview(string id)
    {
        if (await CallerMayActAsync(id) is { } forbidden)
            return forbidden;

        return await ForCallerAsync(id, _preview.StopAsync(id));
    }

    [HttpPost("workitems/{id}/preview/services/{service}/start")]
    public async Task<IActionResult> StartPreviewService(string id, string service, [FromBody] WorktreePreviewStartRequest? request)
    {
        if (await CallerMayActAsync(id) is { } forbidden)
            return forbidden;

        return await ForCallerAsync(id, _preview.StartServiceAsync(id, service, request, startDependencies: false, HttpContext.RequestAborted));
    }

    [HttpPost("workitems/{id}/preview/services/{service}/stop")]
    public async Task<IActionResult> StopPreviewService(string id, string service)
    {
        if (await CallerMayActAsync(id) is { } forbidden)
            return forbidden;

        return await ForCallerAsync(id, _preview.StopServiceAsync(id, service));
    }

    [HttpGet("workitems/{id}/preview/services/{service}/config")]
    public async Task<IActionResult> GetPreviewServiceConfig(string id, string service)
    {
        if (await CallerMayReadAsync(id) is { } forbidden)
            return forbidden;

        return (await _preview.GetServiceConfigAsync(id, service)).ToActionResult();
    }

    [HttpPut("workitems/{id}/preview/services/{service}/config")]
    public async Task<IActionResult> UpdatePreviewServiceConfig(string id, string service, [FromBody] WorktreePreviewServiceConfigUpdateRequest? request)
    {
        if (await CallerMayActAsync(id) is { } forbidden)
            return forbidden;

        return (await _preview.UpdateServiceConfigAsync(id, service, request)).ToActionResult();
    }

    [HttpGet("workitems/{id}/preview/logs")]
    public async Task<IActionResult> GetPreviewLog(string id, [FromQuery] string service)
    {
        if (await CallerMayReadAsync(id) is { } forbidden)
            return forbidden;

        return (await _preview.GetLogAsync(id, service)).ToActionResult();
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

    [HttpGet("repositories")]
    public async Task<IActionResult> ListRepositories([FromQuery] int skip = 0, [FromQuery] int take = 100)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;
        var repos = await _db.Repositories.AsNoTracking()
            .OrderBy(r => r.Name)
            .Skip(skip).Take(take)
            .Select(r => new
            {
                id = r.Id,
                name = r.Name,
                cloneUrl = r.CloneUrl,
                defaultBranch = r.DefaultBranch,
                defaultIntakeStatus = r.DefaultIntakeStatus.ToString(),
            })
            .ToListAsync();
        // Stripped after the query: a clone URL may carry credentials an agent must not read.
        return Ok(repos.Select(r => new { r.id, r.name, cloneUrl = RepositoryManager.WithoutUserInfo(r.cloneUrl), r.defaultBranch, r.defaultIntakeStatus }));
    }

    [HttpGet("loop-templates")]
    public async Task<IActionResult> ListLoopTemplates([FromQuery] int skip = 0, [FromQuery] int take = 100, [FromQuery] bool includeArchived = false)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;
        var templates = await _templates.GetAllLoopTemplatesAsync(skip, take, includeArchived);
        return Ok(templates.Select(t => new
        {
            id = t.Id,
            name = t.Name,
            description = t.Description ?? string.Empty,
            isDefault = t.IsDefault,
            isArchived = t.IsArchived,
        }));
    }

    /// <summary>
    /// A saved loop template version as an <c>ild-loop-template/v2</c> document, the
    /// format <c>current-loop</c> reads and takes. <paramref name="nameOrId"/> is a
    /// template id, or else an exact name (case and surrounding whitespace ignored,
    /// archived templates included); a name more than one template has is 409 with
    /// the candidates. No <paramref name="version"/> means the latest.
    /// </summary>
    [HttpGet("loop-templates/document")]
    public async Task<IActionResult> GetLoopTemplateDocument(
        [FromServices] ILoopTemplateLookup lookup, [FromQuery] string? nameOrId = null, [FromQuery] int? version = null)
    {
        if (string.IsNullOrWhiteSpace(nameOrId))
            return BadRequest(new { error = "nameOrId is required: a loop template id or name." });
        if (version < 1)
            return BadRequest(new { error = "version must be 1 or greater." });

        // One snapshot: a save writes the template's name and policy with its new version, so separate reads could mix them.
        await using var snapshot = await _db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        var (template, notFound) = await FindLoopTemplateAsync(lookup, nameOrId);
        if (template == null)
            return notFound!;

        var versions = (await _templates.GetVersionsAsync(template.Id)).ToList();
        var latest = versions.MaxBy(v => v.VersionNumber);
        if (latest == null)
            return NotFound(new { error = $"Loop template {template.Id} has no saved version." });
        var chosen = version is int number ? versions.SingleOrDefault(v => v.VersionNumber == number) : latest;
        if (chosen == null)
            return NotFound(new
            {
                error = $"Loop template {template.Id} has no version {version}; the latest is {latest.VersionNumber}.",
                latestVersion = latest.VersionNumber,
            });

        var graph = await _templates.GetVersionGraphAsync(template.Id, chosen.VersionNumber);
        if (graph == null)
            return NotFound(new { error = $"Loop template {template.Id} has no version {chosen.VersionNumber}." });
        await snapshot.CommitAsync();
        return Ok(new
        {
            templateId = template.Id,
            version = chosen.VersionNumber,
            latestVersion = latest.VersionNumber,
            isLatest = chosen.VersionNumber == latest.VersionNumber,
            versionCreatedAt = chosen.CreatedAt,
            isArchived = template.IsArchived,
            document = new RawJson(LoopTemplateDocument.From(template, graph).Render()),
        });
    }

    private async Task<(LoopTemplate? Template, IActionResult? Error)> FindLoopTemplateAsync(ILoopTemplateLookup lookup, string nameOrId)
    {
        var found = await lookup.FindAsync(nameOrId);
        if (found.Template is { } template)
            return (template, null);
        return found.Outcome == LoopTemplateLookupOutcome.Ambiguous
            ? (null, AmbiguousLoopTemplateName(found.Error!, found.Candidates!))
            : (null, NotFound(new { error = found.Error }));
    }

    private ConflictObjectResult AmbiguousLoopTemplateName(string error, IReadOnlyList<LoopTemplate> candidates)
        => Conflict(new
        {
            error,
            candidates = candidates.OrderBy(t => t.IsArchived).ThenBy(t => t.Name, StringComparer.Ordinal)
                .Select(t => new { id = t.Id, name = t.Name, isArchived = t.IsArchived }),
        });

    /// <summary>
    /// The analytics dashboard's per-template rows for the same filters, each with
    /// per-node figures from the runs that still exist (<c>runsWithNodeDetail</c>
    /// of them; deleted runs keep no per-node history). A finished run is kept for
    /// the run retention period and then deleted; its worktree goes when it ends,
    /// unless it is pinned.
    /// </summary>
    [HttpGet("analytics/templates")]
    public async Task<IActionResult> GetTemplateAnalytics(
        [FromServices] IRunAnalyticsService analytics,
        [FromQuery] string? from = null,
        [FromQuery] string? to = null,
        [FromQuery] string? provider = null,
        [FromQuery] string? templateId = null,
        CancellationToken cancellationToken = default)
    {
        if (ParseRunFilters(from, to, templateId, out var fromDate, out var toDate, out var templateGuid) is { } invalid)
            return invalid;

        var query = new AnalyticsQuery(fromDate, toDate, string.IsNullOrWhiteSpace(provider) ? null : provider);
        var rows = await analytics.GetTemplateAnalyticsAsync(query, templateGuid, cancellationToken);
        return Ok(new
        {
            from = query.From,
            to = query.To,
            provider = query.Provider,
            templateId = templateGuid,
            templates = rows.Select(r => new
            {
                templateId = r.Totals.TemplateId,
                templateName = r.Totals.TemplateName,
                totalRuns = r.Totals.TotalRuns,
                completedRuns = r.Totals.CompletedRuns,
                failedRuns = r.Totals.FailedRuns,
                cancelledRuns = r.Totals.CancelledRuns,
                successRate = r.Totals.SuccessRate,
                avgNodeSeconds = r.Totals.AvgNodeSeconds,
                onFailureRoutings = r.Totals.OnFailureRoutings,
                rejectRoutings = r.Totals.RejectRoutings,
                avgFeedbackSeconds = r.Totals.AvgHumanFeedbackSeconds,
                totalInputTokens = r.Totals.TotalInputTokens,
                totalOutputTokens = r.Totals.TotalOutputTokens,
                totalCostUsd = r.Totals.TotalCostUsd,
                runsWithNodeDetail = r.RunsWithNodeDetail,
                nodes = r.Nodes,
            }),
        });
    }

    /// <summary>
    /// Loop runs, newest first by start (creation for a run not yet started).
    /// <paramref name="from"/>/<paramref name="to"/> are inclusive UTC days on that
    /// same start, as on the analytics dashboard.
    /// </summary>
    [HttpGet("loop-runs")]
    public async Task<IActionResult> ListLoopRuns(
        [FromQuery] string? workItemId = null,
        [FromQuery] string? from = null,
        [FromQuery] string? to = null,
        [FromQuery] string? templateId = null,
        [FromQuery] int skip = 0,
        [FromQuery] int take = 100)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;
        if (!string.IsNullOrEmpty(workItemId))
        {
            if (await CallerMayReadAsync(workItemId) is { } forbidden)
                return forbidden;
        }
        else if (Caller.GrantId is not null && await _actors.PermissionsOfAsync(Caller) is not { Scope: ActorScope.All })
            return StatusCode(403, new { error = "A grant whose scope is not all lists the runs of one work item: give workItemId." });
        if (ParseRunFilters(from, to, templateId, out var fromDate, out var toDate, out var templateGuid) is { } invalid)
            return invalid;

        var query = _db.LoopRuns.AsNoTracking();
        if (!string.IsNullOrEmpty(workItemId))
            query = query.Where(r => r.WorkItemId == workItemId);
        if (templateGuid is Guid template)
            query = query.Where(r => r.LoopTemplateVersion.LoopTemplateId == template);
        if (fromDate is DateOnly fromDay)
        {
            var start = fromDay.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            query = query.Where(r => (r.StartedAt ?? r.CreatedAt) >= start);
        }
        if (toDate is DateOnly toDay && toDay < DateOnly.MaxValue)
        {
            var end = toDay.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            query = query.Where(r => (r.StartedAt ?? r.CreatedAt) < end);
        }

        // One snapshot, so each row's cost totals come from the same moment as the row.
        await using var snapshot = await _db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        var runs = await query
            .OrderByDescending(r => r.StartedAt ?? r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .Skip(skip).Take(take)
            .Select(r => new
            {
                r.Id,
                r.WorkItemId,
                r.Status,
                r.StartedAt,
                r.CompletedAt,
                TemplateId = r.LoopTemplateVersion.LoopTemplateId,
                TemplateName = r.LoopTemplateVersion.LoopTemplate.Name,
                TemplateVersion = r.LoopTemplateVersion.VersionNumber,
            })
            .ToListAsync();

        var costs = await AggregateRunCostsAsync(runs.Select(r => r.Id).ToList());
        await snapshot.CommitAsync();
        return Ok(runs.Select(r =>
        {
            costs.TryGetValue(r.Id, out var cost);
            return new
            {
                id = r.Id,
                workItemId = r.WorkItemId,
                status = r.Status.ToString(),
                startedAt = r.StartedAt,
                completedAt = r.CompletedAt,
                costUsd = cost?.CostUsd,
                inputTokens = cost?.InputTokens ?? 0,
                outputTokens = cost?.OutputTokens ?? 0,
                templateId = r.TemplateId,
                templateName = r.TemplateName,
                templateVersion = r.TemplateVersion,
            };
        }));
    }

    /// <summary>
    /// One run's path through its template, its human feedback, its counters and its
    /// pull request's last stored review state, as a bounded summary. Read from what
    /// is stored; nothing is fetched from the forge.
    /// </summary>
    [HttpGet("loop-runs/{id}")]
    public async Task<IActionResult> GetLoopRun(
        string id, [FromServices] ILoopRunDigestService digests, CancellationToken cancellationToken,
        [FromQuery] bool fullText = false)
    {
        if (!Guid.TryParse(id, out var runId))
            return BadRequest(new { error = $"Invalid run id '{id}'; expected a GUID." });

        var run = await _runs.GetByIdAsync(runId);
        if (run is not null && await CallerMayReadAsync(run.WorkItemId) is { } forbidden)
            return forbidden;

        var digest = await digests.GetAsync(runId, fullText, cancellationToken);
        return digest == null ? NotFound(new { error = $"Loop run not found: {runId}" }) : Ok(digest);
    }

    /// <summary>The run filters shared by the run list and template analytics, or the 400 naming the malformed one.</summary>
    private IActionResult? ParseRunFilters(
        string? from, string? to, string? templateId,
        out DateOnly? fromDate, out DateOnly? toDate, out Guid? templateGuid)
    {
        toDate = null;
        templateGuid = null;
        if (!AnalyticsController.TryParseDate(from, out fromDate))
            return BadRequest(new { error = "Invalid 'from' date; expected yyyy-MM-dd." });
        if (!AnalyticsController.TryParseDate(to, out toDate))
            return BadRequest(new { error = "Invalid 'to' date; expected yyyy-MM-dd." });
        if (string.IsNullOrWhiteSpace(templateId))
            return null;
        if (!Guid.TryParse(templateId, out var parsed))
            return BadRequest(new { error = "Invalid 'templateId'; expected a loop template GUID." });
        templateGuid = parsed;
        return null;
    }

    private sealed record RunCost(decimal? CostUsd, long InputTokens, long OutputTokens);

    /// <summary>
    /// Roll up per-run token/cost totals from <c>LoopRunNode</c> rows for the
    /// given run ids in one query. Backs the read-only run cost visibility the
    /// chat agent gets (ADR-0011). Cost is null for a run whose nodes reported
    /// no monetary figure (e.g. subscription-auth providers).
    /// </summary>
    private async Task<Dictionary<Guid, RunCost>> AggregateRunCostsAsync(IReadOnlyList<Guid> runIds)
    {
        if (runIds.Count == 0) return new Dictionary<Guid, RunCost>();

        var rows = await _db.LoopRunNodes.AsNoTracking()
            .Where(n => runIds.Contains(n.LoopRunId))
            .GroupBy(n => n.LoopRunId)
            .Select(g => new
            {
                RunId = g.Key,
                CostUsd = g.Sum(n => n.CostUsd),
                InputTokens = g.Sum(n => n.InputTokens ?? 0),
                OutputTokens = g.Sum(n => n.OutputTokens ?? 0),
            })
            .ToListAsync();

        return rows.ToDictionary(r => r.RunId, r => new RunCost(r.CostUsd, r.InputTokens, r.OutputTokens));
    }

    [HttpGet("variables")]
    public async Task<IActionResult> ListVariables()
    {
        if (Caller.RunId is not { } runId)
            return BadRequest(new { error = "A loop-run id is required. Only an agent launched for a run has one." });

        var variables = await _runs.GetVariablesAsync(runId);
        return Ok(variables.Select(v => new
        {
            name = v.Name,
            value = v.Value,
            updatedAt = v.UpdatedAt ?? v.CreatedAt,
        }));
    }

    [HttpPut("variables/{name}")]
    public async Task<IActionResult> SetVariable(string name, [FromBody] AgentSetVariableRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        if (Caller.RunId is not { } runId)
            return BadRequest(new { error = "A loop-run id is required. Only an agent launched for a run has one." });

        if (!PromptPlaceholderRegistry.IsValidVariableName(name))
            return BadRequest(new { error = "Variable name must start with a letter and contain only letters, digits, and underscores." });

        if (!await _sessions.RunExistsAsync(runId))
            return NotFound(new { error = $"Loop run not found: {runId}" });

        var value = request.Value ?? string.Empty;
        await _runs.SetVariableAsync(runId, name, value);
        return Ok(new { name, length = value.Length });
    }

    [HttpPost("variables/{name}/append")]
    public async Task<IActionResult> AppendVariable(string name, [FromBody] AgentAppendVariableRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        if (Caller.RunId is not { } runId)
            return BadRequest(new { error = "A loop-run id is required. Only an agent launched for a run has one." });

        if (!PromptPlaceholderRegistry.IsValidVariableName(name))
            return BadRequest(new { error = "Variable name must start with a letter and contain only letters, digits, and underscores." });

        if (!await _sessions.RunExistsAsync(runId))
            return NotFound(new { error = $"Loop run not found: {runId}" });

        var length = await _runs.AppendVariableAsync(runId, name, request.Text ?? string.Empty);
        return Ok(new { name, length });
    }

    // -- Control of work (ADR-0037, ADR-0050) --------------------------
    //
    // A chat or a grant drives the work it is handed as far as its actor permissions say, read at every call: it starts a
    // work item, moves one into the work queue, reorders one within its status, answers a human-feedback stop, merges the
    // pull request of an item parked on its PR node, and pauses, resumes or stops its run. Off refuses, Ask makes a request
    // a person decides, Allow acts inside the actor's scope and asks outside it. A run may answer a human-feedback stop, and its answer is always a request a person decides; it cannot start, queue, reorder, merge or control runs. A stop is the operator's
    // Abandon and so moves the item to Backlog; no other transition and not link-pr is reachable: they stay with the operator.

    private const string NoControlForCaller = "Only an external-agent grant, a chat or a run can answer human feedback; only a grant or a chat can start work items, queue them, reorder them, merge a pull request, or pause, resume and stop a run.";

    private async Task<(WorkItemActor? Actor, IActionResult? Error)> ControlActorAsync(
        string workItemId, ActorAction action, Func<AgentRequester, Task<IActionResult>>? ask = null)
    {
        ActorDecision decision;
        try
        {
            decision = await _actors.DecideAsync(Caller, action, workItemId);
        }
        catch (HttpRequestException ex)
        {
            return (null, WorkItemServerUnreachable(ex));
        }
        return await ControlActorAsync(decision, ask);
    }

    private async Task<(WorkItemActor? Actor, IActionResult? Error)> ControlActorAsync(ActorDecision decision, Func<AgentRequester, Task<IActionResult>>? ask)
    {
        switch (decision)
        {
            case { Kind: ActorDecisionKind.Act, Actor: { } actor }:
                return (actor, null);
            case { Kind: ActorDecisionKind.Request } when ask is not null:
                var (proposer, sessionError) = await ResolveRequestingSessionAsync();
                return (null, sessionError ?? await ask(proposer!));
            case { Kind: ActorDecisionKind.Request }:
                return (null, StatusCode(403, new { error = "This needs a person's approval, which this route cannot ask for." }));
            case { Kind: ActorDecisionKind.NotAnActor }:
                return (null, StatusCode(403, new { error = NoControlForCaller }));
            default:
                return (null, StatusCode(decision.StatusCode, new { error = decision.Error }));
        }
    }

    /// <summary>
    /// The actor an answer is made as, or the request it becomes. A run is not an actor and reaches this route to say what it found,
    /// so its answer is always a request a person decides.
    /// </summary>
    private async Task<(WorkItemActor? Actor, IActionResult? Error)> AnswerActorAsync(string workItemId, Func<AgentRequester, Task<IActionResult>> ask)
    {
        var (decision, unreachable) = await DecideAsync(ActorAction.AnswerRun, workItemId);
        if (decision is null)
            return (null, unreachable);
        if (decision.Kind == ActorDecisionKind.NotAnActor && Caller.RunId is not null)
            decision = decision with { Kind = ActorDecisionKind.Request };
        return await ControlActorAsync(decision, ask);
    }

    private async Task<(ActorDecision? Decision, IActionResult? Unreachable)> DecideAsync(ActorAction action, string workItemId)
    {
        try
        {
            return (await _actors.DecideAsync(Caller, action, workItemId), null);
        }
        catch (HttpRequestException ex)
        {
            return (null, WorkItemServerUnreachable(ex));
        }
    }

    /// <summary>The act becomes a request a person approves; nothing is done yet.</summary>
    private async Task<IActionResult> RequestControlAsync(
        AgentRequester proposer, string workItemId, string action, Guid? runId = null, string? aboveId = null, string? belowId = null)
    {
        var created = await HttpContext.RequestServices.GetRequiredService<IRequestAsker>().AskAsync(
            RequestKinds.ControlRun, workItemId, RequestTargets.ControlRun(workItemId, action),
            new RequestPayloads.ControlRun(action, runId, aboveId, belowId).ToJson(), snapshot: null, proposer, HttpContext.RequestAborted);
        return created.Request is { } stored
            ? StatusCode(StatusCodes.Status202Accepted, new
            {
                requestId = stored.Id,
                state = stored.State,
                note = $"request created: nothing was done, a person approves or rejects the {action}.",
            })
            : TooManyRequests(workItemId);
    }

    /// <summary>Start a Ready item now, as <c>POST /api/v1/workitems/{id}/start</c> does for the operator.</summary>
    [HttpPost("workitems/{id}/start")]
    public async Task<IActionResult> StartWorkItem(
        string id, [FromServices] IRunControl runControl, CancellationToken cancellationToken)
    {
        var (actor, error) = await ControlActorAsync(id, ActorAction.ControlRuns, proposer => RequestControlAsync(proposer, id, RequestPayloads.ControlRunActions.Start));
        if (actor is null)
            return error!;

        try
        {
            if ((await runControl.StartAsync(actor, id, cancellationToken)).ToRefusal() is { } refusal)
                return refusal;
            return await _workItems.GetWorkItemAsync(id) is { } started ? Ok(started) : NotFound();
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    /// <summary>
    /// Merge the pull request of an item parked on its PR node, as the operator's merge does, once CI has passed and the pull request
    /// has no changes requested or conflict. The merge is in the item's history under the actor's name: a grant's name or a chat's title.
    /// </summary>
    [HttpPost("workitems/{id}/pr/merge")]
    public async Task<IActionResult> MergePullRequest(
        string id, [FromServices] IRequestAsker requests, [FromBody] AgentMergePullRequestRequest? request = null)
    {
        var (actor, error) = await ControlActorAsync(id, ActorAction.Merge, async _ =>
        {
            try
            {
                return await _workItems.GetWorkItemAsync(id) is { } item
                    ? await RequestMergeAsync(item, request?.DeleteBranch ?? true, requests)
                    : NotFound();
            }
            catch (HttpRequestException ex)
            {
                return WorkItemServerUnreachable(ex);
            }
        });
        if (actor is null)
            return error!;

        try
        {
            var result = await _workItems.MergeGreenPullRequestAsync(actor, id, request?.DeleteBranch ?? true);
            if (result is null) return NotFound();
            // A merge the forge reported as failed can still have happened: the fresh read then shows the pull request merged and the run goes on along on_merged.
            var mergedAfterAll = !result.Merged && result.FiredEdge == LoopOutputs.OnMerged;
            if (!result.Merged && !mergedAfterAll)
                return Conflict(new
                {
                    error = result.Error ?? $"The pull request was not merged; the run continued along {result.FiredEdge}.",
                    firedEdge = result.FiredEdge,
                });

            // The merge is done: a failure reading the item back must not turn it into an error.
            WorkItemView? workItem = null;
            string? warning = mergedAfterAll ? "The forge reported the merge as failed, but the pull request is merged; the run continued along on_merged." : result.BranchWarning;
            try { workItem = await _workItems.GetWorkItemAsync(id); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                const string unread = "The pull request was merged, but the work item could not be read back; fetch it with GET workitems/{id}.";
                warning = warning is null ? unread : $"{warning} {unread}";
            }
            return Ok(new { workItem, branchDeleted = result.BranchDeleted, warning });
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    /// <summary>Merge = Ask: the call becomes a request pinned to the pull request's head commit now, which a person approves or rejects.</summary>
    private async Task<IActionResult> RequestMergeAsync(WorkItemView item, bool deleteBranch, IRequestAsker requests)
    {
        var (proposer, sessionError) = await ResolveRequestingSessionAsync();
        if (sessionError is not null)
            return sessionError;

        var id = item.Id;
        var run = item.CurrentLoopRunId is { } runId ? await _runs.GetByIdAsync(runId) : null;
        if (run is not { Status: LoopRunStatus.WaitingHuman, IsHalted: false }
            || !string.Equals(run.HumanFeedbackReason, HumanFeedbackReasons.PrAwaitingMerge, StringComparison.Ordinal))
            return Conflict(new { error = "The run is not parked on its pull request node, so there is nothing to merge." });

        var head = await _workItems.ReadPullRequestHeadAsync(id);
        if (head is null) return NotFound();
        if (head.Error is not null) return Conflict(new { error = head.Error });

        var created = await requests.AskAsync(
            RequestKinds.Merge, id, $"{RequestKinds.Merge}:{id}",
            new RequestPayloads.Merge(head.PrUrl!, head.HeadSha, deleteBranch).ToJson(), new RequestPayloads.MergeSnapshot(head.HeadSha).ToJson(), proposer!, HttpContext.RequestAborted);
        return created.Request is { } stored
            ? StatusCode(StatusCodes.Status202Accepted, new
            {
                requestId = stored.Id,
                state = stored.State,
                note = "request created: the pull request was not merged, a person approves or rejects the merge.",
            })
            : TooManyRequests(id);
    }

    /// <summary>Move an item into the work queue, where the scheduler picks it up. No other status can be reached from here.</summary>
    [HttpPost("workitems/{id}/queue")]
    public async Task<IActionResult> QueueWorkItem(string id)
    {
        var (actor, error) = await ControlActorAsync(id, ActorAction.ControlRuns, proposer => RequestControlAsync(proposer, id, RequestPayloads.ControlRunActions.Queue));
        if (actor is null)
            return error!;

        try
        {
            return await _workItems.MoveAsync(actor, id, RemoteWorkItemStatus.WorkQueue)
                ? Ok()
                : BadRequest(new { error = "Transition not allowed" });
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    /// <summary>
    /// Place an item above or below another, as the operator's drop on the board does. Within the item's current status only:
    /// the route has no target status, so it never transitions.
    /// </summary>
    [HttpPost("workitems/{id}/reorder")]
    public async Task<IActionResult> ReorderWorkItem(string id, [FromBody] AgentWorkItemReorderRequest request)
    {
        var (decision, unreachable) = await DecideAsync(ActorAction.ControlRuns, id);
        if (decision is null)
            return unreachable!;
        if (decision.Kind is ActorDecisionKind.Refuse or ActorDecisionKind.NotAnActor)
            return (await ControlActorAsync(decision, null)).Error!;

        // The neighbours fix where the item lands, so the actor's scope must cover them too, or the reorder is asked for.
        foreach (var neighbour in new[] { request.AboveId, request.BelowId })
        {
            if (string.IsNullOrEmpty(neighbour)) continue;
            var (neighbourDecision, neighbourUnreachable) = await DecideAsync(ActorAction.ControlRuns, neighbour);
            if (neighbourDecision is null)
                return neighbourUnreachable!;
            if (neighbourDecision is { Kind: ActorDecisionKind.Refuse, StatusCode: StatusCodes.Status404NotFound })
                continue;
            if (neighbourDecision.Kind is ActorDecisionKind.Refuse or ActorDecisionKind.NotAnActor)
                return (await ControlActorAsync(neighbourDecision, null)).Error!;
            if (neighbourDecision.Kind == ActorDecisionKind.Request && decision.Kind == ActorDecisionKind.Act)
                decision = decision with { Kind = ActorDecisionKind.Request };
        }

        var (actor, error) = await ControlActorAsync(decision, proposer => RequestControlAsync(
            proposer, id, RequestPayloads.ControlRunActions.Reorder, aboveId: request.AboveId, belowId: request.BelowId));
        if (actor is null)
            return error!;

        try
        {
            return await _workItems.ReorderAsync(actor, id, request.AboveId, request.BelowId) switch
            {
                ReorderOutcome.NotFound => NotFound(),
                ReorderOutcome.InvalidNeighbour => BadRequest(new { error = "aboveId or belowId must name another work item." }),
                ReorderOutcome.TransitionRefused => BadRequest(new { error = "Transition not allowed" }),
                _ => await _workItems.GetWorkItemAsync(id) is { } moved ? Ok(moved) : NotFound(),
            };
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    /// <summary>Pause the item's current run, as the operator's Pause does. The run's events say who.</summary>
    [HttpPost("workitems/{id}/runs/pause")]
    public Task<IActionResult> PauseRun(string id, [FromBody] AgentRunRequest request, [FromServices] IRunControl runControl)
        => ControlRunAsync(id, RequestPayloads.ControlRunActions.Pause, request, (actor, runId) => runControl.PauseAsync(actor, id, runId));

    /// <summary>Resume the item's paused run, as the operator's Resume does. The run's events say who.</summary>
    [HttpPost("workitems/{id}/runs/resume")]
    public Task<IActionResult> ResumeRun(string id, [FromBody] AgentRunRequest request, [FromServices] IRunControl runControl)
        => ControlRunAsync(id, RequestPayloads.ControlRunActions.Resume, request, (actor, runId) => runControl.ResumeAsync(actor, id, runId));

    /// <summary>
    /// Stop the item's current run the way the operator's Abandon does: the item goes back to Backlog (in its history under the
    /// grant's name) and the run ends but is kept. The worktree, local branch and AI session data are removed unless the run is
    /// pinned; the remote branch and any pull request stay.
    /// </summary>
    [HttpPost("workitems/{id}/runs/stop")]
    public Task<IActionResult> StopRun(string id, [FromBody] AgentRunRequest request, [FromServices] IRunControl runControl)
        => ControlRunAsync(id, RequestPayloads.ControlRunActions.Stop, request, (actor, runId) => runControl.StopAsync(actor, id, runId));

    /// <summary>Apply <paramref name="act"/> to the run the request names, and return the item read back.</summary>
    private async Task<IActionResult> ControlRunAsync(string id, string action, AgentRunRequest? request, Func<WorkItemActor, Guid, Task<RunControlOutcome>> act)
    {
        var (actor, error) = await ControlActorAsync(id, ActorAction.ControlRuns, proposer => request?.RunId is not { } asked || asked == Guid.Empty
            ? Task.FromResult<IActionResult>(BadRequest(new { error = "The request must name the run (runId)." }))
            : RequestControlAsync(proposer, id, action, runId: asked));
        if (actor is null)
            return error!;
        if (request?.RunId is not { } runId || runId == Guid.Empty)
            return BadRequest(new { error = "The request must name the run (runId)." });

        try
        {
            if ((await act(actor, runId)).ToRefusal() is { } refusal)
                return refusal;
            return await _workItems.GetWorkItemAsync(id) is { } item ? Ok(item) : NotFound();
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    [HttpPost("workitems/{id}/human-feedback/input")]
    public async Task<IActionResult> HumanFeedbackInput(string id, [FromBody] HumanFeedbackInputRequest request)
    {
        if (await DecideOpenPrAsync(id, request.RunId, LoopOutputs.OnSuccess, request.Input) is { } openPr)
            return openPr;
        var (actor, error) = await AnswerActorAsync(id, proposer => AnswerAsRequestAsync(id, request.RunId, "OnSuccess", request.Input, request.Rationale, proposer));
        if (actor is null)
            return error!;
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        return await RunControlHttpResult.AnswerAsync(request.RunId,
            runId => _workItems.SubmitHumanFeedbackInputAsync(id, runId, request.Input ?? string.Empty, actor));
    }

    [HttpPost("workitems/{id}/human-feedback/respond")]
    public async Task<IActionResult> HumanFeedbackRespond(string id, [FromBody] HumanFeedbackInputRequest request)
    {
        var (actor, error) = await AnswerActorAsync(id, proposer => AnswerAsRequestAsync(id, request.RunId, "Respond", request.Input, request.Rationale, proposer));
        if (actor is null)
            return error!;
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        return await RunControlHttpResult.AnswerAsync(request.RunId,
            runId => _workItems.SubmitHumanFeedbackRespondAsync(id, runId, request.Input ?? string.Empty, actor));
    }

    [HttpPost("workitems/{id}/human-feedback/reject")]
    public async Task<IActionResult> HumanFeedbackReject(string id, [FromBody] HumanFeedbackRejectRequest request)
    {
        if (await DecideOpenPrAsync(id, request.RunId, LoopOutputs.OnFailure, request.Input) is { } openPr)
            return openPr;
        var (actor, error) = await AnswerActorAsync(id, proposer => AnswerAsRequestAsync(id, request.RunId, "OnFailure", request.Input, request.Rationale, proposer));
        if (actor is null)
            return error!;

        return await RunControlHttpResult.AnswerAsync(request.RunId,
            runId => _workItems.RejectHumanFeedbackAsync(id, runId, request.Input, actor));
    }

    [HttpPost("workitems/{id}/human-feedback/edge")]
    public async Task<IActionResult> HumanFeedbackEdge(string id, [FromBody] HumanFeedbackEdgeRequest request)
    {
        if (request.Name is LoopOutputs.OnSuccess or LoopOutputs.OnFailure
            && await DecideOpenPrAsync(id, request.RunId, request.Name, request.Input) is { } openPr)
            return openPr;
        var (actor, error) = await AnswerActorAsync(id, proposer => AnswerAsRequestAsync(id, request.RunId, request.Name ?? string.Empty, request.Input, request.Rationale, proposer));
        if (actor is null)
            return error!;
        if (!ModelState.IsValid)
            return BadRequest(ModelState);
        if (string.IsNullOrWhiteSpace(request.Name))
            return BadRequest(new { error = "Edge name is required" });

        return await RunControlHttpResult.AnswerAsync(request.RunId,
            runId => _workItems.SubmitHumanFeedbackEdgeAsync(id, runId, request.Name, request.Input ?? string.Empty, actor));
    }

    /// <summary>
    /// A run parked on its ask to open the pull request has the request the Action tab decides, and an answer to it is a decision on
    /// that request (ADR-0048, amended). Sending it back (OnFailure) is an answer to the run, governed by Manage runs; approving it opens
    /// a pull request, so the item's Open PR permission applies too, as for a merge. Null when the run has no such request or the
    /// answer is one the caller makes as a request: the human-feedback routes go on as for any other answer.
    /// </summary>
    private async Task<IActionResult?> DecideOpenPrAsync(string id, Guid? runId, string output, string? input)
    {
        if (runId is not { } run || run == Guid.Empty)
            return null;
        if (HttpContext.RequestServices?.GetService<IRequestService>() is not { } requests
            || await requests.PendingOpenPrAsync(id, run, HttpContext.RequestAborted) is not { } pending)
            return null;

        var approve = output == LoopOutputs.OnSuccess;
        // A no leaves the PR node through on_rejected; with that unwired the run would park at a dead end, so the request is left pending.
        if (!approve && await _runs.GetByIdAsync(run) is { } parked && await ParkedNode.NotConnectedReasonAsync(_runs, parked, output) is { } notWired)
            return Conflict(new { error = notWired });
        var (decision, unreachable) = await DecideAsync(approve ? ActorAction.OpenPr : ActorAction.AnswerRun, id);
        if (decision is null)
            return unreachable;
        switch (decision)
        {
            case { Kind: ActorDecisionKind.Refuse }:
                return StatusCode(decision.StatusCode, new { error = decision.Error });
            case { Kind: ActorDecisionKind.Request } when approve:
                // The pending request is the one a person decides, so approving it asks nothing new.
                return StatusCode(StatusCodes.Status202Accepted, new
                {
                    requestId = pending.Id,
                    kind = pending.Kind,
                    workItemId = pending.WorkItemId,
                    state = pending.State,
                    note = "nothing was done: the run's own request to open the pull request is waiting for a person to approve or reject it. It is the run's, so you cannot withdraw it.",
                });
            case { Kind: ActorDecisionKind.Act, Actor: { } actor }:
                var decided = approve
                    ? await requests.ApproveAsync(pending.Id, actor, input, HttpContext.RequestAborted)
                    : await requests.RejectAsync(pending.Id, input, actor, HttpContext.RequestAborted);
                return decided.Outcome switch
                {
                    RequestDecisionOutcome.Approved or RequestDecisionOutcome.Rejected => Ok(),
                    RequestDecisionOutcome.StillPending => StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = decided.Error }),
                    _ => Conflict(new { error = decided.Error ?? "The request is no longer waiting for an answer." }),
                };
            default:
                // A send back that needs a person's approval is the answer request of the routes; a run or another caller is not an actor here.
                return null;
        }
    }

    /// <summary>An answer that needs a person's approval is the human input request a person decides, along the output the route stands for.</summary>
    private Task<IActionResult> AnswerAsRequestAsync(string id, Guid? runId, string output, string? input, string? rationale, AgentRequester proposer)
    {
        if (runId is not { } run || run == Guid.Empty)
            return Task.FromResult<IActionResult>(BadRequest(new { error = "The answer must name the run it answers (runId)." }));
        var text = AppDbContext.WithoutNul(input ?? string.Empty);
        return AskHumanInputAsync(id, run, output, text, RationaleOf(rationale), proposer,
            HttpContext.RequestServices.GetRequiredService<IHumanInputRequestService>(), HttpContext.RequestAborted);
    }


    /// <summary>The reason an agent gave for its answer, or a plain note when it gave none.</summary>
    private static string RationaleOf(string? rationale)
        => AppDbContext.WithoutNul(rationale ?? string.Empty).Trim() is { Length: > 0 } given
            ? given
            : "Answered with the human feedback tools while answers need a person's approval.";

    // -- Loop Editor context (ADR-0011) ----------------------------------------
    //
    // The browser stashes the loop currently open in the Loop Editor into a
    // per-session scratchpad on every chat message; the agent reads it here and
    // pushes a full-document replacement back to the open editor. Both are scoped
    // to the chat session its token names. The agent is never
    // given a persist tool — update_current_loop mutates transient client state
    // only; the sole write to a LoopTemplateVersion stays the editor's human Save.

    // The authoring guide is static text, so it is served without a chat session:
    // it describes the loop template model itself, not the loop anyone has open. The
    // chat pushes it once per agent session and this endpoint is how the agent gets
    // it back for the rest of that session (#27).
    [HttpGet("loop-authoring-guide")]
    public IActionResult GetLoopAuthoringGuide()
        => Content(LoopAuthoringGuide.Text, "text/plain");

    [HttpGet("current-loop")]
    public async Task<IActionResult> GetCurrentLoop()
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error != null) return error;

        var document = _loopScratchpad.Get(chatSessionId);
        // No document stashed this turn means the Loop Editor is not open. Report it
        // as data (not an error) so the tool surfaces a clean "no loop open" notice.
        if (string.IsNullOrWhiteSpace(document))
            return Ok(new { loopEditorOpen = false });

        return Content(document, "application/json");
    }

    [HttpPut("current-loop")]
    public async Task<IActionResult> UpdateCurrentLoop([FromBody] AgentLoopUpdateRequest? request)
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error != null) return error;
        if (request == null || string.IsNullOrWhiteSpace(request.Document))
            return BadRequest(new { error = "document is required — pass a complete ild-loop-template/v2 document." });
        if (request.Document.Length > LoopTemplateRequestService.MaxLoopDocumentChars)
            return BadRequest(new { error = $"document is too large ({request.Document.Length} chars); the limit is {LoopTemplateRequestService.MaxLoopDocumentChars}." });

        // Retrofit (ADR-0011): the server now validates the full replacement itself
        // (reject-on-invalid) and returns the same synchronous ack as the scoped
        // edits. A valid document is stashed and pushed to the canvas; a rejected one
        // leaves both untouched and the agent is told now, not next turn.
        var result = LoopDocumentEditor.ReplaceDocument(request.Document);
        return await ApplyEditAsync(chatSessionId, result);
    }

    [HttpGet("current-loop/file")]
    public async Task<IActionResult> GetLoopFile()
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error != null) return error;

        var document = _loopScratchpad.Get(chatSessionId);
        if (string.IsNullOrWhiteSpace(document))
            return Ok(new { loopEditorOpen = false });

        return Content(document, "application/json");
    }

    [HttpPost("current-loop/file/edit")]
    public async Task<IActionResult> EditLoopFile([FromBody] AgentLoopFileEditRequest? request)
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error != null) return error;
        if (request == null || string.IsNullOrEmpty(request.OldString))
            return BadRequest(new { error = "old_string is required." });

        var notOpen = RequireOpenLoop(chatSessionId, out var document);
        if (notOpen != null) return notOpen;

        var result = LoopDocumentEditor.EditFile(document, request.OldString, request.NewString ?? string.Empty);
        return await ApplyEditAsync(chatSessionId, result);
    }

    [HttpGet("current-loop/nodes/{nodeId}")]
    public async Task<IActionResult> GetLoopNode(string nodeId)
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error != null) return error;

        var document = _loopScratchpad.Get(chatSessionId);
        if (string.IsNullOrWhiteSpace(document))
            return Ok(new { loopEditorOpen = false });

        var (found, nodeJson, nodeError) = LoopDocumentEditor.GetNode(document, nodeId);
        if (!found)
            return NotFound(new { error = nodeError });
        return Content(nodeJson!, "application/json");
    }

    [HttpPost("current-loop/nodes/{nodeId}/edit-field")]
    public async Task<IActionResult> EditLoopNodeField(string nodeId, [FromBody] AgentLoopNodeFieldEditRequest? request)
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error != null) return error;
        if (request == null || string.IsNullOrWhiteSpace(request.Field))
            return BadRequest(new { error = LoopDocumentEditor.FieldRequired });

        var notOpen = RequireOpenLoop(chatSessionId, out var document);
        if (notOpen != null) return notOpen;

        var result = LoopDocumentEditor.EditNodeField(
            document, nodeId, request.Field, request.OldString ?? string.Empty, request.NewString ?? string.Empty);
        return await ApplyEditAsync(chatSessionId, result);
    }

    [HttpPost("current-loop/nodes/{nodeId}/set-field")]
    public async Task<IActionResult> SetLoopNodeField(string nodeId, [FromBody] AgentLoopNodeFieldSetRequest? request)
    {
        var (chatSessionId, error) = await ResolveChatSessionAsync();
        if (error != null) return error;
        if (request == null || string.IsNullOrWhiteSpace(request.Field))
            return BadRequest(new { error = LoopDocumentEditor.FieldRequired });

        var notOpen = RequireOpenLoop(chatSessionId, out var document);
        if (notOpen != null) return notOpen;

        var result = LoopDocumentEditor.SetNodeField(document, nodeId, request.Field, request.Value ?? string.Empty);
        return await ApplyEditAsync(chatSessionId, result);
    }

    /// <summary>
    /// The scoped edits act on the document the browser stashed this turn. When no
    /// loop is open there is nothing to edit — reported as a clean <c>applied:false</c>
    /// ack (not an HTTP error) so the agent gets the same structured shape it gets for
    /// a bad match or a validation failure. Returns null (and the document) when a
    /// loop is open.
    /// </summary>
    private IActionResult? RequireOpenLoop(Guid chatSessionId, out string document)
    {
        document = _loopScratchpad.Get(chatSessionId) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(document))
            return null;

        return Ok(new
        {
            applied = false,
            matchCount = 0,
            validationErrors = Array.Empty<string>(),
            error = "No loop is open in the Loop Editor, so there is nothing to edit.",
        });
    }

    /// <summary>
    /// Turn a <see cref="LoopEditResult"/> into the synchronous ack every loop edit
    /// surface returns, and — only when the edit applied — stash the new document in
    /// the scratchpad and push it to the open canvas via the same
    /// <c>LoopUpdateRequested</c> path a full replacement uses. A rejected edit (bad
    /// match or failed validation) leaves both the scratchpad and the canvas exactly
    /// as they were, but the agent is told now rather than next turn (ADR-0011).
    /// </summary>
    private async Task<IActionResult> ApplyEditAsync(Guid chatSessionId, LoopEditResult result)
    {
        if (result is { Applied: true, Document: not null })
        {
            if (result.Document.Length > LoopTemplateRequestService.MaxLoopDocumentChars)
                return Ok(new
                {
                    applied = false,
                    matchCount = result.MatchCount,
                    validationErrors = Array.Empty<string>(),
                    error = $"The edited document is too large ({result.Document.Length} chars); the limit is {LoopTemplateRequestService.MaxLoopDocumentChars}.",
                    summary = (string?)null,
                });

            _loopScratchpad.Set(chatSessionId, result.Document);
            await _chatNotifier.LoopUpdateRequestedAsync(chatSessionId, result.Document);
        }

        return Ok(new
        {
            applied = result.Applied,
            matchCount = result.MatchCount,
            validationErrors = result.ValidationErrors,
            error = result.Error,
            summary = result.Summary,
        });
    }

    /// <summary>
    /// Resolve the caller's chat session for the loop-editor endpoints: the
    /// caller's token must be a chat's AND name a chat session that still
    /// exists. This is the loop-tool equivalent of
    /// <see cref="IAgentSessionResolver.Owns"/> — the MCP server is scoped to one session, so a
    /// token naming no session is not the caller's to act on (403).
    /// </summary>
    private async Task<(Guid ChatSessionId, IActionResult? Error)> ResolveChatSessionAsync()
    {
        if (Caller.ChatSessionId is not { } chatSessionId)
            return (Guid.Empty, BadRequest(new { error = "A chat-session id is required. Only an agent launched for a chat has one." }));

        if (!await _sessions.ChatSessionExistsAsync(chatSessionId))
            return (Guid.Empty, StatusCode(403, new { error = "Unknown or inactive chat session." }));

        return (chatSessionId, null);
    }

    [HttpPost("workitems")]
    public async Task<IActionResult> CreateWorkItem([FromBody] AgentWorkItemCreateRequest request, [FromServices] IRequestAsker requests)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        // Read from the actor's row on every call, so a change holds at once, also for a turn already running.
        var decision = await _actors.DecideAsync(Caller, ActorAction.CreateWorkItem);
        if (decision.Kind == ActorDecisionKind.Refuse)
            return StatusCode(decision.StatusCode, new { error = decision.Error });

        // We require a real repository here. The WorkItem entity has a
        // [Required] FK to Repository, so passing null/empty would surface
        // as a "FOREIGN KEY constraint failed" database error to the agent.
        // Convert that into a clean 400 instead.
        if (!Guid.TryParse(request.RepositoryId, out var repositoryId))
            return BadRequest(new { error = "repositoryId is required. Call list_repositories first to obtain a valid id." });
        var repoExists = await _db.Repositories.AsNoTracking().AnyAsync(r => r.Id == repositoryId);
        if (!repoExists)
            return BadRequest(new { error = $"Repository not found: {repositoryId}" });

        // A custom branch name is used verbatim as a branch and a worktree
        // directory, so an illegal one is refused rather than mangled. The base
        // branch is a ref too; whether it exists on origin is settled at run start.
        if (BranchNameRules.ValidateOverrides(request.BranchNameOverride, request.BaseBranchOverride, request.UseExistingBranch) is { } branchError)
            return BadRequest(new { error = branchError });
        var branchNameOverride = BranchNameRules.Normalize(request.BranchNameOverride);
        var baseBranchOverride = BranchNameRules.Normalize(request.BaseBranchOverride);

        // Legacy `loopTemplateId` (if any) is ignored — template is now
        // resolved from tags at run start (PRD §3.7).

        // The originating run or chat is the caller's own, from its token. A body that names another run is refused.
        var createdByLoopRunId = Caller.RunId;
        if (Guid.TryParse(request.CreatedByLoopRunId, out var bodyRun) && bodyRun != createdByLoopRunId)
            return StatusCode(403, new { error = "createdByLoopRunId is not the calling run." });

        // A standalone Chat Session (ADR-0010) stamps through its own token.
        // It is never both: a token is for a run or a chat.
        var createdByChatSessionId = Caller.ChatSessionId;
        var createdByExternalGrantId = Caller.GrantId;

        // Validate dependencies up-front so we don't half-create.
        var dependencyIds = new List<string>();
        if (request.Dependencies is { Count: > 0 })
        {
            foreach (var raw in request.Dependencies)
            {
                var dep = raw.Trim();
                if (dep.Length == 0)
                    return BadRequest(new { error = "Dependency id cannot be empty" });
                var exists = await _workItems.GetWorkItemAsync(dep) != null;
                if (!exists)
                    return BadRequest(new { error = $"Dependency not found: {dep}" });
                dependencyIds.Add(dep);
            }
        }

        if (decision.Kind == ActorDecisionKind.Request || (decision.Kind == ActorDecisionKind.NotAnActor && await RunAsksBeforeCreatingAsync()))
        {
            var (proposer, sessionError) = await ResolveRequestingSessionAsync();
            if (sessionError is not null)
                return sessionError;
            var asked = await requests.AskAsync(
                RequestKinds.CreateWorkItem, null, RequestTargets.CreateWorkItem(Guid.NewGuid()),
                new RequestPayloads.CreateWorkItem(
                    request.Title, request.Description ?? string.Empty, repositoryId, request.Tags, dependencyIds,
                    branchNameOverride, baseBranchOverride, request.UseExistingBranch == true, request.IssueUrl).ToJson(), snapshot: null,
                proposer!, HttpContext.RequestAborted);
            return asked.Request is { } stored
                ? StatusCode(StatusCodes.Status202Accepted, new
                {
                    requestId = stored.Id,
                    state = stored.State,
                    note = "request created: no work item was created, a person approves or rejects it.",
                })
                : StatusCode(StatusCodes.Status429TooManyRequests, new { error = $"{Data.Entities.Request.MaxWorkItemRequests} requests are already waiting for a person; wait for them to be decided." });
        }

        if (await _sessions.ActorAsync(Caller) is not { } actor)
            return Unauthorized();

        string id;
        try
        {
            id = await _workItems.CreateWorkItemAsync(
                actor,
                request.Title,
                request.Description ?? string.Empty,
                repositoryId,
                createdByLoopRunId,
                forceBacklog: true,
                tags: request.Tags,
                createdByChatSessionId: createdByChatSessionId,
                createdByExternalGrantId: createdByExternalGrantId,
                branchNameOverride: branchNameOverride,
                baseBranchOverride: baseBranchOverride,
                useExistingBranch: request.UseExistingBranch == true,
                issueUrl: request.IssueUrl);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        foreach (var dep in dependencyIds)
        {
            try { await _workItems.AddDependencyAsync(actor, id, dep); }
            catch (InvalidOperationException ex) { return BadRequest(new { error = ex.Message }); }
        }

        var created = await _workItems.GetWorkItemAsync(id);
        return CreatedAtAction(nameof(GetWorkItem), new { id }, new
        {
            id,
            status = created?.Status.ToString(),
            createdByLoopRunId = created?.CreatedByLoopRunId,
            createdByChatSessionId = created?.CreatedByChatSessionId,
            createdByExternalGrantId = created?.CreatedByExternalGrantId,
            issueUrl = created?.IssueUrl,
        });
    }

    [HttpPut("workitems/{id}")]
    public async Task<IActionResult> UpdateWorkItem(
        string id, [FromBody] AgentWorkItemUpdateRequest request, [FromServices] IWorkItemEditRequestService requests,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var wi = await _workItems.GetWorkItemAsync(id);
        if (wi == null) return NotFound();

        if (BranchNameRules.ValidateOverrides(
                request.BranchNameOverride, request.BaseBranchOverride, request.UseExistingBranch, wi.BranchNameOverride) is { } branchError)
            return BadRequest(new { error = branchError });

        // A chat or a grant follows its actor permissions and scope (ADR-0051); a run edits what it created unless its own item asks
        // first (createWorkItems), and asks for anything else.
        var decision = await _actors.DecideAsync(Caller, ActorAction.Edit, wi);
        if (decision.Kind == ActorDecisionKind.Refuse)
            return StatusCode(decision.StatusCode, new { error = decision.Error });
        if (await EditAsksAsync(decision, wi))
            return await AskForEditAsync(wi, request, requests, cancellationToken);

        if (await _sessions.ActorAsync(Caller) is not { } actor)
            return Unauthorized();
        bool ok;
        try
        {
            ok = await _workItems.UpdateAsync(
                actor, id, request.Title ?? wi.Title, request.Description ?? wi.Description ?? string.Empty, request.Tags,
                branchNameOverride: request.BranchNameOverride,
                baseBranchOverride: request.BaseBranchOverride,
                useExistingBranch: request.UseExistingBranch,
                issueUrl: request.IssueUrl);
        }
        catch (IssueLinkRefusedException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        if (!ok)
            return StatusCode(503, new { error = "Work item update failed." });

        var updated = await _workItems.GetWorkItemAsync(id);
        return Ok(new
        {
            id,
            title = updated?.Title,
            description = updated?.Description,
            status = updated?.Status.ToString(),
            branchNameOverride = updated?.BranchNameOverride,
            baseBranchOverride = updated?.BaseBranchOverride,
            useExistingBranch = updated?.UseExistingBranch,
            issueUrl = updated?.IssueUrl,
        });
    }

    /// <summary>A chat or a grant asks when its decision says so; a run changes at once only an item it created, and asks first when its own item says so.</summary>
    private async Task<bool> EditAsksAsync(ActorDecision decision, WorkItemView workItem)
        => decision.Kind == ActorDecisionKind.NotAnActor
            ? !_sessions.Owns(Caller, workItem) || await RunAsksBeforeCreatingAsync()
            : decision.Kind == ActorDecisionKind.Request;

    /// <summary>Whether the work item the calling run works on has Create follow-up work items on Ask, so the run asks to create and to edit what it created. A run or item that cannot be loaded asks.</summary>
    private async Task<bool> RunAsksBeforeCreatingAsync()
    {
        if (Caller.RunId is not { } runId) return false;
        if (await _runs.GetByIdAsync(runId) is not { } run || await _workItems.GetWorkItemAsync(run.WorkItemId) is not { } own)
            return true;
        return (own.Permissions ?? RemoteWorkItemPermissions.ReadAsDefaults()).CreateWorkItems == RemoteWorkItemPermissionState.Ask;
    }

    /// <summary>Turns a full update into a request for just what it would change.</summary>
    private async Task<IActionResult> AskForEditAsync(
        WorkItemView workItem, AgentWorkItemUpdateRequest update, IWorkItemEditRequestService requests, CancellationToken cancellationToken)
    {
        static string? Changed(string? now, string? wanted) => wanted is null || (now ?? string.Empty) == wanted ? null : wanted;

        var edit = new AgentWorkItemEditRequest
        {
            Title = Changed(workItem.Title, update.Title),
            Description = Changed(workItem.Description, update.Description),
            Tags = update.Tags is { } tags && !tags.SequenceEqual(workItem.Tags) ? tags : null,
            BranchNameOverride = update.BranchNameOverride is null ? null : Changed(workItem.BranchNameOverride, update.BranchNameOverride),
            BaseBranchOverride = update.BaseBranchOverride is null ? null : Changed(workItem.BaseBranchOverride, update.BaseBranchOverride),
            UseExistingBranch = update.UseExistingBranch is { } existing && existing != workItem.UseExistingBranch ? existing : null,
            IssueUrl = update.IssueUrl is null ? null : Changed(workItem.IssueUrl, update.IssueUrl),
            Rationale = update.Rationale,
        };
        if (edit is { Title: null, Description: null, Tags: null, BranchNameOverride: null, BaseBranchOverride: null, UseExistingBranch: null, IssueUrl: null })
            return Ok(new { id = workItem.Id, note = "nothing to change: the work item already has these values." });
        return await AskForEditAsync(workItem.Id, edit, requests, cancellationToken);
    }

    /// <summary>Stores the edit as a request a person decides, and answers that it is waiting.</summary>
    private async Task<IActionResult> AskForEditAsync(
        string workItemId, AgentWorkItemEditRequest edit, IWorkItemEditRequestService requests, CancellationToken cancellationToken)
    {
        var (proposer, sessionError) = await ResolveRequestingSessionAsync();
        if (sessionError is not null)
            return sessionError;

        WorkItemEditRequestResult result;
        try
        {
            result = await requests.AskAsync(workItemId, edit, proposer!, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }

        return result.Outcome switch
        {
            WorkItemEditRequestOutcome.Created => StatusCode(StatusCodes.Status202Accepted, CreatedRequest(result.Request!)),
            WorkItemEditRequestOutcome.NotFound => NotFound(),
            WorkItemEditRequestOutcome.TooManyPending => Conflict(new { error = result.Error }),
            _ => BadRequest(new { error = result.Error }),
        };
    }

    [HttpDelete("workitems/{id}")]
    public async Task<IActionResult> DeleteWorkItem(string id)
    {
        var wi = await _workItems.GetWorkItemAsync(id);
        if (wi == null) return NotFound();
        if (!_sessions.Owns(Caller, wi))
            return StatusCode(403, new { error = "You can only delete work items your own session created." });
        if (await RefuseActThatCannotBeAskedForAsync(wi, "deleting a work item") is { } refused)
            return refused;

        if (await _sessions.ActorAsync(Caller) is not { } actor)
            return Unauthorized();
        var ok = await _workItems.DeleteAsync(actor, id);
        if (!ok) return NotFound();
        return NoContent();
    }

    // -- Dependencies -------------------------------------------------------------
    //
    // The edge belongs to the dependent item (the one in the route), so that is the item the change is decided for. The other item is only
    // pointed at. Like an edit, the change is made at once or becomes an edit request, as the caller's permissions say.

    [HttpPost("workitems/{id}/dependencies")]
    public Task<IActionResult> AddWorkItemDependency(
        string id, [FromBody] AgentWorkItemDependencyRequest request, [FromServices] IWorkItemEditRequestService requests, CancellationToken cancellationToken)
        => ChangeWorkItemDependencyAsync(id, request.DependsOnWorkItemId, adding: true, requests, cancellationToken);

    [HttpDelete("workitems/{id}/dependencies/{dependsOnId}")]
    public Task<IActionResult> RemoveWorkItemDependency(
        string id, string dependsOnId, [FromServices] IWorkItemEditRequestService requests, CancellationToken cancellationToken)
        => ChangeWorkItemDependencyAsync(id, dependsOnId, adding: false, requests, cancellationToken);

    private async Task<IActionResult> ChangeWorkItemDependencyAsync(
        string id, string? rawDependsOn, bool adding, IWorkItemEditRequestService requests, CancellationToken cancellationToken)
    {
        try
        {
            var wi = await _workItems.GetWorkItemAsync(id);
            if (wi == null) return NotFound();

            var decision = await _actors.DecideAsync(Caller, ActorAction.Edit, wi);
            if (decision.Kind == ActorDecisionKind.Refuse)
                return StatusCode(decision.StatusCode, new { error = decision.Error });
            var asks = await EditAsksAsync(decision, wi);

            var dependsOn = rawDependsOn?.Trim() ?? string.Empty;
            if (dependsOn.Length == 0)
                return BadRequest(new { error = "dependsOnWorkItemId is required." });
            if (dependsOn == id)
                return BadRequest(new { error = "A work item cannot depend on itself." });
            if (await _workItems.GetWorkItemAsync(dependsOn) == null)
                return BadRequest(new { error = $"Dependency not found: {dependsOn}" });

            var before = await _workItems.GetDependenciesAsync(id);
            if (before.Any(d => d.Id == dependsOn) == adding)
            {
                var unchanged = adding
                    ? $"Nothing changed: work item {id} already depends on {dependsOn}."
                    : $"Nothing changed: work item {id} does not depend on {dependsOn}.";
                return Ok(DependencyChange(id, dependsOn, changed: false, unchanged, before));
            }

            if (asks)
                return await AskForEditAsync(id, new AgentWorkItemEditRequest
                {
                    AddDependencies = adding ? [dependsOn] : null,
                    RemoveDependencies = adding ? null : [dependsOn],
                }, requests, cancellationToken);

            if (await _sessions.ActorAsync(Caller) is not { } actor)
                return Unauthorized();
            bool ok;
            try
            {
                ok = adding
                    ? await _workItems.AddDependencyAsync(actor, id, dependsOn)
                    : await _workItems.RemoveDependencyAsync(actor, id, dependsOn);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { error = ex.Message });
            }
            if (!ok)
                return StatusCode(503, new { error = "Work item dependency change failed." });

            var message = adding
                ? $"Work item {id} now depends on {dependsOn}."
                : $"Work item {id} no longer depends on {dependsOn}.";
            return Ok(DependencyChange(id, dependsOn, changed: true, message, await _workItems.GetDependenciesAsync(id)));
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    /// <summary>An act on an item the caller created that has no request to ask for it: refused when Edit work items is off, when the actor asks first, and when a run's own item says its follow-up items ask.</summary>
    private async Task<IActionResult?> RefuseActThatCannotBeAskedForAsync(WorkItemView workItem, string what)
    {
        var decision = await _actors.DecideAsync(Caller, ActorAction.Edit, workItem);
        if (decision.Kind == ActorDecisionKind.NotAnActor && await RunAsksBeforeCreatingAsync())
            return StatusCode(403, new { error = $"This run's work item asks before it creates follow-up work items, and {what} cannot be asked for." });
        return decision.Kind switch
        {
            ActorDecisionKind.Refuse => StatusCode(decision.StatusCode, new { error = decision.Error }),
            ActorDecisionKind.Request => StatusCode(403, new { error = $"This actor asks before it edits work items, and {what} cannot be asked for." }),
            _ => null,
        };
    }

    private static object DependencyChange(
        string id, string dependsOn, bool changed, string message, IReadOnlyList<WorkItemView> dependencies) => new
    {
        workItemId = id,
        dependsOnWorkItemId = dependsOn,
        changed,
        message,
        dependencies = dependencies.Select(d => new { id = d.Id, title = d.Title, status = d.Status.ToString() }),
    };

    private static object CreatedRequest(Data.Entities.Request created) => new
    {
        requestId = created.Id,
        kind = created.Kind,
        workItemId = created.WorkItemId,
        state = created.State,
        note = "request created: nothing changed yet, a person approves or rejects it.",
    };

    // -- Global variables (ADR-0027, ADR-0048, ADR-0051) -----------------------
    //
    // Agents read the global variables and ask for a whole new value for one. It is always a request a person approves or rejects on
    // RequestsController, from a run, a chat or a grant, whatever the actor's switches say.

    [HttpGet("global-variables")]
    public async Task<IActionResult> ListGlobalVariables(
        [FromServices] IGlobalVariableStore globals, CancellationToken cancellationToken)
        => Ok((await globals.GetAllAsync(cancellationToken)).Select(v => new
        {
            name = v.Name,
            value = v.Value,
            updatedAt = v.UpdatedAt,
        }));

    [HttpPut("global-variables/{name}")]
    public async Task<IActionResult> SetGlobalVariable(
        string name,
        [FromBody] AgentGlobalVariableRequest request,
        [FromServices] IGlobalVariableRequestService requests,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);
        request.Name = name;

        var (proposer, sessionError) = await ResolveRequestingSessionAsync();
        if (sessionError is not null)
            return sessionError;

        var result = await requests.AskAsync(request, proposer!, cancellationToken);
        return result.Outcome switch
        {
            GlobalVariableRequestOutcome.Created => StatusCode(StatusCodes.Status202Accepted, CreatedRequest(result.Request!)),
            GlobalVariableRequestOutcome.TooManyPending => Conflict(new { error = Data.Entities.Request.MaxWorkItemRequests + " requests are already waiting; wait for them to be decided." }),
            _ => BadRequest(new { error = result.Error }),
        };
    }

    // -- Answering a waiting run (ADR-0030, ADR-0048) ---------------------------
    //
    // The human-feedback routes answer a work item parked at a Human or PR node: under Allow the answer is delivered, under Ask
    // (and always for a run) it is a request a person approves or rejects on RequestsController, and off refuses.

    private async Task<IActionResult> AskHumanInputAsync(
        string id, Guid runId, string output, string text, string rationale, AgentRequester proposer, IHumanInputRequestService requests, CancellationToken cancellationToken)
    {
        var result = await requests.AskAsync(id, runId, output, text, rationale, proposer, cancellationToken);
        return result.Outcome switch
        {
            HumanInputRequestOutcome.Created => StatusCode(StatusCodes.Status202Accepted, CreatedRequest(result.Request!)),
            HumanInputRequestOutcome.NotFound => NotFound(),
            HumanInputRequestOutcome.TooManyPending => Conflict(new { error = Data.Entities.Request.MaxWorkItemRequests + " requests are already waiting; wait for them to be decided." }),
            HumanInputRequestOutcome.NotParked => Conflict(new { error = "This work item is not waiting for human input at a Human or PR node." }),
            HumanInputRequestOutcome.OtherRun => Conflict(new { error = "The run this answer is for is no longer the work item's current run." }),
            _ => BadRequest(new
            {
                error = result.Refusal,
            }),
        };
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
        if (!string.IsNullOrWhiteSpace(workItemId))
        {
            if (await _workItems.GetWorkItemAsync(workItemId) is not { } workItem) return NotFound();
            if (await CallerMayReadAsync(workItemId) is { } unreachable) return unreachable;
            if (workItem.IssueUrl is not { } linked)
                return Conflict(new { error = $"Work item {workItemId} has no linked issue. Pass an issueUrl and a repositoryId to read an issue that is not linked." });
            (repository, url) = (workItem.RepositoryId, linked);
        }
        else
        {
            if (!Guid.TryParse(repositoryId, out var parsed))
                return BadRequest(new { error = "repositoryId is required with an issueUrl: the issue is read through that repository's provider. Call list_repositories to find it." });
            (repository, url) = (parsed, issueUrl!);
        }

        var read = await tracker.GetAsync(repository, url, cancellationToken);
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

        var post = decision.Kind == ActorDecisionKind.NotAnActor ? workItem.Permissions?.IssueComments == RemoteWorkItemPermissionState.Allow : decision.Kind == ActorDecisionKind.Act;
        if (post)
        {
            var posted = await tracker.CommentAsync(workItem.RepositoryId, issueUrl, body, cancellationToken);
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

    private const int MaxIssueCommentLength = 8192;

    private ObjectResult TooManyRequests(string workItemId)
        => StatusCode(StatusCodes.Status429TooManyRequests, new
        {
            error = $"Work item {workItemId} already has {Data.Entities.Request.MaxWorkItemRequests} requests waiting for a person; wait for them to be decided.",
        });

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
            RequestDecisionOutcome.CannotWithdraw => Conflict(new { error = result.Error }),
            _ => Conflict(new { error = "Only your own pending request can be withdrawn." }),
        };
    }

    // -- Loop templates (ADR-0028, ADR-0048, ADR-0051) --------------------------
    //
    // Agents ask for a change to a saved template with a whole document, or an Edit List, against its latest version. It is always a
    // request a person saves or rejects on RequestsController (saving from review is a LoopTemplatesController save), whatever the
    // actor's switches say.

    [HttpPut("loop-templates/{nameOrId}")]
    public async Task<IActionResult> ChangeLoopTemplate(
        string nameOrId,
        [FromBody] AgentLoopTemplateRequest request,
        [FromServices] ILoopTemplateRequestService requests,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);
        request.NameOrId = nameOrId;

        var (proposer, sessionError) = await ResolveRequestingSessionAsync();
        if (sessionError is not null)
            return sessionError;
        var result = await requests.AskAsync(request, proposer!, cancellationToken);

        switch (result.Outcome)
        {
            case LoopTemplateRequestOutcome.Created:
                return StatusCode(StatusCodes.Status202Accepted, new
                {
                    requestId = result.Request!.Id,
                    kind = result.Request.Kind,
                    templateId = result.TemplateId,
                    state = result.Request.State,
                    note = "request created: nothing was saved, a person approves or rejects it.",
                });
            case LoopTemplateRequestOutcome.TemplateNotFound:
                return NotFound(new { error = result.Error });
            case LoopTemplateRequestOutcome.AmbiguousName:
                return AmbiguousLoopTemplateName(result.Error!, result.Candidates!);
            case LoopTemplateRequestOutcome.NotLatest:
                return Conflict(new { error = result.Error, latestVersion = result.LatestVersion });
            case LoopTemplateRequestOutcome.TooManyPending:
                return Conflict(new { error = result.Error });
            default:
                if (result.EditIndex is { } editIndex)
                    return BadRequest(new { error = result.Error, editIndex });
                if (result.ValidationErrors is { } validationErrors)
                    return BadRequest(new { error = result.Error, validationErrors });
                return BadRequest(new { error = result.Error });
        }
    }

    private AgentCaller Caller => new(
        IsAgent: User.IsInRole(IldAuthentication.AgentRole),
        IsExternalAgent: User.IsInRole(IldAuthentication.ExternalAgentRole),
        SessionSource: User.FindFirstValue(IldAuthentication.SessionSourceClaim),
        SessionId: Guid.TryParse(User.FindFirstValue(IldAuthentication.SessionIdClaim), out var sessionId) ? sessionId : null,
        UserName: User.Identity?.Name);

    private async Task<(AgentRequester? Requester, IActionResult? Error)> ResolveRequestingSessionAsync()
    {
        var resolution = await _sessions.ResolveRequesterAsync(Caller);
        return resolution.Outcome switch
        {
            RequesterOutcome.Resolved => (resolution.Requester, null),
            RequesterOutcome.Unknown => (null, StatusCode(403, new { error = resolution.Error })),
            _ => (null, BadRequest(new { error = resolution.Error })),
        };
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

    private async Task<IActionResult?> CallerMayReadAsync(string workItemId, ActorRead read = ActorRead.Item)
        => await _actors.ReadRefusalAsync(Caller, read, workItemId) is { } refusal
            ? StatusCode(403, new { error = refusal })
            : null;

    private async Task<IActionResult?> CallerMayTouchAsync(string workItemId)
        => await _sessions.ReachRefusalAsync(Caller, workItemId) is { } refusal
            ? StatusCode(403, new { error = refusal })
            : null;

    /// <summary>
    /// Whether the caller may do something to a work item that no request can stand in for, such as start its preview or pull its
    /// branch (ADR-0051): the actor policy decides for a chat or a grant; a run reaches its own item.
    /// </summary>
    private async Task<IActionResult?> CallerMayActAsync(string workItemId, bool takingBackOwnWrite = false)
    {
        var decision = await _actors.DecideDirectAsync(Caller, workItemId, takingBackOwnWrite);
        return decision.Kind switch
        {
            ActorDecisionKind.NotAnActor => await CallerMayTouchAsync(workItemId),
            ActorDecisionKind.Refuse => StatusCode(decision.StatusCode, new { error = decision.Error }),
            _ => null,
        };
    }

    private static ObjectResult WorkItemServerUnreachable(Exception ex)
        => new(new { error = "WorkItemServer unreachable", detail = ex.Message }) { StatusCode = 503 };
}
