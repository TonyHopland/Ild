import { Fragment, useCallback, useEffect, useRef, useState } from "react";
import { useNavigate } from "react-router";
import {
  WorkItem,
  WorkItemStatus,
  LoopRun,
  LoopRunNode,
  LoopRunStatus,
  LoopRunNodeStatus,
  NodeType,
  type RunBackgroundTask,
  type RunConversationMessage,
  type ApiError,
} from "../../types";
import { loopRunService } from "../../services/auth";
import { ROUTES } from "../../utils/constants";
import { formatDuration } from "../../utils/duration";
import { nodeIconOf } from "../../utils/nodeStyles";
import LiveStream from "../NodeTimeline/LiveStream";
import BackgroundTasks from "../NodeTimeline/BackgroundTasks";
import { ClippedText } from "../ClippedText";
import MarkdownRenderer from "../MarkdownRenderer";
import EdgeArrow from "../NodeTimeline/EdgeArrow";
import {
  Collapsible,
  failureMessage,
  NodeEvents,
  RunSessions,
  RunVariables,
  useRunEvents,
  type RunEvents,
} from "./RunDetailSections";
import { RunChecksSection, runProgress } from "./RunChecks";
import type { VersionGraph } from "./useWorkItemDetail";
import { useRunActionLock, type RunAction, type RunActionLock } from "./useRunActionLock";
import HaltSteerControls from "./HaltSteerControls";
import RunCostSummary from "./RunCostSummary";
import RunLoopMap from "./RunLoopMap";
import Icon from "../Icon";
import MenuButton, { type MenuItem } from "../MenuButton";
import { nodeStatusLabel, pillClass, runStatusLabel, runStatusTone } from "../../utils/labels";
import {
  nodeOffersResume,
  nodeTakesRetry,
  resumeDisabledReason,
  retryableRunNodeId,
  runOffersRetry,
  runTakesRetryNow,
} from "./retry";
import { holderElsewhere, runElsewhere } from "../../utils/claim";
import { runHasEnded } from "../../utils/runEnded";

interface EffectiveInput {
  nodeType?: string;
  command?: string;
  prompt?: string;
  resolvedPrompt?: string;
  message?: string;
}

function normalizeRunStatus(value: unknown): LoopRunStatus {
  if (typeof value === "string") return value as LoopRunStatus;
  if (typeof value === "number") {
    const map: Record<number, LoopRunStatus> = {
      0: LoopRunStatus.Running,
      1: LoopRunStatus.Completed,
      2: LoopRunStatus.Failed,
      3: LoopRunStatus.Cancelled,
      4: LoopRunStatus.WaitingHuman,
    };
    return map[value] ?? LoopRunStatus.Running;
  }
  return LoopRunStatus.Running;
}

function normalizeNodeStatus(value: unknown): LoopRunNodeStatus {
  if (typeof value === "string") return value as LoopRunNodeStatus;
  if (typeof value === "number") {
    const map: Record<number, LoopRunNodeStatus> = {
      0: LoopRunNodeStatus.Pending,
      1: LoopRunNodeStatus.Running,
      2: LoopRunNodeStatus.Succeeded,
      3: LoopRunNodeStatus.Failed,
      4: LoopRunNodeStatus.Skipped,
      5: LoopRunNodeStatus.WaitingHuman,
      6: LoopRunNodeStatus.Interrupted,
    };
    return map[value] ?? LoopRunNodeStatus.Pending;
  }
  return LoopRunNodeStatus.Pending;
}

function normalizeRun(data: LoopRun): LoopRun {
  return {
    ...data,
    status: normalizeRunStatus(data.status),
    nodes: data.nodes.map((n) => ({ ...n, status: normalizeNodeStatus(n.status) })),
  };
}

// Nodes record the plain text they started with (the rendered prompt, the
// command, the message shown). Older runs recorded a JSON object carrying that
// text, or only the node type when there was none.
function inputTextOf(node: LoopRunNode): string | null {
  const raw = node.effectiveInput;
  if (!raw) return null;
  let parsed: unknown;
  try {
    parsed = JSON.parse(raw);
  } catch {
    return raw;
  }
  if (!parsed || typeof parsed !== "object") return raw;
  const input = parsed as EffectiveInput;
  const text = input.resolvedPrompt ?? input.prompt ?? input.command ?? input.message;
  if (text !== undefined) return text;
  return "nodeType" in input ? null : raw;
}

const NODE_TYPES: ReadonlySet<string> = new Set(Object.values(NodeType));

function recordedNodeType(node: LoopRunNode): NodeType | undefined {
  return node.nodeType && NODE_TYPES.has(node.nodeType) ? (node.nodeType as NodeType) : undefined;
}

