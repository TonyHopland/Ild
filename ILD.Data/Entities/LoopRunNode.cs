using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using ILD.Data.Enums;

namespace ILD.Data.Entities;

public class LoopRunNode
{
    [Key]
    public Guid Id { get; set; }

    [Required]
    [ForeignKey("LoopRun")]
    public Guid LoopRunId { get; set; }

    [Required]
    [ForeignKey("LoopNode")]
    public Guid LoopNodeId { get; set; }

    public string? NodeLabel { get; set; }

    public LoopRunNodeStatus Status { get; set; }

    public string? Output { get; set; }

    public string? Error { get; set; }

    public string? EffectiveInput { get; set; }

    // Previous LoopRunNode in this run; nullable for the entry node.
    public Guid? PreviousNodeId { get; set; }

    // The LoopNodeEdge the engine traversed to enter this node visit; null
    // for the entry visit. Attribution for the run timeline and the event log
    // — no safety net reads it (see LoopRun.AiTraversalCount, ADR-0018).
    public Guid? IncomingEdgeId { get; set; }

    public DateTime? StartedAt { get; set; }

    public DateTime? CompletedAt { get; set; }

    // AI token/cost accounting captured from the agent CLI's own usage
    // reporting. Null for non-AI nodes and for AI turns where the provider
    // reported no usage. CostUsd is null when the CLI reports no monetary cost
    // (e.g. subscription-auth providers). Aggregated per run/template by the
    // analytics dashboard.
    public long? InputTokens { get; set; }

    public long? OutputTokens { get; set; }

    public decimal? CostUsd { get; set; }

    // The AI provider (by configured name) that executed this node, stamped on
    // every successful AI node so the analytics dashboard can attribute
    // tokens/cost per provider. Null for non-AI nodes.
    public string? AiProvider { get; set; }

    // Cache parts of InputTokens, the turns the visit took (a woken session has several) and the
    // model id(s) that spent the tokens, when the CLI reports them.
    public long? CacheReadTokens { get; set; }

    public long? CacheWriteTokens { get; set; }

    public int? Turns { get; set; }

    // The shell commands the agent ran in this visit that were a check's command or alias but did not go through the
    // check shim (ADR-0045). Null when the visit measured none: not an AI node, or a repository with no checks.
    public int? CheckShimBypasses { get; set; }

    public string? Model { get; set; }

    // The agent CLI's session id for this visit, written as soon as the adapter
    // reports it (so it survives a non-zero exit). What Resume continues from.
    public string? AiSessionId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [ForeignKey(nameof(LoopRunId))]
    public LoopRun LoopRun { get; set; } = null!;

    [ForeignKey(nameof(LoopNodeId))]
    public LoopNode LoopNode { get; set; } = null!;
}
