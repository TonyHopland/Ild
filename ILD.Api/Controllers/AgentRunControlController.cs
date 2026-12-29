using ILD.Api.Filters;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

public class AgentRunControlController : AgentControllerBase
{
    public AgentRunControlController(
        IWorkItemManager workItems,
        ILoopRunStore runs,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
        : base(workItems, runs, sessions, actors)
    {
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
            return await ReadBackAsync(id) is { } started ? Ok(started) : NotFound();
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
            try { workItem = await ReadBackAsync(id); }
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
        catch (LoopRequiredException ex)
        {
            return BadRequest(new { error = ex.Message });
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
                _ => await ReadBackAsync(id) is { } moved ? Ok(moved) : NotFound(),
            };
        }
        catch (HttpRequestException ex)
        {
            return WorkItemServerUnreachable(ex);
        }
    }

    /// <summary>Pause the item's current run, as the operator's Pause does. The run's events say who.</summary>
    [HttpPost("workitems/{id}/runs/pause")]
    [NeedsNoClaim("stopping work on this ILD disturbs no other one")]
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

    /// <summary>The item as an agent is answered with it after acting on it.</summary>
    private async Task<WorkItemView?> ReadBackAsync(string id)
    {
        var item = await _workItems.GetWorkItemAsync(id);
        if (item is not null) item.Moves = null;
        return item;
    }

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
            return await ReadBackAsync(id) is { } item ? Ok(item) : NotFound();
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
            || await requests.PendingOpenPrAsync(id, run, null, HttpContext.RequestAborted) is not { } pending)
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
                    RequestDecisionOutcome.StillPending when decided.Code is { } code => Conflict(new { error = decided.Error, code }),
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
}
