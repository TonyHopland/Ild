using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace ILD.Data.Stores;

public sealed class IssueCommentProposalStore : IIssueCommentProposalStore
{
    private readonly AppDbContext _db;
    private readonly AgentProposals<IssueCommentProposal, IssueCommentProposalStatus> _proposals;

    public IssueCommentProposalStore(AppDbContext db)
    {
        _db = db;
        _proposals = new(db);
    }

    public Task<IssueCommentProposal> ProposeAsync(IssueCommentProposal proposal, CancellationToken ct)
        => _proposals.ProposeAsync(
            proposal,
            p => p.WorkItemId == proposal.WorkItemId,
            _ => Task.FromResult<IssueCommentProposal?>(null),
            () => proposal,
            ct);

    public async Task<IReadOnlyList<IssueCommentProposal>> ListForWorkItemAsync(
        string workItemId, IssueCommentProposalStatus? status, CancellationToken ct)
    {
        var matching = _db.IssueCommentProposals.AsNoTracking().Where(p => p.WorkItemId == workItemId);
        if (status is { } s) matching = matching.Where(p => p.Status == s);
        return await _proposals.NewestFirstAsync(matching, ct);
    }

    public async Task<IReadOnlyList<IssueCommentProposal>> ListPendingForWorkItemsAsync(
        IReadOnlyCollection<string> workItemIds, CancellationToken ct)
        => workItemIds.Count == 0
            ? []
            : await _db.IssueCommentProposals.AsNoTracking()
                .Where(p => workItemIds.Contains(p.WorkItemId) && p.Status == IssueCommentProposalStatus.Pending)
                .ToListAsync(ct);

    public Task<IssueCommentProposal?> GetAsync(Guid id, CancellationToken ct)
        => _proposals.FindAsync(id, ct);

    public Task<int> ClaimApprovalAsync(Guid id, string decidedBy, CancellationToken ct)
        => _proposals.DecideAsync(id, IssueCommentProposalStatus.Approved, null, DateTime.UtcNow,
            s => s.SetProperty(p => p.DecidedBy, decidedBy), ct);

    public Task<int> RecordPostedAsync(Guid id, string? commentUrl, CancellationToken ct)
        => _db.IssueCommentProposals
            .Where(p => p.Id == id && p.Status == IssueCommentProposalStatus.Approved)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.PostedCommentUrl, commentUrl), ct);

    public Task<int> RevertToStaleAsync(Guid id, string? failureMessage, CancellationToken ct)
        => _db.IssueCommentProposals
            .Where(p => p.Id == id && p.Status == IssueCommentProposalStatus.Approved)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Status, IssueCommentProposalStatus.Stale)
                .SetProperty(p => p.DecidedBy, (string?)null)
                .SetProperty(p => p.FailureMessage, failureMessage)
                .SetProperty(p => p.DecidedAt, DateTime.UtcNow), ct);

    public Task<int> RejectAsync(Guid id, string? reason, string decidedBy, CancellationToken ct)
        => _proposals.RejectAsync(id, reason, s => s.SetProperty(p => p.DecidedBy, decidedBy), ct);

    public async Task<int> StalePendingExceptForUrlAsync(string workItemId, string? currentUrl, CancellationToken ct)
        => (await _proposals.StalePendingAsync(p => p.WorkItemId == workItemId && p.IssueUrl != currentUrl, DateTime.UtcNow, ct)).Count;
}
