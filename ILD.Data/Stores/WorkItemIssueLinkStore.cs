using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace ILD.Data.Stores;

public sealed class WorkItemIssueLinkStore : IWorkItemIssueLinkStore
{
    private readonly AppDbContext _db;

    public WorkItemIssueLinkStore(AppDbContext db) => _db = db;

    public Task<string?> GetUrlAsync(string workItemId, CancellationToken ct = default)
        => _db.WorkItemIssueLinks.AsNoTracking()
            .Where(l => l.WorkItemId == workItemId)
            .Select(l => (string?)l.IssueUrl)
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyDictionary<string, string>> GetUrlsAsync(IReadOnlyCollection<string> workItemIds, CancellationToken ct = default)
        => workItemIds.Count == 0
            ? new Dictionary<string, string>()
            : await _db.WorkItemIssueLinks.AsNoTracking()
                .Where(l => workItemIds.Contains(l.WorkItemId))
                .ToDictionaryAsync(l => l.WorkItemId, l => l.IssueUrl, ct);

    public async Task<bool> SetAsync(string workItemId, string issueUrl, string? updatedBy, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var existing = await _db.WorkItemIssueLinks.FirstOrDefaultAsync(l => l.WorkItemId == workItemId, ct);
        if (existing is null)
        {
            _db.WorkItemIssueLinks.Add(new WorkItemIssueLink { WorkItemId = workItemId, IssueUrl = issueUrl, UpdatedAt = now, UpdatedBy = updatedBy });
            await _db.SaveChangesAsync(ct);
            return true;
        }
        if (existing.IssueUrl == issueUrl) return false;
        existing.IssueUrl = issueUrl;
        existing.UpdatedAt = now;
        existing.UpdatedBy = updatedBy;
        await _db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> RemoveAsync(string workItemId, CancellationToken ct = default)
        => await _db.WorkItemIssueLinks.Where(l => l.WorkItemId == workItemId).ExecuteDeleteAsync(ct) > 0;

    public async Task AddProposalLinkAsync(WorkItemEditProposalIssueLink link, CancellationToken ct = default)
    {
        _db.WorkItemEditProposalIssueLinks.Add(link);
        await _db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyDictionary<Guid, WorkItemEditProposalIssueLink>> GetProposalLinksAsync(
        IReadOnlyCollection<Guid> proposalIds, CancellationToken ct = default)
        => proposalIds.Count == 0
            ? new Dictionary<Guid, WorkItemEditProposalIssueLink>()
            : await _db.WorkItemEditProposalIssueLinks.AsNoTracking()
                .Where(l => proposalIds.Contains(l.ProposalId))
                .ToDictionaryAsync(l => l.ProposalId, ct);

    public Task RemoveProposalLinksOfWorkItemAsync(string workItemId, CancellationToken ct = default)
        => _db.WorkItemEditProposalIssueLinks.Where(l => l.WorkItemId == workItemId).ExecuteDeleteAsync(ct);
}
