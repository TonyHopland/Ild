import { Fragment, useEffect, useMemo, useState } from "react";
import { Link } from "react-router";
import {
  LoopRun,
  LoopRunNode,
  LoopRunNodeStatus,
  LoopRunStatus,
  NodeType,
  Repository,
  RemotePrSnapshot,
  WorkItem,
  WorkItemPullRequest,
  WorkItemStatus,
  WorktreePreviewService,
} from "../../types";
import { loopRunService, repositoryService } from "../../services/auth";
import { NO_ISSUE_PROVIDER_HINT, useIssueUrlCheck } from "../../hooks/useIssueUrlCheck";
import { useStoredPreviewEnv } from "../../hooks/useStoredPreviewEnv";
import { makeLoopTagMatcher, parseTags } from "../../utils/workItemJson";
import { prStatusBadges } from "../../utils/prStatusBadges";
import { compareCreatedAt } from "../../utils/createdAt";
import MarkdownRenderer from "../MarkdownRenderer";
import FeedbackActions from "../FeedbackActions";
import { useSubmitDefaultOnEnter } from "../../hooks/useSubmitDefaultOnEnter";
import AttachmentList from "./AttachmentList";
import FoldedList from "../FoldedList";
import type { WorkItemDetail } from "./useWorkItemDetail";
import type { WorktreePreviewAct } from "./useWorktreePreview";
import type { BranchSyncAct } from "./useBranchSync";
import type { PullRequestMergeAct } from "./usePullRequestMerge";
import type { RunAnswerAct } from "./useRunAnswer";
import Icon from "../Icon";
import {
  feedbackReasonLabel,
  pillClass,
  startBlockOf,
  type Tone,
  FEEDBACK_REASON,
} from "../../utils/labels";
import { failureMessage } from "./RunDetailSections";
import { CheckWarnings } from "./RunChecks";
import { itemRepositoryName, repositoryName } from "../../utils/repositoryName";
import { errorMessage } from "../../utils/errorMessage";
import { holderElsewhere } from "../../utils/claim";
import { waitsForAnswer } from "./offers";
import FailedNodeActions from "./FailedNodeActions";
import { RestorePod } from "./RestorePodButton";
import { BranchRenameStatus } from "./BranchRename";
import {
  NODE_FAILED,
  nodeOffersResume,
  nodeTakesRetry,
  resumeDisabledReason,
  runReopensOnRetry,
  runTakesRetryNow,
} from "./retry";

/**
 * What the round is about to say on the pull request, and the chance to stop
 * it. Agents never write to a pull request themselves — they record an intent
 * and the PR node sends it at the end of the round — so this is the window in
 * which a person can read each answer and drop any of it. Rendered whatever the
 * run's status, because that window opens while the round is still running.
 *
 * Dropping loses nothing: the thread stays open and the finding stays
 * undelivered, so the next review raises it again.
 *
 * When the item asks before pull-request comments go out (PR comments = Ask),
 * each write here is a request: it waits for Approve or Reject, and approving it
 * only releases it to the PR node's next visit — nothing is sent at that moment.
 */
export function QueuedPrWrites({
  workItem,
  detail,
  cardIds,
  onShow,
}: {
  workItem: WorkItem;
  detail: Pick<WorkItemDetail, "currentRun" | "refreshCurrentRun">;
  /** The requests with a card on the page, which `onShow` leads to; a write without one gets no button. */
  cardIds?: ReadonlySet<string>;
  onShow?: (requestId: string) => void;
}) {
  const [busyAction, setBusyAction] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const writes = detail.currentRun?.prQueuedWrites ?? [];
  // A write still awaiting a decision is a request, decided on its own card; here it is only listed.
  const waiting = writes.filter(awaitsDecision);
  const queued = writes.filter((write) => !awaitsDecision(write));
  // The refusal outlives the list it came from: the usual reason a drop is
  // refused is that the round reached the PR node and sent everything, which
  // empties the queue. Returning early on that would swallow the one message
  // saying the comment is already public.
  if (writes.length === 0 && !actionError) return null;

  const runId = workItem.currentLoopRunId;
  const busy = busyAction !== null;
  const act = async (writeId: string, run: () => Promise<unknown>, failure: string) => {
    if (!runId || busy) return;
    setBusyAction(writeId);
    setActionError(null);
    try {
      await run();
    } catch (error) {
      setActionError((error as { message?: string })?.message ?? failure);
    } finally {
      setBusyAction(null);
    }
    // On either outcome, and the queue lives on the current run rather than the
    // runs list. A refusal is itself evidence this panel is stale, so it is the
    // case that most needs the re-read: without it the panel goes on offering to
    // stop comments that are already on the pull request.
    try {
      await detail.refreshCurrentRun();
    } catch {
      setActionError((prev) => prev ?? "Could not re-read the run; this list may be out of date.");
    }
  };
  const drop = (writeId: string) =>
    act(
      writeId,
      () => loopRunService.dropQueuedPrWrite(runId!, writeId),
      "Could not drop this. It may already have gone out on the pull request.",
    );

  return (
    <div className="wiv2-pr-queue">
      {waiting.length > 0 && (
        <div className="wiv2-pr-approval">
          <div className="wiv2-pr-queue-title">Waiting for your approval ({waiting.length})</div>
          <ul>
            {waiting.map((write) => (
              <li key={write.id}>
                <span className="wiv2-pr-queue-where">{writeLine(write)}</span>
                {onShow && cardIds?.has(write.requestId!) && (
                  <button
                    type="button"
                    className="btn btn-secondary btn-sm"
                    aria-label={`Show ${writeLine(write)}`}
                    onClick={() => onShow(write.requestId!)}
                  >
                    Show
                  </button>
                )}
              </li>
            ))}
          </ul>
        </div>
      )}
      {queued.length > 0 && (
        <>
          <div className="wiv2-pr-queue-title">
            Waiting to go out on the pull request ({queued.length})
          </div>
          {queued.some((write) => !waitsForRequest(write)) && (
            <div className="wiv2-pr-queue-hint">
              Sent when the PR node next runs. Drop anything you do not want said — the thread stays
              open and the finding comes back on the next review.
            </div>
          )}
        </>
      )}
      {actionError && (
        <div className="wiv2-pr-queue-error" role="alert">
          {actionError}
          <button
            type="button"
            className="wiv2-pr-queue-dismiss"
            onClick={() => setActionError(null)}
          >
            Dismiss
          </button>
        </div>
      )}
      {queued.map((write) => (
        <div key={write.id} className="wiv2-pr-queue-item">
          <div className="wiv2-pr-queue-where">{writeLine(write)}</div>
          {write.body && <div className="wiv2-pr-queue-body">{write.body}</div>}
          {write.requestState === "approved" && (
            <div className="wiv2-pr-queue-state">
              Approved, will be sent at the PR node's next visit
            </div>
          )}
          {waitsForRequest(write) && (
            <div className="wiv2-pr-queue-state">Waiting for a request</div>
          )}
          <button
            type="button"
            className="wiv2-pr-queue-drop"
            disabled={busy}
            onClick={() => void drop(write.id)}
          >
            {busyAction === write.id ? "Dropping…" : "Drop"}
          </button>
        </div>
      ))}
    </div>
  );
}

/** A write held for a request the PR node has not made yet: there is nothing to decide until it does, but it can be dropped. */
function waitsForRequest(write: { held?: boolean; requestId?: string | null }): boolean {
  return !!write.held && !write.requestId;
}

/** A write a person can approve or reject: its request exists and is pending. Every write can be dropped. */
function awaitsDecision(write: {
  requestId?: string | null;
  requestState?: string | null;
}): boolean {
  return write.requestState === "pending" && !!write.requestId;
}

/**
 * What a queued write is called in the panel. A general comment answers nothing
 * and has no target, so calling it a reply — as this did while the only comments
 * were answers to something — misreads the one write a person is most likely to
 * want to stop.
 */
