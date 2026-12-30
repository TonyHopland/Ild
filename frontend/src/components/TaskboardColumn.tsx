import { useEffect, useId, useState } from "react";
import { WorkItem, WorkItemPermissions, WorkItemStatus } from "../types";
import { columnOf, waitingElsewhereIn, type TaskboardColumnKey } from "../utils/taskboardColumns";
import { workItemService } from "../services/auth";
import type { CardMove } from "../pages/Taskboard/useBoardMoves";
import { refusesCard } from "../utils/boardMoves";
import WorkItemCard, { WORK_ITEM_DRAG_TYPE } from "./WorkItemCard";
import { errorMessage } from "../utils/errorMessage";
import { itemRepositoryName } from "../utils/repositoryName";
import { startBlockOf } from "../utils/labels";
import Icon from "./Icon";
import "./TaskboardColumn.css";

/** What an empty column says: what lands there and how, once it is opened. */
const EMPTY_HINT: Record<TaskboardColumnKey, string> = {
  [WorkItemStatus.Backlog]: "New work items land here.",
  [WorkItemStatus.WorkQueue]: "Move a backlog item here to queue it.",
  [WorkItemStatus.Running]: "Ready items start here while the scheduler is running.",
  [WorkItemStatus.HumanFeedback]: "Runs that stop for a decision show up here.",
  [WorkItemStatus.WaitingForIld]: "Items wait here while ILD finishes something on its own.",
  [WorkItemStatus.Done]: "Finished items end up here.",
};

/** How the Work queue column's order is read: shown on it whether or not it has cards. */
const QUEUE_ORDER_NOTE =
  "ILD starts the top-most item that can start; a waiting item doesn't hold up the ones below it.";

interface TaskboardColumnProps {
  // The status the column is named by; a card dropped in from another column moves to it.
  status: WorkItemStatus;
  label: string;
  // The column's loaded cards, in server order.
  workItems: WorkItem[];
  // How many items the column holds on the server under the board filter.
  total: number;
  // How many of them this ILD cannot start, or wait for a person on another ILD, as the server
  // counts them; without it, the loaded cards are counted.
  cannotStart?: number;
  waitingElsewhere?: number;
  onWorkItemUpdate: (workItem: WorkItem) => void;
  // A dropped card as read back from the server, with the card it now sits
  // directly after; without it, the card goes to onWorkItemUpdate.
  onWorkItemPlaced?: (workItem: WorkItem, placedAfter: string | undefined) => void;
  onWorkItemClick?: (workItem: WorkItem) => void;
  onError?: (message: string) => void;
  onMoveWorkItem?: (workItem: WorkItem, direction: "prev" | "next") => void;
  // A card dropped in from another column.
  onMoveCard: (move: CardMove) => void;
  // The card being dragged on the board, which says whether this column can take it.
  draggedItem?: WorkItem | null;
  onCardDragStart?: (workItem: WorkItem) => void;
  // Fetches the column's next page; offered while fewer cards are loaded than
  // the total.
  onLoadMore?: () => void;
  loadingMore?: boolean;
  // Loop template names, forwarded to each card so loop tags are highlighted.
  loopTemplateNames?: string[];
  // A repository id in words, so each card can show which repository it is on.
  repositoryName?: (id: string) => string | null;
  // A repository's default permissions, so each card can mark where its item departs from them.
  repositoryDefaults?: (id: string) => WorkItemPermissions | undefined;
  // Shown on its own, as on a phone, where a picker above names the column and
  // counts it: no header, and an empty column says what lands there instead of folding.
  alone?: boolean;
  // Whether the user chose to fold this column (true) or open it (false), or
  // null before they have; the board keeps it among their preferences.
  foldChoice: boolean | null;
  onFoldChange: (folded: boolean) => void;
  // Whether the scheduler is paused, for the cards' waiting reasons; undefined until read.
  schedulerPaused?: boolean;
}

