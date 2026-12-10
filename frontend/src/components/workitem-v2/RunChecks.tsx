import { useEffect, useState } from "react";
import type { RunCheckExecution, RunCheckWarning, RunChecksView } from "../../types";
import { loopRunService } from "../../services/auth";
import { Collapsible, failureMessage } from "./RunDetailSections";

type ChecksRead = { runId: string; view: RunChecksView } | { runId: string; failed: string };

/**
 * A run's checks as the server has them: the executions and the warnings at the
 * worktree's current tree. Read again when `progress` changes (the run moved on),
 * so a check that finished meanwhile shows. Null until read; a failed read is
 * reported as one, never as "no checks".
 */
function useRunChecks(runId: string, progress: string): ChecksRead | null {
  const [read, setRead] = useState<ChecksRead | null>(null);

  useEffect(() => {
    let cancelled = false;
    loopRunService.getChecks(runId).then(
      (view) => {
        if (!cancelled) setRead({ runId, view });
      },
      (error: unknown) => {
        if (!cancelled)
          setRead({ runId, failed: failureMessage(error, "The checks could not be read.") });
      },
    );
    return () => {
      cancelled = true;
    };
  }, [runId, progress]);

  return read?.runId === runId ? read : null;
}

function WarningItems({ warnings }: { warnings: RunCheckWarning[] }) {
  return (
    <ul>
      {warnings.map((warning) => (
        <li key={`${warning.check}:${warning.text}`}>
          <strong>{warning.check}</strong>: {warning.text}
        </li>
      ))}
    </ul>
  );
}

/**
 * What to see before a merge: a flaky test at the tested tree, or a check whose
 * definition in this branch differs from the base branch's. Shown at a Human or
 * PR approval; it never blocks one. A read that failed says so: no warnings would
 * otherwise look like nothing to warn about.
 */
export function CheckWarnings({ runId }: { runId: string }) {
  const read = useRunChecks(runId, "");
  if (!read) return null;
  const unread = "failed" in read ? read.failed : read.view.currentError;
  const warnings = "failed" in read ? [] : read.view.warnings;
  if (!unread && warnings.length === 0) return null;
  return (
    <div className="wiv2-check-warnings" role="alert" aria-label="Check warnings">
      <div className="wiv2-check-warnings-title">Check warnings</div>
      {unread && (
        <div>Flaky tests and changed check definitions could not be checked: {unread}</div>
      )}
      {warnings.length > 0 && <WarningItems warnings={warnings} />}
    </div>
  );
}

function shortTree(treeHash: string): string {
  return treeHash.slice(0, 12);
}

function duration(execution: RunCheckExecution): string {
  if (execution.durationSeconds === null) return "";
  const s = execution.durationSeconds;
  return s >= 60 ? `${Math.floor(s / 60)}m ${s % 60}s` : `${s}s`;
}

function ExecutionRow({ runId, execution }: { runId: string; execution: RunCheckExecution }) {
  const [log, setLog] = useState<{ text: string } | { error: string } | null>(null);
  const [loading, setLoading] = useState(false);

  const toggle = async () => {
    if (log) {
      setLog(null);
      return;
    }
    setLoading(true);
    try {
      setLog(await loopRunService.getCheckLog(runId, execution.id));
    } catch (error) {
      setLog({ error: failureMessage(error, "The log could not be read.") });
    } finally {
      setLoading(false);
    }
  };

  return (
    <div className="wiv2-run-entry">
      <div className="wiv2-run-entry-head">
        <span className="wiv2-run-entry-name">{execution.check}</span>
        <span className={`wiv2-check-state wiv2-check-state-${execution.state}`}>
          {execution.state}
        </span>
        <span className="wiv2-run-entry-meta">attempt {execution.attempt}</span>
        <code className="wiv2-run-entry-meta" title={execution.treeHash}>
          {shortTree(execution.treeHash)}
        </code>
        <span className="wiv2-run-entry-meta">{duration(execution)}</span>
        <button
          type="button"
          className="btn btn-sm btn-secondary"
          onClick={() => void toggle()}
          disabled={loading}
          aria-label={`${log ? "Hide" : "Show"} log of ${execution.check} attempt ${execution.attempt}`}
        >
          {loading ? "Loading…" : log ? "Hide log" : "Log"}
        </button>
      </div>
      {execution.error && <div className="wiv2-node-error">{execution.error}</div>}
      {log &&
        ("error" in log ? (
          <div className="wiv2-node-error">{log.error}</div>
        ) : (
          <pre className="wiv2-node-pre">{log.text || "(empty log)"}</pre>
        ))}
    </div>
  );
}

/**
 * The checks ILD ran in this run: each execution with its tree, attempt, state
 * and duration and a viewable log, and the warnings at the current tree. This
 * history is for people; an agent reads results through the check tools.
 */
export function RunChecksSection({ runId, progress }: { runId: string; progress: string }) {
  const read = useRunChecks(runId, progress);
  if (!read) return null;
  if ("failed" in read)
    return <div className="wiv2-run-hint">Checks could not be read: {read.failed}</div>;
  const { view } = read;
  // An execution passed over for a stored result is the same attempt as the one that holds it.
  const executions = view.executions.filter((e) => e.supersededById === null);
  if (executions.length === 0) return null;
  return (
    <Collapsible title={`Checks (${executions.length})`}>
      {view.currentError && (
        <div className="wiv2-run-hint">Current results unavailable: {view.currentError}</div>
      )}
      {view.warnings.length > 0 && (
        <div className="wiv2-check-warnings" role="alert" aria-label="Check warnings">
          <WarningItems warnings={view.warnings} />
        </div>
      )}
      {executions.map((execution) => (
        <ExecutionRow key={execution.id} runId={runId} execution={execution} />
      ))}
    </Collapsible>
  );
}