function writeLabel(write: { kind: string; targetId?: string | null }): string {
  if (write.kind === "resolve") return "Resolve thread";
  if (write.kind === "artifact") return write.targetId ? `Report: ${write.targetId}` : "Report";
  if (write.kind === "comment" && !write.targetId) return "Comment on the pull request";
  return "Reply";
}

/** The write in one line: what it is, and where in the code if it is about a place there. */
function writeLine(write: {
  kind: string;
  targetId?: string | null;
  path?: string | null;
  line?: number | null;
}): string {
  if (!write.path) return writeLabel(write);
  return `${writeLabel(write)} · ${write.path}${write.line ? `:${write.line}` : ""}`;
}

/** Why the item waits on a person, as far as the run on screen bears it out. */
export type Feedback =
  | { kind: "reason"; reason: string }
  | {
      kind: "answer";
      reason: string;
      /** The run the answer goes to. */
      runId: string;
    };

/**
 * What the feedback banner shows beside run `runId`, whose detail is `run`
 * (null until read). The item's own status reason, when there is no run or it
 * was given after the run started; which of the two is not known until the
 * run has been read. Otherwise the reason the item's current run gives, if
 * that is the run on screen: with an answer when it waits for one, and nothing
 * once an answer has set it running again.
 */
export function feedbackFor(
  workItem: WorkItem,
  runId: string | null,
  run: LoopRun | null,
): Feedback | null {
  if (workItem.status !== WorkItemStatus.HumanFeedback) return null;
  if (workItem.statusReason) {
    if (!runId) return { kind: "reason", reason: workItem.statusReason };
    if (!run) return null;
    if (workItem.statusReasonAt && compareCreatedAt(workItem.statusReasonAt, run.startedAt) > 0)
      return { kind: "reason", reason: workItem.statusReason };
  }
  const reason = workItem.humanFeedbackReason;
  if (!runId || !reason || workItem.currentLoopRunId !== runId) return null;
  // Answered, or about to park, and one of the two not read again yet. A run that stopped some
  // other way keeps the answers of its last question on the item, so the list alone does not say so.
  if (run?.status === LoopRunStatus.Running && workItem.humanFeedbackActions) return null;
  return waitsForAnswer(workItem, run)
    ? { kind: "answer", reason, runId }
    : { kind: "reason", reason };
}

/**
 * The node that stopped the run: its last execution, when that one failed. An
 * earlier failure is not it — a run stopped by an unwired output stopped after
 * a node that succeeded.
 */
function failedNodeOf(run: LoopRun | null): LoopRunNode | null {
  const last = run?.nodes[run.nodes.length - 1];
  return last?.status === LoopRunNodeStatus.Failed ? last : null;
}

/** The node visit the run waits at, once the run is read. */
const waitingVisitOf = (run: LoopRun | null) =>
  run?.nodes.find((node) => node.id === run.waitingRunNodeId);

/**
 * What the banner shows the waiting node as saying: its prompt, or for a wait with no prompt of its own
 * what the node put out. A pull request's is shown in PR details. Null when the banner offers no answer.
 */
export function askedMessageOf(
  workItem: WorkItem,
  runId: string | null,
  run: LoopRun | null,
  prompt: string | null,
): string | null {
  const feedback = feedbackFor(workItem, runId, run);
  if (feedback?.kind !== "answer") return null;
  if (prompt !== null) return prompt;
  if (feedback.reason === FEEDBACK_REASON.PrAwaitingMerge) return null;
  return waitingVisitOf(run)?.output ?? null;
}

/** The failed node a banner of this kind shows, or null when it shows none. */
function failedNodeShown(feedback: Feedback, run: LoopRun | null): LoopRunNode | null {
  const stoppedOnNode =
    feedback.kind === "reason" &&
    (feedback.reason === NODE_FAILED || feedback.reason === FEEDBACK_REASON.OutOfMemory);
  return stoppedOnNode ? failedNodeOf(run) : null;
}

/** The same rule as the Runs tab, plus a run that ended on this node. */
function canRetryNode(workItem: WorkItem, run: LoopRun, node: LoopRunNode): boolean {
  return (
    (runTakesRetryNow(run) || runReopensOnRetry(run, workItem)) &&
    nodeTakesRetry(node.status, node.nodeType)
  );
}

/** A run parked on a failed node takes a note with its retry; one that ended on it has no box for one. */
const takesNote = (workItem: WorkItem, run: LoopRun, node: LoopRunNode) =>
  run.status === LoopRunStatus.WaitingHuman && canRetryNode(workItem, run, node);

/**
 * The visit of the question the banner asks: the one a run waits at for an answer, or the failed node
 * whose retry takes a note. Empty when the banner has nothing to type into.
 */
export function questionVisitOf(workItem: WorkItem, run: LoopRun): string {
  const feedback = feedbackFor(workItem, run.id, run);
  if (!feedback) return "";
  if (feedback.kind === "answer") return run.waitingRunNodeId ?? "";
  const failed = failedNodeShown(feedback, run);
  return failed && takesNote(workItem, run, failed) ? failed.id : "";
}

/** The note on a failed node, where the page keeps it beyond the banner's life. */
export interface NoteDraft {
  value: string;
  /** The retry or resume that takes the note is on its way. */
  sending: boolean;
  update: (change: { input?: string; loading?: boolean }) => void;
}

/**
 * A run stopped on a failed node: which node, what it recorded when it failed,
 * and the ways on from here, so the human does not have to hunt for them on the
 * Runs tab. Everything shown is what the run recorded; nothing is guessed.
 *
 * A run parked on the node retries or resumes it with an optional note. One that
 * had already ended on it is reopened from that execution instead.
 */
