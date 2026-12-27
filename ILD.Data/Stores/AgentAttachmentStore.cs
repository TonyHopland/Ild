using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace ILD.Data.Stores;

public class AgentAttachmentStore : IAgentAttachmentStore
{
    private readonly AppDbContext _db;

    public AgentAttachmentStore(AppDbContext db) { _db = db; }

    public async Task RecordAsync(string workItemId, IEnumerable<Guid> attachmentIds, Guid loopRunId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        foreach (var id in attachmentIds)
            _db.AgentAttachments.Add(new AgentAttachment { AttachmentId = id, WorkItemId = workItemId, LoopRunId = loopRunId, CreatedAt = now });
        await _db.SaveChangesAsync(ct);
    }

    public Task<bool> IsAgentUploadedAsync(string workItemId, Guid attachmentId, CancellationToken ct = default)
        => _db.AgentAttachments.AsNoTracking().AnyAsync(a => a.AttachmentId == attachmentId && a.WorkItemId == workItemId, ct);

    public async Task<IReadOnlySet<Guid>> AgentUploadedAmongAsync(string workItemId, IReadOnlyCollection<Guid> attachmentIds, CancellationToken ct = default)
        => (await _db.AgentAttachments.AsNoTracking()
            .Where(a => a.WorkItemId == workItemId && attachmentIds.Contains(a.AttachmentId))
            .Select(a => a.AttachmentId)
            .ToListAsync(ct)).ToHashSet();

    public Task ForgetAsync(string workItemId, Guid attachmentId, CancellationToken ct = default)
        => _db.AgentAttachments.Where(a => a.AttachmentId == attachmentId && a.WorkItemId == workItemId).ExecuteDeleteAsync(ct);

    public async Task ForgetWorkItemAsync(string workItemId, CancellationToken ct = default)
        => await (await _db.AgentAttachments.OfThisServerAsync(_db, ct)).Where(a => a.WorkItemId == workItemId).ExecuteDeleteAsync(ct);
}
