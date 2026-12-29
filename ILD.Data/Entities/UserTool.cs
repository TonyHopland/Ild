using System.ComponentModel.DataAnnotations;
using ILD.Data.Enums;

namespace ILD.Data.Entities;

/// <summary>
/// A tool listed in Settings, which every run and chat gets from the toolchain store: what to install, and the version
/// installed now, which stays in use while another is installed or an install fails.
/// </summary>
public class UserTool
{
    public const int MaxNameLength = 64;
    public const int MaxSpecLength = 200;
    public const int MaxScriptLength = 64 * 1024;
    public const int MaxBinFolderLength = 200;

    [Key]
    public Guid Id { get; set; }

    /// <summary>Unique, and fixed once added: it names the folder the tool is mounted at.</summary>
    [Required]
    [MaxLength(MaxNameLength)]
    public string Name { get; set; } = string.Empty;

    public UserToolKind Kind { get; set; }

    /// <summary>The mise tool spec of a <see cref="UserToolKind.ByName"/> entry.</summary>
    [MaxLength(MaxSpecLength)]
    public string? Spec { get; set; }

    /// <summary>The install script of a <see cref="UserToolKind.ByScript"/> entry.</summary>
    [MaxLength(MaxScriptLength)]
    public string? Script { get; set; }

    /// <summary>The folder inside the script's that holds the programs; empty for that folder itself.</summary>
    [MaxLength(MaxBinFolderLength)]
    public string BinFolder { get; set; } = string.Empty;

    /// <summary>Counts edits and requests to install, so an install that was overtaken by one is not recorded.</summary>
    [ConcurrencyCheck]
    public int Revision { get; set; }

    public UserToolState State { get; set; }

    /// <summary>Whether the definition changed since the installed version was, so that it is installed again however new it is.</summary>
    public bool Reinstall { get; set; }

    /// <summary>The installed version's zone in the store; null when none is installed.</summary>
    [ConcurrencyCheck]
    public Guid? InstallId { get; set; }

    [MaxLength(100)]
    public string? Version { get; set; }

    /// <summary>The <c>PATH</c> entries of the installed version, as a JSON list.</summary>
    public string? PathJson { get; set; }

    /// <summary>The variables of the installed version, as a JSON object.</summary>
    public string? VariablesJson { get; set; }

    /// <summary>Why the last install failed.</summary>
    public string? Error { get; set; }

    /// <summary>The end of the last install's log.</summary>
    public string? Log { get; set; }

    /// <summary>When an install or a look for a newer version last ended.</summary>
    public DateTime? CheckedAt { get; set; }

    public DateTime CreatedAt { get; set; }
}