function FailedNodeCard({
  workItem,
  run,
  node,
  detail,
  onShowRuns,
  held,
  note,
}: {
  workItem: WorkItem;
  run: LoopRun;
  node: LoopRunNode;
  detail: Pick<
    WorkItemDetail,
    "handleCleanupBacklog" | "handleResumeFailed" | "handleRetryFailed" | "refreshRuns" | "runLock"
  >;
  onShowRuns?: () => void;
  held: boolean;
  note?: NoteDraft;
}) {
  const [error, setError] = useState<string | null>(null);
  const canRetry = canRetryNode(workItem, run, node);
  const busy = held || !!note?.sending || detail.runLock.pendingOf(run.id) !== null;
  const recorded = node.error ?? node.output;
  const parked = run.status === LoopRunStatus.WaitingHuman;
  const outOfMemory = workItem.humanFeedbackReason === FEEDBACK_REASON.OutOfMemory;
  const failedAt = node.completedAt ? new Date(node.completedAt).toLocaleString() : null;

  const actOnParked = async (act: () => Promise<unknown>) => {
    note?.update({ loading: true });
    let sent = false;
    try {
      sent = await detail.runLock.hold(run.id, "steer", act);
    } finally {
      // Cleared as the wait ends, in one change, or the note would be reported as not delivered.
      note?.update(sent ? { input: "", loading: false } : { loading: false });
    }
    detail.refreshRuns();
  };

  const resume = async () => {
    setError(null);
    try {
      await detail.runLock.hold(run.id, "retry", () =>
        loopRunService.resumeFromNode(run.id, node.id),
      );
      detail.refreshRuns();
    } catch (e) {
      setError(failureMessage(e, "Failed to resume from node."));
    }
  };

  const retry = async () => {
    setError(null);
    try {
      await detail.runLock.hold(run.id, "retry", () =>
        loopRunService.retryFromNode(run.id, node.id),
      );
      detail.refreshRuns();
    } catch (e) {
      setError(failureMessage(e, "Failed to retry from node."));
    }
  };

  const cleanUpToBacklog = async () => {
    setError(null);
    try {
      await detail.runLock.hold(workItem.currentLoopRunId, "abandon", detail.handleCleanupBacklog);
    } catch (e) {
      setError(failureMessage(e, "Failed to clean up."));
    }
  };

  const otherWays = (
    <>
      <button
        type="button"
        className="btn btn-sm btn-secondary"
        disabled={busy}
        title="End the run and send the work item to Backlog. Unless the run is pinned, its worktree, local branch and AI session data are removed."
        onClick={() => void cleanUpToBacklog()}
      >
        Clean up → Backlog
      </button>
      {onShowRuns && (
        <button type="button" className="btn btn-sm btn-ghost" onClick={onShowRuns}>
          See it in the run timeline
        </button>
      )}
    </>
  );

  return (
    <div className="wiv2-feedback wiv2-feedback-failed">
      <div className="wiv2-failed-head">
        <Icon name="alert" size={18} />
        <div>
          <div className="wiv2-failed-title">
            “{node.nodeLabel}” {outOfMemory ? "ran out of memory" : "failed"}
          </div>
          <div className="wiv2-failed-meta">
            {[node.nodeType ? `${node.nodeType} node` : null, failedAt && `failed ${failedAt}`]
              .filter(Boolean)
              .join(" · ")}
          </div>
        </div>
      </div>
      {recorded ? (
        <>
          <div className="wiv2-section-label">Recorded error output</div>
          <pre className="wiv2-failed-output">{recorded}</pre>
        </>
      ) : (
        <div className="wiv2-failed-meta">The node recorded no output when it failed.</div>
      )}
      {canRetry && parked ? (
        <FailedNodeActions
          node={node}
          outOfMemory={outOfMemory}
          onRetry={(note) => actOnParked(() => detail.handleRetryFailed(run.id, note))}
          onResume={(note) => actOnParked(() => detail.handleResumeFailed(run.id, note))}
          onStart={() => setError(null)}
          onError={setError}
          blocked={busy}
          note={
            note && {
              value: note.value,
              sending: note.sending,
              onChange: (input) => note.update({ input }),
            }
          }
        >
          {otherWays}
        </FailedNodeActions>
      ) : (
        <>
          <div className="feedback-actions">
            {canRetry && (
              <button
                type="button"
                className="btn btn-sm btn-primary"
                disabled={busy}
                onClick={() => void retry()}
              >
                <Icon name="retry" />
                Retry this node
              </button>
            )}
            {canRetry && nodeOffersResume(node) && (
              <button
                type="button"
                className="btn btn-sm btn-secondary"
                disabled={busy || !node.canResume}
                title={resumeDisabledReason(node) ?? "Continue the agent session where it left off"}
                onClick={() => void resume()}
              >
                <Icon name="retry" />
                Resume agent session
              </button>
            )}
            {otherWays}
          </div>
          {canRetry && (
            <div className="wiv2-failed-meta">
              Retry runs “{node.nodeLabel}” again with the same input, in the same worktree. The run
              keeps its history. Resume instead continues the agent's earlier session, so it keeps
              what it had read and planned.
            </div>
          )}
        </>
      )}
      {error && <div className="preview-message preview-error">{error}</div>}
    </div>
  );
}

/** Prominent feedback banner shown in the Action tab while the item waits on a human. */
export function FeedbackBanner({
  workItem,
  runId,
  run,
  detail,
  prompt,
  onShowRuns,
  shortcuts = false,
  held = false,
  note,
}: {
  workItem: WorkItem;
  runId: string | null;
  run: LoopRun | null;
  detail: RunAnswerAct &
    PullRequestMergeAct &
    Pick<
      WorkItemDetail,
      | "feedbackOutputs"
      | "handleCleanupBacklog"
      | "handleResumeFailed"
      | "handleRetryFailed"
      | "refreshRuns"
      | "runLock"
    >;
  prompt: string | null;
  /** Opens the Runs tab, offered from a failed node's card. */
  onShowRuns?: () => void;
  /** Number the answers and press them with the keyboard. */
  shortcuts?: boolean;
  /** What is on screen is being read again: it can be typed into, but not sent. */
  held?: boolean;
  /** Keeps the note on a failed node; without it the note lasts as long as the banner. */
  note?: NoteDraft;
}) {
  const submitDefaultOnEnter = useSubmitDefaultOnEnter();
  const feedback = feedbackFor(workItem, runId, run);
  if (!feedback) return null;

  if (feedback.kind === "reason") {
    const failed = failedNodeShown(feedback, run);
    if (failed && run)
      return (
        <FailedNodeCard
          workItem={workItem}
          run={run}
          node={failed}
          detail={detail}
          onShowRuns={onShowRuns}
          held={held}
          note={note}
        />
      );
    return (
      <div className="wiv2-feedback">
        <div className="wiv2-feedback-title">Waiting for you</div>
        <div className="feedback-reason">{feedbackReasonLabel(feedback.reason)}</div>
      </div>
    );
  }

  const isPr = feedback.reason === FEEDBACK_REASON.PrAwaitingMerge;
  const answering = feedback.runId;
  const asked = run?.waitingRunNodeId ?? undefined;
  const reply = detail.replyFor(answering, asked);
  const busy = reply.loading || held || (isPr && detail.mergeLoading);
  // Answers are offered once the run has been read to be waiting for one, and
  // the parked node's outputs are known.
  const outputs = run?.waitingRunNodeId ? detail.feedbackOutputs : null;
  const visit = waitingVisitOf(run);
  const message = askedMessageOf(workItem, runId, run, prompt);

  return (
    <div className="wiv2-feedback">
      <div className="wiv2-feedback-title">{isPr ? "PR feedback" : "Waiting for you"}</div>
      {message && (
        <div className="feedback-scroll">
          {visit?.nodeType === NodeType.Check ? (
            // As written: Markdown would run the indented log lines together.
            <pre className="wiv2-check-report">{message}</pre>
          ) : (
            <div className="markdown-container">
              <MarkdownRenderer content={message} />
            </div>
          )}
        </div>
      )}
      <CheckWarnings runId={answering} />
      <FeedbackActions
        input={{
          value: reply.input,
          onChange: (value) => detail.setReplyInput(answering, value),
          placeholder: isPr
            ? "Optional feedback for the next node..."
            : "Optional input or context...",
          rows: isPr ? 5 : 3,
          // What is typed while an answer is on its way would be cleared along with it.
          readOnly: reply.loading,
        }}
        question={`${answering}|${asked ?? ""}`}
        actions={workItem.humanFeedbackActions}
        onApprove={() => detail.handleApprove(answering, asked)}
        onReject={() => detail.handleReject(answering, asked)}
        onEdge={(name) => detail.handleEdge(answering, name, asked)}
        onMerge={isPr ? detail.handleMerge : undefined}
        busy={busy}
        isVisible={outputs?.status === "ready" ? outputs.isVisible : () => false}
        needsConfirm={outputs?.status === "ready" ? outputs.needsConfirm : undefined}
        colorOf={outputs?.status === "ready" ? outputs.colorOf : undefined}
        defaultOutput={outputs?.status === "ready" ? outputs.defaultOutput : null}
        answersPending={outputs === null || outputs.status === "loading"}
        submitDefaultOnEnter={submitDefaultOnEnter}
        destinationOf={outputs?.status === "ready" ? outputs.destinationOf : undefined}
        shortcuts={shortcuts}
      />
      {detail.feedbackOutputs.status === "error" && (
        <div className="preview-message preview-error">
          This node's outputs could not be loaded, so none are offered here. Reopen the work item to
          try again.
        </div>
      )}
      {reply.error && <div className="preview-message preview-error">{reply.error}</div>}
      {isPr && detail.mergeError && (
        <div className="preview-message preview-error">{detail.mergeError}</div>
      )}
      {isPr && detail.mergeError && detail.mergeSuggestedEdge && (
        <button
          type="button"
          disabled={busy}
          onClick={() => detail.handleEdge(answering, detail.mergeSuggestedEdge!, asked)}
        >
          Continue along {detail.mergeSuggestedEdge}
        </button>
      )}
      {isPr && !detail.mergeError && detail.mergeMessage && (
        <div className="preview-message">{detail.mergeMessage}</div>
      )}
    </div>
  );
}

/**
 * Full PR view rendered from the persisted heartbeat snapshot: title, state,
 * CI/review badges, description, and the full conversation. Updates live as the
 * poller refreshes the snapshot over the run hub.
 */
