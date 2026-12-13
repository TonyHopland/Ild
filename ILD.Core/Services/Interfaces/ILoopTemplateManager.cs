using ILD.Data;
using ILD.Data.DTOs;
using Microsoft.Extensions.Logging;
using ILD.Data.Enums;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
namespace ILD.Core.Services.Interfaces;

public interface ILoopTemplateManager
{
    Task<Guid> CreateLoopTemplateAsync(string name, string description, LoopTemplateGraph graph, RecoveryPolicy recoveryPolicy = RecoveryPolicy.AutoResume);
    Task<LoopTemplate?> GetLoopTemplateAsync(Guid templateId);
    Task<LoopTemplate?> GetLatestVersionAsync(Guid templateId);
    Task<IEnumerable<LoopTemplate>> GetAllLoopTemplatesAsync(int skip = 0, int take = 100, bool includeArchived = false);
    Task ArchiveLoopTemplateAsync(Guid templateId);
    Task UnarchiveLoopTemplateAsync(Guid templateId);

    /// <summary>
    /// A Loop Editor save: the next version of the template, and the name,
    /// description and policy with it. Naming the loop template request it was
    /// reviewed from approves that request when it can still be; any other pending
    /// request of the template goes stale. An invalid graph throws
    /// <see cref="InvalidOperationException"/>.
    /// </summary>
    Task<LoopTemplateVersionSave> SaveNewVersionAsync(
        Guid templateId, string name, string description, LoopTemplateGraph graph, RecoveryPolicy recoveryPolicy, LoopTemplateRequestSave? fromRequest = null);

    /// <summary>
    /// A loop template request's approval, which has claimed the request already: its document as the next version, only
    /// while the request's base version is the latest. A template that has moved on writes nothing and is a conflict.
    /// </summary>
    Task<LoopTemplateVersionSave> SaveRequestAsync(Request request);

    /// <summary>
    /// Check a proposed <c>ild-loop-template/v2</c> document the way a Loop Editor
    /// save is checked, upgrading a v1 document first; a valid one comes back as
    /// the document a save of it would store.
    /// </summary>
    ProposedLoopDocument CheckProposedDocument(string document);
    Task<Guid> CloneLoopTemplateAsync(Guid sourceTemplateId, string newName);
    Task<LoopTemplateVersion> GetVersionAsync(Guid templateId, int version);
    Task<IEnumerable<LoopTemplateVersion>> GetVersionsAsync(Guid templateId);
    Task<LoopTemplateGraph?> GetLatestGraphAsync(Guid templateId);
    /// <summary>
    /// <paramref name="template"/>'s latest version number and its document as the
    /// text <c>get_loop_template</c> returns: what an Edit List applies to. Null
    /// when the template has no saved version.
    /// </summary>
    Task<(int Version, string Document)?> GetLatestDocumentAsync(LoopTemplate template);
    Task<LoopTemplateGraph?> GetVersionGraphAsync(Guid templateId, int versionNumber);
    Task<(bool Valid, IReadOnlyList<string> Errors)> ValidateGraphAsync(LoopTemplateGraph graph);

    /// <summary>Deletes the template, making its pending requests stale; they are returned to be announced.</summary>
    Task<IReadOnlyList<Request>> DeleteLoopTemplateAsync(Guid templateId);
}
