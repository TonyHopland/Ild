import { useCallback, useEffect, useState, useSyncExternalStore } from "react";
import { useNow } from "../../hooks/useNow";
import type {
  LoopRun,
  RunCheckExecution,
  RunCheckLogPage,
  RunCheckRequest,
  RunCheckWarning,
  RunChecksView,
} from "../../types";
import { loopRunService } from "../../services/auth";
import { formatDurationMs } from "../../utils/duration";
import { sameData } from "../../utils/sameData";
import { Collapsible, failureMessage } from "./RunDetailSections";

type ChecksRead = { runId: string; view: RunChecksView } | { runId: string; failed: string };

/** How often a live run's checks are read again while one of them is queued or running. */
export const CHECKS_POLL_MS = 3000;

function isPending(execution: RunCheckExecution): boolean {
  return execution.state === "queued" || execution.state === "running";
}

/** What tells a view that the run's checks may have changed. */
export interface ChecksCues {
  /** Where the run stands (see `runProgress`); absent until known. */
  progress?: string;
  /** The newest announced request to run checks; 0 or absent when there was none. */
  requested?: number;
  /** How often the hub announcing those came back, after which one may have been missed. */
  reconnections?: number;
}

/** Changes when the run moves on: its status, or a step starting or finishing. */
export function runProgress(run: LoopRun): string {
  return `${run.status}|${run.nodes.length}|${run.nodes[run.nodes.length - 1]?.status ?? ""}`;
}

/** One run's checks, shared by the views showing them and gone with the last of them. */
interface SharedChecks {
  runId: string;
  read: ChecksRead | null;
  views: Set<() => void>;
  liveViews: number;
  cues: ChecksCues;
  reading: boolean;
  readAgain: boolean;
  // Of the last view read: a failed read in between keeps it, so one failure does not stop the polling.
  pending: boolean;
  timer?: ReturnType<typeof setTimeout>;
}

const sharedChecks = new Map<string, SharedChecks>();

function joinChecks(runId: string, view: () => void): () => void {
  let shared = sharedChecks.get(runId);
  if (!shared) {
    shared = {
      runId,
      read: null,
      views: new Set(),
      liveViews: 0,
      cues: {},
      reading: false,
      readAgain: false,
      pending: false,
    };
    sharedChecks.set(runId, shared);
    readChecks(shared);
  }
  const joined = shared;
  joined.views.add(view);
  return () => {
    joined.views.delete(view);
    if (joined.views.size > 0) return;
    clearTimeout(joined.timer);
    sharedChecks.delete(runId);
  };
}

/** One read at a time: asking during a read reads once more after it. */
function readChecks(shared: SharedChecks) {
  if (shared.reading) {
    shared.readAgain = true;
    return;
  }
  shared.reading = true;
  clearTimeout(shared.timer);
  shared.timer = undefined;
  const { runId } = shared;
  void loopRunService
    .getChecks(runId)
    .then(
      (view) => {
        shared.pending = view.executions.some(isPending);
        const had = shared.read;
        if (!had || !("view" in had) || !sameData(had.view, view)) shared.read = { runId, view };
      },
      (error: unknown) => {
        shared.read = { runId, failed: failureMessage(error, "The checks could not be read.") };
      },
    )
    .then(() => {
      shared.reading = false;
      if (sharedChecks.get(runId) !== shared) return;
      shared.views.forEach((view) => view());
      if (shared.readAgain) {
        shared.readAgain = false;
        readChecks(shared);
      } else pollChecks(shared);
    });
}

function pollChecks(shared: SharedChecks) {
  if (shared.liveViews === 0 || !shared.pending) {
    clearTimeout(shared.timer);
    shared.timer = undefined;
  } else if (!shared.reading) {
    shared.timer ??= setTimeout(() => readChecks(shared), CHECKS_POLL_MS);
  }
}

