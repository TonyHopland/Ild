import { useState, useEffect, useRef } from "react";
import { useNavigate, useParams, useSearchParams } from "react-router";
import { Repository, WorkItem, WorkItemStatus } from "../../types";
import type { TypedSignalRMessage } from "../../types/signalr";
import { workItemService, repositoryService, loopTemplateService } from "../../services/auth";
import TaskboardColumn from "../../components/TaskboardColumn";
import WorkItemModalV2 from "../../components/workitem-v2/WorkItemModalV2";
import Icon from "../../components/Icon";
import WorkItemFilters from "../../components/WorkItemFilters";
import { useIsMobile } from "../../hooks/useIsMobile";
import { useFoldedColumns } from "../../hooks/useFoldedColumns";
import SetupChecklist from "../../components/SetupChecklist";
import { useSetupStatus } from "../../hooks/useSetupStatus";
import ErrorBanner from "../../components/ErrorBanner";
import { useSharedWorkItemHub } from "../../hooks/useWorkItemHub";
import type { SignalRConnection } from "../../hooks/useSignalR";
import { useSchedulerState } from "../../hooks/useSchedulerState";
import { useChangeRefused } from "../../hooks/useChangeRefused";
import { useLatest } from "../../hooks/useLatest";
import { CLAIM_REFRESH_MS, holderElsewhere } from "../../utils/claim";
import { EMPTY_TASKBOARD_FILTER, type TaskboardFilter } from "../../utils/taskboardFilter";
import {
  findLoadedItem,
  TASKBOARD_COLUMNS,
  waitingElsewhereIn,
  type ApplyOptions,
  type TaskboardColumnKey,
} from "../../utils/taskboardColumns";
import { useTaskboardColumns } from "./useTaskboardColumns";
import { useBoardMoves } from "./useBoardMoves";
import { keyMove } from "../../utils/boardMoves";
import { workItemStatusLabel } from "../../utils/labels";
import { repositoryName } from "../../utils/repositoryName";
import "./Taskboard.css";

const SEARCH_DEBOUNCE_MS = 300;
/** How long the board's first read waits for the live updates to connect. */
const CONNECT_WAIT_MS = 1000;

/**
 * Whether the board may be read: once the hub is connected, so nothing changes
 * unheard between the read and the join, or once there is no use waiting for it.
 */
function useReadyToRead(connectionState: SignalRConnection["connectionState"]): boolean {
  const [waited, setWaited] = useState(false);
  useEffect(() => {
    const timer = setTimeout(() => setWaited(true), CONNECT_WAIT_MS);
    return () => clearTimeout(timer);
  }, []);
  const attempted = useRef(false);
  if (connectionState === "connecting") attempted.current = true;
  const ready = useRef(false);
  ready.current ||=
    waited ||
    connectionState === "connected" ||
    connectionState === "reconnecting" ||
    (attempted.current && connectionState === "disconnected");
  return ready.current;
}

