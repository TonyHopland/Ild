namespace ILD.Data.Stores.Interfaces;

/// <summary>Which attachments of a work item a run agent uploaded (ADR-0044).</summary>
public interface IAgentAttachmentStore
{
    Task RecordAsync(string workItemId, IEnumerable<Guid> attachmentIds, Guid loopRunId, CancellationToken ct = default);

    Task<bool> IsAgentUploadedAsync(string workItemId, Guid attachmentId, CancellationToken ct = default);

    /// <summary>The ids among <paramref name="attachmentIds"/> that an agent uploaded to the item.</summary>
    Task<IReadOnlySet<Guid>> AgentUploadedAmongAsync(string workItemId, IReadOnlyCollection<Guid> attachmentIds, CancellationToken ct = default);

    Task ForgetAsync(string workItemId, Guid attachmentId, CancellationToken ct = default);

    Task ForgetWorkItemAsync(string workItemId, CancellationToken ct = default);
}
