using System.Text.Json;
using Microsoft.Extensions.Logging;
using ILD.Core.Services.Remote;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.DTOs;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

public sealed class RequestService : IRequestService
{
    private const string LinkChanged = "The work item's linked issue changed, so the comment was not posted.";
    private const string Unexpected = "This failed unexpectedly, and part of it may have been done. Check before asking for it again.";
    private const string LeftTheAsk = "The run has left the question this was asked at, so nothing was sent.";
    private const string WorkItemServerUnreachable = "The WorkItem Server cannot be reached; nothing was changed. Try again.";

    private const string OfAnotherServer =
        "This request is about a work item on another WorkItem Server than the one ILD uses now, so nothing was done. It can be decided once ILD uses that server again.";

    private readonly IRequestStore _requests;
    private readonly IRequestEvents _events;
    private readonly IWorkItemManager _workItems;
    private readonly IIssueTracker _tracker;
    private readonly IGlobalVariableStore _variables;
    private readonly ILoopTemplateManager _templates;
    private readonly ILoopRunStore _runs;
    private readonly PrWriteQueueEditor _queue;
    private readonly IEventLogService? _eventLog;
    private readonly ILogger<RequestService>? _logger;
    private readonly IServiceProvider? _services;
    private readonly IWorkItemClaims? _claims;

    public RequestService(
        IRequestStore requests, IRequestEvents events, IWorkItemManager workItems, IIssueTracker tracker,
        IGlobalVariableStore variables, ILoopTemplateManager templates, ILoopRunStore runs,
        IRunNotifier? notifier = null, IEventLogService? eventLog = null, ILogger<RequestService>? logger = null, IServiceProvider? services = null, IWorkItemClaims? claims = null)
    {
        _claims = claims;
        _logger = logger;
        _services = services;
        _queue = new PrWriteQueueEditor(runs, notifier);
        _eventLog = eventLog;
        _requests = requests;
        _events = events;
        _workItems = workItems;
        _tracker = tracker;
        _variables = variables;
        _templates = templates;
        _runs = runs;
    }

    public async Task<RequestCreateResult> CreateAsync(NewRequest request, CancellationToken ct)
    {
        var created = await _requests.CreateAsync(EntityOf(request), ct);
        foreach (var superseded in created.Superseded)
            await _events.SupersededAsync(superseded);
        if (created.Request is { } stored)
            await _events.CreatedAsync(stored);
        return new RequestCreateResult(created.Request);
    }

    private static Request EntityOf(NewRequest request) => new()
    {
        Kind = request.Kind,
        WorkItemId = request.WorkItemId,
        TargetKey = request.TargetKey,
        Payload = request.Payload,
        Snapshot = request.Snapshot,
        RequesterKind = request.RequesterKind,
        RequesterId = request.RequesterId,
        RequesterDetail = request.RequesterDetail,
        RunNodeId = request.RunNodeId,
        ChatReplySequence = request.ChatReplySequence,
    };

    /// <summary>
    /// A person decides a request. The one exception is the ask to open a pull request, which a chat or a grant may decide once
    /// the actor policy has let it (ADR-0048, amended): the caller asks the policy, this only keeps every other kind human.
    /// </summary>
    private static bool MayDecide(Request? request, WorkItemActor decider)
        => decider.Kind == RemoteWorkItemActorKind.Human
            || (request?.Kind == RequestKinds.OpenPr && decider.Kind is RemoteWorkItemActorKind.Chat or RemoteWorkItemActorKind.ExternalAgent);

    private static string DeciderKind(WorkItemActor decider) => decider.Kind switch
    {
        RemoteWorkItemActorKind.Chat => DeciderKinds.Chat,
        RemoteWorkItemActorKind.ExternalAgent => DeciderKinds.ExternalAgent,
        _ => DeciderKinds.Human,
    };

    /// <summary>A person by their username; a chat or a grant by its name, without the ids its history detail carries.</summary>
    private static string DeciderName(WorkItemActor decider)
        => decider.Kind == RemoteWorkItemActorKind.Human ? decider.Username : decider.Name ?? decider.Detail ?? decider.Username;

    public Task<RequestDecision> ApproveAsync(Guid id, WorkItemActor decider, CancellationToken ct)
        => ApproveCoreAsync(id, decider, null, null, null, ct);

    public Task<RequestDecision> ApproveAsync(Guid id, WorkItemActor decider, string? input, CancellationToken ct)
        => ApproveCoreAsync(id, decider, null, input, null, ct);

    public Task<RequestDecision> ApproveAsync(Guid id, WorkItemActor decider, OpenPrEdit edit, CancellationToken ct)
        => ApproveCoreAsync(id, decider, null, null, edit, ct);

