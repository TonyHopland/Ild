import { useState, type ReactNode } from "react";
import type { LoopRunNode } from "../../types";
import { RUN_MEMORY_LIMIT_SETTING } from "../../utils/labels";
import NodeActionButtons from "./NodeActionButtons";
import { failureMessage } from "./RunDetailSections";

/**
 * Retry or resume the node a run is parked on after it failed, with an optional
 * note for the agent: shared by the Action tab's card and the Runs tab.
 */
export default function FailedNodeActions({
  node,
  outOfMemory,
  onRetry,
  onResume,
  onStart,
  onError,
  blocked,
  note: kept,
  children,
}: {
  node: Pick<LoopRunNode, "canResume" | "resumeUnavailableReason">;
  /** The node was killed for exceeding its memory limit, which trying again is likely to repeat. */
  outOfMemory: boolean;
  onRetry: (note: string) => void | Promise<unknown>;
  onResume: (note: string) => void | Promise<unknown>;
  onStart: () => void;
  onError: (message: string) => void;
  blocked: boolean;
  /**
   * The note, where it is kept outside this view; whoever keeps it also clears it once it has been
   * sent. Without it the note lasts as long as this view.
   */
  note?: { value: string; onChange: (value: string) => void; sending: boolean };
  /** Other ways on, shown in the same row of buttons. */
  children?: ReactNode;
}) {
  const [own, setOwn] = useState("");
  const note = kept?.value ?? own;
  const memoryWarning = ` The same work is likely to run out of memory again unless the memory limit (${RUN_MEMORY_LIMIT_SETTING}) is raised or the node does less at once.`;
  const noteAdded = "anything you typed above is added after its prompt";
  const cannotResume =
    node.canResume === false
      ? `This node cannot be resumed${node.resumeUnavailableReason ? `: ${node.resumeUnavailableReason}` : ""}`
      : null;
  const saying = (act: (note: string) => void | Promise<unknown>, failure: string) => {
    return async (typed: string) => {
      try {
        await act(typed);
      } catch (error) {
        throw new Error(failureMessage(error, failure));
      }
    };
  };

  return (
    <>
      {cannotResume && <div className="feedback-reason">{cannotResume}. Retry starts it over.</div>}
      <textarea
        className="feedback-textarea"
        value={note}
        onChange={(e) => (kept?.onChange ?? setOwn)(e.target.value)}
        readOnly={kept?.sending}
        placeholder="Optional note for the agent — leave blank to add nothing…"
        rows={3}
      />
      <div className="feedback-actions">
        <NodeActionButtons
          first={{
            label: "Retry node",
            title: "Start this node again from scratch",
            confirmLabel: "Confirm retry",
            pendingLabel: "Retrying…",
            groupLabel: "Confirm retry node",
            prompt: outOfMemory
              ? `Retry starts this node again from scratch. The agent is told the previous attempt ran out of memory; ${noteAdded}.${memoryWarning}`
              : `Retry starts this node again from scratch; ${noteAdded}.`,
            tone: "danger",
            act: saying(onRetry, "Failed to retry node."),
          }}
          second={{
            label: "Resume node",
            title: "Continue this node in the same agent session",
            confirmLabel: "Confirm resume",
            pendingLabel: "Resuming…",
            groupLabel: "Confirm resume node",
            prompt: outOfMemory
              ? `Resume continues this node in the same agent session, from its saved session and the run's files as they were left, so finished work is not redone. The agent is told it ran out of memory; anything you typed above is added.${memoryWarning}`
              : "Resume continues this node in the same agent session, from its saved session and the run's files as they were left, so finished work is not redone. Anything you typed above is added.",
            tone: "primary",
            unavailableReason: cannotResume,
            act: saying(onResume, "Failed to resume node."),
          }}
          note={note}
          onStart={onStart}
          onActed={() => setOwn("")}
          onError={onError}
          blocked={blocked}
        />
        {children}
      </div>
    </>
  );
}