// An AI node's prompt and answer are Markdown. Rendered as such only when the
// node's type is known to be AI; otherwise shown as recorded.
function NodeText({ text, nodeType }: { text: string; nodeType: NodeType | undefined }) {
  return (
    <ClippedText
      text={text}
      render={(shown) =>
        nodeType === NodeType.AI ? (
          <MarkdownRenderer content={shown} className="wiv2-node-markdown" />
        ) : (
          <pre className="wiv2-node-pre">{shown}</pre>
        )
      }
    />
  );
}

function RunConversationHistory({ runId }: { runId: string }) {
  const [attempt, setAttempt] = useState(0);
  const [messages, setMessages] = useState<RunConversationMessage[] | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (attempt === 0) return;
    let cancelled = false;
    loopRunService.getConversation(runId).then(
      (page) => {
        if (!cancelled) {
          setMessages(page.messages);
          setError(null);
        }
      },
      (failure: unknown) => {
        if (!cancelled) setError(failureMessage(failure, "Failed to load conversation."));
      },
    );
    return () => {
      cancelled = true;
    };
  }, [attempt, runId]);

  return (
    <Collapsible title="Conversation" onOpen={() => setAttempt((n) => n + 1)}>
      {error ? (
        <div className="wiv2-node-error" role="alert">
          {error}
        </div>
      ) : messages === null ? (
        <div className="wiv2-empty">Loading conversation…</div>
      ) : messages.length === 0 ? (
        <div className="wiv2-empty">No conversation recorded.</div>
      ) : (
        messages.map((message) =>
          message.role === "system" ? (
            <div key={message.id} className="wiv2-run-event">
              <strong>{message.name}</strong>
              <span className="wiv2-run-event-text">{message.text}</span>
              <span>{new Date(message.timestamp).toLocaleString()}</span>
            </div>
          ) : (
            <div key={message.id} className={`wiv2-bubble-row wiv2-bubble-row-${message.role}`}>
              <div className="wiv2-bubble-meta">
                <strong>{message.name}</strong>
                <span>{new Date(message.timestamp).toLocaleString()}</span>
              </div>
              <div className={`wiv2-bubble wiv2-bubble-${message.role}`}>
                {message.role === "human" && !message.text ? (
                  "No comment"
                ) : (
                  <ClippedText
                    text={message.text}
                    render={(shown) => <MarkdownRenderer content={shown} />}
                  />
                )}
              </div>
            </div>
          ),
        )
      )}
    </Collapsible>
  );
}

const nodeRowId = (runNodeId: string) => `run-node-${runNodeId}`;