export default function Taskboard() {
  const navigate = useNavigate();
  // The id in the URL is the source of truth for which item's detail dialog is
  // open, so a work item can be linked to directly (e.g. /taskboard/<id>).
  const { workItemId: openWorkItemId } = useParams<{ workItemId?: string }>();
  const [searchParams] = useSearchParams();
  const [createModalOpen, setCreateModalOpen] = useState(false);
  const [editingItem, setEditingItem] = useState<WorkItem | null>(null);
  const [errorText, setErrorText] = useState("");
  const [repositories, setRepositories] = useState<Repository[]>([]);
  const [repositoriesLoaded, setRepositoriesLoaded] = useState(false);
  const [loopTemplateNames, setLoopTemplateNames] = useState<string[]>([]);
  const [tagOptions, setTagOptions] = useState<string[]>([]);
  const tagsRefreshRef = useRef({ inFlight: false, dirty: false });
  const [filter, setFilter] = useState<TaskboardFilter>(EMPTY_TASKBOARD_FILTER);
  // A phone shows one column at a time, picked above the board; it opens on
  // Waiting for you, the column a person looks at the board for.
  const isMobile = useIsMobile();
  const [mobileColumn, setMobileColumn] = useState<TaskboardColumnKey>(
    WorkItemStatus.HumanFeedback,
  );
  const foldedColumns = useFoldedColumns();
  const pickerRef = useRef<HTMLDivElement>(null);
  // Search reaches the server once typing pauses; the repository and tags at once.
  const [appliedSearch, setAppliedSearch] = useState(filter.search);
  const { on, off, connectionState } = useSharedWorkItemHub();
  const readyToRead = useReadyToRead(connectionState);
  const {
    columns,
    counted,
    isInitialLoading,
    reloadAll,
    loadMore,
    applyItem,
    removeItem,
    findItem,
    requestCountsRefresh,
  } = useTaskboardColumns({ ...filter, search: appliedSearch }, setErrorText, readyToRead);
  // Only a pause the server has reported shows on the cards and in the dialog.
  const { running: schedulerRunning, serverProblem } = useSchedulerState();
  const { status: setupStatus, refresh: refreshSetup } = useSetupStatus();
  const schedulerPaused = schedulerRunning === null ? undefined : !schedulerRunning;
  // Highest getById request ordinal issued per work item. A newly created item
  // receives a burst of hub events (create → claim → run-progressed → human),
  // each firing a getById; an early fetch the server answered with an older
  // status can resolve *after* a later one and clobber the fresher state. We
  // apply a fetch's result only when it is still the latest request for that
  // item, so a late, stale response is dropped instead of reverting the card.
  const syncSeqRef = useRef<Map<string, number>>(new Map());
  // Items whose latest getById is still out. A copy this client reads back after
  // changing the item may postdate that read, so the read is started again
  // rather than let land on top of it.
  const syncInFlightRef = useRef(new Set<string>());
  // Items announced as created, edited or moved whose fresh copy has not landed
  // yet. Only those can change the totals or the tags in use, and the mark
  // outlives any fetch a later run or preview event supersedes, so both are
  // still reconciled.
  const itemChangedRef = useRef(new Set<string>());
  // The hub state the board was last read or seen under; null until first read.
  const readUnderRef = useRef<string | null>(null);

  useEffect(() => {
    void repositoryService
      .getEvery()
      .then((repos) => {
        setRepositories(repos);
        setRepositoriesLoaded(true);
      })
      .catch(() => {});
    void loopTemplateService
      .getEvery()
      .then((templates) => setLoopTemplateNames(templates.map((t) => t.name)))
      .catch(() => {});
  }, []);

  useEffect(() => {
    const timer = setTimeout(() => setAppliedSearch(filter.search), SEARCH_DEBOUNCE_MS);
    return () => clearTimeout(timer);
  }, [filter.search]);

  const syncWorkItem = (workItemId: string, { itemChanged }: { itemChanged: boolean }) => {
    if (itemChanged) itemChangedRef.current.add(workItemId);
    const seq = (syncSeqRef.current.get(workItemId) ?? 0) + 1;
    syncSeqRef.current.set(workItemId, seq);
    syncInFlightRef.current.add(workItemId);
    const isLatest = () => syncSeqRef.current.get(workItemId) === seq;
    void workItemService
      .getById(workItemId)
      .then((wi) => {
        // Drop a response that a newer request has already superseded — the
        // later request reflects a fresher server state, so honoring this one
        // would revert the card to a stale status.
        if (!isLatest()) return;
        syncInFlightRef.current.delete(workItemId);
        if (itemChangedRef.current.delete(workItemId)) showLiveItem(wi, { countAsNew: false });
        else refreshShownItem(wi);
      })
      .catch(() => {
        if (isLatest()) syncInFlightRef.current.delete(workItemId);
      });
  };

  // Supersedes any fetch still out for an item, so a late response cannot put it back.
  const cancelSync = (workItemId: string) => {
    syncSeqRef.current.set(workItemId, (syncSeqRef.current.get(workItemId) ?? 0) + 1);
    syncInFlightRef.current.delete(workItemId);
    itemChangedRef.current.delete(workItemId);
  };

  // The hub handlers below are bound once, so they read the open item through this.
  const openWorkItemIdRef = useRef(openWorkItemId);
  openWorkItemIdRef.current = openWorkItemId;

  useEffect(() => {
    const delayedTimers: number[] = [];

    const onHumanFeedback = async (message: TypedSignalRMessage<"HumanFeedbackRequired">) => {
      const { workItemId, reason } = message.payload;
      const loaded = findItem(workItemId);
      if (loaded) {
        applyItem(
          {
            ...loaded,
            status: WorkItemStatus.HumanFeedback,
            humanFeedbackReason: reason,
            moves: undefined,
          },
          { countAsNew: false },
        );
      }
      syncWorkItem(workItemId, { itemChanged: true });
      delayedTimers.push(setTimeout(() => syncWorkItem(workItemId, { itemChanged: false }), 500));
    };

    const onWorkItemStateChanged = async (message: TypedSignalRMessage<"WorkItemStateChanged">) => {
      const { workItemId, newStatus } = message.payload;
      // Optimistically reflect the new status on a card already on the board; an
      // item we have not seen yet is placed by the syncWorkItem fetch below. Both
      // the optimistic write and the fetch are reconciled by that fetch, so the
      // status never lingers behind the event.
      const loaded = findItem(workItemId);
      if (loaded) {
        applyItem({ ...loaded, status: newStatus, moves: undefined }, { countAsNew: false });
      }
      syncWorkItem(workItemId, { itemChanged: true });
      delayedTimers.push(setTimeout(() => syncWorkItem(workItemId, { itemChanged: false }), 500));
    };

    const onPreviewStateChanged = (message: TypedSignalRMessage<"PreviewStateChanged">) => {
      syncWorkItem(message.payload.workItemId, { itemChanged: false });
    };

    // When a running item advances to a new node, re-sync it so its card shows
    // the current step. Node transitions don't change the work item's status, so
    // this is the only signal that keeps a running card's step fresh. A poll that
    // moved a parked item's PR badges re-syncs it the same way.
    const resyncCard = (
      message: TypedSignalRMessage<"WorkItemRunProgressed" | "WorkItemPrStatusChanged">,
    ) => {
      syncWorkItem(message.payload.workItemId, { itemChanged: false });
    };

    // A renumber changed every item's order value at once, keeping the order:
    // re-read the columns as loaded rather than one card at a time.
    const onBoardReordered = () => {
      reloadAll({ windowed: true });
    };

    // A deleted item's card leaves the board. A fetch still out for it must not
    // put the card back, so it is superseded; a detail dialog open on it closes;
    // the neighbours it was linked to are re-read for their new dependency lists.
    const onWorkItemDeleted = (message: TypedSignalRMessage<"WorkItemDeleted">) => {
      const { workItemId, affectedIds } = message.payload;
      cancelSync(workItemId);
      handleDeleted(workItemId);
      if (openWorkItemIdRef.current === workItemId) void navigate("/taskboard", { replace: true });
      for (const id of affectedIds) {
        if (findItem(id)) syncWorkItem(id, { itemChanged: false });
      }
    };

    // A request of any kind made or decided changes the item's pending count, and its fields when an edit is approved.
    const onRequestChanged = (
      message: TypedSignalRMessage<"RequestCreated"> | TypedSignalRMessage<"RequestDecided">,
    ) => {
      const { workItemId } = message.payload;
      if (workItemId) syncWorkItem(workItemId, { itemChanged: false });
    };

    on("HumanFeedbackRequired", onHumanFeedback);
    on("WorkItemStateChanged", onWorkItemStateChanged);
    on("PreviewStateChanged", onPreviewStateChanged);
    on("WorkItemRunProgressed", resyncCard);
    on("WorkItemPrStatusChanged", resyncCard);
    on("WorkItemBoardReordered", onBoardReordered);
    on("WorkItemDeleted", onWorkItemDeleted);
    on("RequestCreated", onRequestChanged);
    on("RequestDecided", onRequestChanged);

    return () => {
      off("HumanFeedbackRequired", onHumanFeedback);
      off("WorkItemStateChanged", onWorkItemStateChanged);
      off("PreviewStateChanged", onPreviewStateChanged);
      off("WorkItemRunProgressed", resyncCard);
      off("WorkItemPrStatusChanged", resyncCard);
      off("WorkItemBoardReordered", onBoardReordered);
      off("WorkItemDeleted", onWorkItemDeleted);
      off("RequestCreated", onRequestChanged);
      off("RequestDecided", onRequestChanged);
      for (const t of delayedTimers) clearTimeout(t);
    };
  }, [on, off]);

  // The work-item hub replays nothing on (re)subscribe, so whatever happened
  // while it was not connected is lost: every connection reloads what each column
  // shows, unless the first read already ran under it. The item open in the
  // dialog is re-read too, since it may not be on any column, and so are the tags.
  useEffect(() => {
    if (!readyToRead) return;
    const readUnder = readUnderRef.current;
    readUnderRef.current = connectionState;
    if (readUnder === connectionState) return;
    if (readUnder === null) {
      requestTagsRefresh();
      return;
    }
    if (connectionState !== "connected") return;
    reloadAll({ windowed: true });
    if (openWorkItemId) syncWorkItem(openWorkItemId, { itemChanged: false });
    requestTagsRefresh();
  }, [connectionState, readyToRead]);

  // The change that was refused left the item as it was; how it stands now is read again.
  useChangeRefused(({ workItemId }) => {
    for (const id of new Set([workItemId, openWorkItemId]))
      if (id) syncWorkItem(id, { itemChanged: true });
  });

  // How long ago another ILD was heard from is not announced, so while the board shows one of its items it reads again.
  const showsOtherIlds =
    (editingItem !== null && holderElsewhere(editingItem) !== null) ||
    TASKBOARD_COLUMNS.some(({ key }) => columns[key].items.some(holderElsewhere));
  const rereadClaims = useLatest(() => {
    reloadAll({ windowed: true });
    if (openWorkItemId) syncWorkItem(openWorkItemId, { itemChanged: false });
  });
  useEffect(() => {
    if (!showsOtherIlds) return;
    const timer = setInterval(() => rereadClaims.current(), CLAIM_REFRESH_MS);
    return () => clearInterval(timer);
  }, [showsOtherIlds, rereadClaims]);

  // Keep the open detail item in sync with the id in the URL. Resolving from
  // the loaded board keeps the dialog's data fresh; a direct link to an item
  // not on the board is fetched on demand and shown in the dialog only — it
  // joins no column, where it could sit out of order — and a stale/invalid id
  // bounces back to the bare taskboard so the URL always matches what is open.
  const boardItem = openWorkItemId ? findLoadedItem(columns, openWorkItemId) : undefined;
  const editingItemId = editingItem?.id;
  useEffect(() => {
    if (!openWorkItemId) {
      setEditingItem(null);
      return;
    }
    if (boardItem) {
      setEditingItem(boardItem);
      return;
    }
    // Already open — fetched directly, or its card has since left the loaded
    // columns; live updates keep it fresh.
    if (editingItemId === openWorkItemId) return;
    if (isInitialLoading) return;
    let cancelled = false;
    void workItemService
      .getById(openWorkItemId)
      .then((wi) => {
        if (!cancelled) setEditingItem(wi);
      })
      .catch(() => {
        if (!cancelled) void navigate("/taskboard", { replace: true });
      });
    return () => {
      cancelled = true;
    };
  }, [openWorkItemId, boardItem, editingItemId, isInitialLoading, navigate]);

  // The tags in use, re-read from the server after every change that may add or
  // drop one: at most one read in flight, and one more if asked meanwhile, so
  // the last answer always postdates the last change.
  const requestTagsRefresh = () => {
    const refresh = tagsRefreshRef.current;
    if (refresh.inFlight) {
      refresh.dirty = true;
      return;
    }
    refresh.inFlight = true;
    void workItemService
      .getTags()
      .then(setTagOptions)
      .catch(() => {
        // Keep the chips already shown if the fetch fails.
      })
      .finally(() => {
        refresh.inFlight = false;
        if (refresh.dirty) {
          refresh.dirty = false;
          requestTagsRefresh();
        }
      });
  };

  // A created, edited or moved item: placed on the board, counted, its tags
  // reconciled with the chips, and refreshed in the dialog when it is the one open.
  const showLiveItem = (wi: WorkItem, options: ApplyOptions) => {
    applyItem(wi, options);
    requestCountsRefresh();
    requestTagsRefresh();
    setEditingItem((open) => (open?.id === wi.id ? wi : open));
  };

  // A fresh copy of an item nothing announced as changed (a run step, a preview,
  // edit proposals): it updates the card and the dialog showing it, and no more.
  const refreshShownItem = (wi: WorkItem) => {
    if (findItem(wi.id)) applyItem(wi, { countAsNew: false });
    setEditingItem((open) => (open?.id === wi.id ? wi : open));
  };

  // A copy read back after this client changed the item: an answer, an edit, a
  // move, a drop or a creation.
  const showReadBack = (wi: WorkItem, options: ApplyOptions) => {
    showLiveItem(wi, options);
    if (syncInFlightRef.current.has(wi.id)) syncWorkItem(wi.id, { itemChanged: false });
  };

  const handleWorkItemUpdate = (updated: WorkItem) => {
    showReadBack(updated, { countAsNew: false });
  };

  const handleWorkItemPlaced = (placed: WorkItem, placedAfter: string | undefined) => {
    showReadBack(placed, { countAsNew: false, placedAfter });
  };

  const handleCreated = (created: WorkItem) => {
    showReadBack(created, { countAsNew: true });
    if (setupStatus?.showChecklist !== false) void refreshSetup();
  };

  const openCreateModal = () => {
    setCreateModalOpen(true);
  };

  const handleCardClick = (wi: WorkItem) => {
    void navigate(`/taskboard/${wi.id}`);
  };

  const handleDeleted = (id: string) => {
    removeItem(id);
    requestCountsRefresh();
    requestTagsRefresh();
  };

  const [announcement, setAnnouncement] = useState("");

  const { move: moveCard, dialog: moveDialog } = useBoardMoves({
    findItem,
    onMoved: (moved, placedAfter, spot) =>
      spot ? handleWorkItemPlaced(moved, placedAfter) : handleWorkItemUpdate(moved),
    onError: setErrorText,
    onRefused: (id) => syncWorkItem(id, { itemChanged: true }),
  });

  // The card being dragged, so that each column can say whether it takes it. Looked up as it stands now.
  const [draggedId, setDraggedId] = useState<string | null>(null);
  const draggedItem = draggedId ? (findLoadedItem(columns, draggedId) ?? null) : null;
  useEffect(() => {
    if (!draggedId) return;
    // As in a column, a mousemove says that a drag whose card was removed is over.
    const ends = ["dragend", "drop", "mousemove"];
    const clear = () => setDraggedId(null);
    for (const end of ends) window.addEventListener(end, clear);
    return () => {
      for (const end of ends) window.removeEventListener(end, clear);
    };
  }, [draggedId]);

  // A card moved by key keeps the focus. A folded column it lands in opens until
  // the focus leaves it, without changing the user's choice.
  const [openedColumn, setOpenedColumn] = useState<TaskboardColumnKey | null>(null);
  // State, so that the effect runs once the move has been rendered.
  const [focusDue, setFocusDue] = useState<{ id: string } | null>(null);
  useEffect(() => {
    // Focus the person has put somewhere since stays there, and a card not shown by now is let go.
    if (!focusDue || document.activeElement !== document.body) return;
    document
      .querySelector<HTMLElement>(`[data-work-item-id="${CSS.escape(focusDue.id)}"]`)
      ?.focus();
  }, [focusDue]);
  useEffect(() => {
    if (!openedColumn) return;
    const leave = (e: FocusEvent) => {
      const target = e.target as Element;
      if (target.closest("[data-move-dialog]")) return;
      if (target.closest("[data-status]")?.getAttribute("data-status") !== openedColumn) {
        setOpenedColumn(null);
      }
    };
    document.addEventListener("focusin", leave);
    return () => document.removeEventListener("focusin", leave);
  }, [openedColumn]);

  const handleMoveWorkItem = async (workItem: WorkItem, direction: "prev" | "next") => {
    const next = keyMove(workItem, direction);
    if (next.column === null) {
      setAnnouncement(`${workItem.title} stays. ${next.reason}`);
      return;
    }
    const moved = await moveCard({ id: workItem.id, column: next.column, byKey: true });
    // Also when nothing moved: a cancelled question left the focus on a button that is gone.
    setFocusDue({ id: workItem.id });
    if (!moved) return;
    setOpenedColumn(next.column);
    if (isMobile) setMobileColumn(next.column);
    const skipped = next.skipped.map(workItemStatusLabel).join(" and ");
    setAnnouncement(
      `${workItem.title} moved to ${workItemStatusLabel(next.column)}${skipped && `, skipping ${skipped}`}`,
    );
  };

  // Centres the picked column's tab. The picker first renders once both the
  // board and the folds have loaded, so each of those re-runs it too.
  useEffect(() => {
    pickerRef.current
      ?.querySelector<HTMLElement>('[aria-selected="true"]')
      ?.scrollIntoView?.({ inline: "center", block: "nearest" });
  }, [mobileColumn, isMobile, isInitialLoading, foldedColumns.loaded]);

  const repositoryNameOf = (id: string) => repositoryName(id, repositories, repositoriesLoaded);
  const repositoryDefaultsOf = (id: string) =>
    repositories.find((r) => r.id === id)?.defaultWorkItemPermissions;
  // The folds wait for the user's preferences too, so no column opens only to fold again.
  if (isInitialLoading || !foldedColumns.loaded) {
    return (
      <div className="page-container">
        <p>Loading taskboard...</p>
      </div>
    );
  }

  return (
    <div className="page-container taskboard-page">
      <ErrorBanner message={errorText} onDismiss={() => setErrorText("")} />
      {serverProblem && (
        <p className="taskboard-problem" role="alert">
          Nothing new starts here. {serverProblem}
        </p>
      )}
      <div className="taskboard-toolbar">
        <WorkItemFilters
          filter={filter}
          onChange={setFilter}
          repositories={repositories}
          tags={tagOptions}
          loopTemplateNames={loopTemplateNames}
        />
        <button
          type="button"
          className={`btn btn-primary taskboard-new${isMobile ? " btn-icon" : ""}`}
          aria-label={isMobile ? "New work item" : undefined}
          onClick={openCreateModal}
        >
          <Icon name="plus" />
          {!isMobile && "New work item"}
        </button>
      </div>
      <div role="status" aria-live="polite" className="taskboard-live-region">
        {announcement}
      </div>
      {isMobile && !setupStatus?.showChecklist && (
        <div className="taskboard-picker" role="tablist" aria-label="Columns" ref={pickerRef}>
          {TASKBOARD_COLUMNS.map(({ key, label }) => {
            const { items, total: all } = columns[key];
            const total = all - waitingElsewhereIn(key, items, counted.waitingElsewhere);
            const picked = key === mobileColumn;
            return (
              <button
                key={key}
                type="button"
                role="tab"
                aria-selected={picked}
                className={`taskboard-picker-tab${
                  key === WorkItemStatus.HumanFeedback && total > 0 ? " is-needs" : ""
                }`}
                onClick={() => setMobileColumn(key)}
              >
                {label}
                <span className="taskboard-picker-count count-badge">{total}</span>
              </button>
            );
          })}
        </div>
      )}
      {setupStatus?.showChecklist ? (
        <SetupChecklist
          status={setupStatus}
          onCreateWorkItem={openCreateModal}
          onChanged={() => void refreshSetup()}
        />
      ) : (
        <div className={`taskboard${isMobile ? " taskboard--one" : ""}`}>
          {TASKBOARD_COLUMNS.filter(({ key }) => !isMobile || key === mobileColumn).map(
            ({ key, label }) => {
              const column = columns[key];
              return (
                <TaskboardColumn
                  key={key}
                  status={key}
                  label={label}
                  workItems={column.items}
                  total={column.total}
                  {...counted}
                  onWorkItemUpdate={handleWorkItemUpdate}
                  onWorkItemPlaced={handleWorkItemPlaced}
                  onWorkItemClick={handleCardClick}
                  onError={(msg) => setErrorText(msg)}
                  onMoveWorkItem={handleMoveWorkItem}
                  onMoveCard={(move) => void moveCard(move)}
                  draggedItem={draggedItem}
                  onCardDragStart={(item) => setDraggedId(item.id)}
                  loopTemplateNames={loopTemplateNames}
                  repositoryName={repositoryNameOf}
                  repositoryDefaults={repositoryDefaultsOf}
                  onLoadMore={() => loadMore(key)}
                  loadingMore={column.loadingMore}
                  alone={isMobile}
                  foldChoice={openedColumn === key ? false : (foldedColumns.choices[key] ?? null)}
                  onFoldChange={(folded) => {
                    setOpenedColumn(null);
                    foldedColumns.setFolded(key, folded);
                  }}
                  schedulerPaused={schedulerPaused}
                />
              );
            },
          )}
        </div>
      )}
      {moveDialog}
      {/* Existing items open in the tabbed detail dialog, keyed by the URL so the
          link matches the open item; a new item opens the same dialog with no
          work item, which renders its creation form. */}
      {editingItem && (
        // Keyed by the item, so opening another one builds a new dialog rather
        // than swapping the item under the old one. Everything the dialog holds
        // — staged files, a request still in flight, the errors it would report
        // — belongs to the item it was opened for, and this is what ends it with
        // that item rather than leaving it to be carried into the next.
        <WorkItemModalV2
          key={editingItem.id}
          workItem={editingItem}
          onClose={() => void navigate("/taskboard")}
          onSave={handleWorkItemUpdate}
          onDelete={handleDeleted}
          revealGlobalProposalId={searchParams.get("globalRequest")}
          requestedTab={searchParams.get("tab")}
          schedulerPaused={schedulerPaused}
        />
      )}
      {createModalOpen && (
        <WorkItemModalV2
          key="new-work-item"
          workItem={null}
          onClose={() => setCreateModalOpen(false)}
          onSave={handleCreated}
          onDelete={handleDeleted}
        />
      )}
    </div>
  );
}