export function PrView({ snapshot }: { snapshot: RemotePrSnapshot }) {
  return (
    <div className="pr-view">
      {snapshot.title && <div className="pr-view-title">{snapshot.title}</div>}
      <div className="pr-view-badges">
        {prStatusBadges(snapshot).map((badge) => (
          <span key={badge.label} className={`preview-state preview-state--${badge.tone}`}>
            {badge.label}
          </span>
        ))}
      </div>
      {snapshot.body && (
        <div className="markdown-container pr-view-description">
          <MarkdownRenderer content={snapshot.body} />
        </div>
      )}
      <div className="pr-view-conversation">
        {snapshot.conversation.length === 0 ? (
          <div className="wiv2-empty">No conversation yet.</div>
        ) : (
          snapshot.conversation.map((entry, i) => (
            <div key={i} className={`conversation-message conversation-${entry.kind}`}>
              <div className="conversation-message-header">
                <strong className="conversation-message-role">{entry.author || "unknown"}</strong>
                <span>
                  {entry.kind === "review" && entry.state ? `${entry.state} · ` : ""}
                  {new Date(entry.createdAt).toLocaleString()}
                </span>
              </div>
              {entry.body && (
                <div className="conversation-message-content">
                  <MarkdownRenderer content={entry.body} />
                </div>
              )}
            </div>
          ))
        )}
      </div>
    </div>
  );
}

/** Maps a service's raw status to the State column's label. */
function serviceState(status: string): { label: string; tone: Tone } {
  if (status === "running") return { label: "Running", tone: "success" };
  if (status === "pending") return { label: "Pending", tone: "muted" };
  if (status === "starting") return { label: "Starting", tone: "accent" };
  if (status === "waitingForHealth") return { label: "Waiting for health", tone: "accent" };
  if (status === "failed") return { label: "Failed", tone: "danger" };
  if (status === "exited" || status === "error") return { label: "Error", tone: "danger" };
  return { label: "Stopped", tone: "muted" };
}

/** Statuses of a service that a start has claimed, whose port can no longer be chosen. */
const PORT_LOCKED_STATUSES = ["pending", "starting", "waitingForHealth", "running"];

/** Whether a full start is still running on the server. */
const isStartInProgress = (state: string | undefined) =>
  state === "installing" || state === "starting";

/** The preview as a whole, as the server names its state, in words and a tone. */
function previewStatePill(state: string): { label: string; tone: Tone } {
  if (state === "running") return { label: "Running", tone: "success" };
  if (state === "stopped") return { label: "Stopped", tone: "muted" };
  if (state === "installing") return { label: "Installing", tone: "accent" };
  if (state === "starting") return { label: "Starting", tone: "accent" };
  if (state === "error" || state === "failed") return { label: "Error", tone: "danger" };
  return { label: state.charAt(0).toUpperCase() + state.slice(1), tone: "muted" };
}

/**
 * One row per service: State, Name, Port (editable while that service is stopped),
 * Link, and an Actions column with the per-service Start/Stop, Config and Log
 * toggles. Config and Log each expand the row beneath it like the original Log row.
 */