/** Whether `cues` say something the views of the run have not heard yet. */
function hearCues(shared: SharedChecks, { progress, requested, reconnections }: ChecksCues) {
  const had = shared.cues;
  const moved = !!progress && !!had.progress && progress !== had.progress;
  // Unlike the progress, the first of these is news already: they only count what happened since.
  const asked = !!requested && requested > (had.requested ?? 0);
  const reconnected = !!reconnections && reconnections > (had.reconnections ?? 0);
  if (progress) had.progress = progress;
  if (asked) had.requested = requested;
  if (reconnected) had.reconnections = reconnections;
  return moved || asked || reconnected;
}

/**
 * A run's checks as the server has them: the executions, the requests that
 * started them and the warnings at the worktree's current tree. The views of a
 * run share one read of them. Read again when a cue changes, so a check that
 * finished meanwhile shows, and while a `live` view shows them every few seconds
 * while one is queued or running. Null until read; a failed read is reported as
 * one, never as "no checks".
 */
export function useRunChecks(
  runId: string | null,
  { progress, requested, reconnections }: ChecksCues = {},
  live = false,
): ChecksRead | null {
  const subscribe = useCallback(
    (view: () => void) => (runId ? joinChecks(runId, view) : () => {}),
    [runId],
  );
  const read = useSyncExternalStore(
    subscribe,
    () => (runId ? sharedChecks.get(runId)?.read : null) ?? null,
  );

  // Both after the subscription above, which is what makes the run's entry.
  useEffect(() => {
    const shared = runId ? sharedChecks.get(runId) : undefined;
    if (shared && hearCues(shared, { progress, requested, reconnections })) readChecks(shared);
  }, [runId, progress, requested, reconnections]);

  useEffect(() => {
    const shared = runId ? sharedChecks.get(runId) : undefined;
    if (!shared || !live) return;
    shared.liveViews++;
    pollChecks(shared);
    return () => {
      shared.liveViews--;
      pollChecks(shared);
    };
  }, [runId, live]);

  return read;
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
  const read = useRunChecks(runId);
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
  return execution.durationSeconds === null
    ? ""
    : (formatDurationMs(execution.durationSeconds * 1000) ?? "");
}

/** Time since `startedAt`, counting up once a second. */
function Elapsed({ startedAt }: { startedAt: string }) {
  const now = useNow(1000);
  return <>{formatDurationMs(Math.max(0, now - Date.parse(startedAt)))}</>;
}

function OnDemandTag() {
  return <span className="wiv2-check-on-demand">on demand</span>;
}

function StateBadge({ state }: { state: string }) {
  return <span className={`wiv2-check-state wiv2-check-state-${state}`}>{state}</span>;
}

/** `12 passed · 1 failed · 2 skipped`, from the execution's test report. */
function testCounts(execution: RunCheckExecution, flaky = 0): string | null {
  const counts = execution.testCounts;
  if (!counts) return null;
  return [
    `${counts.passed} passed`,
    counts.failed > 0 && `${counts.failed} failed`,
    flaky > 0 && `${flaky} flaky`,
    counts.skipped > 0 && `${counts.skipped} skipped`,
  ]
    .filter(Boolean)
    .join(" · ");
}

/** The time a request's finished executions of a check took between them. */
function totalDuration(executions: RunCheckExecution[]): string {
  const seconds = executions.flatMap((e) =>
    e.durationSeconds === null ? [] : [e.durationSeconds],
  );
  if (seconds.length === 0) return "";
  return formatDurationMs(seconds.reduce((a, b) => a + b, 0) * 1000) ?? "";
}

const LOG_PAGE = 200;

