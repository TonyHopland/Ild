using ILD.Data.Entities;

namespace ILD.Data.DTOs;

/// <summary>What <b>Open agent</b> used on a run with one agent: the part of the run's totals that no step spent.</summary>
public sealed record AgentTerminalUsageTotals(string Agent, long InputTokens, long OutputTokens, decimal? CostUsd)
{
    public static IReadOnlyList<AgentTerminalUsageTotals> PerAgent(IEnumerable<AgentTerminalUsage> usage)
        => usage
            .GroupBy(u => u.AgentName)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new AgentTerminalUsageTotals(
                g.Key, g.Sum(u => u.InputTokens), g.Sum(u => u.OutputTokens),
                g.Any(u => u.CostUsd is not null) ? g.Sum(u => u.CostUsd ?? 0m) : null))
            .ToList();
}