function NodeRow({
  node,
  nodeType,
  isLive,
  progressText,
  backgroundTasks,
  events,
  onRetry,
  onResume,
  retryDisabled,
}: {
  node: LoopRunNode;
  /**
   * The node's type as the run recorded it, or else from the loop version's
   * graph; unknown when neither says.
   */
  nodeType: NodeType | undefined;
  isLive: boolean;
  progressText: string;
  backgroundTasks: RunBackgroundTask[];
  events: RunEvents;
  /** Absent when the run has ended: an ended run is not started again. */
  onRetry?: (runNodeId: string) => void;
  /** Continue the failed attempt's agent session instead of starting the node over. */
  onResume?: (runNodeId: string) => void;
  retryDisabled: boolean;
}) {
  const [expanded, setExpanded] = useState(false);
  const inputText = inputTextOf(node);
  const duration = formatDuration(node.startedAt, node.completedAt);
  const status = normalizeNodeStatus(node.status);

  return (
    <div id={nodeRowId(node.id)} className={`wiv2-node ${expanded ? "wiv2-node-expanded" : ""}`}>
      <div className="wiv2-node-header-row">
        <button type="button" className="wiv2-node-header" onClick={() => setExpanded((p) => !p)}>
          <span
            className={`wiv2-node-dot wiv2-node-dot-${status.toLowerCase()}`}
            aria-hidden="true"
          />
          {nodeType && (
            <span className="wiv2-node-type" title={nodeType}>
              {nodeIconOf(nodeType)} {nodeType}
            </span>
          )}
          <span className="wiv2-node-label">{node.nodeLabel}</span>
          {node.executionCount > 1 && (
            <span className="wiv2-node-count">×{node.executionCount}</span>
          )}
          <span className="wiv2-node-meta">
            {nodeStatusLabel(status)}
            {duration ? ` · ${duration}` : ""}
          </span>
          <Icon
            name="chevron"
            className={`wiv2-chevron wiv2-node-chevron ${expanded ? "wiv2-chevron-open" : ""}`}
          />
        </button>
        {/* A failed node is where a retry usually belongs, so it is the one that stands out. */}
        {onRetry && nodeTakesRetry(status, nodeType) && (
          <button
            type="button"
            className={`btn btn-sm ${status === LoopRunNodeStatus.Failed ? "btn-primary" : "btn-ghost"} wiv2-node-retry`}
            disabled={retryDisabled}
            title="Retry from this node with the same input as last time"
            aria-label="Retry from this node"
            onClick={() => onRetry(node.id)}
          >
            <Icon name="retry" size={14} />
            Retry
          </button>
        )}
        {onResume && nodeOffersResume({ status, nodeType }) && (
          <button
            type="button"
            className="btn btn-sm btn-ghost wiv2-node-resume"
            disabled={retryDisabled || !node.canResume}
            title={
              resumeDisabledReason(node) ?? "Continue this node's agent session where it left off"
            }
            aria-label="Resume this node's agent session"
            onClick={() => onResume(node.id)}
          >
            <Icon name="retry" size={14} />
            Resume
          </button>
        )}
      </div>
      {expanded && (
        <div className="wiv2-node-body">
          <div className="wiv2-node-section">
            <span className="detail-label">Input</span>
            {inputText ? (
              <NodeText text={inputText} nodeType={nodeType} />
            ) : (
              <div className="wiv2-empty">No input recorded.</div>
            )}
          </div>
          {isLive ? (
            <div className="wiv2-node-section">
              <LiveStream text={progressText} />
              <BackgroundTasks tasks={backgroundTasks} />
            </div>
          ) : (
            <div className="wiv2-node-section">
              <span className="detail-label">Output</span>
              {node.output ? (
                <NodeText text={node.output} nodeType={nodeType} />
              ) : (
                <div className="wiv2-empty">No output recorded.</div>
              )}
            </div>
          )}
          {node.error && (
            <div className="wiv2-node-section">
              <span className="detail-label">Error</span>
              <pre className="wiv2-node-pre wiv2-node-error">{node.error}</pre>
            </div>
          )}
          <div className="wiv2-node-section">
            <NodeEvents runNodeId={node.id} events={events} />
          </div>
        </div>
      )}
    </div>
  );
}

interface RunsPanelProps {
  workItem: WorkItem;
  runs: LoopRun[];
  /** Why an empty list does not mean there are no runs: still loading, or a failed read. */
  runsUnknown?: string | null;
  progressText: string;
  backgroundTasks?: RunBackgroundTask[];
  /** Called after a retry so the parent can refresh the run list. */
  onRunsChanged?: () => void;
  /** Halt the in-flight AI node of the current run. */
  onHalt?: () => void | Promise<unknown>;
  /** Retry the node the current run is parked on after it failed (Node Failed, Out of Memory): it starts over from scratch. */
  onRetryFailed?: (note: string) => void | Promise<unknown>;
  /** Resume that failed node in the same agent session, from the run's files as they were left. */
  onResumeFailed?: (note: string) => void | Promise<unknown>;
  /** Resume a halted run with optional steering guidance. */
  onResumeSteer?: (note: string) => void | Promise<unknown>;
  /** Cleanup handlers reused from the work item dialog for a halted run. */
  onCleanupDone?: () => void | Promise<unknown>;
  onCleanupBacklog?: () => void | Promise<unknown>;
  /**
   * Free a finished run's worktree, branch and AI session data, keeping the run and its history.
   * Rejects (409) when the git state survives, so its error is shown.
   */
  onReclaimRun?: (runId: string) => Promise<unknown>;
  /** Pause a running run. Rejects when refused, so its error is shown. */
  onPauseRun?: (runId: string) => Promise<unknown>;
  /** Resume a paused run. Rejects when refused, so its error is shown. */
  onResumeRun?: (runId: string) => Promise<unknown>;
  /** Cancel a running run. Rejects when refused, so its error is shown. */
  onCancelRun?: (runId: string) => Promise<unknown>;
  /**
   * Delete a run that is not running, with its event history. Rejects when
   * refused (400/409/503), so its error is shown.
   */
  onDeleteRun?: (runId: string) => Promise<unknown>;
  /**
   * Read a loop version's graph, for the edge a run recorded into each node,
   * and a node's type where the run did not record it. Without it no edges
   * are shown.
   */
  readVersionGraph?: (loopTemplateId: string, templateVersion: number) => Promise<VersionGraph>;
  /**
   * The dialog's one-action-at-a-time-per-run lock, shared with its other
   * controls that act on a run. Without it the panel keeps a lock of its own.
   */
  runLock?: RunActionLock;
}

const asDate = (iso: string) =>
  new Date(iso).toLocaleDateString(undefined, { dateStyle: "medium" });