    /// <param name="releasedBy">What a released pull-request write says it was released by, when not a person's approval.</param>
    private async Task<RequestDecision> ApproveCoreAsync(
        Guid id, WorkItemActor decider, string? releasedBy, string? input, OpenPrEdit? edit, CancellationToken ct)
    {
        var found = await _requests.GetAsync(id, ct);
        if (!MayDecide(found, decider))
            return new(RequestDecisionOutcome.NotHuman, found);
        if (found is not { } request)
            return new(RequestDecisionOutcome.NotFound, null);
        string? approvedPayload = null;
        if (edit is not null)
        {
            var edited = EditedOpenPr(request, edit);
            if (edited.Error is { } invalid)
                return new(RequestDecisionOutcome.Invalid, request, invalid);
            approvedPayload = edited.Payload;
        }
        if (request.State != RequestStates.Pending)
            return new(RequestDecisionOutcome.NotPending, request);
        if (await _requests.IsOfAnotherServerAsync(request, ct))
            return new(RequestDecisionOutcome.StillPending, request, OfAnotherServer);

        await RequireNoOtherHolderAsync(request, ct);

        // Claimed before acting so that of two approvals only one acts; a refused or failed action gives the claim back.
        if (await _requests.ClaimApprovalAsync(id, DeciderName(decider), approvedPayload, ct, DeciderKind(decider)) == 0)
            return await RefusedAsync(id, ct);

        // The claim is held, so what follows does not stop for a caller that went away.
        Applied applied;
        try
        {
            applied = await ApplyAsync(request, decider, releasedBy, input);
        }
        catch (Exception ex) when (ex is WorkItemClaimedException or WorkItemServerNoAnswerException)
        {
            await _requests.RevertToPendingAsync(id, ex.Message, CancellationToken.None);
            await _events.DecidedAsync((await _requests.GetAsync(id, CancellationToken.None))!);
            throw;
        }
        catch
        {
            await _requests.RevertToStaleAsync(id, Unexpected, CancellationToken.None);
            await _queue.RemoveHeldByAsync(request);
            await _events.DecidedAsync((await _requests.GetAsync(id, CancellationToken.None))!);
            throw;
        }

        if (applied.Error is null)
        {
            await _requests.RecordOutcomeAsync(id, applied.Outcome, CancellationToken.None);
            if (request.Kind == RequestKinds.PrComment)
                await _queue.ChangedAsync(RequestPayloads.PrComment.Read(request.Payload).RunId);
        }
        else if (applied.KeepPending)
            await _requests.RevertToPendingAsync(id, applied.Error, CancellationToken.None);
        else
        {
            await _requests.RevertToStaleAsync(id, applied.Error, CancellationToken.None);
            await _queue.RemoveHeldByAsync(request);
        }

        var after = (await _requests.GetAsync(id, CancellationToken.None))!;
        await _events.DecidedAsync(after);
        return new(
            applied.Error is null ? RequestDecisionOutcome.Approved
                : after.State == RequestStates.Pending ? RequestDecisionOutcome.StillPending
                : RequestDecisionOutcome.Stale,
            after, applied.Error, applied.Code);
    }

    /// <summary>
    /// Another ILD holds the item, or the server does not say: the decision throws that and the request stays as it is. Asked before
    /// the request is claimed, so that a run which is ended because it lost the item still takes its pending requests with it.
    /// </summary>
    private async Task RequireNoOtherHolderAsync(Request request, CancellationToken ct)
    {
        if (_claims is not null && request.WorkItemId is { } workItemId) await _claims.RequireUnlessGoneAsync(workItemId, ct: ct);
    }

    public async Task<RequestDecision> RejectAsync(Guid id, string? reason, WorkItemActor decider, CancellationToken ct)
    {
        var found = await _requests.GetAsync(id, ct);
        if (!MayDecide(found, decider))
            return new(RequestDecisionOutcome.NotHuman, found);
        if (found is not { } request)
            return new(RequestDecisionOutcome.NotFound, null);
        if (request.State == RequestStates.Pending && await _requests.IsOfAnotherServerAsync(request, ct))
            return new(RequestDecisionOutcome.StillPending, request, OfAnotherServer);
        if (request.Kind == RequestKinds.OpenPr && request.State == RequestStates.Pending)
            await RequireNoOtherHolderAsync(request, ct);
        if (await _requests.RejectAsync(id, reason, DeciderName(decider), ct, DeciderKind(decider)) == 0)
            return await RefusedAsync(id, ct);

        // The no is written: what follows does not stop for a caller that went away.
        var rejected = (await _requests.GetAsync(id, CancellationToken.None))!;
        if (request.Kind == RequestKinds.OpenPr && await RejectOpenPrAsync(request, Request.GivenReason(reason), decider) is { } undelivered)
        {
            await _requests.ReopenRejectedAsync(id, undelivered, CancellationToken.None);
            var reopened = (await _requests.GetAsync(id, CancellationToken.None))!;
            await _events.DecidedAsync(reopened);
            return new(reopened.State == RequestStates.Pending ? RequestDecisionOutcome.StillPending : RequestDecisionOutcome.Stale, reopened, undelivered,
                undelivered == AgentTerminalOpenException.Text ? AgentTerminalOpenException.Code : null);
        }

        await _queue.RemoveHeldByAsync(request);
        await _events.DecidedAsync(rejected);
        return new(RequestDecisionOutcome.Rejected, rejected);
    }