/** An execution's log, its last lines first, with the earlier ones a click away. */
function CheckLog({ runId, executionId }: { runId: string; executionId: string }) {
  const [pages, setPages] = useState<RunCheckLogPage[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);

  useEffect(() => {
    let cancelled = false;
    loopRunService.getCheckLog(runId, executionId).then(
      (page) => {
        if (!cancelled) setPages([page]);
      },
      (e: unknown) => {
        if (!cancelled) setError(failureMessage(e, "The log could not be read."));
      },
    );
    return () => {
      cancelled = true;
    };
  }, [runId, executionId]);

  if (error) return <div className="wiv2-node-error">{error}</div>;
  if (!pages) return <div className="wiv2-run-hint">Loading log…</div>;
  const first = pages[0].firstLine;
  const text = pages.map((p) => p.text).join("\n");

  const loadEarlier = async () => {
    const offset = Math.max(1, first - LOG_PAGE);
    setLoading(true);
    try {
      const page = await loopRunService.getCheckLog(runId, executionId, {
        offset,
        limit: first - offset,
      });
      setPages((had) => (had ? [page, ...had] : [page]));
    } catch (e) {
      setError(failureMessage(e, "The log could not be read."));
    } finally {
      setLoading(false);
    }
  };

  return (
    <div className="wiv2-check-log">
      {first > 1 && (
        <button
          type="button"
          className="btn btn-sm btn-secondary"
          onClick={() => void loadEarlier()}
          disabled={loading}
        >
          {loading ? "Loading…" : `Load earlier lines (${first - 1} more)`}
        </button>
      )}
      <pre className="wiv2-node-pre">{text || "(empty log)"}</pre>
    </div>
  );
}

function TestList({
  title,
  tests,
}: {
  title: string;
  tests: { name: string; message: string | null; description?: string }[];
}) {
  if (tests.length === 0) return null;
  return (
    <div className="wiv2-check-tests">
      <div className="wiv2-check-tests-title">{title}</div>
      {tests.map((test) => (
        <div key={test.name}>
          <code>{test.name}</code>
          {test.description && (
            <>
              {" "}
              <span className="wiv2-run-entry-meta">{test.description}</span>
            </>
          )}
          {test.message && <pre className="wiv2-node-pre">{test.message}</pre>}
        </div>
      ))}
    </div>
  );
}

/**
 * One execution: its check, state, attempt and tree, and why it could not run.
 * The Runs tab lists it with its counts and duration and the log a click away;
 * an opened test run card (`details`) adds the exit code, the report's problem,
 * the failed and flaky tests, and shows the log at once.
 */
function ExecutionRow({
  runId,
  execution,
  onDemand,
  details = false,
}: {
  runId: string;
  execution: RunCheckExecution;
  onDemand: boolean;
  details?: boolean;
}) {
  const [open, setOpen] = useState(false);
  const counts = details ? null : testCounts(execution);
  const showLog = details || open;
  return (
    <div className="wiv2-run-entry">
      <div className="wiv2-run-entry-head">
        <span className="wiv2-run-entry-name">{execution.check}</span>
        <StateBadge state={execution.state} />
        {onDemand && <OnDemandTag />}
        {counts && <span className="wiv2-check-counts">{counts}</span>}
        <span className="wiv2-run-entry-meta">
          attempt {execution.attempt} · tree{" "}
          <code title={execution.treeHash}>{shortTree(execution.treeHash)}</code>
          {details && execution.exitCode !== null && ` · exit ${execution.exitCode}`}
          {!details && duration(execution) && ` · ${duration(execution)}`}
        </span>
        {!details && (
          <button
            type="button"
            className="btn btn-sm btn-secondary"
            onClick={() => setOpen(!open)}
            aria-label={`${open ? "Hide" : "Show"} log of ${execution.check} attempt ${execution.attempt}`}
          >
            {open ? "Hide log" : "Log"}
          </button>
        )}
      </div>
      {execution.error && <div className="wiv2-node-error">{execution.error}</div>}
      {details && (
        <>
          {execution.reportError && <div className="wiv2-run-hint">{execution.reportError}</div>}
          <TestList title="Failed tests" tests={execution.failedTests} />
          <TestList title="Flaky tests" tests={execution.flakyTests} />
        </>
      )}
      {showLog && (
        <CheckLog
          key={`${execution.state}:${execution.lineCount ?? ""}`}
          runId={runId}
          executionId={execution.id}
        />
      )}
    </div>
  );
}

