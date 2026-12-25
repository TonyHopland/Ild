import { useState } from "react";
import { Link } from "react-router";
import { ROUTES } from "../../utils/constants";
import { FEEDBACK_REASON } from "../../utils/labels";
import FailedNodeActions from "./FailedNodeActions";
import { failureMessage } from "./RunDetailSections";
import {
  HaltReason,
  LoopRun,
  LoopRunNode,
  LoopRunStatus,
  LoopRunNodeStatus,
  WorkItemStatus,
} from "../../types";

interface HaltSteerControlsProps {
  /** The work item's current run (detail with nodes + nodeType), or null. */
  run: LoopRun | null;
  workItemStatus: WorkItemStatus;
  /** Halt the in-flight AI node. */
  onHalt?: () => void | Promise<unknown>;
  /**
   * Retry the node a run is parked on after it failed: it starts over from scratch, with the optional note
   * after its prompt. Offered with `onResumeFailed`, for a run parked as Node Failed or Out of Memory.
   */
  onRetryFailed?: (note: string) => void | Promise<unknown>;
  /** Resume that node in the same agent session, from the run's files as they were left. */
  onResumeFailed?: (note: string) => void | Promise<unknown>;
  /** Resume a halted run with optional steering guidance. */
  onResumeSteer?: (note: string) => void | Promise<unknown>;
  /** Cleanup handlers reused for a halted run. */
  onCleanupDone?: () => void | Promise<unknown>;
  onCleanupBacklog?: () => void | Promise<unknown>;
  /** Another action on this run is in flight: every control here waits for it. */
  blocked?: boolean;
}

// The run/node status fields arrive as strings from the API but can be numeric
// in some payloads; normalize both so the control shows reliably.
function isRunStatus(value: unknown, target: LoopRunStatus): boolean {
  if (value === target) return true;
  if (typeof value === "number") {
    const map: Record<number, LoopRunStatus> = {
      0: LoopRunStatus.Running,
      1: LoopRunStatus.Completed,
      2: LoopRunStatus.Failed,
      3: LoopRunStatus.Cancelled,
      4: LoopRunStatus.WaitingHuman,
    };
    return map[value] === target;
  }
  return false;
}

function isNodeRunning(value: unknown): boolean {
  return value === LoopRunNodeStatus.Running || value === 1;
}

function isNodeInterrupted(value: unknown): boolean {
  return value === LoopRunNodeStatus.Interrupted || value === 6;
}

/**
 * Whether an AI provider parked this run rather than a person. Read off the
 * run's own `haltReason`, which both run endpoints project as the enum's name —
 * the engine records who parked it, so there is nothing to infer. A human's Halt
 * also ends its node `Interrupted` with an error ("Run cancelled"), so the node
 * rows cannot tell the two apart.
 */
function isThrottleParked(run: LoopRun): boolean {
  return run.haltReason === HaltReason.Throttled;
}

/**
 * Whether the engine parked this run because it had run its budget of AI steps
 * with nobody in the loop. Read off `haltReason` for the same reason the
 * throttle park is: the node rows of a capped park and a human's Halt are
 * indistinguishable. Resuming — with or without a note — refills the budget.
 */
function isStepCapParked(run: LoopRun): boolean {
  return run.haltReason === HaltReason.MaxAiTraversals;
}

/**
 * Whether the engine parked this run before a node whose prompt uses a global
 * variable that is missing or empty. `missingGlobalVariables` is read from the
 * values as they are now, so it shrinks as a person sets them.
 */
function isGlobalMissingParked(run: LoopRun): boolean {
  return run.haltReason === HaltReason.GlobalVariableMissing;
}

/**
 * The node the provider interrupted. It carries the explanation of which Resume
 * the human is about to get (same agent session, or a cold restart of the node)
 * and the provider's own words, which is where the reset time is stated: ILD
 * parses no timestamps and schedules nothing.
 */
function interruptedNode(run: LoopRun): LoopRunNode | null {
  const interrupted = run.nodes?.filter((n) => isNodeInterrupted(n.status)) ?? [];
  return interrupted[interrupted.length - 1] ?? null;
}

