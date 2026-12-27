using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using ILD.Data.Enums;

namespace ILD.Data.Entities;

public class Repository : IHasUpdatedAt
{
    [Key]
    public Guid Id { get; set; }

    [Required]
    [MaxLength(256)]
    public string Name { get; set; } = string.Empty;

    [Required]
    [ForeignKey("RemoteProvider")]
    public Guid RemoteProviderId { get; set; }

    /// <summary>The provider the repository's issues are on when they are not kept with the code, or null.</summary>
    public Guid? IssueProviderId { get; set; }

    /// <summary>The project there: <c>owner/repo</c>, or the organisation and project on Azure DevOps. Set with <see cref="IssueProviderId"/>.</summary>
    [MaxLength(512)]
    public string? IssueProject { get; set; }

    [Required]
    [MaxLength(2048)]
    public string CloneUrl { get; set; } = string.Empty;

    [MaxLength(128)]
    public string? DefaultBranch { get; set; }

    [MaxLength(1024)]
    public string? WorktreesPath { get; set; }

    /// <summary>
    /// Raw text of a repository-wide custom <c>.env</c> file, injected into every
    /// preview process (install steps and services) as a baseline the committed
    /// <c>ild.config.json</c> per-service env can still override. Holds uncommitted
    /// secrets and machine-specific config, so it is encrypted at rest via
    /// <see cref="ILD.Data.Security.SecretProtector"/>. The column width and the
    /// value converter are owned by <c>AppDbContext.ConfigureSecretProtection</c>,
    /// which sizes it for the encrypted envelope (no <c>[MaxLength]</c> here, so the
    /// two can't drift); the plaintext input cap lives on <c>RepositoryDto</c>.
    /// Stored verbatim (comments/formatting preserved) and parsed at injection time.
    /// </summary>
    public string? PreviewEnv { get; set; }

    /// <summary>
    /// Whether the preview's named volumes are one folder per repository, shared by
    /// every work item and run, instead of a fresh folder per run. While on, only one
    /// preview of the repository runs at a time.
    /// </summary>
    public bool KeepPreviewData { get; set; }

    /// <summary>
    /// Max work items of this repository in progress at once. 0 means unlimited.
    /// </summary>
    public int Parallelism { get; set; }

    public WorkItemStatus DefaultIntakeStatus { get; set; }

    /// <summary>
    /// The permissions a new work item of this repository starts with, and an item
    /// first seen without any gets (ADR-0047). Changing them leaves existing items as they are.
    /// </summary>
    public WorkItemPermissions DefaultWorkItemPermissions { get; set; } = WorkItemPermissions.Defaults();

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }

    [ForeignKey(nameof(RemoteProviderId))]
    public RemoteProvider RemoteProvider { get; set; } = null!;

    public List<RepositoryPackageFeed> PackageFeeds { get; set; } = new();
}