function PreviewServiceTable({
  services,
  portInputs,
  onPortChange,
  detail,
  startProfile,
}: {
  /** The profile the tab shows; every start names it so the server does not fall back to the config's default. */
  startProfile?: string;
  services: WorktreePreviewService[];
  portInputs: Record<string, string>;
  onPortChange: (alias: string, value: string) => void;
  detail: WorktreePreviewAct;
}) {
  // The service whose log row is expanded, plus the fetched content keyed by
  // service name so re-opening a row shows the last load until refreshed.
  const [openLog, setOpenLog] = useState<string | null>(null);
  const [logs, setLogs] = useState<
    Record<string, { loading: boolean; error: string | null; content: string }>
  >({});

  // The service whose config editor is expanded, plus the edited JSON keyed by
  // service name so an open editor keeps unsaved edits while another row is used.
  const [openConfig, setOpenConfig] = useState<string | null>(null);
  const [configs, setConfigs] = useState<
    Record<
      string,
      {
        loading: boolean;
        error: string | null;
        content: string;
        saving: boolean;
        saveError: string | null;
      }
    >
  >({});

  const loadLog = (service: string) => {
    setLogs((prev) => ({
      ...prev,
      [service]: { loading: true, error: null, content: prev[service]?.content ?? "" },
    }));
    detail
      .fetchPreviewLogs(service)
      .then((content) =>
        setLogs((prev) => ({ ...prev, [service]: { loading: false, error: null, content } })),
      )
      .catch((error: { message?: string }) =>
        setLogs((prev) => ({
          ...prev,
          [service]: {
            loading: false,
            error: error?.message ?? "Failed to load log.",
            content: prev[service]?.content ?? "",
          },
        })),
      );
  };

  const toggleLog = (service: string) => {
    if (openLog === service) {
      setOpenLog(null);
      return;
    }
    setOpenLog(service);
    if (!logs[service]) loadLog(service);
  };

  const loadConfig = (service: string) => {
    setConfigs((prev) => ({
      ...prev,
      [service]: {
        loading: true,
        error: null,
        content: prev[service]?.content ?? "",
        saving: false,
        saveError: null,
      },
    }));
    detail
      .fetchServiceConfig(service)
      .then((content) =>
        setConfigs((prev) => ({
          ...prev,
          [service]: { loading: false, error: null, content, saving: false, saveError: null },
        })),
      )
      .catch((error: { message?: string }) =>
        setConfigs((prev) => ({
          ...prev,
          [service]: {
            loading: false,
            error: error?.message ?? "Failed to load config.",
            content: prev[service]?.content ?? "",
            saving: false,
            saveError: null,
          },
        })),
      );
  };

  const toggleConfig = (service: string) => {
    if (openConfig === service) {
      setOpenConfig(null);
      return;
    }
    setOpenConfig(service);
    if (!configs[service]) loadConfig(service);
  };

  const saveConfig = (service: string) => {
    const current = configs[service];
    if (!current) return;
    setConfigs((prev) => ({
      ...prev,
      [service]: { ...prev[service], saving: true, saveError: null },
    }));
    detail
      .saveServiceConfig(service, current.content)
      .then(() =>
        setConfigs((prev) => ({
          ...prev,
          [service]: { ...prev[service], saving: false, saveError: null },
        })),
      )
      .catch((error: { message?: string }) =>
        setConfigs((prev) => ({
          ...prev,
          [service]: {
            ...prev[service],
            saving: false,
            saveError: error?.message ?? "Failed to save config.",
          },
        })),
      );
  };

  const startService = (service: WorktreePreviewService) => {
    const raw = portInputs[service.portAlias];
    const overrides: Record<string, number> = {};
    if (raw !== undefined) {
      const parsed = Number.parseInt(raw, 10);
      if (Number.isFinite(parsed) && parsed > 0) overrides[service.portAlias] = parsed;
    }
    void detail.handleStartService(service.name, overrides, true, startProfile);
  };

  const startInProgress = isStartInProgress(detail.preview?.state);

  return (
    <table className="preview-table">
      <thead>
        <tr>
          <th>State</th>
          <th>Name</th>
          <th>Port</th>
          <th>Link</th>
          <th>Actions</th>
        </tr>
      </thead>
      <tbody>
        {services.map((service) => {
          const state = serviceState(service.status);
          const running = service.status === "running";
          const portLocked = PORT_LOCKED_STATUSES.includes(service.status);
          const portValue =
            portInputs[service.portAlias] ?? String(service.port ?? service.suggestedPort ?? "");
          const log = logs[service.name];
          const config = configs[service.name];
          const missingDependencies = running
            ? []
            : (service.dependsOn ?? []).filter(
                (name) => services.find((other) => other.name === name)?.status !== "running",
              );
          return (
            <Fragment key={service.name}>
              <tr className="preview-service-row">
                <td data-label="State">
                  <span className={pillClass(state.tone)}>{state.label}</span>
                  {service.exitCode != null && (
                    <span className="preview-exit-code"> (exit {service.exitCode})</span>
                  )}
                  {service.error && (
                    <div className="preview-message preview-error">{service.error}</div>
                  )}
                  {missingDependencies.length > 0 && (
                    <div className="preview-message">
                      Needs {missingDependencies.join(", ")}; Start will start{" "}
                      {missingDependencies.length === 1 ? "it" : "them"} first.
                    </div>
                  )}
                </td>
                <td className="preview-cell-name">{service.name}</td>
                <td data-label="Port">
                  {running ? (
                    <span className="detail-value">{service.port ?? "—"}</span>
                  ) : (
                    <input
                      type="number"
                      className="preview-port-input"
                      value={portValue}
                      min={1}
                      readOnly={portLocked}
                      aria-label={`Port for ${service.name}`}
                      onChange={(e) => onPortChange(service.portAlias, e.target.value)}
                    />
                  )}
                </td>
                <td data-label="Link">
                  <div>
                    {service.publicUrl ? (
                      <a
                        href={service.publicUrl}
                        target="_blank"
                        rel="noopener noreferrer"
                        className="preview-url"
                      >
                        {service.publicUrl}
                      </a>
                    ) : (
                      <span className="detail-value">—</span>
                    )}
                    {service.hostnameTakenBy && (
                      <div className="preview-message">
                        The name {service.hostname} was taken by work item {service.hostnameTakenBy}{" "}
                        when this service started.
                      </div>
                    )}
                  </div>
                </td>
                <td className="preview-cell-actions">
                  <div className="preview-row-actions">
                    <button
                      type="button"
                      className="btn btn-sm btn-secondary"
                      onClick={() =>
                        running
                          ? void detail.handleStopService(service.name)
                          : startService(service)
                      }
                      disabled={startInProgress || detail.previewStarting || detail.previewLoading}
                    >
                      {running ? "Stop" : "Start"}
                    </button>
                    <button
                      type="button"
                      className="btn btn-sm btn-ghost"
                      aria-expanded={openConfig === service.name}
                      onClick={() => toggleConfig(service.name)}
                    >
                      {openConfig === service.name ? "Hide config" : "Config"}
                    </button>
                    <button
                      type="button"
                      className="btn btn-sm btn-ghost"
                      aria-expanded={openLog === service.name}
                      onClick={() => toggleLog(service.name)}
                    >
                      {openLog === service.name ? "Hide log" : "Log"}
                    </button>
                  </div>
                </td>
              </tr>
              {openConfig === service.name && (
                <tr className="preview-config-row">
                  <td colSpan={5}>
                    <textarea
                      className="preview-config-editor"
                      value={config?.content ?? ""}
                      aria-label={`Config for ${service.name}`}
                      spellCheck={false}
                      rows={12}
                      disabled={config?.loading || config?.saving}
                      onChange={(e) =>
                        setConfigs((prev) => {
                          const existing = prev[service.name] ?? {
                            loading: false,
                            error: null,
                            content: "",
                            saving: false,
                            saveError: null,
                          };
                          return {
                            ...prev,
                            [service.name]: { ...existing, content: e.target.value },
                          };
                        })
                      }
                    />
                    <div className="preview-config-toolbar">
                      <span className="preview-message">
                        Changes apply the next time this service is started.
                      </span>
                      <div className="preview-config-buttons">
                        <button
                          type="button"
                          className="btn btn-sm btn-secondary"
                          onClick={() => loadConfig(service.name)}
                          disabled={config?.loading || config?.saving}
                        >
                          {config?.loading ? "Loading..." : "Reload"}
                        </button>
                        <button
                          type="button"
                          className="btn btn-sm btn-primary"
                          onClick={() => saveConfig(service.name)}
                          disabled={config?.loading || config?.saving}
                        >
                          {config?.saving ? "Saving..." : "Save"}
                        </button>
                      </div>
                    </div>
                    {config?.error && (
                      <div className="preview-message preview-error">{config.error}</div>
                    )}
                    {config?.saveError && (
                      <div className="preview-message preview-error">{config.saveError}</div>
                    )}
                  </td>
                </tr>
              )}
              {openLog === service.name && (
                <tr className="preview-log-row">
                  <td colSpan={5}>
                    <div className="preview-log-toolbar">
                      <button
                        type="button"
                        className="btn btn-sm btn-secondary"
                        onClick={() => loadLog(service.name)}
                        disabled={log?.loading}
                      >
                        {log?.loading ? "Loading..." : "Refresh log"}
                      </button>
                    </div>
                    {log?.error && <div className="preview-message preview-error">{log.error}</div>}
                    <pre className="preview-log-terminal">
                      {log?.content?.length
                        ? log.content
                        : log?.loading
                          ? "Loading..."
                          : "No log output yet."}
                    </pre>
                  </td>
                </tr>
              )}
            </Fragment>
          );
        })}
      </tbody>
    </table>
  );
}

/**
 * Repository-wide preview environment editor embedded in the Preview tab. Despite
 * the ".env" label it is NOT a file: the text is stored encrypted in ILD and
 * injected as environment variables when a preview starts — never written into the
 * worktree, so it can't be committed. It is a property of the *repository*, not this
 * work item, so the warning makes the repo-wide, persisted scope explicit.
 *
 * The stored text is fetched only when the user expands the editor — it is the one
 * plaintext read of a secret in the UI, so it does not ride along on every Preview
 * tab render — and the field is then prefilled with it, so an edit is an edit rather
 * than a retype. {@link useStoredPreviewEnv} owns that text, which repository it
 * belongs to, and what saving an emptied field means.
 */
function RepoEnvEditor({
  repository,
  onSaved,
}: {
  repository: Repository | undefined;
  onSaved: () => void;
}) {
  const [open, setOpen] = useState(false);
  const [saving, setSaving] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  // Only fetched while the editor is expanded, and re-fetched if the dialog swings
  // to a work item in another repository — this component is not remounted then.
  const env = useStoredPreviewEnv(repository?.id ?? null, open);

  if (!repository) return null;

  const save = async () => {
    if (saving || !env.dirty) return;
    setSaving(true);
    setMessage(null);
    setError(null);
    try {
      // The PUT replaces the whole repository row, so carry its current fields
      // through unchanged and only set the new custom .env. A removal has nothing
      // to write into the row — it is all in the commit below.
      if (env.pendingWrite) {
        await repositoryService.update(repository.id, {
          name: repository.name,
          cloneUrl: repository.cloneUrl,
          remoteProviderId: repository.remoteProviderId,
          defaultBranch: repository.defaultBranch,
          ...env.pendingWrite,
        });
      }
      await env.commit();
      setMessage(
        env.removing
          ? "Removed. Applied on the next preview start."
          : "Saved. Applied on the next preview start.",
      );
      onSaved();
    } catch {
      setError("Failed to save the custom .env.");
    } finally {
      setSaving(false);
    }
  };

  return (
    <details className="preview-env" onToggle={(e) => setOpen(e.currentTarget.open)}>
      <summary className="preview-env-summary">
        Custom .env{" "}
        <span className="preview-env-state">{repository.hasPreviewEnv ? "(set)" : "(none)"}</span>
      </summary>
      <div className="preview-message preview-env-warning" role="note">
        ⚠ Applies to <strong>every</strong> work item of the <strong>{repository.name}</strong>{" "}
        repository, not just this one. Used from the next preview start, and never written into the
        worktree.
      </div>
      <textarea
        className="preview-config-editor preview-env-editor"
        rows={5}
        value={env.value}
        spellCheck={false}
        disabled={env.loading}
        onChange={(e) => env.setValue(e.target.value)}
        placeholder={
          env.loading
            ? "Loading…"
            : "KEY=value\n# injected into preview processes as environment variables"
        }
      />
      <div className="preview-message">
        To reach a database or another service outside the container, add a forward in Settings →
        Network and use <code>127.0.0.1:&lt;local port&gt;</code>.
      </div>
      <div className="preview-config-toolbar">
        <span className="preview-message">
          {message ?? "These override the env in ild.config.json."}
        </span>
        <div className="preview-config-buttons">
          <button
            type="button"
            className="btn btn-sm btn-primary"
            onClick={() => void save()}
            disabled={!env.dirty || saving}
          >
            {saving ? "Saving…" : env.removing ? "Remove .env" : "Save .env"}
          </button>
        </div>
      </div>
      {env.loadError && <div className="preview-message preview-error">{env.loadError}</div>}
      {error && <div className="preview-message preview-error">{error}</div>}
    </details>
  );
}