    /// <summary>
    /// A write held for a request goes back to its finding, as a rejection does. A run parked on its ask to open a pull request
    /// would be left with no request to answer, so that kind is not taken back: a person rejects it.
    /// </summary>
    public async Task<RequestDecision> WithdrawAsync(Guid id, string requesterKind, Guid requesterId, CancellationToken ct)
    {
        var own = await _requests.GetAsync(id, ct) is { State: RequestStates.Pending } found
            && found.RequesterKind == requesterKind && found.RequesterId == requesterId ? found : null;
        if (own is not null && await _requests.IsOfAnotherServerAsync(own, ct))
            return new(RequestDecisionOutcome.StillPending, own, OfAnotherServer);
        if (own is { Kind: RequestKinds.OpenPr } openPr)
            return new(RequestDecisionOutcome.CannotWithdraw, openPr, "A request to open a pull request is answered by a person; it cannot be taken back.");
        if (await _requests.WithdrawAsync(id, requesterKind, requesterId, ct) == 0)
            return await RefusedAsync(id, ct);
        var withdrawn = (await _requests.GetAsync(id, ct))!;
        await _queue.RemoveHeldByAsync(withdrawn);
        await _events.DecidedAsync(withdrawn);
        return new(RequestDecisionOutcome.Withdrawn, withdrawn);
    }

    /// <summary>The ask to open a pull request that the run is parked on at this visit, if it has one: nothing else answers it.</summary>
    public async Task<Request?> PendingOpenPrAsync(string workItemId, Guid runId, Guid? expectedRunNodeId, CancellationToken ct)
    {
        if (await _runs.GetByIdAsync(runId) is not { HumanFeedbackReason: HumanFeedbackReasons.OpenPrAwaitingApproval } run
            || ParkedNode.WaitingVisitOf(run, await _runs.GetRunNodesAsync(runId)) is not { } visit
            || (expectedRunNodeId is { } expected && visit.Id != expected))
            return null;

        // An ask made with no visit recorded is the run's ask while it is parked here.
        var pending = await _requests.ListAsync(
            new RequestQuery(workItemId, RequesterKinds.Run, runId, RequestStates.Pending, RequestKinds.OpenPr), ct);
        return pending.FirstOrDefault(r => r.RunNodeId == visit.Id) ?? pending.FirstOrDefault(r => r.RunNodeId is null);
    }

    public async Task<RequestPayloads.OpenPr?> ApprovedOpenPrAsync(string workItemId, Guid runId, Guid loopNodeId, CancellationToken ct)
    {
        var approved = (await _requests.ListAsync(
            new RequestQuery(workItemId, RequesterKinds.Run, runId, RequestStates.Approved, RequestKinds.OpenPr), ct)).FirstOrDefault();
        if (approved?.DecidedAt is not { } decidedAt) return null;

        var visits = await _runs.GetRunNodesAsync(runId);
        if (approved.RunNodeId is { } asked && visits.FirstOrDefault(v => v.Id == asked)?.LoopNodeId is { } askedAt && askedAt != loopNodeId)
            return null;
        if (visits.Any(v => v.LoopNodeId != loopNodeId && (v.StartedAt ?? v.CreatedAt) > decidedAt))
            return null;
        return RequestPayloads.OpenPr.Read(approved.ApprovedPayload ?? approved.Payload);
    }

    /// <summary>
    /// The request's ask to open a pull request with <paramref name="edit"/> applied, as JSON when it differs from what was asked
    /// (null when it does not), or why the edit cannot be used.
    /// </summary>
    private static (string? Payload, string? Error) EditedOpenPr(Request request, OpenPrEdit edit)
    {
        if (request.Kind != RequestKinds.OpenPr)
            return (null, "Only a request to open a pull request takes a title and description with its approval.");
        var asked = RequestPayloads.OpenPr.Read(request.Payload);
        var title = edit.Title is null ? asked.Title : AppDbContext.WithoutNul(edit.Title).Trim();
        var body = edit.Description is null ? asked.Body : AppDbContext.WithoutNul(edit.Description);
        if (title.Length == 0)
            return (null, "The pull request needs a title.");
        if (title.Length > RequestPayloads.OpenPr.MaxTitleLength)
            return (null, $"The title is longer than {RequestPayloads.OpenPr.MaxTitleLength} characters.");
        if (body.Length > RequestPayloads.OpenPr.MaxBodyLength)
            return (null, $"The description is longer than {RequestPayloads.OpenPr.MaxBodyLength} characters.");

        var approved = asked with { Title = title, Body = body };
        return (approved == asked ? null : approved.ToJson(), null);
    }

    private async Task<Applied> ApplyAsync(Request request, WorkItemActor decider, string? releasedBy, string? input)
        => request.Kind switch
        {
            RequestKinds.PrComment => await ReleasePrCommentAsync(request, releasedBy),
            RequestKinds.IssueComment => await PostIssueCommentAsync(request),
            RequestKinds.OpenPr => await ContinueOpenPrAsync(request, decider, input),
            RequestKinds.Merge => await MergeAsync(request, decider),
            RequestKinds.AnswerRun => await AnswerRunAsync(request, decider),
            RequestKinds.GlobalVariable => await ChangeGlobalVariableAsync(request),
            RequestKinds.LoopTemplate => await SaveLoopTemplateAsync(request),
            RequestKinds.WorkItemEdit => await EditWorkItemAsync(request, decider),
            RequestKinds.WorkItemDelete => await DeleteWorkItemAsync(request, decider),
            RequestKinds.CreateWorkItem => await CreateWorkItemAsync(request, decider),
            RequestKinds.ControlRun => await ControlRunAsync(request, decider),
            _ => new Applied($"Nothing can do requests of kind '{request.Kind}'."),
        };

