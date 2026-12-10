import { useEffect, useState } from "react";
import type { RunCheckExecution, RunChecksView } from "../../types";
import { loopRunService } from "../../services/auth";
import { Collapsible, failureMessage } from "./RunDetailSections";

/**
 * A run's checks as the server has them: the executions and the warnings at the
 * worktree's current tree. Read again when `progress` changes (the run moved on),
 * so a check that finished meanwhile shows; a failed read leaves nothing shown.
 */
type ChecksRead = { runId: string; view: RunChecksView } | { runId: string; failed: string };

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

/**
 * What to see before a merge: a flaky test at the tested tree, or a check whose
 * definition in this branch differs from the base branch's. Shown at a Human or
 * PR approval; it never blocks one.
 */
export function CheckWarnings({ runId }: { runId: string }) {
  const read = useRunChecks(runId, "");
  if (!read) return null;
  // A read that failed says so: no warnings would otherwise look like nothing to warn about.
  const unread = "failed" in read ? read.failed : read.view.currentError;
  const warnings = "failed" in read ? [] : read.view.warnings;
  if (!unread && warnings.length === 0) return null;
  return (
    <div className="wiv2-check-warnings" role="alert" aria-label="Check warnings">
      <div className="wiv2-check-warnings-title">Check warnings</div>
      {unread && (
        <div>Flaky tests and changed check definitions could not be checked: {unread}</div>
      )}
      <ul>
        {warnings.map((warning) => (
          <li key={`${warning.check}:${warning.text}`}>
            <strong>{warning.check}</strong>: {warning.text}
          </li>
        ))}
      </ul>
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
  const view = read && "view" in read ? read.view : null;
  // An execution passed over for a stored result is the same attempt as the one that holds it.
  const executions = view?.executions.filter((e) => e.supersededById === null) ?? [];
  if (!view || executions.length === 0) return null;
  return (
    <Collapsible title={`Checks (${executions.length})`}>
      {view.currentError && (
        <div className="wiv2-run-hint">Current results unavailable: {view.currentError}</div>
      )}
      {view.warnings.length > 0 && (
        <div className="wiv2-check-warnings" role="alert" aria-label="Check warnings">
          <ul>
            {view.warnings.map((warning) => (
              <li key={`${warning.check}:${warning.text}`}>
                <strong>{warning.check}</strong>: {warning.text}
              </li>
            ))}
          </ul>
        </div>
      )}
      {executions.map((execution) => (
        <ExecutionRow key={execution.id} runId={runId} execution={execution} />
      ))}
    </Collapsible>
  );
}
