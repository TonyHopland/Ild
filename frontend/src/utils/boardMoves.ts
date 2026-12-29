import { WorkItemStatus, type WorkItem, type WorkItemMove } from "../types";
import { claimedBy, holderElsewhere } from "./claim";
import { columnOf, TASKBOARD_COLUMNS, type TaskboardColumnKey } from "./taskboardColumns";

/** What the server says about moving the item's card to a column; undefined when it has not said. */
export function moveTo(item: WorkItem, column: WorkItemStatus): WorkItemMove | undefined {
  return item.moves?.find((move) => move.column === column);
}

/** Whether the server has said the card cannot go to this column. */
export function refusesCard(item: WorkItem, column: WorkItemStatus): boolean {
  return columnOf(item.status) !== column && moveTo(item, column)?.allowed === false;
}

export type KeyMove =
  | { column: TaskboardColumnKey; skipped: TaskboardColumnKey[] }
  | { column: null; reason: string };

/**
 * Where an arrow key takes a card: the nearest column in that direction that can take it. Left never
 * queues one, where it could be started again at once, and Right never finishes one that has not started.
 */
export function keyMove(item: WorkItem, direction: "prev" | "next"): KeyMove {
  const holder = holderElsewhere(item);
  if (holder) return { column: null, reason: claimedBy(holder.name) };
  const step = direction === "next" ? 1 : -1;
  const skipped: TaskboardColumnKey[] = [];
  let reason: string | null = null;
  const own = columnOf(item.status);
  const unstarted = own === WorkItemStatus.Backlog || own === WorkItemStatus.WorkQueue;
  const from = TASKBOARD_COLUMNS.findIndex((c) => c.key === own);
  for (let i = from + step; from >= 0 && i >= 0 && i < TASKBOARD_COLUMNS.length; i += step) {
    const column = TASKBOARD_COLUMNS[i].key;
    const left = direction === "prev" && column === WorkItemStatus.WorkQueue;
    const finishes = direction === "next" && unstarted && column === WorkItemStatus.Done;
    if (!left && !finishes && !refusesCard(item, column)) return { column, skipped };
    if (!left) reason ??= moveTo(item, column)?.reason ?? null;
    skipped.push(column);
  }
  const side = direction === "next" ? "right" : "left";
  return { column: null, reason: reason ?? `There is no column to the ${side}.` };
}