/** "Checks (3 runs, 7 requests)": the runs that executed, and the requests (Action-tab cards) they answered, cached ones included. */
function checksTitle(runs: number, requests: number): string {
  const count = (n: number, noun: string) => `${n} ${noun}${n === 1 ? "" : "s"}`;
  return requests === 0
    ? `Checks (${count(runs, "run")})`
    : `Checks (${count(runs, "run")}, ${count(requests, "request")})`;
}

/**
 * The checks ILD ran in this run: each execution with its tree, attempt, state
 * and duration and a viewable log, and the warnings at the current tree. This
 * history is for people; an agent reads results through the check tools.
 */
export function RunChecksSection({
  runId,
  progress,
  live = false,
}: {
  runId: string;
  progress: string;
  live?: boolean;
}) {
  const read = useRunChecks(runId, { progress }, live);
  if (!read) return null;
  if ("failed" in read)
    return <div className="wiv2-run-hint">Checks could not be read: {read.failed}</div>;
  const { view } = read;
  // An execution passed over for a stored result is the same attempt as the one that holds it.
  const executions = view.executions.filter((e) => e.supersededById === null);
  if (executions.length === 0) return null;
  const requests = view.requests.length;
  const anyReused = view.requests.some((r) => r.checks.some((c) => c.cached || c.joined));
  return (
    <Collapsible title={checksTitle(executions.length, requests)}>
      {anyReused && (
        <div className="wiv2-run-hint">
          Cached or joined requests reuse an earlier run instead of running again.
        </div>
      )}
      {view.currentError && (
        <div className="wiv2-run-hint">Current results unavailable: {view.currentError}</div>
      )}
      {view.warnings.length > 0 && (
        <div className="wiv2-check-warnings" role="alert" aria-label="Check warnings">
          <WarningItems warnings={view.warnings} />
        </div>
      )}
      {executions.map((execution) => (
        <ExecutionRow
          key={execution.id}
          runId={runId}
          execution={execution}
          onDemand={!!view.onDemand?.includes(execution.check)}
        />
      ))}
    </Collapsible>
  );
}

/** One check of a request: the executions that answered it, oldest first. */
interface RequestedCheck {
  check: string;
  treeHash: string;
  cached: boolean;
  executions: RunCheckExecution[];
}

function requestedChecks(request: RunCheckRequest, view: RunChecksView): RequestedCheck[] {
  const byId = new Map(view.executions.map((e) => [e.id, e]));
  return request.checks.map((entry) => ({
    check: entry.check,
    treeHash: entry.treeHash,
    cached: entry.cached,
    executions: entry.executionIds.flatMap((id) => byId.get(id) ?? []),
  }));
}

/** The execution that says where a check stands: the one still going, else the last. */
function standing(check: RequestedCheck): RunCheckExecution | null {
  return check.executions.find(isPending) ?? check.executions[check.executions.length - 1] ?? null;
}

/**
 * How the request as a whole stands: still going while any check is, then
 * failed when a test failed. A check that could not be run (error) or was
 * stopped (cancelled) is not a test failure and says so.
 */
function overallState(checks: RequestedCheck[]): string {
  const states = checks.map((c) => standing(c)?.state ?? "unknown");
  for (const state of ["running", "queued", "failed", "error", "cancelled", "unknown"])
    if (states.includes(state)) return state;
  return "passed";
}

const SOURCE_LABEL: Record<NonNullable<RunCheckRequest["source"]>, string> = {
  node: "Check node",
  agent: "run_checks",
  command: "test command",
};

const OVERALL_LABEL: Record<string, string> = {
  running: "Tests running",
  queued: "Tests queued",
  passed: "Tests passed",
  failed: "Tests failed",
  error: "Tests could not be run",
  cancelled: "Tests cancelled",
  unknown: "Tests",
};

