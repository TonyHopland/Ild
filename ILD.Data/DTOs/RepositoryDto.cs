using System.ComponentModel.DataAnnotations;

namespace ILD.Data.DTOs;

public class RepositoryDto
{
    public string Id { get; set; } = string.Empty;

    [Required]
    [StringLength(256, MinimumLength = 1)]
    public string Name { get; set; } = string.Empty;

    [Required]
    [Url]
    [StringLength(2048)]
    public string CloneUrl { get; set; } = string.Empty;

    [StringLength(256)]
    public string DefaultBranch { get; set; } = "main";

    [StringLength(1024)]
    public string? WorktreesPath { get; set; }

    /// <summary>
    /// Raw text of the repository's custom <c>.env</c> file. Write-only from the
    /// client's perspective: it is accepted on create/update but never echoed back
    /// in plaintext (mirrors the provider API-key masking) — see
    /// <c>RepositoriesController</c>. Null/empty on update means "leave the stored
    /// value unchanged".
    /// </summary>
    [StringLength(16384)]
    public string? PreviewEnv { get; set; }

    /// <summary>
    /// Names of the package feeds the repository selects; the feeds' credentials go
    /// to its runs' processes. Null on update keeps the selection as it is.
    /// </summary>
    public List<string>? PackageFeeds { get; set; }

    /// <summary>Keep preview data between runs. Null on update keeps the stored value.</summary>
    public bool? KeepPreviewData { get; set; }

    /// <summary>0 = unlimited. Null on update keeps the stored value.</summary>
    [Range(0, 1000)]
    public int? Parallelism { get; set; }

    [Required]
    public string RemoteProviderId { get; set; } = string.Empty;

    /// <summary>The provider the issues are on when not with the code. Null on update keeps the stored value; empty means with the code.</summary>
    public string? IssueProviderId { get; set; }

    /// <summary><c>owner/repo</c>, or organisation and project, on <see cref="IssueProviderId"/>. Null on update keeps the stored value.</summary>
    [StringLength(512)]
    public string? IssueProject { get; set; }

    public ILD.Data.Enums.WorkItemStatus DefaultIntakeStatus { get; set; }
    public DateTime CreatedAt { get; set; }
}
