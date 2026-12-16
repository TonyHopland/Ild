using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Data.Stores.Interfaces;

public record TemplateGraph(
    LoopTemplate Template,
    LoopTemplateVersion Version,
    IReadOnlyList<LoopNode> Nodes,
    IReadOnlyList<LoopNodeEdge> Edges);

/// <summary>One node config of the latest version of a template.</summary>
public sealed record LatestNodeConfig(Guid TemplateId, string TemplateName, string? Config);

/// <summary>
/// A new version of an existing template, with the name, description and policy
/// a save writes alongside it. <see cref="Version"/>, <see cref="Nodes"/> and
/// <see cref="Edges"/> are ready to insert except for the version number, which
/// the store assigns; <see cref="Document"/> is the same loop as an
/// <c>ild-loop-template/v2</c> document, to compare with a request.
/// </summary>
public sealed record LoopTemplateVersionWrite(
    Guid TemplateId,
    string Name,
    string Description,
    RecoveryPolicy RecoveryPolicy,
    LoopTemplateVersion Version,
    IReadOnlyList<LoopNode> Nodes,
    IReadOnlyList<LoopNodeEdge> Edges,
    string Document);

/// <summary>The loop template request a Loop Editor save was reviewed from, and who saved it.</summary>
public sealed record LoopTemplateRequestSave(Guid RequestId, string DecidedBy);

public interface ILoopTemplateStore
{
    Task<LoopTemplate?> GetByIdAsync(Guid id);
    Task<LoopTemplate?> GetByVersionIdAsync(Guid versionId);
    Task<TemplateGraph?> GetTemplateGraphByVersionIdAsync(Guid versionId);
    Task<IReadOnlyList<LoopTemplate>> GetAllAsync(int skip = 0, int take = 100, bool includeArchived = false);
    Task<LoopTemplateVersion?> GetLatestVersionAsync(Guid templateId);
    Task<LoopTemplateVersion?> GetVersionByIdAsync(Guid versionId);
    Task<LoopTemplateVersion?> GetVersionAsync(Guid templateId, int versionNumber);
    Task<IReadOnlyList<LoopTemplateVersion>> GetVersionsAsync(Guid templateId);
    Task<IReadOnlyList<LoopNode>> GetNodesForVersionAsync(Guid versionId);

    /// <summary>
    /// Every node config of the latest version of each non-archived template, in
    /// one query, ordered by template name then id.
    /// </summary>
    Task<IReadOnlyList<LatestNodeConfig>> GetLatestNodeConfigsOfLiveTemplatesAsync();
    Task<IReadOnlyList<LoopNodeEdge>> GetEdgesForVersionAsync(Guid versionId);
    Task CreateTemplateAsync(LoopTemplate template);
    Task UpdateTemplateAsync(LoopTemplate template);
    Task SetArchivedAsync(Guid templateId, bool archived);

    /// <summary>
    /// Delete the template and make its pending requests stale, in one
    /// transaction: with no template left to save to they could never be decided.
    /// </summary>
    Task<IReadOnlyList<Request>> DeleteTemplateAsync(LoopTemplate template);

    /// <summary>
    /// Save <paramref name="write"/> as the template's next version and make every
    /// pending request of the template stale, except the one it approves, in one
    /// transaction. Every save of a new version of an existing template goes through here.
    /// <paramref name="from"/> names the request the save comes from: it is approved
    /// only while it is pending, of this template, and made against the version this
    /// save follows; otherwise the save is a plain save and the request goes stale with the rest.
    /// </summary>
    Task<LoopTemplateVersionSave> AddVersionAsync(
        LoopTemplateVersionWrite write, LoopTemplateRequestSave? from, CancellationToken ct);

    /// <summary>
    /// A request's own approval, which has claimed the request already: <paramref name="write"/> as the
    /// template's next version, only while that is the one after <paramref name="baseVersion"/>. Otherwise
    /// nothing is written and the outcome is a conflict.
    /// </summary>
    Task<LoopTemplateVersionSave> SaveClaimedAsync(
        LoopTemplateVersionWrite write, int baseVersion, CancellationToken ct);
    Task CreateVersionAsync(LoopTemplateVersion version);
    Task CreateNodesAsync(IReadOnlyList<LoopNode> nodes);
    Task CreateEdgesAsync(IReadOnlyList<LoopNodeEdge> edges);
    Task DeleteNodesForVersionAsync(Guid versionId);
    Task DeleteEdgesForVersionAsync(Guid versionId);
    Task DeleteVersionsForTemplateAsync(Guid templateId);
    Task SaveChangesAsync();
}