    /// <summary>Posts to the issue the request targets if the work item is still linked to it when checked; the check is not atomic with the post.</summary>
    private async Task<Applied> PostIssueCommentAsync(Request request)
    {
        var payload = RequestPayloads.IssueComment.Read(request.Payload);
        WorkItemView? workItem = null;
        if (request.WorkItemId is not null)
        {
            try
            {
                workItem = await _workItems.GetWorkItemAsync(request.WorkItemId);
            }
            catch (Exception ex) when (IsOutage(ex))
            {
                return new(WorkItemServerUnreachable, KeepPending: true);
            }
        }
        if (workItem is null)
            return new("The work item no longer exists, so the comment was not posted.");
        if (workItem.IssueUrl != payload.IssueUrl)
            return new(LinkChanged);

        var posted = await _tracker.CommentAsync(workItem.IssueRepositoryId, payload.IssueUrl, payload.Body, CancellationToken.None);
        return posted.Ok ? new(null, posted.Url) : new(posted.Message ?? "The provider refused the comment.");
    }

    /// <summary>Delivers the yes to the visit of the PR node that asked; once the run has left that ask, nothing is sent.</summary>
    private async Task<Applied> ContinueOpenPrAsync(Request request, WorkItemActor decider, string? input)
    {
        if (request.WorkItemId is null || await AskedVisitAsync(request) is not { } visit)
            return new(LeftTheAsk);
        try
        {
            return await _workItems.SubmitHumanFeedbackAnswerAsync(
                    request.WorkItemId, request.RequesterId, visit, nameof(EdgeType.OnSuccess), input ?? string.Empty, decider, decidesOpenPrRequest: true)
                ? new(null)
                : new("The work item no longer exists.");
        }
        catch (Exception ex) when (IsOutage(ex))
        {
            return new(WorkItemServerUnreachable, KeepPending: true);
        }
        catch (AgentTerminalOpenException ex)
        {
            return TerminalOpen(ex);
        }
        catch (RunBeingRemovedException ex)
        {
            return BeingRemoved(ex);
        }
        catch (Exception ex) when (ex is HumanFeedbackRefusedException or RunClosedException)
        {
            return new(ex.Message);
        }
    }

    /// <summary>
    /// The visit an ask to open the pull request is answered at: the one it recorded, or for an ask made with no visit recorded
    /// the one the run is parked on while it still waits on that ask. Null once the run is anywhere else.
    /// </summary>
    private async Task<Guid?> AskedVisitAsync(Request request)
    {
        if (request.RunNodeId is { } recorded) return recorded;
        return await _runs.GetByIdAsync(request.RequesterId) is { HumanFeedbackReason: HumanFeedbackReasons.OpenPrAwaitingApproval } run
            ? ParkedNode.WaitingVisitOf(run, await _runs.GetRunNodesAsync(run.Id))?.Id
            : null;
    }

