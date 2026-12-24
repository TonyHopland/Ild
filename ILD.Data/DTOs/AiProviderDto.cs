using System.ComponentModel.DataAnnotations;

namespace ILD.Data.DTOs;

/// <summary>Unsaved settings, to see which entries no launch would be given.</summary>
public class AiProviderNotUsedDto
{
    /// <summary>The stored provider they are for; null for a new one.</summary>
    public Guid? Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Type { get; set; } = string.Empty;

    public string? BaseUrl { get; set; }

    public string? Settings { get; set; }
}

public class AiProviderDto
{
    public string Id { get; set; } = string.Empty;

    [Required]
    [StringLength(128, MinimumLength = 1)]
    public string Name { get; set; } = string.Empty;

    [Required]
    [StringLength(64, MinimumLength = 1)]
    public string Type { get; set; } = string.Empty;

    // Optional at the DTO level. Some provider types (e.g. claude-code, which
    // authenticates via the locally-installed CLI's stored credentials) don't
    // need a base URL. The controller enforces it for the types that require it.
    [StringLength(512)]
    public string BaseUrl { get; set; } = string.Empty;

    [StringLength(4096)]
    public string? ApiKey { get; set; }

    /// <summary>Of the first agent; only read on create.</summary>
    public bool IsDefault { get; set; }

    /// <summary>0 = unlimited.</summary>
    [Range(0, 1000)]
    public int Parallelism { get; set; }

    public string? Config { get; set; }

    /// <summary>
    /// The CLI's own settings as one JSON object, under its own names, the model and MCP servers among them.
    /// Null on update leaves them unchanged; blank clears them.
    /// </summary>
    public string? Settings { get; set; }

    /// <summary>
    /// The UI-managed "Extra CLI arguments" value, folded into <see cref="Config"/>, which the controller keeps
    /// any other keys of. Null leaves it unchanged; blank clears it.
    /// </summary>
    public string? ExtraArgs { get; set; }

    /// <summary>Of the first agent; only read on create.</summary>
    public List<string>? Tags { get; set; }

    /// <summary>The first agent's name; blank means the provider's. Only read on create.</summary>
    [StringLength(128)]
    public string? AgentName { get; set; }

    public DateTime CreatedAt { get; set; }
}