/**
 * Halt-and-steer control surfaced wherever the live view of a running work item
 * is shown. While an AI node is in flight it renders a Halt button; once the run
 * is halted it renders the steer window (note + Resume + Cleanup) so the human
 * can continue the same agent session or wind the run down — right where they
 * were watching, not buried in a node detail. Abandoning a run lives in the
 * Runs tab's run menu, not here.
 */
export default function HaltSteerControls({
  run,
  workItemStatus,
  onHalt,
  onResumeSteer,
  onRetryFailed,
  onResumeFailed,
  onCleanupDone,
  onCleanupBacklog,
  blocked = false,
}: HaltSteerControlsProps) {
  const [halting, setHalting] = useState(false);
  const [resuming, setResuming] = useState(false);
  const [steerNote, setSteerNote] = useState("");
  const [errorText, setErrorText] = useState("");

  if (!run) return null;

  const isRunningStatus = isRunStatus(run.status, LoopRunStatus.Running);
  const isWaitingHuman = isRunStatus(run.status, LoopRunStatus.WaitingHuman);
  const runningAiNode = run.nodes?.find((n) => n.nodeType === "AI" && isNodeRunning(n.status));
  const canHalt =
    !!onHalt && workItemStatus === WorkItemStatus.Running && isRunningStatus && !!runningAiNode;
  const isHalted = !!onResumeSteer && isWaitingHuman && !!run.isHalted;
  const throttled = isHalted && isThrottleParked(run);
  const stepCapped = isHalted && isStepCapParked(run);
  const globalMissing = isHalted && isGlobalMissingParked(run);
  // The node the run is parked on after it failed, with what the person can do about it.
  const failedNode =
    isWaitingHuman &&
    !run.isHalted &&
    (run.humanFeedbackReason === FEEDBACK_REASON.OutOfMemory ||
      run.humanFeedbackReason === FEEDBACK_REASON.NodeFailed) &&
    !!onRetryFailed &&
    !!onResumeFailed
      ? (run.nodes?.filter((n) => n.status === LoopRunNodeStatus.Failed).pop() ?? null)
      : null;
  // A node finished but nothing leads on from its result: only cleanup is left.
  const deadEnd =
    isWaitingHuman && !run.isHalted && run.humanFeedbackReason === FEEDBACK_REASON.DeadEnd;
  const outOfMemory = run.humanFeedbackReason === FEEDBACK_REASON.OutOfMemory;
  const interruption = throttled ? interruptedNode(run) : null;
  if (!canHalt && !isHalted && !failedNode && !deadEnd) return null;

  // The API's refusals are plain objects rather than Errors.
  const attempt = async (act: () => void | Promise<unknown>, fallback: string) => {
    setErrorText("");
    try {
      await act();
    } catch (error) {
      setErrorText(failureMessage(error, fallback));
    }
  };

  const handleHalt = async () => {
    if (!onHalt) return;
    setHalting(true);
    await attempt(onHalt, "Failed to halt run.");
    setHalting(false);
  };

  const handleResume = async () => {
    if (!onResumeSteer) return;
    setResuming(true);
    await attempt(async () => {
      await onResumeSteer(steerNote);
      setSteerNote("");
    }, "Failed to resume run.");
    setResuming(false);
  };

  return (
    <div className="wiv2-halt-steer">
      {errorText && (
        <div className="wiv2-error" role="alert">
          {errorText}
          <button type="button" className="wiv2-error-close" onClick={() => setErrorText("")}>
            ✕
          </button>
        </div>
      )}
      {canHalt && (
        <div className="wiv2-halt-bar">
          <button
            type="button"
            className="btn btn-sm btn-warning"
            onClick={() => void handleHalt()}
            disabled={halting || blocked}
            title="Interrupt this AI node now, then resume it with optional guidance"
          >
            {halting ? "Halting…" : "Halt AI node"}
          </button>
        </div>
      )}
      {deadEnd && (
        <div className="wiv2-feedback">
          <div className="wiv2-feedback-title">Dead end — nothing leads on from this node</div>
          <div className="feedback-reason">
            {run.nodes?.find((n) => n.nodeId === run.currentNodeId)?.nodeLabel ?? "A node"}{" "}
            finished, but the template has no outgoing edge for its result, so the run stopped here.
            Clean up to end it; the worktree stays until then, so you can push the branch first.
          </div>
        </div>
      )}
      {failedNode && onRetryFailed && onResumeFailed && (
        <div className="wiv2-feedback">
          <div className="wiv2-feedback-title">
            {outOfMemory ? "Out of memory — retry or resume" : "Node failed — retry or resume"}
          </div>
          {failedNode.error && <div className="feedback-reason">{failedNode.error}</div>}
          <FailedNodeActions
            node={failedNode}
            outOfMemory={outOfMemory}
            onRetry={onRetryFailed}
            onResume={onResumeFailed}
            onStart={() => setErrorText("")}
            onError={setErrorText}
            blocked={blocked}
          />
        </div>
      )}
      {isHalted && (
        <div className="wiv2-feedback">
          <div className="wiv2-feedback-title">
            {throttled && "Provider interrupted — resume when ready"}
            {stepCapped && "Enough AI steps — carry on?"}
            {globalMissing && "Global variables missing — set them, then resume"}
            {!throttled && !stepCapped && !globalMissing && "Halted — steer & resume"}
          </div>
          {stepCapped && (
            <div className="feedback-reason">
              The AI ran {run.aiTraversalCount ?? 0} steps without human input. Resume to let it
              carry on — with guidance if it is heading the wrong way — or abandon the run.
            </div>
          )}
          {globalMissing && (
            <div className="feedback-reason">
              {run.missingGlobalVariables?.length ? (
                <>
                  The next step uses global variables that are missing or empty:{" "}
                  {run.missingGlobalVariables.map((name, i) => (
                    <span key={name}>
                      {i > 0 && ", "}
                      <code>{name}</code>
                    </span>
                  ))}
                  . Set them under{" "}
                  <Link to={ROUTES.GLOBAL_VARIABLES}>Settings → Global variables</Link>, then
                  resume.
                </>
              ) : (
                <>
                  The next step uses global variables that were missing or empty. Set them under{" "}
                  <Link to={ROUTES.GLOBAL_VARIABLES}>Settings → Global variables</Link>, then
                  resume.
                </>
              )}
            </div>
          )}
          {throttled && (
            <div className="feedback-reason">
              <div>{interruption?.error ?? "An AI provider interrupted this run."}</div>
              {interruption?.output && (
                <pre className="wiv2-interruption-output">{interruption.output}</pre>
              )}
            </div>
          )}
          <textarea
            className="feedback-textarea"
            value={steerNote}
            onChange={(e) => setSteerNote(e.target.value)}
            placeholder={
              globalMissing
                ? "Optional guidance — it is added to the run's conversation. Leave blank to just continue…"
                : "Optional guidance for the resumed agent — leave blank to just continue…"
            }
            rows={3}
          />
          <div className="feedback-actions">
            <button
              type="button"
              className="btn btn-sm btn-primary"
              onClick={() => void handleResume()}
              disabled={resuming || blocked}
            >
              {resuming ? "Resuming…" : "Resume"}
            </button>
            {onCleanupDone && (
              <button
                type="button"
                className="btn btn-sm btn-warning"
                onClick={() => void attempt(onCleanupDone, "Failed to clean up.")}
                disabled={blocked}
              >
                Cleanup -&gt; Done
              </button>
            )}
            {onCleanupBacklog && (
              <button
                type="button"
                className="btn btn-sm btn-secondary"
                onClick={() => void attempt(onCleanupBacklog, "Failed to clean up.")}
                disabled={blocked}
              >
                Cleanup -&gt; Backlog
              </button>
            )}
          </div>
        </div>
      )}
    </div>
  );
}
