using System.Security.Claims;
using ILD.Api.Authentication;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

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
public abstract class AgentControllerBase : ControllerBase, IAsyncActionFilter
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

    protected readonly IWorkItemManager _workItems;
    protected readonly ILoopRunStore _runs;
    protected readonly IAgentSessionResolver _sessions;
    protected readonly IActorPolicy _actors;

    protected AgentControllerBase(IWorkItemManager workItems, ILoopRunStore runs, IAgentSessionResolver sessions, IActorPolicy actors)
    {
        _workItems = workItems;
        _runs = runs;
        _sessions = sessions;
        _actors = actors;
    }

    protected IActionResult? RefuseNonRun(string action = "add or remove attachments")
        => Caller.RunId is null
            ? StatusCode(403, new { error = $"Only a run agent may {action}; a chat, a grant and a user cannot." })
            : null;

    /// <summary>
    /// Resolve the caller's chat session for the loop-editor endpoints: the
    /// caller's token must be a chat's AND name a chat session that still
    /// exists. This is the loop-tool equivalent of
    /// <see cref="IAgentSessionResolver.Owns"/> — the MCP server is scoped to one session, so a
    /// token naming no session is not the caller's to act on (403).
    /// </summary>
    protected async Task<(Guid ChatSessionId, IActionResult? Error)> ResolveChatSessionAsync()
    {
        if (Caller.ChatSessionId is not { } chatSessionId)
            return (Guid.Empty, BadRequest(new { error = "A chat-session id is required. Only an agent launched for a chat has one." }));

        if (!await _sessions.ChatSessionExistsAsync(chatSessionId))
            return (Guid.Empty, StatusCode(403, new { error = "Unknown or inactive chat session." }));

        return (chatSessionId, null);
    }

    /// <summary>Whether the work item the calling run works on has Create follow-up work items on Ask, so the run asks to create and to edit what it created. A run or item that cannot be loaded asks.</summary>
    protected async Task<bool> RunAsksBeforeCreatingAsync()
    {
        if (Caller.RunId is not { } runId) return false;
        if (await _runs.GetByIdAsync(runId) is not { } run || await _workItems.GetWorkItemAsync(run.WorkItemId) is not { } own)
            return true;
        return (own.Permissions ?? RemoteWorkItemPermissions.ReadAsDefaults()).CreateWorkItems == RemoteWorkItemPermissionState.Ask;
    }

    /// <summary>Adding or removing an attachment on an item the caller created, which no request can ask for: refused when Edit work items is off, when the actor asks first, and when a run's own item says its follow-up items ask.</summary>
    protected async Task<IActionResult?> RefuseActThatCannotBeAskedForAsync(WorkItemView workItem)
    {
        var decision = await _actors.DecideAsync(Caller, ActorAction.Edit, workItem);
        if (decision.Kind == ActorDecisionKind.NotAnActor && await RunAsksBeforeCreatingAsync())
            return StatusCode(403, new { error = $"This run's work item asks before it creates follow-up work items, and adding or removing an attachment cannot be asked for." });
        return decision.Kind switch
        {
            ActorDecisionKind.Refuse => StatusCode(decision.StatusCode, new { error = decision.Error }),
            ActorDecisionKind.Request => StatusCode(403, new { error = $"This actor asks before it edits work items, and adding or removing an attachment cannot be asked for." }),
            _ => null,
        };
    }

    protected static object CreatedRequest(Data.Entities.Request created) => new
    {
        requestId = created.Id,
        kind = created.Kind,
        workItemId = created.WorkItemId,
        state = created.State,
        note = "request created: nothing changed yet, a person approves or rejects it.",
    };

    protected ObjectResult TooManyRequests(string workItemId)
        => StatusCode(StatusCodes.Status429TooManyRequests, new
        {
            error = $"Work item {workItemId} already has {Data.Entities.Request.MaxWorkItemRequests} requests waiting for a person; wait for them to be decided.",
        });

    protected AgentCaller Caller => new(
        IsAgent: User.IsInRole(IldAuthentication.AgentRole),
        IsExternalAgent: User.IsInRole(IldAuthentication.ExternalAgentRole),
        SessionSource: User.FindFirstValue(IldAuthentication.SessionSourceClaim),
        SessionId: Guid.TryParse(User.FindFirstValue(IldAuthentication.SessionIdClaim), out var sessionId) ? sessionId : null,
        UserName: User.Identity?.Name);

    protected async Task<(AgentRequester? Requester, IActionResult? Error)> ResolveRequestingSessionAsync()
    {
        var resolution = await _sessions.ResolveRequesterAsync(Caller);
        return resolution.Outcome switch
        {
            RequesterOutcome.Resolved => (resolution.Requester, null),
            RequesterOutcome.Unknown => (null, StatusCode(403, new { error = resolution.Error })),
            _ => (null, BadRequest(new { error = resolution.Error })),
        };
    }

    protected async Task<IActionResult?> CallerMayReadAsync(string workItemId, ActorRead read = ActorRead.Item)
        => await _actors.ReadRefusalAsync(Caller, read, workItemId) is { } refusal
            ? StatusCode(403, new { error = refusal })
            : null;

    protected async Task<IActionResult?> CallerMayTouchAsync(string workItemId)
        => await _sessions.ReachRefusalAsync(Caller, workItemId) is { } refusal
            ? StatusCode(403, new { error = refusal })
            : null;

    /// <summary>
    /// Whether the caller may do something to a work item that no request can stand in for, such as start its preview or pull its
    /// branch (ADR-0051): the actor policy decides for a chat or a grant; a run reaches its own item.
    /// </summary>
    protected async Task<IActionResult?> CallerMayActAsync(string workItemId, bool takingBackOwnWrite = false)
    {
        var decision = await _actors.DecideDirectAsync(Caller, workItemId, takingBackOwnWrite);
        return decision.Kind switch
        {
            ActorDecisionKind.NotAnActor => await CallerMayTouchAsync(workItemId),
            ActorDecisionKind.Refuse => StatusCode(decision.StatusCode, new { error = decision.Error }),
            _ => null,
        };
    }

    protected static ObjectResult WorkItemServerUnreachable(Exception ex)
        => new(new { error = "WorkItem Server unreachable", detail = ex.Message }) { StatusCode = 503 };
}