/** Preview tab: worktree preview state, services and start/stop controls. */
export function PreviewPanel({
  workItem,
  detail,
}: {
  workItem: WorkItem;
  detail: WorktreePreviewAct & Pick<WorkItemDetail, "repositories" | "reloadRepositories">;
}) {
  const { preview, previewLoading, previewStarting, previewError, previewPodLost } = detail;

  // User-edited port overrides keyed by port alias. Only touched aliases live
  // here so untouched services keep the backend's automatic port allocation.
  const [portInputs, setPortInputs] = useState<Record<string, string>>({});
  // The profile chosen to start, when there is more than one and nothing is started yet.
  const [chosenProfile, setChosenProfile] = useState<string | null>(null);
  const profiles = preview?.profiles ?? [];
  const canChooseProfile =
    profiles.length > 1 &&
    !isStartInProgress(preview?.state) &&
    !(preview?.services?.some((service) => service.status !== "stopped") ?? false);
  const chosen = canChooseProfile ? profiles.find((p) => p.name === chosenProfile) : undefined;
  // A start names the profile the tab shows: left out, the server starts the config's default, which is not
  // always the one a stopped or failed preview still reports.
  const startProfile = chosen?.name ?? preview?.profileName ?? undefined;
  const shownServices = chosen?.services ?? preview?.services;
  const selfContained = profiles.find((p) => p.name === startProfile)?.selfContained;
  const serviceAliases = shownServices?.map((s) => s.portAlias).join(",") ?? "";
  // Reset edits when the set of services changes (e.g. a different profile).
  useEffect(() => {
    setPortInputs({});
  }, [serviceAliases]);

  // Any running service keeps the bottom Stop control (stop everything) in view;
  // the bulk Start control shows only when nothing is running. Per-service rows
  // own the granular start/stop in between.
  const anyRunning = preview?.services?.some((service) => service.status === "running") ?? false;
  // A preview whose services have all exited is still up as far as the server is
  // concerned, and holds its repository's kept preview data, so it can be stopped too.
  const anyStarted = preview?.services?.some((service) => service.status !== "stopped") ?? false;
  const startInProgress = isStartInProgress(preview?.state);
  const primaryPreviewUrl = useMemo(
    () =>
      preview?.services?.find((service) => service.public && service.publicUrl)?.publicUrl ?? null,
    [preview],
  );

  if (!workItem.worktreePath) {
    return (
      <div className="wiv2-empty">
        No worktree — preview is only available for items with an active worktree.
      </div>
    );
  }

  const startPreview = () => {
    const overrides: Record<string, number> = {};
    for (const [alias, raw] of Object.entries(portInputs)) {
      const parsed = Number.parseInt(raw, 10);
      if (Number.isFinite(parsed) && parsed > 0) overrides[alias] = parsed;
    }
    void detail.handleStartPreview(overrides, startProfile);
  };

  return (
    <div className="wiv2-preview">
      <div className="preview-summary">
        {previewLoading ? (
          <span className="detail-value">Checking preview...</span>
        ) : (
          (() => {
            const pill = previewStatePill(preview?.state ?? "stopped");
            return <span className={`${pillClass(pill.tone)} pill-dot`}>{pill.label}</span>;
          })()
        )}
        {canChooseProfile ? (
          <label className="run-time">
            profile:{" "}
            <select
              aria-label="Preview profile"
              value={chosen?.name ?? preview?.profileName ?? ""}
              onChange={(e) => setChosenProfile(e.target.value)}
            >
              {profiles.map((p) => (
                <option key={p.name} value={p.name}>
                  {p.name}
                </option>
              ))}
            </select>
          </label>
        ) : (
          preview?.profileName && <span className="run-time">profile: {preview.profileName}</span>
        )}
      </div>
      {selfContained && (
        <div className="preview-message">
          This profile is self-contained: it does not use the repository's <code>.env</code>.
        </div>
      )}
      {preview?.install && (
        <div className="preview-message">
          Installing step {preview.install.index} of {preview.install.total}:{" "}
          <code>{preview.install.command}</code>
        </div>
      )}
      {previewError && <div className="preview-message preview-error">{previewError}</div>}
      <RestorePod
        workItemId={workItem.id}
        lost={!!previewError && previewPodLost}
        restore={detail.previewRestore}
        reload={() => void detail.refreshPreview()}
      />
      {!previewError && preview?.message && (
        <div className="preview-message">{preview.message}</div>
      )}
      {shownServices?.length ? (
        <PreviewServiceTable
          services={shownServices}
          startProfile={startProfile}
          portInputs={portInputs}
          onPortChange={(alias, value) => setPortInputs((prev) => ({ ...prev, [alias]: value }))}
          detail={detail}
        />
      ) : null}
      <div className="feedback-actions">
        <button
          type="button"
          className="btn btn-sm btn-ghost"
          onClick={() => void detail.refreshPreview()}
          disabled={previewLoading}
        >
          Refresh
        </button>
        {anyRunning && primaryPreviewUrl && (
          <a
            href={primaryPreviewUrl}
            target="_blank"
            rel="noopener noreferrer"
            className="btn btn-sm btn-secondary preview-open-link"
          >
            Open App
          </a>
        )}
        {!anyRunning && !startInProgress && preview?.configured !== false && (
          <button
            type="button"
            className="btn btn-sm btn-primary"
            onClick={startPreview}
            disabled={previewLoading || previewStarting}
          >
            Start Preview
          </button>
        )}
        {anyStarted && (
          <button
            type="button"
            className="btn btn-sm btn-secondary"
            onClick={() => void detail.handleStopPreview()}
            disabled={previewLoading || previewStarting}
          >
            Stop Preview
          </button>
        )}
      </div>
      <RepoEnvEditor
        repository={detail.repositories.find(
          (r) => r.id === (workItem.runRepositoryId ?? workItem.repositoryId),
        )}
        onSaved={() => void detail.reloadRepositories()}
      />
    </div>
  );
}

const numberedTitle = (id: string, title: string) => `#${id} - ${title}`;

function DependencyLink({ id, label }: { id: string; label: string }) {
  return (
    <Link to={`/taskboard/${id}`} className="wiv2-dep-link" title={label}>
      {label}
    </Link>
  );
}

/**
 * Metadata block: status, repo, tags, PR, dependencies, dates.
 * Used as the persistent sidebar in the split variant and as an overview
 * column in the tab/rail variants.
 */