export default function TaskboardColumn({
  status,
  label,
  workItems,
  total,
  cannotStart,
  waitingElsewhere,
  onWorkItemUpdate,
  onWorkItemPlaced,
  onWorkItemClick,
  onError,
  onMoveWorkItem,
  onMoveCard,
  draggedItem,
  onCardDragStart,
  onLoadMore,
  loadingMore = false,
  loopTemplateNames,
  repositoryName,
  repositoryDefaults,
  alone = false,
  foldChoice,
  onFoldChange,
  schedulerPaused,
}: TaskboardColumnProps) {
  const [dragOver, setDragOver] = useState(false);
  const orderNoteId = useId();
  const orderNote = status === WorkItemStatus.WorkQueue ? QUEUE_ORDER_NOTE : null;
  // Where a card dragged over the column would land: before the loaded card at
  // this index, or after the last one at the end.
  const [dropIndex, setDropIndex] = useState<number | null>(null);
  // Any column folds to a strip and opens again from it. Until the user
  // chooses, Done and the empty columns other than Running start folded, so the
  // busy ones get the room. A drag leaves the folds as they are.
  // Empty means no card on screen and none counted: a card a live update just
  // added shows even before the count catches up.
  const empty = total === 0 && workItems.length === 0;
  const foldedByDefault =
    status === WorkItemStatus.Done || (empty && status !== WorkItemStatus.Running);
  const collapsed = (foldChoice ?? foldedByDefault) && !alone;
  const refuses = !!draggedItem && refusesCard(draggedItem, status);
  const dragClass = refuses ? " taskboard-column--refuses" : dragOver ? " drag-over" : "";
  const hasMore = onLoadMore !== undefined && workItems.length < total;
  const elsewhere = waitingElsewhereIn(status, workItems, waitingElsewhere);
  const count = total - elsewhere;
  const needsYou = status === WorkItemStatus.HumanFeedback && !empty && count > 0;
  const loadedBlocked = workItems.filter((item) => startBlockOf(item)).length;
  const blocked = status === WorkItemStatus.WorkQueue ? (cannotStart ?? loadedBlocked) : 0;
  // Of the loaded cards alone, there may be more.
  const more = cannotStart === undefined && workItems.length < total ? "+" : "";
  const note =
    blocked > 0
      ? `${blocked}${more} cannot start here`
      : elsewhere > 0
        ? `${elsewhere} on other ILDs`
        : null;

  // The drop spot is above the first loaded card whose middle is below the
  // pointer, or after the last one; read from the pointer's height alone, so a
  // gap between cards, the padding or the header map to the nearest spot.
  const dropIndexAt = (e: React.DragEvent<HTMLElement>): number => {
    const cards = new Map(
      Array.from(e.currentTarget.querySelectorAll("[data-work-item-id]"), (card) => [
        card.getAttribute("data-work-item-id"),
        card,
      ]),
    );
    const index = workItems.findIndex((wi) => {
      const rect = cards.get(wi.id)?.getBoundingClientRect();
      return rect !== undefined && e.clientY < rect.top + rect.height / 2;
    });
    return index < 0 ? workItems.length : index;
  };

  const clearDrag = () => {
    setDragOver(false);
    setDropIndex(null);
  };

  // Every part of the column takes a card's drag, as a move; cancelling
  // dragenter as well as dragover is what keeps the cursor from showing "not
  // allowed". Anything else, such as a file or a link, is refused here rather
  // than left to the browser, which would open it in the tab when dropped.
  const handleDragOver = (e: React.DragEvent<HTMLElement>) => {
    e.preventDefault();
    if (!e.dataTransfer.types.includes(WORK_ITEM_DRAG_TYPE) || refuses) {
      e.dataTransfer.dropEffect = "none";
      return;
    }
    e.dataTransfer.dropEffect = "move";
    const index = dropIndexAt(e);
    if (!dragOver) setDragOver(true);
    if (index !== dropIndex) setDropIndex(index);
  };

  // dragleave bubbles up from every card and child the pointer leaves, so only
  // a move out of the column clears it. Browsers can leave relatedTarget out,
  // Firefox at times and Chrome on Escape; then the pointer's position says
  // whether it is still inside, and a drag that ended there is cleared below.
  const handleDragLeave = (e: React.DragEvent<HTMLElement>) => {
    const to = e.relatedTarget;
    if (to instanceof Node) {
      if (e.currentTarget.contains(to)) return;
    } else {
      const { left, right, top, bottom } = e.currentTarget.getBoundingClientRect();
      if (e.clientX > left && e.clientX < right && e.clientY > top && e.clientY < bottom) return;
    }
    clearDrag();
  };

  // A drag that ends anywhere, dropped in another column or cancelled with
  // Escape, need not leave this column through dragleave. A dragged card that a
  // live update removes ends its drag where no dragend reaches the window; but
  // browsers send no mouse events during a drag, so the first mousemove after
  // it says the drag is over.
  useEffect(() => {
    if (!dragOver) return;
    const ends = ["dragend", "drop", "mousemove"];
    for (const end of ends) window.addEventListener(end, clearDrag);
    return () => {
      for (const end of ends) window.removeEventListener(end, clearDrag);
    };
  }, [dragOver]);

  const report = (error: unknown, fallback: string) => {
    const msg = errorMessage(error, fallback);
    if (onError) onError(msg);
    else console.error(fallback, error);
  };

  const handleDrop = async (e: React.DragEvent<HTMLElement>) => {
    e.preventDefault();
    const index = dropIndexAt(e);
    clearDrag();

    const workItemId = e.dataTransfer.getData("text/plain");
    if (!workItemId || refuses) return;

    const fromThisColumn = workItems.some((wi) => wi.id === workItemId);
    // A folded column shows no spot to drop at, and an empty one has none to name.
    const others = collapsed ? [] : workItems.filter((wi) => wi.id !== workItemId);
    const position = workItems.slice(0, index).filter((wi) => wi.id !== workItemId).length;
    if (fromThisColumn && (collapsed || workItems[position]?.id === workItemId)) return;

    const aboveId = others[position - 1]?.id;
    const spot = others.length === 0 ? undefined : { aboveId, belowId: others[position]?.id };
    if (!fromThisColumn) {
      onMoveCard({ id: workItemId, column: status, spot });
      return;
    }
    if (!spot) return;
    try {
      const placed = await workItemService.reorder(workItemId, spot);
      if (onWorkItemPlaced) onWorkItemPlaced(placed, aboveId);
      else onWorkItemUpdate(placed);
    } catch (error) {
      report(error, "Failed to reorder work item.");
    }
  };

  if (collapsed) {
    const items = empty ? "empty" : `${count} ${count === 1 ? "item" : "items"}`;
    const summary = note ? `${items}, ${note}` : items;
    return (
      <div
        className={`taskboard-column taskboard-column--collapsed${dragClass}${needsYou ? " taskboard-column--needs" : ""}`}
        data-status={status}
        onDragEnter={handleDragOver}
        onDragOver={handleDragOver}
        onDragLeave={handleDragLeave}
        onDrop={handleDrop}
      >
        <button
          type="button"
          className="taskboard-column-strip"
          aria-expanded={false}
          aria-label={`${label}: ${summary}. Show column`}
          title={`${label}: ${summary}`}
          onClick={() => onFoldChange(false)}
        >
          <span className="taskboard-column-count count-badge">{count}</span>
          <h3 className="taskboard-column-title">{label}</h3>
        </button>
      </div>
    );
  }

  return (
    <div
      className={`taskboard-column${dragClass}${needsYou ? " taskboard-column--needs" : ""}${alone ? " taskboard-column--alone" : ""}`}
      data-status={status}
      onDragEnter={handleDragOver}
      onDragOver={handleDragOver}
      onDragLeave={handleDragLeave}
      onDrop={handleDrop}
    >
      {!alone && (
        <div className="taskboard-column-header">
          <div className="taskboard-column-heading">
            <h3 className="taskboard-column-title">{label}</h3>
            {orderNote && (
              <span
                className="taskboard-column-info"
                role="img"
                tabIndex={0}
                aria-label={`How ILD picks from ${label}`}
                aria-describedby={orderNoteId}
                title={orderNote}
              >
                <Icon name="info" size={14} />
                <span id={orderNoteId} className="taskboard-column-tooltip">
                  {orderNote}
                </span>
              </span>
            )}
          </div>
          <div className="taskboard-column-header-end">
            <span className="taskboard-column-count count-badge">{count}</span>
            <button
              type="button"
              className="taskboard-column-fold"
              aria-label={`Fold ${label}`}
              title="Fold column"
              onClick={() => onFoldChange(true)}
            >
              <Icon name="back" size={14} />
            </button>
          </div>
          {note && <p className="taskboard-column-blocked">{note}</p>}
        </div>
      )}
      <div className="taskboard-column-body">
        {alone && note && <p className="taskboard-column-blocked">{note}</p>}
        {alone && orderNote && (
          <p className="taskboard-column-note">
            <Icon name="info" size={14} />
            {orderNote}
          </p>
        )}
        {empty && <p className="taskboard-column-empty">{EMPTY_HINT[columnOf(status)]}</p>}
        {workItems.map((item, i) => (
          <WorkItemCard
            key={item.id}
            workItem={item}
            dropEdge={
              dropIndex === i
                ? "above"
                : dropIndex === workItems.length && i === workItems.length - 1
                  ? "below"
                  : undefined
            }
            onClick={onWorkItemClick}
            onMove={onMoveWorkItem}
            onDragStart={onCardDragStart}
            loopTemplateNames={loopTemplateNames}
            repositoryName={itemRepositoryName(item, (id) => repositoryName?.(id)) ?? undefined}
            defaultPermissions={
              item.repositoryId ? repositoryDefaults?.(item.repositoryId) : undefined
            }
            schedulerPaused={schedulerPaused}
          />
        ))}
        {hasMore && (
          <button
            type="button"
            className="btn btn-secondary btn-sm taskboard-column-load-more"
            onClick={onLoadMore}
            disabled={loadingMore}
          >
            Load more
          </button>
        )}
      </div>
    </div>
  );
}