function CheckSummaryLine({ check, onDemand }: { check: RequestedCheck; onDemand: boolean }) {
  const execution = standing(check);
  if (!execution)
    return (
      <div className="wiv2-check-line">
        <span className="wiv2-run-entry-name">{check.check}</span>
        <span className="wiv2-run-hint">no longer recorded</span>
      </div>
    );
  const running = execution.state === "running";
  const counts = testCounts(execution, execution.flakyTests.length);
  const attempts = execution.attemptCount > 1 ? execution.attempts : null;
  const took = isPending(execution) ? "" : totalDuration(check.executions);
  return (
    <div className="wiv2-check-line">
      <span className="wiv2-run-entry-name">{check.check}</span>
      <StateBadge state={execution.state} />
      {onDemand && <OnDemandTag />}
      {counts && <span className="wiv2-check-counts">{counts}</span>}
      {attempts && <span className="wiv2-run-entry-meta">{attempts}</span>}
      {check.cached && <span className="wiv2-check-cached">cached</span>}
      {running && (
        <span className="wiv2-run-entry-meta">
          <Elapsed startedAt={execution.startedAt} />
          {execution.lineCount !== null && ` · ${execution.lineCount} lines`}
        </span>
      )}
      {!running && took && <span className="wiv2-run-entry-meta">{took}</span>}
      {running && execution.lastLine && (
        <code className="wiv2-check-last-line" title={execution.lastLine}>
          {execution.lastLine}
        </code>
      )}
      {execution.state === "error" && execution.error && (
        <span className="wiv2-check-line-error">{execution.error}</span>
      )}
    </div>
  );
}

/**
 * One request to run checks (a Check node, an agent's run_checks or a test command it typed) as the
 * Action thread shows it: at a glance whether the tests passed, each check's
 * state, counts and duration, the warnings to see; opened, each execution's
 * tree, attempt, failed and flaky tests and log.
 */
export function CheckRunCard({
  runId,
  request,
  view,
}: {
  runId: string;
  request: RunCheckRequest;
  view: RunChecksView;
}) {
  // The server could not read what was requested: the test run still happened, so it shows as one that cannot be read.
  if (request.error)
    return (
      <div className="wiv2-check-card wiv2-check-card-error" aria-label="Test run">
        <div className="wiv2-check-line">
          <span className="wiv2-check-state wiv2-check-state-error">
            Test run could not be read
          </span>
        </div>
        <div className="wiv2-run-hint">{request.error}</div>
      </div>
    );
  const checks = requestedChecks(request, view);
  const overall = overallState(checks);
  const warnings: RunCheckWarning[] = checks.flatMap((c) => [
    ...(standing(c)?.warnings ?? []).map((text) => ({ check: c.check, text })),
    ...view.definitionWarnings.filter((w) => w.check === c.check),
  ]);
  const title = (
    <>
      <span className={`wiv2-check-state wiv2-check-state-${overall}`}>
        {OVERALL_LABEL[overall]}
      </span>
      <span className="wiv2-run-entry-meta">{SOURCE_LABEL[request.source ?? "agent"]}</span>
    </>
  );
  return (
    <div className={`wiv2-check-card wiv2-check-card-${overall}`} aria-label="Test run">
      <Collapsible
        title={title}
        summary={
          <>
            {checks.map((c) => (
              <CheckSummaryLine
                key={c.check}
                check={c}
                onDemand={!!view.onDemand?.includes(c.check)}
              />
            ))}
            {warnings.length > 0 && (
              <div className="wiv2-check-warnings" role="note" aria-label="Check warnings">
                <WarningItems warnings={warnings} />
              </div>
            )}
          </>
        }
      >
        {checks.flatMap((c) =>
          c.executions.map((execution) => (
            <ExecutionRow
              key={execution.id}
              runId={runId}
              execution={execution}
              onDemand={!!view.onDemand?.includes(c.check)}
              details
            />
          )),
        )}
      </Collapsible>
    </div>
  );
}
