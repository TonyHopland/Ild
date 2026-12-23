using System.ComponentModel.DataAnnotations;

namespace ILD.Data.DTOs;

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
    // need a base URL or model. The controller enforces the base URL for the
    // types that require it; a model may be left to Configure in CLI.
    [StringLength(512)]
    public string BaseUrl { get; set; } = string.Empty;

    [StringLength(Entities.AiAgent.MaxModelLength)]
    public string Model { get; set; } = string.Empty;

    [StringLength(4096)]
    public string? ApiKey { get; set; }

    /// <summary>Of the first agent; only read on create.</summary>
    public bool IsDefault { get; set; }

    /// <summary>0 = unlimited.</summary>
    [Range(0, 1000)]
    public int Parallelism { get; set; }

    public string? Config { get; set; }

    /// <summary>
    /// The UI-managed "Custom MCP servers (JSON)" value. Non-secret, so it is
    /// surfaced to and accepted from the AI Providers form, as is
    /// <see cref="ExtraArgs"/>; the rest of <see cref="Config"/> is not. The
    /// controller folds it into <see cref="Config"/> on create/update, preserving
    /// any other keys already stored there.
    /// </summary>
    public string? CustomMcpServersJson { get; set; }

    /// <summary>
    /// The UI-managed "Extra CLI arguments" value, folded into <see cref="Config"/>
    /// like <see cref="CustomMcpServersJson"/>. Null leaves it unchanged; blank clears it.
    /// </summary>
    public string? ExtraArgs { get; set; }

    /// <summary>The UI-managed "Custom OpenCode config (JSON)" value, folded into <see cref="Config"/> like <see cref="ExtraArgs"/>.</summary>
    public string? OpencodeConfigJson { get; set; }

    /// <summary>Of the first agent; only read on create.</summary>
    public List<string>? Tags { get; set; }

    /// <summary>The first agent's name; blank means the provider's. Only read on create.</summary>
    [StringLength(128)]
    public string? AgentName { get; set; }

    public DateTime CreatedAt { get; set; }
}
