using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

public sealed class IssueCommentProposalService : IIssueCommentProposalService
{
    private const string LinkChanged = "The work item's linked issue changed, so the comment was not posted.";

    private readonly IIssueCommentProposalStore _proposals;
    private readonly IWorkItemManager _workItems;
    private readonly IWorkItemIssueLinkStore _links;
    private readonly IIssueLinkService _linkService;
    private readonly IIssueTracker _tracker;
    private readonly IWorkItemNotifier _notifier;

    public IssueCommentProposalService(
        IIssueCommentProposalStore proposals,
        IWorkItemManager workItems,
        IWorkItemIssueLinkStore links,
        IIssueLinkService linkService,
        IIssueTracker tracker,
        IWorkItemNotifier notifier)
    {
        _proposals = proposals;
        _workItems = workItems;
        _links = links;
        _linkService = linkService;
        _tracker = tracker;
        _notifier = notifier;
    }

    public async Task<IssueCommentProposalResult> ProposeAsync(
        string workItemId, string body, Guid? runId, Guid? chatSessionId, CancellationToken ct, Guid? externalGrantId = null)
    {
        if (await _workItems.GetWorkItemAsync(workItemId) is null)
            return new(IssueCommentProposalOutcome.NotFound);

        using var held = await _linkService.LockAsync(workItemId, ct);
        if (await _links.GetUrlAsync(workItemId, ct) is not { } issueUrl)
            return new(IssueCommentProposalOutcome.NotLinked);

        var proposal = await _proposals.ProposeAsync(new IssueCommentProposal
        {
            WorkItemId = workItemId,
            IssueUrl = issueUrl,
            Body = body,
            CreatedByLoopRunId = runId,
            CreatedByChatSessionId = chatSessionId,
            CreatedByExternalGrantId = externalGrantId,
        }, ct);
        await _notifier.IssueCommentProposalsChangedAsync(workItemId);
        return new(IssueCommentProposalOutcome.Created, proposal);
    }

    public async Task<IssueCommentDecision> ApproveAsync(Guid id, string decidedBy, CancellationToken ct)
    {
        if (await _proposals.GetAsync(id, ct) is not { } proposal)
            return new(IssueCommentDecisionOutcome.NotFound, null);
        if (proposal.Status != IssueCommentProposalStatus.Pending)
            return new(IssueCommentDecisionOutcome.NotPending, proposal);

        // Claimed before posting so that of two approvals only one posts; a refused or
        // failed post gives the claim back as Stale.
        if (await _proposals.ClaimApprovalAsync(id, decidedBy, ct) == 0)
            return await RefusedAsync(id, ct);

        // The claim is held, so what follows does not stop for a caller that went away.
        string? error;
        string? postedUrl = null;
        try
        {
            (error, postedUrl) = await PostAsync(proposal);
        }
        catch
        {
            await _proposals.RevertToStaleAsync(id, "Posting failed unexpectedly. Nothing is known to have been posted.", CancellationToken.None);
            await _notifier.IssueCommentProposalsChangedAsync(proposal.WorkItemId);
            throw;
        }

        if (error is null)
            await _proposals.RecordPostedAsync(id, postedUrl, CancellationToken.None);
        else
            await _proposals.RevertToStaleAsync(id, error, CancellationToken.None);
        await _notifier.IssueCommentProposalsChangedAsync(proposal.WorkItemId);
        return new(error is null ? IssueCommentDecisionOutcome.Approved : IssueCommentDecisionOutcome.Stale,
            await _proposals.GetAsync(id, CancellationToken.None), error);
    }

    public async Task<IssueCommentDecision> RejectAsync(Guid id, string? reason, string decidedBy, CancellationToken ct)
    {
        if (await _proposals.RejectAsync(id, reason, decidedBy, ct) == 0)
            return await RefusedAsync(id, ct);
        var proposal = await _proposals.GetAsync(id, ct);
        await _notifier.IssueCommentProposalsChangedAsync(proposal!.WorkItemId);
        return new(IssueCommentDecisionOutcome.Rejected, proposal);
    }

    /// <summary>
    /// Posts under the work item's link lock, so a link change cannot slip between the check that the
    /// proposal still targets the linked issue and the post.
    /// </summary>
    private async Task<(string? Error, string? Url)> PostAsync(IssueCommentProposal proposal)
    {
        using var held = await _linkService.LockAsync(proposal.WorkItemId, CancellationToken.None);
        if (await _links.GetUrlAsync(proposal.WorkItemId, CancellationToken.None) != proposal.IssueUrl)
            return (LinkChanged, null);
        if (await _workItems.GetWorkItemAsync(proposal.WorkItemId) is not { } workItem)
            return ("The work item no longer exists, so the comment was not posted.", null);

        var posted = await _tracker.CommentAsync(workItem.RepositoryId, proposal.IssueUrl, proposal.Body, CancellationToken.None);
        return posted.Ok ? (null, posted.Url) : (posted.Message ?? "The provider refused the comment.", null);
    }

    private async Task<IssueCommentDecision> RefusedAsync(Guid id, CancellationToken ct)
        => await _proposals.GetAsync(id, ct) is { } current
            ? new(IssueCommentDecisionOutcome.NotPending, current)
            : new(IssueCommentDecisionOutcome.NotFound, null);
}