/** Where the work of a run that lost its work item is, while it is there. */
function KeptWorkNote({ run }: { run: LoopRun }) {
  return (
    <p className="wiv2-run-ended-note">
      This run lost its work item. Its work is kept{" "}
      {run.historyKeptUntil
        ? `until ${asDate(run.historyKeptUntil)}`
        : "for as long as the run is pinned"}
      : worktree <code>{run.worktreePath}</code>, branch <code>{run.branchName}</code>. Clean up
      worktree under Run actions removes it now.
    </p>
  );
}

/**
 * Where an ended run's worktree went and until when its history is kept. The
 * date is the server's: the run ended plus the retention days. Retention also
 * waits for the work item to be Done, so until it is the date is a lower bound.
 */
function EndedRunNote({ run, workItemDone }: { run: LoopRun; workItemDone: boolean }) {
  if (!runHasEnded(run.status)) return null;
  if (run.workKept && run.worktreePath) return <KeptWorkNote run={run} />;
  if (run.hasLocalGitState !== false) return null;
  if (run.retain)
    return (
      <p className="wiv2-run-ended-note">
        No worktree. The run history is kept for as long as the run is pinned.
      </p>
    );
  if (!run.historyKeptUntil) return null;
  const until = asDate(run.historyKeptUntil);
  return (
    <p className="wiv2-run-ended-note">
      Worktree removed when the run ended.{" "}
      {workItemDone
        ? `The run history is kept until ${until}.`
        : `The run history is kept until at least ${until}, and for as long as the work item is not Done.`}
    </p>
  );
}

const RUN_REREAD_MS = 5000;

type RunDetailProps = Omit<RunsPanelProps, "runs" | "runsUnknown" | "runLock"> & {
  runId: string;
  runLock: RunActionLock;
  /** Called once a delete of this run went through. */
  onDeleted: (runId: string) => void;
};

/**
 * One run's detail, actions and node timeline. Rendered keyed by run id, so
 * everything here (the run as read, loading, the error, the confirmations,
 * the event log, the graph) belongs to that one run and is discarded when
 * another run is shown; nothing of one run can be shown or acted on as
 * another's (ADR-0021).
 */
