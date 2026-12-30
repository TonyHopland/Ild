import { LoopRun } from "../../types";
import { formatCost, formatTokens } from "../../utils/cost";

/**
 * Compact "this loop cost $X" summary for a run, shown on the work-item detail
 * panel. Renders nothing when the run has no token/cost data (e.g. a run with
 * no AI nodes, or before any AI node has reported usage).
 */
export default function RunCostSummary({ run }: { run: LoopRun }) {
  const input = run.totalInputTokens ?? 0;
  const output = run.totalOutputTokens ?? 0;
  const cost = formatCost(run.totalCostUsd);

  if (input === 0 && output === 0 && cost === null) return null;

  return (
    <div className="wiv2-run-cost" aria-label="AI cost and token usage for this run">
      {cost !== null && (
        <span className="wiv2-run-cost-item">
          <span className="wiv2-run-cost-value">{cost}</span>
          <span className="wiv2-run-cost-label">cost</span>
        </span>
      )}
      <span className="wiv2-run-cost-item">
        <span className="wiv2-run-cost-value">{formatTokens(input)}</span>
        <span className="wiv2-run-cost-label">in</span>
      </span>
      <span className="wiv2-run-cost-item">
        <span className="wiv2-run-cost-value">{formatTokens(output)}</span>
        <span className="wiv2-run-cost-label">out</span>
      </span>
      {run.agentTerminalUsage?.map((used) => (
        <span key={used.agent} className="wiv2-run-cost-part">
          of which Open agent ({used.agent}):{" "}
          {[
            formatCost(used.costUsd),
            `${formatTokens(used.inputTokens)} in`,
            `${formatTokens(used.outputTokens)} out`,
          ]
            .filter(Boolean)
            .join(" · ")}
        </span>
      ))}
      <style>{`
        .wiv2-run-cost {
          display: flex;
          flex-wrap: wrap;
          gap: 0.15rem 0.9rem;
          padding: 0.15rem 0.25rem;
          font-size: 0.75rem;
        }
        .wiv2-run-cost-item { display: flex; align-items: baseline; gap: 0.25rem; }
        .wiv2-run-cost-part { flex-basis: 100%; min-width: 0; overflow-wrap: anywhere; color: var(--text-3); }
        .wiv2-run-cost-value { font-weight: 600; color: var(--text); }
        .wiv2-run-cost-label { font-size: 0.65rem; color: var(--text-3); text-transform: uppercase; letter-spacing: 0.03em; }
      `}</style>
    </div>
  );
}