    /// <summary>
    /// A no leaves the run through OnFailure, with the reason as its feedback. A run that left the ask has nothing to leave, so the request
    /// stays rejected. Answers why the no could not be delivered when the request is to be asked again; otherwise null.
    /// </summary>
    private async Task<string?> RejectOpenPrAsync(Request request, string? reason, WorkItemActor decider)
    {
        if (request.WorkItemId is null) return null;
        try
        {
            // An ask made with no visit recorded is delivered only while the run is still parked on the ask to open
            // the pull request; a run that went on to the merge wait or another Human node is not answered for it.
            if (await AskedVisitAsync(request) is { } answered)
                await _workItems.SubmitHumanFeedbackAnswerAsync(
                    request.WorkItemId, request.RequesterId, answered, nameof(EdgeType.OnFailure), reason ?? string.Empty, decider, decidesOpenPrRequest: true);
            return null;
        }
        catch (Exception ex) when (ex is HumanFeedbackRefusedException or RunClosedException)
        {
            return null;
        }
        catch (Exception ex) when (IsOutage(ex))
        {
            return WorkItemServerUnreachable;
        }
        catch (AgentTerminalOpenException ex)
        {
            return ex.Message;
        }
        catch (RunBeingRemovedException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>A failed call or a timeout of the WorkItem Server is an outage, not a decision. The caller's token is not passed to these calls, so a cancellation here is the client's timeout.</summary>
    private static bool IsOutage(Exception ex)
        => ex is HttpRequestException or TaskCanceledException;

    private async Task<Applied> MergeAsync(Request request, WorkItemActor decider)
    {
        var payload = RequestPayloads.Merge.Read(request.Payload);
        MergePullRequestResult? result;
        try
        {
            result = request.WorkItemId is null
                ? null
                : await _workItems.MergePullRequestAsync(decider, request.WorkItemId, payload.DeleteBranch, payload.HeadSha);
        }
        catch (AgentTerminalOpenException ex)
        {
            return TerminalOpen(ex);
        }
        catch (RunBeingRemovedException ex)
        {
            return BeingRemoved(ex);
        }
        catch (Exception ex) when (IsOutage(ex))
        {
            return new(WorkItemServerUnreachable, KeepPending: true);
        }
        if (result is null)
            return new("The work item has no run to merge.");
        if (result.Merged || result.FiredEdge == LoopOutputs.OnMerged)
            return new(null, payload.PrUrl);
        if (result.FiredEdge is { } fired)
            return new($"The pull request was not merged: the run went on along {fired} to deal with it.");
        return new(result.Error ?? "The pull request was not merged.", KeepPending: !result.NoLongerHolds);
    }

    /// <summary>Delivers the answer to the one visit it was made for, as given by the person who approved it; once that visit is no longer open nothing is sent.</summary>
    private async Task<Applied> AnswerRunAsync(Request request, WorkItemActor decider)
    {
        var payload = RequestPayloads.AnswerRun.Read(request.Payload);
        try
        {
            // On the run's ask to open its pull request an answer is only ever the person's no to that request, which sends the run
            // back; it is never delivered beside the request, which may be in the middle of opening the pull request.
            var parkedRun = request.WorkItemId is not null ? await _runs.GetByIdAsync(payload.RunId) : null;
            if (request.WorkItemId is not null && parkedRun is { HumanFeedbackReason: HumanFeedbackReasons.OpenPrAwaitingApproval })
            {
                if (payload.Output != nameof(EdgeType.OnFailure))
                    return new("The question this answer was for is no longer open, so nothing was sent.");
                if (await ParkedNode.NotConnectedReasonAsync(_runs, parkedRun, payload.Output) is { } notWired)
                    return new(notWired + " Nothing was sent.");
                if (await PendingOpenPrAsync(request.WorkItemId, payload.RunId, null, CancellationToken.None) is not { } openPr)
                    return new("The ask to open the pull request is being decided right now, so nothing was sent; approve this again once it is settled.", KeepPending: true);
                if (openPr.RunNodeId is { } asked && asked != payload.RunNodeId)
                    return new("The question this answer was for is no longer open, so nothing was sent.");
                var rejected = await RejectAsync(openPr.Id, payload.Text, decider, CancellationToken.None);
                return rejected.Outcome switch
                {
                    RequestDecisionOutcome.Rejected => new(null),
                    RequestDecisionOutcome.StillPending => new(rejected.Error, KeepPending: true, Code: rejected.Code),
                    _ => new(rejected.Error ?? "The question this answer was for is no longer open, so nothing was sent."),
                };
            }
            // The run's template version may differ from when the answer was proposed, or the suggestion predates the check: an output
            // with no edge would fail the node and park the run, so it is never delivered.
            if (parkedRun is not null && await ParkedNode.NotConnectedReasonAsync(_runs, parkedRun, payload.Output) is { } notConnected)
                return new(notConnected + " Nothing was sent.");
            return request.WorkItemId is not null
                && await _workItems.SubmitHumanFeedbackAnswerAsync(request.WorkItemId, payload.RunId, payload.RunNodeId, payload.Output, payload.Text,
                    decider with { Detail = $"answer request {request.Id} by {request.RequesterKind} {request.RequesterId}" })
                    ? new(null)
                    : new("The question this answer was for is no longer open, so nothing was sent.");
        }
        catch (Exception ex) when (IsOutage(ex))
        {
            return new(WorkItemServerUnreachable, KeepPending: true);
        }
        catch (AgentTerminalOpenException ex)
        {
            return TerminalOpen(ex);
        }
        catch (RunBeingRemovedException ex)
        {
            return BeingRemoved(ex);
        }
        catch (Exception ex) when (ex is HumanFeedbackRefusedException or RunClosedException)
        {
            return new("The question this answer was for is no longer open, so nothing was sent.");
        }
    }

    /// <summary>Writes the value only while the variable is as it was when asked; a write made since is never overwritten.</summary>
    private async Task<Applied> ChangeGlobalVariableAsync(Request request)
    {
        var payload = RequestPayloads.GlobalVariable.Read(request.Payload);
        var snapshot = RequestPayloads.GlobalVariableSnapshot.Read(request.Snapshot!);
        var write = await _variables.WriteAsync(payload.Name, payload.Value, snapshot.Exists ? snapshot.UpdatedAt : null, CancellationToken.None);
        foreach (var staled in write.Staled)
            await _events.DecidedAsync(staled);
        return write.Written ? new(null) : new("The variable changed after this was asked for, so nothing was written.");
    }

    /// <summary>Saves the document as asked, as the next version, only while the template is still at the version it was made against.</summary>
    private async Task<Applied> SaveLoopTemplateAsync(Request request)
    {
        LoopTemplateVersionSave saved;
        try
        {
            saved = await _templates.SaveRequestAsync(request);
        }
        catch (InvalidOperationException ex)
        {
            return new(ex.Message);
        }
        foreach (var staled in saved.Staled)
            await _events.DecidedAsync(staled);
        return saved.Outcome switch
        {
            LoopTemplateVersionSaveOutcome.Saved => new(null, LoopTemplateOutcome.Format(saved.VersionNumber!.Value, editedBeforeSave: false)),
            LoopTemplateVersionSaveOutcome.Conflict => new("The template has a newer version than the one this was made against, so nothing was saved."),
            _ => new("The loop template this was made for no longer exists."),
        };
    }

    /// <summary>Applies the edit if the item still holds what it did when asked, atomically on the WorkItem Server.</summary>
    private async Task<Applied> EditWorkItemAsync(Request request, WorkItemActor decider)
    {
        if (request.WorkItemId is null)
            return new("The work item no longer exists.");
        var actor = await OnBehalfOfAsync(request, decider, "edit");
        WorkItemEditResult result;
        try
        {
            result = await _workItems.ApplyEditAsync(
                actor, request.WorkItemId, RequestPayloads.WorkItemEdit.Read(request.Payload),
                RequestPayloads.WorkItemEditSnapshot.Read(request.Snapshot!), earlierWriteUnanswered: request.WriteUnansweredAt is not null);
        }
        catch (Exception ex) when (IsOutage(ex))
        {
            return new(WorkItemServerUnreachable, KeepPending: true);
        }
        if (result.Outcome == WorkItemEditOutcome.Unanswered)
            await _requests.MarkWriteUnansweredAsync(request.Id, DateTime.UtcNow, CancellationToken.None);
        if (result.Outcome != WorkItemEditOutcome.Applied)
            return new(result.Error, KeepPending: result.Outcome is WorkItemEditOutcome.Refused or WorkItemEditOutcome.Unanswered);

        // Every other pending edit of the item was made against the fields just replaced.
        await _events.StaleAsync(RequestKinds.WorkItemEdit, request.WorkItemId, _ => true, "The work item changed.");
        return new(null);
    }

    /// <summary>The decider's act, recorded with the request it came from and the work item of the run that asked.</summary>
    private async Task<WorkItemActor> OnBehalfOfAsync(Request request, WorkItemActor decider, string what)
    {
        var requestedBy = request.RequesterKind == RequesterKinds.Run ? (await _runs.GetByIdAsync(request.RequesterId))?.WorkItemId : null;
        return decider with { Detail = $"{what} request {request.Id} by {request.RequesterKind} {request.RequesterId}", WorkItemId = requestedBy };
    }

    /// <summary>A person's Delete, held back also while a run has not ended: the ask may be old, and deleting would stop that work.</summary>
    private async Task<Applied> DeleteWorkItemAsync(Request request, WorkItemActor decider)
    {
        const string Gone = "The work item no longer exists.";
        if (request.WorkItemId is not { } workItemId)
            return new(Gone);
        var actor = await OnBehalfOfAsync(request, decider, "delete");
        try
        {
            var deletion = await _workItems.DeleteUnlessNeededAsync(
                actor, workItemId, unlessRunning: true, earlierDeleteUnanswered: request.WriteUnansweredAt is not null);
            return deletion.Outcome switch
            {
                WorkItemDeletionOutcome.Deleted => new(null),
                WorkItemDeletionOutcome.HasDependents => new(
                    $"Other work items depend on this one, so it was not deleted: {string.Join(", ", deletion.Dependents!)}.", KeepPending: true),
                WorkItemDeletionOutcome.RunNotEnded => new("The work item has a run that has not ended, so it was not deleted.", KeepPending: true),
                _ => new(Gone),
            };
        }
        catch (WorkItemDeleteUnansweredException)
        {
            await _requests.MarkWriteUnansweredAsync(request.Id, DateTime.UtcNow, CancellationToken.None);
            return new("The WorkItem Server did not answer, so the work item may have been deleted. Approve again to finish.", KeepPending: true);
        }
        catch (Exception ex) when (IsOutage(ex))
        {
            return new(WorkItemServerUnreachable, KeepPending: true);
        }
    }

    /// <summary>
    /// Creates the work item into the Backlog, stamped as the asking chat's or grant's own, so it is inside that actor's scope from then on.
    /// The request's id goes with the create, so approving again after an answer that never came finishes with the item already made,
    /// without checking the issue link again: the address that create sent, as the provider names it, is kept with the request.
    /// </summary>
    private async Task<Applied> CreateWorkItemAsync(Request request, WorkItemActor decider)
    {
        var payload = RequestPayloads.CreateWorkItem.Read(request.Payload);
        var actor = decider with { Detail = $"create request {request.Id} by {request.RequesterKind} {request.RequesterId}" };
        try
        {
            var id = await _workItems.CreateWorkItemAsync(
                actor, payload.Title, payload.Description, payload.RepositoryId, createdByLoopRunId: request.RequesterKind == RequesterKinds.Run ? request.RequesterId : null, tags: payload.Tags,
                createdByChatSessionId: request.RequesterKind == RequesterKinds.Chat ? request.RequesterId : null,
                branchNameOverride: payload.BranchNameOverride, baseBranchOverride: payload.BaseBranchOverride,
                createdByExternalGrantId: request.RequesterKind == RequesterKinds.Grant ? request.RequesterId : null,
                issueUrl: payload.IssueUrl, idempotencyKey: $"request:{request.Id}",
                issueLinkChecked: request.WriteUnansweredAt is not null);
            var created = $"Created work item {id}";
            var notAdded = await AddDependenciesAsync(actor, id, payload.Dependencies ?? []);
            return new(null, notAdded.Count == 0 ? created : $"{created}; these dependencies were not added: {string.Join(", ", notAdded)}");
        }
        catch (Exception ex) when (ex is IssueProviderUnreachableException or WorkItemCreateNotSentException)
        {
            return new("A server the work item needs cannot be reached; nothing was created. Try again.", KeepPending: true);
        }
        catch (Exception ex) when (ex is RepositoryAddressException or IssueLinkRefusedException)
        {
            return new(ex.Message, KeepPending: true);
        }
        catch (InvalidOperationException ex)
        {
            return new(ex.Message);
        }
        catch (WorkItemCreateRefusedException ex)
        {
            // Answered, so this approval made nothing; the person may fix what was refused (an API key, say) and approve again.
            return new($"The WorkItem Server refused to create the work item: {ex.Message}", KeepPending: true);
        }
        catch (WorkItemCreateUnansweredException ex)
        {
            await _requests.MarkWriteUnansweredAsync(
                request.Id, DateTime.UtcNow, (payload with { IssueUrl = ex.IssueLink }).ToJson(), CancellationToken.None);
            return new(CreateMayHaveBeenMade, KeepPending: true);
        }
        catch (Exception ex) when (IsOutage(ex))
        {
            return new(CreateMayHaveBeenMade, KeepPending: true);
        }
    }

    private const string CreateMayHaveBeenMade =
        "The WorkItem Server cannot be reached, so the work item may have been created. Approve again to finish.";

    /// <summary>The work item exists by now, so a dependency that cannot be added is reported in the outcome and never makes the request ask to be approved again.</summary>
    private async Task<List<string>> AddDependenciesAsync(WorkItemActor actor, string id, IEnumerable<string> dependencies)
    {
        var notAdded = new List<string>();
        foreach (var dependency in dependencies)
        {
            try
            {
                if (!await _workItems.AddDependencyAsync(actor, id, dependency))
                    notAdded.Add(dependency);
            }
            catch (Exception ex) when (ex is InvalidOperationException || IsOutage(ex))
            {
                notAdded.Add(dependency);
            }
        }
        return notAdded;
    }

    /// <summary>Does the one act on the run the request names, as the person who approved it.</summary>
    private async Task<Applied> ControlRunAsync(Request request, WorkItemActor decider)
    {
        var payload = RequestPayloads.ControlRun.Read(request.Payload);
        if (request.WorkItemId is not { } workItemId)
            return new("The work item no longer exists.");
        var actor = decider with { Detail = $"{payload.Action} request {request.Id} by {request.RequesterKind} {request.RequesterId}" };
        var runControl = _services?.GetService(typeof(IRunControl)) as IRunControl;
        try
        {
            RunControlOutcome? outcome = payload.Action switch
            {
                RequestPayloads.ControlRunActions.Start when runControl is not null => await runControl.StartAsync(actor, workItemId),
                RequestPayloads.ControlRunActions.Pause when runControl is not null && payload.RunId is { } run => await runControl.PauseAsync(actor, workItemId, run),
                RequestPayloads.ControlRunActions.Resume when runControl is not null && payload.RunId is { } run => await runControl.ResumeAsync(actor, workItemId, run),
                RequestPayloads.ControlRunActions.Stop when runControl is not null && payload.RunId is { } run => await runControl.StopAsync(actor, workItemId, run),
                RequestPayloads.ControlRunActions.Queue => await _workItems.MoveAsync(actor, workItemId, RemoteWorkItemStatus.WorkQueue)
                    ? RunControlOutcome.Done
                    : RunControlOutcome.Refused("The work item cannot be moved into the work queue from where it is."),
                RequestPayloads.ControlRunActions.Reorder => await _workItems.ReorderAsync(actor, workItemId, payload.AboveId, payload.BelowId) switch
                {
                    ReorderOutcome.NotFound => RunControlOutcome.WorkItemNotFound,
                    ReorderOutcome.Moved => RunControlOutcome.Done,
                    _ => RunControlOutcome.Refused("The work item cannot be placed there."),
                },
                _ => null,
            };
            return outcome switch
            {
                null => new($"Nothing can do '{payload.Action}' as asked."),
                { Result: RunControlResult.Done } => new(null, payload.Action),
                { Result: RunControlResult.WorkItemNotFound } => new("The work item no longer exists."),
                var refused => new(refused.Error ?? $"The {payload.Action} was refused."),
            };
        }
        catch (AgentTerminalOpenException ex)
        {
            return TerminalOpen(ex);
        }
        catch (RunBeingRemovedException ex)
        {
            return BeingRemoved(ex);
        }
        catch (LoopRequiredException ex)
        {
            return new(ex.Message);
        }
        catch (Exception ex) when (IsOutage(ex))
        {
            return new(WorkItemServerUnreachable, KeepPending: true);
        }
    }

    private const string ReleasedOutcome = "Released: goes out at the PR node's next visit.";
    private const string ReleasedByAllowOutcome = "Released by switching PR comments to Allow: goes out at the PR node's next visit.";

    /// <summary>
    /// Approving a pull-request write sends nothing. It is released to the queue the PR node drains at its next visit, if
    /// the write is still queued under this request and the run it waits for is still going to visit.
    /// </summary>
    private async Task<Applied> ReleasePrCommentAsync(Request request, string? releasedBy)
    {
        var payload = RequestPayloads.PrComment.Read(request.Payload);
        if (await _runs.GetByIdAsync(payload.RunId) is not { Status: LoopRunStatus.Running or LoopRunStatus.WaitingHuman })
            return new("The run this was queued on has ended, so the write will not be sent.");
        var held = PrCommentQueueJson.TryParse(await _runs.GetPrCommentQueueAsync(payload.RunId))
            .Any(q => string.Equals(q.Id, payload.WriteId, StringComparison.Ordinal) && q.RequestId == request.Id);
        return held
            ? new(null, releasedBy ?? ReleasedOutcome)
            : new("The write is no longer queued, so there is nothing to release.");
    }

    /// <summary>How long a write may wait at <see cref="PrQueuedWrite.RequestPending"/> before it counts as one whose request was never made.</summary>
    private static readonly TimeSpan AskingTakes = TimeSpan.FromMinutes(1);

    public async Task HoldQueuedPrWritesAsync(string workItemId, CancellationToken ct)
    {
        if (await _runs.GetActiveByWorkItemAsync(workItemId) is not { } run)
            return;

        var pending = (await _requests.ListAsync(new RequestQuery(workItemId, State: RequestStates.Pending), ct)).Count;
        var room = Math.Max(0, Request.MaxWorkItemRequests - pending);

        // One step, so the drain cannot send a write between its being found unheld and its being held. A write beyond
        // the room is removed: nothing is sent unapproved, and the finding it answered comes back on the next review.
        var askingSince = DateTime.UtcNow;
        var asking = new List<PrQueuedWrite>();
        var removed = new List<PrQueuedWrite>();
        await _queue.MutateAsync(run.Id, queued =>
        {
            asking.Clear();
            removed.Clear();
            // A write left at RequestPending long after asking began lost its request when the asking failed; it is asked about again.
            var unheld = queued.Where(q => (!q.IsHeld && !q.ClearedByActor) || (q.RequestId == PrQueuedWrite.RequestPending && (q.AskingSince ?? q.QueuedAt) < DateTime.UtcNow - AskingTakes)).ToList();
            if (unheld.Count == 0)
                return null;
            asking.AddRange(unheld.Take(room));
            removed.AddRange(unheld.Skip(room));
            return queued
                .Where(q => !removed.Contains(q))
                .Select(q => asking.Contains(q)
                    ? q with { RequestId = PrQueuedWrite.RequestPending, AskingSince = askingSince, HeldBy = q.HeldBy ?? RequestPayloads.PrCommentHeldBy.Switch }
                    : q)
                .ToList();
        });

        foreach (var write in removed)
        {
            await _queue.PutFindingBackAsync(run.Id, write.SourceHash);
            await RecordAsync(run.Id, EventType.PrQueuedWriteWithdrawn,
                $"Queued write {write.Id} removed: PR comments now ask, and this work item already has {Request.MaxWorkItemRequests} requests waiting. It was not sent.");
        }

        foreach (var write in asking)
        {
            var (requesterKind, requesterId) = write.QueuedByRunId is { } byRun ? (RequesterKinds.Run, byRun)
                : write.QueuedByChatSessionId is { } byChat ? (RequesterKinds.Chat, byChat)
                : write.QueuedByGrantId is { } byGrant ? (RequesterKinds.Grant, byGrant)
                : (RequesterKinds.Run, run.Id);
            // A write held when it was queued keeps the reason it was held for; only one the switch caught here is held by the switch.
            var payload = new RequestPayloads.PrComment(run.Id, write.Id, write.Kind, write.TargetId, write.Body, write.HeldBy ?? RequestPayloads.PrCommentHeldBy.Switch);
            var created = await CreateAsync(new NewRequest(
                RequestKinds.PrComment, workItemId, RequestTargets.PrComment(run.Id, write.Id), payload.ToJson(), null,
                requesterKind, requesterId, $"{requesterKind} {requesterId}"), ct);
            if (created.Request is not { } request)
                await _queue.RemoveAsync(run.Id, write.Id, onlyHeldBy: PrQueuedWrite.RequestPending);
            else if (!await _queue.HoldAsync(run.Id, write.Id, PrQueuedWrite.RequestPending, request.Id))
                await WithdrawAsync(request.Id, request.RequesterKind, request.RequesterId, ct);
        }
    }

    public async Task ReleasePendingPrWritesAsync(string workItemId, WorkItemActor decider, CancellationToken ct)
    {
        foreach (var request in await _requests.ListAsync(
                     new RequestQuery(workItemId, State: RequestStates.Pending, Kind: RequestKinds.PrComment), ct))
            if (RequestPayloads.PrComment.Read(request.Payload).HeldBy == RequestPayloads.PrCommentHeldBy.Switch)
                await ApproveCoreAsync(request.Id, decider, ReleasedByAllowOutcome, null, null, ct);
    }

    /// <summary>Best-effort: an event log that will not take the record costs the record, not the decision it describes. The failure is logged.</summary>
    private async Task RecordAsync(Guid runId, EventType type, string data)
    {
        if (_eventLog is null)
            return;
        try
        {
            await _eventLog.AppendAsync(runId, type, data);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Could not record {EventType} for run {RunId}", type, runId);
        }
    }

    private async Task<RequestDecision> RefusedAsync(Guid id, CancellationToken ct)
        => await _requests.GetAsync(id, ct) is { } current
            ? new(RequestDecisionOutcome.NotPending, current)
            : new(RequestDecisionOutcome.NotFound, null);

    /// <param name="Error">Why it was not done; null when it was.</param>
    /// <param name="KeepPending">An error that is not final: the request stays pending.</param>
    private readonly record struct Applied(string? Error, string? Outcome = null, bool KeepPending = false, string? Code = null);

    // Not final: a removal can fail, which leaves the run parked and still to be decided for.
    private static Applied BeingRemoved(RunBeingRemovedException ex) => new(ex.Message, KeepPending: true);

    private static Applied TerminalOpen(AgentTerminalOpenException ex) => new(ex.Message, KeepPending: true, Code: AgentTerminalOpenException.Code);
}