function RunDetail({
  runId,
  workItem,
  progressText,
  backgroundTasks = [],
  onRunsChanged,
  onHalt,
  onResumeSteer,
  onRetryFailed,
  onResumeFailed,
  onCleanupDone,
  onCleanupBacklog,
  onReclaimRun,
  onPauseRun,
  onResumeRun,
  onCancelRun,
  onDeleteRun,
  readVersionGraph,
  runLock,
  onDeleted,
}: RunDetailProps) {
  const readOnly = holderElsewhere(workItem) !== null;
  const [runDetail, setRunDetail] = useState<LoopRun | null>(null);
  const [loading, setLoading] = useState(true);
  // How many reads in a row have failed. While any has, the run shown is as an
  // earlier read found it.
  const [failedReads, setFailedReads] = useState(0);
  const [confirmingReclaim, setConfirmingReclaim] = useState(false);
  const [confirmingDelete, setConfirmingDelete] = useState(false);
  const [confirmingAbandon, setConfirmingAbandon] = useState(false);
  const navigate = useNavigate();
  const [errorText, setErrorText] = useState("");
  // Best effort: without the graph no node types or edges are shown.
  const [graph, setGraph] = useState<VersionGraph | null>(null);
  // Reads of this run, in the order they started: only the latest one started
  // is applied, so a read begun before an action settled never overwrites the
  // read made after it.
  const reads = useRef(0);

  const runEvents = useRunEvents(runDetail);

  // How many actions on this run went through, and how many of them the run as
  // shown was read after. An action that settles re-reads the run here even if
  // it was started from another tab, or by an earlier view of this run the
  // user left and came back from mid-request.
  const settled = runLock.settledOf(runId);
  const [readAfter, setReadAfter] = useState(-1);

  const readRun = useCallback(
    async (settledBefore: number) => {
      const read = ++reads.current;
      let data: LoopRun | null = null;
      let failed = false;
      try {
        data = normalizeRun(await loopRunService.getById(runId));
      } catch (error) {
        // A run that is gone is not one that could not be refreshed.
        failed = (error as Partial<ApiError> | null)?.status !== 404;
      }
      if (read !== reads.current) return;
      setLoading(false);
      if (failed) {
        setFailedReads((count) => count + 1);
        return;
      }
      setRunDetail(data);
      setFailedReads(0);
      setReadAfter(settledBefore);
    },
    [runId],
  );

  // workItem identity doubles as a refresh trigger: the parent refetches the
  // work item on every node/run state change, so the inline timeline stays
  // current without its own SignalR subscription.
  useEffect(() => {
    void readRun(settled);
  }, [readRun, workItem, settled]);

  // A failed read is asked again, or the controls could wait for it for good.
  useEffect(() => {
    if (failedReads === 0) return;
    const retry = setTimeout(() => void readRun(settled), RUN_REREAD_MS);
    return () => clearTimeout(retry);
  }, [failedReads, readRun, settled]);

  const templateId = runDetail?.loopTemplateId;
  const templateVersion = runDetail?.templateVersion;
  useEffect(() => {
    if (!readVersionGraph || !templateId || !templateVersion) return;
    let cancelled = false;
    readVersionGraph(templateId, templateVersion).then(
      (read) => {
        if (!cancelled) setGraph(read);
      },
      () => {
        if (!cancelled) setGraph(null);
      },
    );
    return () => {
      cancelled = true;
    };
  }, [readVersionGraph, templateId, templateVersion]);

  // Shows a refused action's reason. Once it went through, refreshes the run
  // list and applies its effect here; the run is re-read through `settled`.
  const actOnRun = async (
    kind: RunAction,
    action: (runId: string) => Promise<unknown>,
    fallback: string,
    applied?: () => void,
  ) => {
    setErrorText("");
    try {
      await runLock.hold(runId, kind, async () => {
        await action(runId);
        onRunsChanged?.();
        applied?.();
      });
    } catch (error) {
      setErrorText(failureMessage(error, fallback));
    }
  };
  const pending = runLock.pendingOf(runId);
  // Controls wait for the action in flight, and after it for a read of the run
  // that shows what it did.
  const busy = pending !== null || readAfter < settled;

  // Halt, steer and abandon act on the work item's current run, which need not
  // be the run shown here; they hold that run's slot. Their handlers come from
  // the dialog and let a failure through, for the control that was pressed to show.
  const currentRunId = workItem.currentLoopRunId;
  const holdingCurrentRun = <A extends unknown[]>(
    kind: RunAction,
    handler?: (...args: A) => void | Promise<unknown>,
  ) => handler && ((...args: A) => runLock.hold(currentRunId, kind, () => handler(...args)));

  const handleRetry = (runNodeId: string) =>
    actOnRun(
      "retry",
      (id) => loopRunService.retryFromNode(id, runNodeId),
      "Failed to retry from node.",
    );

  const handleResume = (runNodeId: string) =>
    actOnRun(
      "retry",
      (id) => loopRunService.resumeFromNode(id, runNodeId),
      "Failed to resume from node.",
    );

  const handleReclaim = (reclaimRun: (runId: string) => Promise<unknown>) =>
    actOnRun("reclaim", reclaimRun, "Failed to free the run's worktree and branch.", () =>
      setConfirmingReclaim(false),
    );

  const handleAbandon = async (abandonRun: () => void | Promise<unknown>) => {
    setErrorText("");
    try {
      await abandonRun();
      setConfirmingAbandon(false);
    } catch (error) {
      setErrorText(failureMessage(error, "Failed to abandon run."));
    }
  };

  const handleDelete = async (deleteRun: (runId: string) => Promise<unknown>) => {
    await actOnRun("delete", deleteRun, "Failed to delete run.", () => onDeleted(runId));
    setConfirmingDelete(false);
  };

  if (!runDetail) {
    return (
      <div className="wiv2-empty">
        {loading ? "Loading run..." : "This run could not be loaded."}
      </div>
    );
  }

  // A live run offers a retry; it takes one only when parked or paused, and
  // not while another action on it is in flight.
  const retryDisabled = busy || !runTakesRetryNow(runDetail);
  const canRetry = !readOnly && runOffersRetry(runDetail);
  // Retry and Resume belong to the one attempt a run can go on from, not to every completed node.
  const retryNodeId = canRetry ? retryableRunNodeId(runDetail) : undefined;

  // The map's node stands for every visit; the list entry shown is its latest.
  const scrollToNode = (nodeId: string) => {
    const latest = runDetail.nodes.filter((node) => node.nodeId === nodeId).pop();
    if (!latest) return;
    document
      .getElementById(nodeRowId(latest.id))
      ?.scrollIntoView({ behavior: "smooth", block: "center" });
  };

  const isLiveRun =
    runDetail.id === workItem.currentLoopRunId && workItem.status === WorkItemStatus.Running;

  // An ended run loses its worktree and branch on its own unless it is pinned;
  // a pinned or Failed run keeps them, which is what blocks a later run wanting
  // the same branch name. Offered only while there is something left to reclaim.
  const canReclaim =
    (runDetail.status === LoopRunStatus.Completed ||
      runDetail.status === LoopRunStatus.Failed ||
      runDetail.status === LoopRunStatus.Cancelled) &&
    !!runDetail.hasLocalGitState;

  // The run's less frequent actions sit behind ⋯ so the header stays short.
  // Cleaning up and deleting still ask to confirm, inline under the header.
  const isRunning = runDetail.status === LoopRunStatus.Running;
  const isWaitingHuman = runDetail.status === LoopRunStatus.WaitingHuman;
  // Abandon drops the work item's current run, so it is offered on that run only. A halted run is
  // left out: its steer window already offers Clean up → Backlog.
  const abandonCurrentRun = holdingCurrentRun("abandon", onCleanupBacklog);
  const canAbandon =
    !!abandonCurrentRun &&
    runDetail.id === currentRunId &&
    (isRunning || isWaitingHuman) &&
    !(onResumeSteer && isWaitingHuman && runDetail.isHalted);
  const runMenu: MenuItem[] = [
    {
      id: "network-run",
      label: "Network log of this run",
      onSelect: () =>
        navigate(`${ROUTES.SETTINGS}/network?runId=${encodeURIComponent(runDetail.id)}`),
    },
    {
      id: "network-work-item",
      label: "Network log of this work item",
      onSelect: () =>
        navigate(`${ROUTES.SETTINGS}/network?workItemId=${encodeURIComponent(workItem.id)}`),
    },
    ...(onReclaimRun && canReclaim
      ? [
          {
            id: "reclaim",
            label: "Clean up worktree",
            disabled: busy,
            onSelect: () => setConfirmingReclaim(true),
          },
        ]
      : []),
    ...(canAbandon
      ? [
          {
            id: "abandon",
            label: "Abandon run",
            title:
              "Stop this run and send the work item to Backlog. Unless the run is pinned, its worktree, local branch and AI session data are removed.",
            danger: true,
            disabled: busy || runLock.pendingOf(currentRunId) !== null,
            onSelect: () => setConfirmingAbandon(true),
          },
        ]
      : []),
    ...(isRunning && onCancelRun
      ? [
          {
            id: "cancel",
            label: "Cancel run",
            title:
              "Stop this run; the work item goes to Waiting for you. Unless the run is pinned, its worktree, local branch and AI session data are removed.",
            danger: true,
            disabled: busy,
            onSelect: () => void actOnRun("cancel", onCancelRun, "Failed to cancel run."),
          },
        ]
      : []),
    ...(!isRunning && onDeleteRun
      ? [
          {
            id: "delete",
            label: "Delete run",
            danger: true,
            disabled: busy,
            onSelect: () => setConfirmingDelete(true),
          },
        ]
      : []),
  ];

  return (
    <>
      {failedReads > 0 && (
        <div className="wiv2-error" role="status">
          This run could not be refreshed; it is shown as last read.
        </div>
      )}
      {errorText && (
        <div className="wiv2-error" role="alert">
          {errorText}
          <button type="button" className="wiv2-error-close" onClick={() => setErrorText("")}>
            ✕
          </button>
        </div>
      )}
      <div className="wiv2-runs-detail-header">
        <span className={`${pillClass(runStatusTone(runDetail.status))} pill-dot`}>
          {runStatusLabel(runDetail.status)}
          {runDetail.isPaused && " · paused"}
        </span>
        <span className="run-time">
          Started {new Date(runDetail.startedAt).toLocaleString()}
          {runDetail.completedAt &&
            ` · finished ${new Date(runDetail.completedAt).toLocaleString()}`}
        </span>
        <span className="wiv2-runs-detail-spacer" />
        {runDetail.status === LoopRunStatus.Running &&
          (runDetail.isPaused
            ? onResumeRun && (
                <button
                  type="button"
                  className="btn btn-sm btn-primary"
                  disabled={busy}
                  onClick={() => void actOnRun("resume", onResumeRun, "Failed to resume run.")}
                >
                  Resume run
                </button>
              )
            : onPauseRun && (
                <button
                  type="button"
                  className="btn btn-sm btn-secondary"
                  disabled={busy}
                  onClick={() => void actOnRun("pause", onPauseRun, "Failed to pause run.")}
                  title="Stops the current step now and holds the run. Resume run starts that step again."
                >
                  Pause run
                </button>
              ))}
        {!readOnly && (
          <button
            type="button"
            className={`btn btn-sm ${runDetail.retain ? "btn-secondary" : "btn-ghost"}`}
            aria-pressed={!!runDetail.retain}
            disabled={busy}
            onClick={() =>
              void actOnRun(
                "retain",
                (id) => loopRunService.setRetain(id, !runDetail.retain),
                "Failed to pin or unpin the run.",
              )
            }
            title={
              runDetail.retain
                ? "Its worktree, branch, AI sessions and history are not auto-deleted. Click to unpin."
                : "Keep this run's worktree, branch, AI sessions and history from being auto-deleted."
            }
          >
            {runDetail.retain ? "📌 Pinned" : "Pin"}
          </button>
        )}
        <MenuButton label="Run actions" items={runMenu} placement="down" small />
      </div>
      {confirmingReclaim && onReclaimRun && (
        <div className="wiv2-abandon-confirm" role="group" aria-label="Confirm clean up run">
          <span className="wiv2-abandon-prompt">
            Delete this run&rsquo;s worktree, local branch and AI session data? The run and its
            history are kept.
          </span>
          <button
            type="button"
            className="btn btn-sm btn-danger"
            onClick={() => void handleReclaim(onReclaimRun)}
            disabled={busy}
          >
            {pending === "reclaim" ? "Cleaning up…" : "Confirm clean up"}
          </button>
          <button
            type="button"
            className="btn btn-sm btn-secondary"
            onClick={() => setConfirmingReclaim(false)}
            disabled={busy}
          >
            Cancel
          </button>
        </div>
      )}
      {confirmingAbandon && abandonCurrentRun && (
        <div className="wiv2-abandon-confirm" role="group" aria-label="Confirm abandon run">
          <span className="wiv2-abandon-prompt">
            Abandon this run and reset the work item to Backlog? Its worktree, local branch and AI
            session data are removed unless it is pinned; the run and its history are kept.
          </span>
          <button
            type="button"
            className="btn btn-sm btn-danger"
            onClick={() => void handleAbandon(abandonCurrentRun)}
            disabled={busy || runLock.pendingOf(currentRunId) !== null}
          >
            {runLock.pendingOf(currentRunId) === "abandon" ? "Abandoning…" : "Confirm abandon"}
          </button>
          <button
            type="button"
            className="btn btn-sm btn-secondary"
            onClick={() => setConfirmingAbandon(false)}
            disabled={runLock.pendingOf(currentRunId) !== null}
          >
            Cancel
          </button>
        </div>
      )}
      {confirmingDelete && onDeleteRun && (
        <div className="wiv2-abandon-confirm" role="group" aria-label="Confirm delete run">
          <span className="wiv2-abandon-prompt">
            Delete this loop run? This deletes the run history itself — its nodes, event log and
            feedback — along with any worktree, local branch and AI session data it still has.
          </span>
          <button
            type="button"
            className="btn btn-sm btn-danger"
            onClick={() => void handleDelete(onDeleteRun)}
            disabled={busy}
          >
            {pending === "delete" ? "Deleting…" : "Confirm delete"}
          </button>
          <button
            type="button"
            className="btn btn-sm btn-secondary"
            onClick={() => setConfirmingDelete(false)}
            disabled={busy}
          >
            Cancel
          </button>
        </div>
      )}
      {graph && (
        <RunLoopMap
          graph={graph}
          runNodes={runDetail.nodes}
          currentNodeId={runDetail.currentNodeId}
          onSelectNode={scrollToNode}
        />
      )}
      {runDetail.serverWait && !runHasEnded(runDetail.status) && (
        <p className="wiv2-run-ended-note" role="status">
          This run is waiting. {runDetail.serverWait}
        </p>
      )}
      <EndedRunNote run={runDetail} workItemDone={workItem.status === WorkItemStatus.Done} />
      <RunCostSummary run={runDetail} />
      <RunVariables variables={runDetail.availableVariables ?? []} />
      <RunSessions runId={runDetail.id} sessions={runDetail.availableSessions ?? []} />
      <RunChecksSection
        runId={runDetail.id}
        live={runDetail.id === currentRunId}
        progress={runProgress(runDetail)}
      />
      {runDetail.id !== workItem.latestLoopRunId && <RunConversationHistory runId={runDetail.id} />}
      {!readOnly && (
        <HaltSteerControls
          run={runDetail}
          workItemStatus={workItem.status}
          onHalt={holdingCurrentRun("halt", onHalt)}
          onResumeSteer={holdingCurrentRun("steer", onResumeSteer)}
          onRetryFailed={holdingCurrentRun("steer", onRetryFailed)}
          onResumeFailed={holdingCurrentRun("steer", onResumeFailed)}
          onCleanupDone={holdingCurrentRun("abandon", onCleanupDone)}
          onCleanupBacklog={holdingCurrentRun("abandon", onCleanupBacklog)}
          blocked={busy || runLock.pendingOf(currentRunId) !== null}
        />
      )}
      <div className="wiv2-node-list">
        {runDetail.nodes.length === 0 && <div className="wiv2-empty">No nodes executed yet.</div>}
        {runDetail.nodes.map((node, i) => {
          const incomingEdge =
            i > 0
              ? graph?.edges.find(
                  (e) => e.id === node.incomingEdgeId && e.targetNodeId === node.nodeId,
                )
              : undefined;
          return (
            <Fragment key={node.id}>
              {incomingEdge && (
                <EdgeArrow edgeType={incomingEdge.edgeType} edgeName={incomingEdge.name} />
              )}
              <NodeRow
                node={node}
                nodeType={
                  recordedNodeType(node) ?? graph?.nodes.find((n) => n.id === node.nodeId)?.type
                }
                isLive={
                  isLiveRun &&
                  i === runDetail.nodes.length - 1 &&
                  normalizeNodeStatus(node.status) === LoopRunNodeStatus.Running
                }
                progressText={progressText}
                backgroundTasks={backgroundTasks}
                events={runEvents}
                onRetry={
                  node.id === retryNodeId ? (runNodeId) => void handleRetry(runNodeId) : undefined
                }
                onResume={
                  node.id === retryNodeId ? (runNodeId) => void handleResume(runNodeId) : undefined
                }
                retryDisabled={retryDisabled}
              />
            </Fragment>
          );
        })}
      </div>
    </>
  );
}