export function MetaPanel({
  workItem,
  detail,
}: {
  workItem: WorkItem;
  detail: BranchSyncAct &
    Pick<
      WorkItemDetail,
      | "allWorkItems"
      | "currentRun"
      | "dependencies"
      | "dependents"
      | "editAttachments"
      | "handleAddDependency"
      | "handleLinkIssue"
      | "handleLinkPr"
      | "handleRemoveDependency"
      | "refetchWorkItem"
      | "repositories"
      | "repositoriesLoaded"
      | "templates"
    >;
}) {
  const [showLinkPr, setShowLinkPr] = useState(false);
  const [prUrlInput, setPrUrlInput] = useState("");
  const [prError, setPrError] = useState<string | null>(null);
  const { uncovered: issueUncovered } = useIssueUrlCheck(
    workItem.issueUrl ?? "",
    workItem.repositoryId ?? workItem.runRepositoryId,
    true,
  );
  const [showLinkIssue, setShowLinkIssue] = useState(false);
  const [issueUrlInput, setIssueUrlInput] = useState("");
  const [issueError, setIssueError] = useState<string | null>(null);
  const [showAddDep, setShowAddDep] = useState(false);
  const [selectedDepId, setSelectedDepId] = useState("");
  const [depError, setDepError] = useState<string | null>(null);

  // The repository by name. An id that matches none of the loaded repositories
  // says so in words (the id is on hover), never as a bare GUID; until the list
  // has loaded nothing is claimed either way.
  const repoName = itemRepositoryName(workItem, (id) =>
    repositoryName(id, detail.repositories, detail.repositoriesLoaded),
  );
  const baseOverride = workItem.baseBranchOverride?.trim();
  const repository = detail.repositories.find((r) => r.id === workItem.repositoryId);
  const baseBranch = baseOverride
    ? { name: baseOverride, isDefault: false }
    : repository
      ? { name: repository.defaultBranch?.trim() || "main", isDefault: true }
      : null;
  const branchOverride = workItem.branchNameOverride?.trim();
  const readOnly = holderElsewhere(workItem) !== null;
  const tagList = parseTags(workItem);
  const isLoopTag = makeLoopTagMatcher(
    workItem.loopName ? [workItem.loopName] : detail.templates.map((t) => t.name),
  );
  const fmt = (d: string | null) => (d ? new Date(d).toLocaleString() : "—");

  // Every PR ever opened against the item, newest first, and a superset of
  // prUrl — which only ever holds the *current* run's PR, so it empties out the
  // moment the run finishes and could never show more than one (WI-203).
  const prHistory: WorkItemPullRequest[] = workItem.pullRequests ?? [];

  // While the item is mid run, the loop is the one its run is pinned to, with the node the engine is on.
  const isRunning = workItem.status === WorkItemStatus.Running;
  const { currentRun } = detail;
  const runLoop = detail.templates.find((t) => t.id === currentRun?.loopTemplateId)?.name;
  const loopName = (isRunning ? runLoop : null) ?? workItem.loopName ?? null;
  const currentNodeLabel = workItem.preparingContainer
    ? "Preparing container"
    : (currentRun?.nodes.find((n) => n.nodeId === currentRun.currentNodeId)?.nodeLabel ?? null);

  return (
    <div className="wiv2-meta">
      <div className="wiv2-meta-row">
        <span className="detail-label">Repository</span>
        {workItem.repositoryId ? (
          <span className="detail-value" title={repository ? undefined : workItem.repositoryId}>
            {repoName}
          </span>
        ) : (
          <span className={repoName ? "detail-value wiv2-meta-mono" : "detail-value pr-none"}>
            {repoName ?? "No repository address"}
          </span>
        )}
      </div>
      {baseBranch && (
        <div className="wiv2-meta-row">
          <span className="detail-label">Base branch</span>
          <span className="detail-value wiv2-meta-mono">
            {baseBranch.name}
            {baseBranch.isDefault && <span className="wiv2-meta-node"> · repository default</span>}
          </span>
        </div>
      )}
      <div className="wiv2-meta-row wiv2-meta-col">
        <span className="detail-label">Branch</span>
        {workItem.branchName ? (
          <>
            {detail.branchUrl ? (
              <a
                href={detail.branchUrl}
                target="_blank"
                rel="noopener noreferrer"
                className="detail-value wiv2-meta-mono pr-link"
              >
                {workItem.branchName}
              </a>
            ) : (
              <span className="detail-value wiv2-meta-mono">{workItem.branchName}</span>
            )}
            {branchOverride && branchOverride !== workItem.branchName && (
              <span className="detail-value">
                Next run: <span className="wiv2-meta-mono">{branchOverride}</span>
              </span>
            )}
            <BranchRenameStatus
              pendingBranchName={detail.currentRun?.pendingBranchName}
              note={detail.currentRun?.branchRenameNote}
              dropped={detail.currentRun?.branchRenameDropped}
            />
            {detail.worktreeProblem && (
              <span className="preview-message preview-error" role="alert">
                {detail.worktreeProblem}
              </span>
            )}
            {workItem.worktreePath && !readOnly && (
              <>
                <button
                  type="button"
                  className="btn btn-sm btn-secondary wiv2-meta-btn"
                  onClick={() => void detail.handlePushBranch()}
                  disabled={detail.pushBranchLoading}
                  title="Commit all changes and push this branch to origin"
                >
                  {detail.pushBranchLoading ? "Pushing..." : "Push branch"}
                </button>
                {detail.pushBranchError && (
                  <span className="preview-message preview-error">{detail.pushBranchError}</span>
                )}
                {!detail.pushBranchError && detail.pushBranchMessage && (
                  <span className="preview-message">{detail.pushBranchMessage}</span>
                )}
                <button
                  type="button"
                  className="btn btn-sm btn-secondary wiv2-meta-btn"
                  onClick={() => void detail.handlePullBranch()}
                  disabled={detail.pullBranchLoading}
                  title="Fetch origin and rebase this branch onto its remote counterpart"
                >
                  {detail.pullBranchLoading ? "Pulling..." : "Pull branch"}
                </button>
                {detail.pullBranchError && (
                  <span className="preview-message preview-error">{detail.pullBranchError}</span>
                )}
                {!detail.pullBranchError && detail.pullBranchMessage && (
                  <span className="preview-message">{detail.pullBranchMessage}</span>
                )}
              </>
            )}
          </>
        ) : branchOverride ? (
          <span className="detail-value wiv2-meta-mono">{branchOverride}</span>
        ) : (
          <span className="detail-value pr-none">Autogenerated</span>
        )}
      </div>
      {loopName && (
        <div className="wiv2-meta-row">
          <span className="detail-label">Loop</span>
          <span className="detail-value">
            {loopName}
            {isRunning && currentNodeLabel && (
              <span className="wiv2-meta-node"> · {currentNodeLabel}</span>
            )}
            {startBlockOf(workItem)?.kind === "missingLoop" && (
              <span className="wiv2-meta-node"> · not on this ILD</span>
            )}
          </span>
        </div>
      )}
      {tagList.length > 0 && (
        <div className="wiv2-meta-row">
          <span className="detail-label">Tags</span>
          <span className="detail-value">
            {tagList.map((t) => (
              <span
                key={t}
                className={`work-item-tag${isLoopTag(t) ? " work-item-tag--loop" : ""}`}
                style={{ marginRight: 4 }}
              >
                {t}
              </span>
            ))}
          </span>
        </div>
      )}
      <div className="wiv2-meta-row wiv2-meta-col">
        <span className="detail-label">
          {prHistory.length > 1 ? "Pull Requests" : "Pull Request"}
        </span>
        {prHistory.length > 0 ? (
          <ul className="pr-history">
            {prHistory.map((pr) => (
              <li key={pr.url} className="pr-history-entry">
                <a href={pr.url} target="_blank" rel="noopener noreferrer" className="pr-link">
                  {pr.url}
                </a>
                {pr.merged && <span className="pr-history-merged">merged</span>}
              </li>
            ))}
          </ul>
        ) : (
          <span className="detail-value pr-none">No PR linked</span>
        )}
        {/* A form already open stays when another ILD takes the item, with what was typed in it. */}
        {showLinkPr ? (
          <div className="link-pr-form">
            <input
              type="url"
              value={prUrlInput}
              onChange={(e) => setPrUrlInput(e.target.value)}
              placeholder="https://forgejo/pr/..."
              className="pr-input"
            />
            {prError && (
              <span className="detail-value" role="alert">
                {prError}
              </span>
            )}
            <div className="link-pr-actions">
              <button
                type="button"
                className="btn btn-sm btn-primary"
                onClick={() => {
                  if (!prUrlInput.trim()) return;
                  setPrError(null);
                  detail.handleLinkPr(prUrlInput.trim()).then(
                    () => {
                      setShowLinkPr(false);
                      setPrUrlInput("");
                    },
                    (error: unknown) => setPrError(errorMessage(error, "Could not link the PR")),
                  );
                }}
              >
                Link
              </button>
              <button
                type="button"
                className="btn btn-sm btn-secondary"
                onClick={() => {
                  setShowLinkPr(false);
                  setPrError(null);
                }}
              >
                Cancel
              </button>
            </div>
          </div>
        ) : (
          !readOnly && (
            <button
              type="button"
              className="btn btn-sm btn-ghost wiv2-meta-btn"
              onClick={() => setShowLinkPr(true)}
            >
              <Icon name="plus" size={14} />
              Link PR
            </button>
          )
        )}
      </div>
      <div className="wiv2-meta-row wiv2-meta-col">
        <span className="detail-label">Issue</span>
        {workItem.issueUrl ? (
          <a
            href={workItem.issueUrl}
            target="_blank"
            rel="noopener noreferrer"
            className="detail-value wiv2-meta-mono pr-link"
          >
            {workItem.issueUrl}
          </a>
        ) : (
          <span className="detail-value pr-none">No issue linked</span>
        )}
        {issueUncovered && <span className="form-hint">{NO_ISSUE_PROVIDER_HINT}</span>}
        {showLinkIssue ? (
          <div className="link-pr-form">
            <input
              type="url"
              value={issueUrlInput}
              onChange={(e) => setIssueUrlInput(e.target.value)}
              placeholder="https://github.com/owner/repo/issues/..."
              className="pr-input"
              aria-label="Issue URL"
            />
            {issueError && (
              <span className="detail-value" role="alert">
                {issueError}
              </span>
            )}
            <div className="link-pr-actions">
              <button
                type="button"
                className="btn btn-sm btn-primary"
                onClick={() => {
                  if (!issueUrlInput.trim()) return;
                  setIssueError(null);
                  detail.handleLinkIssue(issueUrlInput.trim()).then(
                    () => {
                      setShowLinkIssue(false);
                      setIssueUrlInput("");
                    },
                    (error: unknown) =>
                      setIssueError(
                        (error as { message?: string })?.message ?? "Could not link the issue",
                      ),
                  );
                }}
              >
                Link
              </button>
              <button
                type="button"
                className="btn btn-sm btn-secondary"
                onClick={() => {
                  setShowLinkIssue(false);
                  setIssueError(null);
                }}
              >
                Cancel
              </button>
            </div>
          </div>
        ) : (
          !readOnly && (
            <div className="link-pr-actions">
              <button
                type="button"
                className="btn btn-sm btn-ghost wiv2-meta-btn"
                onClick={() => {
                  setIssueUrlInput(workItem.issueUrl ?? "");
                  setShowLinkIssue(true);
                }}
              >
                <Icon name="plus" size={14} />
                {workItem.issueUrl ? "Change" : "Link issue"}
              </button>
              {workItem.issueUrl && (
                <button
                  type="button"
                  className="btn btn-sm btn-ghost wiv2-meta-btn"
                  onClick={() => {
                    setIssueError(null);
                    detail.handleLinkIssue("").catch((error: unknown) => {
                      setIssueError(
                        (error as { message?: string })?.message ?? "Could not unlink the issue",
                      );
                    });
                  }}
                >
                  Unlink
                </button>
              )}
            </div>
          )
        )}
        {!showLinkIssue && issueError && (
          <span className="detail-value" role="alert">
            {issueError}
          </span>
        )}
      </div>
      <div className="wiv2-meta-row wiv2-meta-col">
        <span className="detail-label">Attachments</span>
        <AttachmentList
          workItem={workItem}
          readOnly={readOnly}
          onRemoved={(attachmentId) => {
            detail.editAttachments.forgetUploaded(attachmentId);
            void detail.refetchWorkItem();
          }}
        />
      </div>
      <div className="wiv2-meta-row wiv2-meta-col">
        <span className="detail-label">Dependencies</span>
        {detail.dependencies.length === 0 ? (
          <span className="detail-value">None</span>
        ) : (
          <FoldedList items={detail.dependencies} buttonClassName="wiv2-meta-btn">
            {(shown) => (
              <ul className="wiv2-dep-list">
                {shown.map((dep) => (
                  <li key={dep.id} className="wiv2-dep-row">
                    <DependencyLink id={dep.id} label={numberedTitle(dep.id, dep.title)} />
                    {!readOnly && (
                      <div className="wiv2-attach-actions">
                        <button
                          type="button"
                          className="btn btn-icon btn-sm btn-secondary"
                          onClick={() => {
                            setDepError(null);
                            detail.handleRemoveDependency(dep.id).catch((error: unknown) => {
                              setDepError(errorMessage(error, "Could not remove the dependency"));
                            });
                          }}
                          aria-label={`Remove dependency ${dep.title}`}
                          title="Remove"
                        >
                          <Icon name="close" />
                        </button>
                      </div>
                    )}
                  </li>
                ))}
              </ul>
            )}
          </FoldedList>
        )}
        {showAddDep ? (
          <div className="link-pr-form">
            <select
              value={selectedDepId}
              onChange={(e) => setSelectedDepId(e.target.value)}
              className="pr-input"
            >
              <option value="">Select work item...</option>
              {detail.allWorkItems
                .filter(
                  (w) => w.id !== workItem.id && !detail.dependencies.some((d) => d.id === w.id),
                )
                .map((w) => (
                  <option key={w.id} value={w.id}>
                    {numberedTitle(w.id, w.title)}
                  </option>
                ))}
            </select>
            <div className="link-pr-actions">
              <button
                type="button"
                className="btn btn-sm btn-primary"
                onClick={() => {
                  if (!selectedDepId) return;
                  setDepError(null);
                  detail.handleAddDependency(selectedDepId).then(
                    () => {
                      setShowAddDep(false);
                      setSelectedDepId("");
                    },
                    (error: unknown) =>
                      setDepError(errorMessage(error, "Could not add the dependency")),
                  );
                }}
              >
                Add
              </button>
              <button
                type="button"
                className="btn btn-sm btn-secondary"
                onClick={() => {
                  setShowAddDep(false);
                  setDepError(null);
                }}
              >
                Cancel
              </button>
            </div>
          </div>
        ) : (
          !readOnly && (
            <button
              type="button"
              className="btn btn-sm btn-ghost wiv2-meta-btn"
              onClick={() => setShowAddDep(true)}
            >
              <Icon name="plus" size={14} />
              Add Dependency
            </button>
          )
        )}
        {depError && (
          <span className="detail-value" role="alert">
            {depError}
          </span>
        )}
      </div>
      {detail.dependents.length > 0 && (
        <div className="wiv2-meta-row wiv2-meta-col">
          <span className="detail-label">Blocks</span>
          <FoldedList items={detail.dependents} buttonClassName="wiv2-meta-btn">
            {(shown) => (
              <ul className="wiv2-dep-list">
                {shown.map((b) => (
                  <li key={b.id} className="wiv2-dep-row">
                    <DependencyLink id={b.id} label={numberedTitle(b.id, b.title)} />
                  </li>
                ))}
              </ul>
            )}
          </FoldedList>
        </div>
      )}
      <div className="wiv2-meta-row">
        <span className="detail-label">Created</span>
        <span className="detail-value wiv2-meta-date">{fmt(workItem.createdAt)}</span>
      </div>
      <div className="wiv2-meta-row">
        <span className="detail-label">Started</span>
        <span className="detail-value wiv2-meta-date">{fmt(workItem.startedAt)}</span>
      </div>
      <div className="wiv2-meta-row">
        <span className="detail-label">Completed</span>
        <span className="detail-value wiv2-meta-date">{fmt(workItem.completedAt)}</span>
      </div>
    </div>
  );
}

/** Description as rendered markdown, used by the Overview tab. */
export function DescriptionPanel({ workItem }: { workItem: WorkItem }) {
  if (!workItem.description) {
    return <div className="wiv2-empty">No description.</div>;
  }
  return (
    <div className="markdown-container wiv2-description">
      <MarkdownRenderer content={workItem.description} />
    </div>
  );
}
