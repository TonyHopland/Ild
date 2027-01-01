using ILD.Api.Mcp;
using ILD.Api.Configuration;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

public class AgentController : AgentControllerBase
{
    public AgentController(
        IWorkItemManager workItems,
        ILoopRunStore runs,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
        : base(workItems, runs, sessions, actors)
    {
    }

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
                    "POST workitems (creates into the Backlog), PUT workitems/{id} (edits an item; with the edit work items permission allowed and the item inside your scope the edit is made, otherwise it becomes a request a person decides) and DELETE workitems/{id} (deletes an item this grant created; for any other item it becomes a request a person decides, also with edit work items allowed; optional body {rationale})",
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
                createWorkItem = "POST workitems: title (required, 1-512 chars), description, repositoryId (required; from GET repositories), tags (a list of strings; a tag that is the name of a loop picks that loop, the others are labels), dependencies (work item ids), branchNameOverride, baseBranchOverride, createdByLoopRunId (ignored for a grant).",
                updateWorkItem = "PUT workitems/{id}: title, description, tags (replaces the list, and picks the loop again as in createWorkItem), branchNameOverride, baseBranchOverride.",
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
                "The operator gives you three permissions, each off, ask or allow: create new work items, edit work items and manage runs (queue, start, reorder, pause, resume, stop, answer, merge, comment on the pull request and the issue, pull the branch, the preview and its config), and a scope of own, selected or all work items. Off refuses with 403 and asks for nothing. Changing a global variable or a loop template is always a request, whatever the three say. Pulling the branch and the preview cannot be asked for: they are refused when manage runs is off, and a grant does them only inside its scope. Ask makes your call a request a person decides and answers 202 with { requestId }; follow it with GET requests/{id}. Allow acts at once, except that deleting a work item the grant did not create is always a request. A tool is listed only while its permission is not off. A work item outside your scope is asked for instead of acted on. A change holds from your next call. Your scope also decides what you read beyond the backlog and work items, which every grant reads: another item's conversation, preview, pull request review, CI log and attachments are read for the items you created and the items in your scope, and an item's worktree for the items in your scope when it is selected or all, never when it is own.",
                "Order: priority is the item's place in the board order and the lowest priority runs first; the scheduler starts the top-most Ready item. GET workitems?orderBy=priority returns items in that run order. Queueing keeps an item's place and a new item lands above every other one, so items queued in creation order run newest first; use reorder to set the order.",
                "A grant allowed to manage runs acts on any work item inside its scope, and its starts, queue moves, answers, merges and stops appear in the item's history under this grant's name. A reorder is not a history entry; it is only audited in the grant's activity. A pause or resume is not in the item's history either: it is an event of the run, under the grant's name, and in the grant's activity.",
                "An ILD chat may carry an operator-set override that lets it merge and comment on an item whose own permission says ask, while manage runs is allow and the item is in scope; a grant never does, and nobody but the operator changes it.",
                "Every request is audited under the grant, and each grant has a request budget per minute (429 when it is spent).",
            },
        });
    }

    /// <summary>The operator's texts the MCP server adds to its tool descriptions. Only a person writes them, on <see cref="SettingsController"/>.</summary>
    [HttpGet("instructions")]
    public async Task<IActionResult> GetInstructions([FromServices] IAppSettingStore settings, CancellationToken cancellationToken)
        => Ok(await settings.ReadOperatorInstructionsAsync(cancellationToken));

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
}
