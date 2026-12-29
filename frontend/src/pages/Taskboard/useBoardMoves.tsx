import { useRef, useState } from "react";
import ConfirmModal from "../../components/ConfirmModal";
import { workItemService, type MoveConfirmation } from "../../services/auth";
import { WorkItemStatus, type ApiError, type WorkItem, type WorkItemMove } from "../../types";
import { moveTo } from "../../utils/boardMoves";
import { errorMessage } from "../../utils/errorMessage";
import { workItemStatusLabel } from "../../utils/labels";

/** The cards a dropped one lands between. */
export interface DropSpot {
  aboveId?: string;
  belowId?: string;
}

export interface CardMove {
  id: string;
  column: WorkItemStatus;
  /** Where in the column it was dropped; without one it is only moved. */
  spot?: DropSpot;
  /** A key press is easily made by mistake, so one that starts a run asks first. */
  byKey?: boolean;
}

interface Question {
  title: string;
  message: string;
  notes?: string[];
  confirmText: string;
  danger: boolean;
}

interface BoardMovesOptions {
  findItem: (id: string) => WorkItem | undefined;
  onMoved: (item: WorkItem, placedAfter: string | undefined, spot: boolean) => void;
  onError: (message: string) => void;
  /** The server refused the move, so the item may stand elsewhere than the board shows. */
  onRefused: (id: string) => void;
}

const START_ANYWAY = "Start anyway (ignore repository limit)";

function questionFor(
  move: Pick<WorkItemMove, "column" | "confirm" | "reason">,
  title: string,
): Question {
  if (move.confirm === "endsRun") {
    const column = workItemStatusLabel(move.column);
    return {
      title: "Abandon the active run?",
      message: `Moving "${title}" to ${column} abandons its active run.`,
      notes: [
        "Unless the run is pinned, its worktree, local branch and AI session data are removed.",
      ],
      confirmText: `Clean up → ${column}`,
      danger: true,
    };
  }
  return {
    title: START_ANYWAY,
    message: move.reason ?? "The repository has reached its parallelism limit.",
    confirmText: START_ANYWAY,
    danger: false,
  };
}

/**
 * Moving a card to another column, by drop and by key alike: asks first where the server says so,
 * and asks again when what was agreed to is no longer what the move would do.
 */
export function useBoardMoves({ findItem, onMoved, onError, onRefused }: BoardMovesOptions) {
  // Moves of different cards overlap, so a question waits until the one before it is answered.
  const [questions, setQuestions] = useState<
    (Question & { key: number; answer: (yes: boolean) => void })[]
  >([]);
  const asked = questions[0];
  const lastKey = useRef(0);

  const ask = (question: Question) =>
    new Promise<boolean>((resolve) => {
      const waiting = {
        ...question,
        key: ++lastKey.current,
        answer: (yes: boolean) => {
          setQuestions((open) => open.slice(1));
          resolve(yes);
        },
      };
      setQuestions((open) => [...open, waiting]);
    });

  const send = async (
    { id, column, spot }: CardMove,
    confirmation: MoveConfirmation | undefined,
  ) => {
    if (spot) {
      return workItemService.reorder(id, { ...spot, targetStatus: column, ...confirmation });
    }
    return confirmation
      ? workItemService.moveTo(id, column, confirmation)
      : workItemService.moveTo(id, column);
  };

  const moving = useRef(new Set<string>());

  /** Resolves to whether the card was moved. A card already on its way is left to get there. */
  const move = async (wanted: CardMove): Promise<boolean> => {
    if (moving.current.has(wanted.id)) return false;
    moving.current.add(wanted.id);
    try {
      return await askAndSend(wanted);
    } finally {
      moving.current.delete(wanted.id);
    }
  };

  const askAndSend = async (wanted: CardMove): Promise<boolean> => {
    const item = findItem(wanted.id);
    const known = item && moveTo(item, wanted.column);
    const title = item?.title ?? `#${wanted.id}`;
    let confirmation: MoveConfirmation | undefined;
    let needed: Pick<WorkItemMove, "column" | "confirm" | "reason" | "runId"> | undefined =
      known?.confirm ? known : undefined;

    if (!needed && wanted.byKey && wanted.column === WorkItemStatus.Running) {
      const start = await ask({
        title: "Start now?",
        message: `Moving "${title}" to Running starts it now.`,
        confirmText: "Start now",
        danger: false,
      });
      if (!start) return false;
    }

    for (;;) {
      if (needed) {
        if (!(await ask(questionFor(needed, title)))) return false;
        confirmation =
          needed.confirm === "endsRun"
            ? { ...confirmation, confirmRunId: needed.runId ?? undefined }
            : { ...confirmation, confirmRepositoryLimit: true };
      }
      try {
        const moved = await send(wanted, confirmation);
        onMoved(moved, wanted.spot?.aboveId, wanted.spot !== undefined);
        return true;
      } catch (error) {
        const refusal = error as Partial<ApiError>;
        const details = refusal.details as Partial<WorkItemMove> | undefined;
        if (refusal.status === 409 && details?.confirm) {
          needed = {
            column: wanted.column,
            confirm: details.confirm,
            runId: details.runId,
            reason: (refusal.details as { error?: string }).error,
          };
          continue;
        }
        onError(errorMessage(error, "Failed to move work item."));
        onRefused(wanted.id);
        return false;
      }
    }
  };

  const dialog = (
    <div data-move-dialog="">
      <ConfirmModal
        key={asked?.key}
        isOpen={asked !== undefined}
        title={asked?.title ?? ""}
        message={asked?.message ?? ""}
        notes={asked?.notes}
        confirmText={asked?.confirmText}
        danger={asked?.danger}
        focusCancel
        onConfirm={() => asked?.answer(true)}
        onCancel={() => asked?.answer(false)}
      />
    </div>
  );

  return { move, dialog };
}
