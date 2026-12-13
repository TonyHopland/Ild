using System.Text.Json;
using ILD.Core.Services.Remote;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

public sealed class RequestService : IRequestService
{
    private const string LinkChanged = "The work item's linked issue changed, so the comment was not posted.";
    private const string Unexpected = "Doing what was asked failed unexpectedly. Nothing is known to have been done.";

    private readonly IRequestStore _requests;
    private readonly IRequestEvents _events;
    private readonly IWorkItemManager _workItems;
    private readonly IIssueTracker _tracker;
    private readonly IGlobalVariableStore _variables;
    private readonly ILoopTemplateManager _templates;
    private readonly ILoopRunStore _runs;

    public RequestService(
        IRequestStore requests, IRequestEvents events, IWorkItemManager workItems, IIssueTracker tracker,
        IGlobalVariableStore variables, ILoopTemplateManager templates, ILoopRunStore runs)
    {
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
        var created = await _requests.CreateAsync(new Request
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
        }, ct);
        foreach (var superseded in created.Superseded)
            await _events.SupersededAsync(superseded);
        if (created.Request is { } stored)
            await _events.CreatedAsync(stored);
        return new RequestCreateResult(created.Request);
    }

    public async Task<RequestDecision> ApproveAsync(Guid id, WorkItemActor decider, CancellationToken ct)
    {
        if (decider.Kind != RemoteWorkItemActorKind.Human)
            return new(RequestDecisionOutcome.NotHuman, await _requests.GetAsync(id, ct));
        if (await _requests.GetAsync(id, ct) is not { } request)
            return new(RequestDecisionOutcome.NotFound, null);
        if (request.State != RequestStates.Pending)
            return new(RequestDecisionOutcome.NotPending, request);

        // Claimed before acting so that of two approvals only one acts; a refused or failed action gives the claim back.
        if (await _requests.ClaimApprovalAsync(id, decider.Username, ct) == 0)
            return await RefusedAsync(id, ct);

        // The claim is held, so what follows does not stop for a caller that went away.
        Applied applied;
        try
        {
            applied = await ApplyAsync(request, decider);
        }
        catch
        {
            await _requests.RevertToStaleAsync(id, Unexpected, CancellationToken.None);
            await _events.DecidedAsync((await _requests.GetAsync(id, CancellationToken.None))!);
            throw;
        }

        if (applied.Error is null)
            await _requests.RecordOutcomeAsync(id, applied.Outcome, CancellationToken.None);
        else if (applied.KeepPending)
            await _requests.RevertToPendingAsync(id, applied.Error, CancellationToken.None);
        else
            await _requests.RevertToStaleAsync(id, applied.Error, CancellationToken.None);

        var after = (await _requests.GetAsync(id, CancellationToken.None))!;
        await _events.DecidedAsync(after);
        return new(
            applied.Error is null ? RequestDecisionOutcome.Approved
                : after.State == RequestStates.Pending ? RequestDecisionOutcome.StillPending
                : RequestDecisionOutcome.Stale,
            after, applied.Error);
    }

    public async Task<RequestDecision> RejectAsync(Guid id, string? reason, WorkItemActor decider, CancellationToken ct)
    {
        if (decider.Kind != RemoteWorkItemActorKind.Human)
            return new(RequestDecisionOutcome.NotHuman, await _requests.GetAsync(id, ct));
        if (await _requests.GetAsync(id, ct) is not { } request)
            return new(RequestDecisionOutcome.NotFound, null);
        if (await _requests.RejectAsync(id, reason, decider.Username, ct) == 0)
            return await RefusedAsync(id, ct);

        var rejected = (await _requests.GetAsync(id, ct))!;
        if (request.Kind == RequestKinds.OpenPr)
            await RejectOpenPrAsync(request, rejected.Reason, decider);
        await _events.DecidedAsync(rejected);
        return new(RequestDecisionOutcome.Rejected, rejected);
    }

    public async Task<RequestDecision> WithdrawAsync(Guid id, string requesterKind, Guid requesterId, CancellationToken ct)
    {
        if (await _requests.WithdrawAsync(id, requesterKind, requesterId, ct) == 0)
            return await RefusedAsync(id, ct);
        var withdrawn = (await _requests.GetAsync(id, ct))!;
        await _events.DecidedAsync(withdrawn);
        return new(RequestDecisionOutcome.Withdrawn, withdrawn);
    }

    public async Task<Request?> PendingOpenPrAsync(string workItemId, Guid runId, CancellationToken ct)
        => (await _requests.ListAsync(
                new RequestQuery(workItemId, RequesterKinds.Run, runId, RequestStates.Pending, RequestKinds.OpenPr), ct))
            .FirstOrDefault();

    private async Task<Applied> ApplyAsync(Request request, WorkItemActor decider)
        => request.Kind switch
        {
            RequestKinds.IssueComment => await PostIssueCommentAsync(request),
            RequestKinds.OpenPr => await ContinueOpenPrAsync(request, decider),
            RequestKinds.Merge => await MergeAsync(request, decider),
            RequestKinds.AnswerRun => await AnswerRunAsync(request),
            RequestKinds.GlobalVariable => await ChangeGlobalVariableAsync(request),
            RequestKinds.LoopTemplate => await SaveLoopTemplateAsync(request),
            RequestKinds.WorkItemEdit => await EditWorkItemAsync(request, decider),
            _ => new Applied($"Nothing can do requests of kind '{request.Kind}'."),
        };

    /// <summary>Posts to the issue the request targets if the work item is still linked to it when checked; the check is not atomic with the post.</summary>
    private async Task<Applied> PostIssueCommentAsync(Request request)
    {
        var payload = RequestPayloads.IssueComment.Read(request.Payload);
        if (request.WorkItemId is null || await _workItems.GetWorkItemAsync(request.WorkItemId) is not { } workItem)
            return new("The work item no longer exists, so the comment was not posted.");
        if (workItem.IssueUrl != payload.IssueUrl)
            return new(LinkChanged);

        var posted = await _tracker.CommentAsync(workItem.RepositoryId, payload.IssueUrl, payload.Body, CancellationToken.None);
        return posted.Ok ? new(null, posted.Url) : new(posted.Message ?? "The provider refused the comment.");
    }

    private async Task<Applied> ContinueOpenPrAsync(Request request, WorkItemActor decider)
    {
        try
        {
            return request.WorkItemId is not null
                && await _workItems.SubmitHumanFeedbackInputAsync(request.WorkItemId, request.RequesterId, string.Empty, decider)
                    ? new(null)
                    : new("The work item no longer exists.");
        }
        catch (Exception ex) when (ex is HumanFeedbackRefusedException or RunClosedException)
        {
            return new(ex.Message);
        }
    }

    /// <summary>A no from a person leaves the run through on_rejected. A run that moved on has nothing to leave, so the request stays rejected.</summary>
    private async Task RejectOpenPrAsync(Request request, string? reason, WorkItemActor decider)
    {
        if (request.WorkItemId is null) return;
        try
        {
            await _workItems.RejectHumanFeedbackAsync(request.WorkItemId, request.RequesterId, reason, decider);
        }
        catch (Exception ex) when (ex is HumanFeedbackRefusedException or RunClosedException)
        {
            // The run is not waiting on this ask any more.
        }
    }

    private async Task<Applied> MergeAsync(Request request, WorkItemActor decider)
    {
        var payload = RequestPayloads.Merge.Read(request.Payload);
        if (request.WorkItemId is null || await _workItems.MergePullRequestAsync(decider, request.WorkItemId, payload.DeleteBranch, payload.HeadSha) is not { } result)
            return new("The work item has no run to merge.");
        if (result.Merged || result.FiredEdge == LoopOutputs.OnMerged)
            return new(null, payload.PrUrl);
        if (result.FiredEdge is { } fired)
            return new($"The run continued along {fired} instead of merging.");
        return new(result.Error ?? "The pull request was not merged.", KeepPending: !result.NoLongerHolds);
    }

    /// <summary>Delivers the answer to the one visit it was made for; once that visit is no longer open nothing is sent.</summary>
    private async Task<Applied> AnswerRunAsync(Request request)
    {
        var payload = RequestPayloads.AnswerRun.Read(request.Payload);
        try
        {
            return request.WorkItemId is not null
                && await _workItems.SubmitHumanFeedbackAnswerAsync(request.WorkItemId, payload.RunId, payload.RunNodeId, payload.Output, payload.Text)
                    ? new(null)
                    : new("The question this answer was for is no longer open, so nothing was sent.");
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

    /// <summary>Applies the edit if the item still holds what it did when asked, atomically on the WorkItem server.</summary>
    private async Task<Applied> EditWorkItemAsync(Request request, WorkItemActor decider)
    {
        if (request.WorkItemId is null)
            return new("The work item no longer exists.");
        var requestedBy = request.RequesterKind == RequesterKinds.Run ? (await _runs.GetByIdAsync(request.RequesterId))?.WorkItemId : null;
        var actor = decider with { Detail = $"edit request {request.Id} by {request.RequesterKind} {request.RequesterId}", WorkItemId = requestedBy };
        WorkItemEditResult result;
        try
        {
            result = await _workItems.ApplyEditAsync(
                actor, request.WorkItemId, RequestPayloads.WorkItemEdit.Read(request.Payload),
                RequestPayloads.WorkItemEditSnapshot.Read(request.Snapshot!));
        }
        catch (HttpRequestException)
        {
            return new("The WorkItem server cannot be reached; nothing was changed. Try again.", KeepPending: true);
        }
        if (result.Outcome != WorkItemEditOutcome.Applied)
            return new(result.Error, KeepPending: result.Outcome == WorkItemEditOutcome.Refused);

        // Every other pending edit of the item was made against the fields just replaced.
        await _events.StaleAsync(RequestKinds.WorkItemEdit, request.WorkItemId, _ => true, "The work item changed.");
        return new(null);
    }

    private async Task<RequestDecision> RefusedAsync(Guid id, CancellationToken ct)
        => await _requests.GetAsync(id, ct) is { } current
            ? new(RequestDecisionOutcome.NotPending, current)
            : new(RequestDecisionOutcome.NotFound, null);

    /// <param name="Error">Why it was not done; null when it was.</param>
    /// <param name="KeepPending">An error that is not final: the request stays pending.</param>
    private readonly record struct Applied(string? Error, string? Outcome = null, bool KeepPending = false);
}