/**
 * Run history tab: run list on the left, the selected run on the right — its
 * actions, variables, AI sessions and node timeline with each node's events.
 * The only place runs are shown and managed.
 */
export default function RunsPanel({ runs, runsUnknown, runLock, ...allProps }: RunsPanelProps) {
  const { workItem, progressText, readVersionGraph } = allProps;
  const elsewhere = runElsewhere(workItem);
  // Without its handlers the detail offers none of the actions they stand for.
  const detailProps = holderElsewhere(workItem)
    ? { workItem, progressText, readVersionGraph }
    : allProps;
  const [selectedRunId, setSelectedRunId] = useState<string | null>(null);
  const ownRunLock = useRunActionLock();
  // Hides a deleted run until the parent's refetched `runs` drop it, and keeps
  // the selection from falling back to it. Run ids are never reused.
  const [deletedRunIds, setDeletedRunIds] = useState<ReadonlySet<string>>(new Set());

  const visibleRuns = runs.filter((run) => !deletedRunIds.has(run.id));
  const effectiveRunId =
    [selectedRunId, workItem.currentLoopRunId, visibleRuns[0]?.id].find(
      (id): id is string => !!id && !deletedRunIds.has(id),
    ) ?? null;

  const handleDeleted = useCallback((runId: string) => {
    setDeletedRunIds((prev) => new Set(prev).add(runId));
    setSelectedRunId((prev) => (prev === runId ? null : prev));
  }, []);

  if (visibleRuns.length === 0) {
    return (
      <div className="wiv2-empty">
        {elsewhere ?? runsUnknown ?? "No runs yet for this work item."}
      </div>
    );
  }

  return (
    <div className="wiv2-runs">
      <div className="wiv2-runs-list">
        {runsUnknown && (
          <div className="wiv2-error" role="status">
            {runsUnknown}
          </div>
        )}

        {visibleRuns.map((run) => {
          const status = normalizeRunStatus(run.status);
          return (
            <button
              key={run.id}
              type="button"
              className={`wiv2-run-item ${run.id === effectiveRunId ? "wiv2-run-item-active" : ""}`}
              onClick={() => setSelectedRunId(run.id)}
            >
              <span className={`${pillClass(runStatusTone(status))} pill-dot`}>
                {runStatusLabel(status)}
              </span>
              <span className="wiv2-run-item-time">{new Date(run.startedAt).toLocaleString()}</span>
              <span className="wiv2-run-item-sub">
                Run {run.id.slice(0, 8)} · {run.id === workItem.currentLoopRunId && "current · "}
                {run.retain && "📌 "}
                {run.nodeExecutionCount} {run.nodeExecutionCount === 1 ? "step" : "steps"}
              </span>
            </button>
          );
        })}
      </div>
      <div className="wiv2-runs-detail">
        {elsewhere && (
          <p className="wiv2-runs-elsewhere">{elsewhere}. These are earlier runs on this ILD.</p>
        )}
        {effectiveRunId ? (
          <RunDetail
            key={effectiveRunId}
            {...detailProps}
            runId={effectiveRunId}
            runLock={runLock ?? ownRunLock}
            onDeleted={handleDeleted}
          />
        ) : (
          <div className="wiv2-empty">Select a run.</div>
        )}
      </div>
    </div>
  );
}
