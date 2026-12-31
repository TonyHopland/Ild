import { memo, useEffect, useRef, useState, type ReactNode } from "react";
import { AiRequest, RunConversationMessage, TurnVariableChange, WorkItem } from "../../types";
import { useRequests } from "../../hooks/useRequests";
import { workItemService } from "../../services/auth";
import JumpToBottomButton from "../JumpToBottomButton";
import RelativeTime from "../RelativeTime";
import RequestCard from "../RequestCard";
import { placeActionRequests } from "../requestPlacement";
import { sameData } from "../../utils/sameData";
import { formatRelativeTime } from "../../utils/relativeTime";
import MarkdownRenderer from "../MarkdownRenderer";
import LiveStream from "../NodeTimeline/LiveStream";
import BackgroundTasks from "../NodeTimeline/BackgroundTasks";
import ConfirmRepository from "./ConfirmRepository";
import HaltSteerControls from "./HaltSteerControls";
import { CheckRunCard, runProgress, useRunChecks } from "./RunChecks";
import Icon from "../Icon";
import {
  OPEN_PR_AWAITING_APPROVAL,
  asksForManualMerge,
  asksWhichRepository,
  providerMayStillMerge,
  waitsToMerge,
} from "./offers";
import { MergeConfirm } from "../FeedbackActions";
import { DEFAULT_WORK_ITEM_PERMISSIONS, permissionStateLabel } from "../../utils/permissions";
import { FeedbackBanner, PrView, QueuedPrWrites, feedbackFor } from "./panels";
import { ClippedText } from "../ClippedText";
import { holderElsewhere, lapseOf, runElsewhere } from "../../utils/claim";
import { notDelivered } from "./answerDrafts";
import { variablesSetByTurn } from "./turnVariables";
import { useFollowBottom } from "../../hooks/useFollowBottom";
import { useRunView } from "./useRunView";
import type { WorkItemDetail } from "./useWorkItemDetail";

type Side = "ai" | "human";

/** A Merge button that asks whether to delete the branch before it merges. */
function ManualMerge({ onMerge }: { onMerge: (deleteBranch: boolean) => void }) {
  const [confirming, setConfirming] = useState(false);
  return (
    <>
      <div className="feedback-actions">
        <button
          type="button"
          className="btn btn-sm btn-primary"
          onClick={() => setConfirming(true)}
        >
          Merge
        </button>
      </div>
      {confirming && (
        <MergeConfirm
          onMerge={(deleteBranch) => {
            setConfirming(false);
            onMerge(deleteBranch);
          }}
          onCancel={() => setConfirming(false)}
        />
      )}
    </>
  );
}

function Bubble({
  side,
  author,
  timestamp,
  ago,
  live,
  footer,
  children,
}: {
  side: Side;
  author?: string;
  timestamp?: string;
  ago?: string;
  live?: boolean;
  footer?: ReactNode;
  children: ReactNode;
}) {
  return (
    <div className={`wiv2-bubble-row wiv2-bubble-row-${side}`}>
      <div className="wiv2-bubble-meta">
        {author && <strong>{author}</strong>}
        {live && <span className="wiv2-bubble-live">● live</span>}
        {timestamp && <RelativeTime at={timestamp} text={ago} />}
      </div>
      <div className={`wiv2-bubble wiv2-bubble-${side}`}>
        <div className="wiv2-bubble-body">{children}</div>
        {footer}
      </div>
    </div>
  );
}

/** Something that happened to the run (it started, waited, ended), rather than a turn in the dialogue. */
function RunEvent({
  name,
  text,
  timestamp,
  ago,
}: {
  name: string;
  text: string;
  timestamp: string;
  ago: string;
}) {
  return (
    <div className="wiv2-run-event">
      <strong>{name}</strong>
      <RelativeTime at={timestamp} text={ago} />
      <span className="wiv2-run-event-text">{text}</span>
    </div>
  );
}

function TurnVariables({ variables }: { variables: TurnVariableChange[] }) {
  const [open, setOpen] = useState<ReadonlySet<string>>(new Set());
  const toggle = (name: string) =>
    setOpen((prev) => {
      const next = new Set(prev);
      if (!next.delete(name)) next.add(name);
      return next;
    });
  return (
    <div className="wiv2-turn-vars">
      <div className="wiv2-turn-vars-pills">
        {variables.map((v) => (
          <button
            key={v.name}
            type="button"
            className="wiv2-turn-vars-toggle"
            aria-expanded={open.has(v.name)}
            onClick={() => toggle(v.name)}
          >
            <span className="wiv2-turn-vars-icon">{"{x}"}</span>
            {v.name}
            <span className={`wiv2-turn-var-tag wiv2-turn-var-${v.change}`}>
              {v.appended ? "added" : v.change === "created" ? "new" : "changed"}
            </span>
            <span className="wiv2-turn-vars-chevron">{open.has(v.name) ? "▾" : "▸"}</span>
          </button>
        ))}
      </div>
      {variables
        .filter((v) => open.has(v.name))
        .map((v) => (
          <div key={v.name} className="wiv2-turn-var">
            <div className="wiv2-turn-var-head">
              {v.name}
              {v.appended && (
                <span className="wiv2-turn-var-later">only the text this step added</span>
              )}
              {v.changedLater && <span className="wiv2-turn-var-later">changed again later</span>}
            </div>
            <ClippedText text={v.value} />
          </div>
        ))}
    </div>
  );
}

/** One entry of the run's conversation. */
const Turn = memo(function Turn({
  message,
  turnVariables,
  ago,
}: {
  message: RunConversationMessage;
  turnVariables: TurnVariableChange[];
  ago: string;
}) {
  if (message.role === "system") {
    return (
      <RunEvent name={message.name} text={message.text} timestamp={message.timestamp} ago={ago} />
    );
  }
  const variables = variablesSetByTurn(message, turnVariables);
  return (
    <Bubble
      side={message.role}
      author={message.role === "ai" ? message.name : undefined}
      timestamp={message.timestamp}
      ago={ago}
      footer={variables.length > 0 && <TurnVariables variables={variables} />}
    >
      <div className="conversation-message-content">
        {message.role === "human" && !message.text ? (
          "No comment"
        ) : (
          <ClippedText
            text={message.text}
            render={(shown) => <MarkdownRenderer content={shown} />}
          />
        )}
      </div>
    </Bubble>
  );
});

/** The current run's detail as last read, when that is the run `runId`. */
function currentRunIf(detail: WorkItemDetail, runId: string | null) {
  return runId && detail.currentRun?.id === runId ? detail.currentRun : null;
}

/**
 * Whether the thread's run has a pull request, or anything queued for one, to
 * show. What the item holds about a pull request is its current run's, so it
 * shows only when that is the thread's run.
 */
function hasPrDetails(workItem: WorkItem, detail: WorkItemDetail, runId: string | null): boolean {
  if (!runId || workItem.currentLoopRunId !== runId) return false;
  const run = currentRunIf(detail, runId);
  return !!run?.prSnapshot || (run?.prQueuedWrites?.length ?? 0) > 0 || !!workItem.prUrl;
}

/**
 * The current run's pull request as it stands, rather than a turn in the
 * dialogue: the PR and its review thread, and what the AI has queued to say on
 * it but not sent yet.
 */
function PrDetails({
  workItem,
  detail,
  runId,
  onOpen,
  cardIds,
  onShowCard,
}: {
  workItem: WorkItem;
  detail: WorkItemDetail;
  runId: string | null;
  onOpen: (panel: HTMLElement) => void;
  cardIds: ReadonlySet<string>;
  onShowCard: (requestId: string) => void;
}) {
  // null until the user opens or shuts it: the panel then starts open while
  // replies are queued, since the feedback asks the human to read them first.
  const [chosen, setChosen] = useState<boolean | null>(null);
  const panelRef = useRef<HTMLElement | null>(null);
  useEffect(() => {
    if (chosen && panelRef.current) onOpen(panelRef.current);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [chosen]);
  const run = currentRunIf(detail, runId);
  const snapshot = run?.prSnapshot ?? null;
  const pending = run?.prQueuedWrites?.length ?? 0;
  const open = chosen ?? pending > 0;
  const autoMergeFailed = run ? asksForManualMerge(run) : false;
  const permissions =
    workItem.permissions ??
    detail.repositories.find((r) => r.id === workItem.repositoryId)?.defaultWorkItemPermissions ??
    DEFAULT_WORK_ITEM_PERMISSIONS;
  const waitingOn = run ? waitsToMerge(run, permissions.merge) : null;
  if (!hasPrDetails(workItem, detail, runId)) return null;
  return (
    <section ref={panelRef} className="wiv2-pr-details">
      <div className="wiv2-pr-details-header">
        <button
          type="button"
          className="wiv2-pr-details-toggle"
          aria-expanded={open}
          onClick={() => setChosen(!open)}
        >
          <Icon name="chevron" className={`wiv2-chevron ${open ? "wiv2-chevron-open" : ""}`} />
          PR details
          {pending > 0 && <span className="wiv2-pr-details-pending">{pending} pending</span>}
        </button>
        {workItem.prUrl && (
          <a
            className="feedback-pr-link"
            href={workItem.prUrl}
            target="_blank"
            rel="noopener noreferrer"
          >
            Open PR
          </a>
        )}
      </div>
      <div className="wiv2-pr-details-permissions">
        <p>
          Open PR: <strong>{permissionStateLabel(permissions.openPr)}</strong>
          {" · "}
          Merge: <strong>{permissionStateLabel(permissions.merge)}</strong>
        </p>
        {run && providerMayStillMerge(run) && (
          <div className="wiv2-pr-details-automerge-failed" role="alert">
            <p>
              An earlier version of ILD turned on the provider's auto-merge for this pull request,
              so the provider may merge it whatever Merge is set to.{" "}
              {run.prAutoMergeError
                ? "ILD could not cancel it: please cancel it at the provider."
                : "ILD is cancelling it."}
            </p>
          </div>
        )}
        {waitingOn && <p>ILD has not merged it: {waitingOn}</p>}
        {autoMergeFailed && (
          <div className="wiv2-pr-details-automerge-failed" role="alert">
            <p>Merge was Allow, but ILD could not merge: {run?.prAutoMergeError}</p>
            <ManualMerge onMerge={detail.handleMerge} />
          </div>
        )}
      </div>
      {open && (
        <div className="wiv2-pr-details-body">
          {snapshot ? (
            <PrView snapshot={snapshot} />
          ) : (
            <div className="wiv2-empty">The pull request has not been fetched yet.</div>
          )}
          <QueuedPrWrites
            workItem={workItem}
            detail={detail}
            cardIds={cardIds}
            onShow={onShowCard}
          />
        </div>
      )}
    </section>
  );
}

/**
 * What each turn of the item did to its variables, re-read whenever the
 * conversation grows — a new turn is the moment a new variable can appear.
 */
function useTurnVariables(workItemId: string, refreshKey: number): TurnVariableChange[] {
  const [changes, setChanges] = useState<TurnVariableChange[]>([]);
  useEffect(() => {
    let cancelled = false;
    void workItemService
      .getTurnVariables(workItemId)
      .catch(() => [])
      .then((c) => {
        if (!cancelled) setChanges((had) => (sameData(had, c) ? had : c));
      });
    return () => {
      cancelled = true;
    };
  }, [workItemId, refreshKey]);
  return changes;
}

interface ActionThreadProps {
  workItem: WorkItem;
  detail: WorkItemDetail;
  feedbackPrompt: string | null;
  active: boolean;
  /** The global variable suggestion a link points at, scrolled to once its card shows. */
  revealGlobalProposalId?: string | null;
  /** Opens the Runs tab, where a failed node sits in its run's timeline. */
  onShowRuns?: () => void;
}

/**
 * The Action tab as one chronological thread for the item's latest run,
 * finished or not: its conversation so far, the live run as the latest AI
 * bubble, and the pending human feedback as the latest human bubble, with the
 * edit proposals and global variable suggestions its runs made after the turns
 * that made them. Opens scrolled to the newest entry, or to the suggestion a
 * link points at. Earlier runs are on the Runs tab.
 */
export default function ActionThread(props: ActionThreadProps) {
  // An older run of this ILD does not speak for an item another ILD works on, or did last.
  const runId = runElsewhere(props.workItem) ? null : (props.workItem.latestLoopRunId ?? null);
  return <RunThread key={runId ?? ""} runId={runId} {...props} />;
}

function RunThread({
  runId,
  workItem,
  detail,
  feedbackPrompt,
  active,
  revealGlobalProposalId,
  onShowRuns,
}: ActionThreadProps & { runId: string | null }) {
  const elsewhere = runElsewhere(workItem);
  const isCurrent = !!runId && workItem.currentLoopRunId === runId;
  const view = useRunView(runId, detail.runLock.settledOf(runId), {
    isCurrent,
    run: detail.currentRun,
  });
  const { messages } = view;
  // A step or a request is when new checks can have started; the hook polls while one runs.
  const checks = useRunChecks(
    runId,
    {
      progress: view.run ? runProgress(view.run) : undefined,
      requested: view.checksRequested,
      reconnections: view.reconnections,
    },
    isCurrent,
  );
  const checksView = checks && "view" in checks ? checks.view : null;
  const checkRequests = checksView?.requests ?? [];
  const turnVariables = useTurnVariables(workItem.id, messages.length);
  // What concerns this item, and what its runs asked for elsewhere, whoever and whatever kind.
  const concerning = useRequests({ workItemId: workItem.id });
  const asked = useRequests({ requestedByWorkItemId: workItem.id });
  const refreshRequests = () => {
    concerning.refresh();
    asked.refresh();
  };
  const requests = [
    ...new Map(
      [...(concerning.requests ?? []), ...(asked.requests ?? [])].map((r) => [r.id, r]),
    ).values(),
  ].filter((request) => !holderElsewhere(workItem) || request.state !== "pending");
  const threadRef = useRef<HTMLDivElement | null>(null);
  const scrollerRef = useRef<HTMLElement | null>(null);
  // A lapse is told in the dialog's header, with the ways on.
  const feedback = lapseOf(workItem) ? null : feedbackFor(workItem, runId, view.run);
  const awaitingHuman = feedback !== null;
  // Whether to open the pull request is asked as a request, whose card is in the thread.
  const asksToOpen = feedback?.kind === "answer" && feedback.reason === OPEN_PR_AWAITING_APPROVAL;
  // The live output is the current run's, so it belongs here only while that is this run.
  const streaming = detail.shouldStream && workItem.currentLoopRunId === runId;

  // Stay on the newest entry while content loads in and grows beneath it, until the
  // reader scrolls away; then a button offers the way back down. Coming back to the
  // tab returns to where the reader left it: the bottom if they were following it,
  // otherwise the same place.
  useEffect(() => {
    scrollerRef.current = threadRef.current?.closest<HTMLElement>(".wiv2-tabpanel") ?? null;
  }, []);
  const { showJump, jumpToBottom, stopFollowing } = useFollowBottom(scrollerRef, threadRef, {
    active,
  });

  // Opening something tall above the bottom of the thread should show it from
  // its top, not stay pinned to the bottom and push its header out of view.
  const revealFromTop = (el: HTMLElement) => {
    stopFollowing();
    el.scrollIntoView?.({ block: "start" });
  };

  // The request PR details last asked to see; `click` counts the presses, so each one scrolls again.
  const [shown, setShown] = useState<{ requestId: string; click: number } | null>(null);
  const showCard = (requestId: string) =>
    setShown((last) => ({ requestId, click: (last?.click ?? 0) + 1 }));
  const revealAndFocus = (card: HTMLElement) => {
    revealFromTop(card);
    card.focus({ preventScroll: true });
  };

  const { head, afterTurn, live } = placeActionRequests(runId, messages, requests);
  // A suggested answer is for the question the run waits at; once it has left, there is nothing to answer.
  const decidable = (request: AiRequest) =>
    request.kind !== "answerRun" ||
    (request.payload as { runNodeId?: string }).runNodeId === view.run?.waitingRunNodeId;
  // The outputs the parked node is wired through (the item lists them as its actions), for the card to warn on an answer outside them.
  const connectedOutputsOf = (request: AiRequest) =>
    request.kind === "answerRun" && decidable(request) && workItem.humanFeedbackActions
      ? workItem.humanFeedbackActions.split(",")
      : undefined;
  const cards = (list: AiRequest[] = []) =>
    list.map((request) => (
      <RequestCard
        key={`request:${request.id}`}
        request={request}
        decidable={decidable(request)}
        connectedOutputs={connectedOutputsOf(request)}
        itemKnown={request.workItemId === workItem.id}
        onSettled={() => {
          refreshRequests();
          // PR details lists the run's queued writes, which a decision here changes.
          void detail.refreshCurrentRun().catch(() => {});
        }}
        // A link's card is revealed once the turns it follows are in place, so none lands above it afterwards.
        reveal={
          request.id === shown?.requestId
            ? revealAndFocus
            : view.conversationRead && request.id === revealGlobalProposalId
              ? revealFromTop
              : undefined
        }
        revealKey={request.id === shown?.requestId ? shown.click : undefined}
      />
    ));

  const asksRepository = asksWhichRepository(workItem);

  const isEmpty =
    !elsewhere &&
    requests.length === 0 &&
    messages.length === 0 &&
    checkRequests.length === 0 &&
    !view.error &&
    !streaming &&
    !awaitingHuman &&
    !detail.movedOn &&
    !asksRepository &&
    !hasPrDetails(workItem, detail, runId);

  // One keyed list, so a card that moves to a new slot (its step's turn
  // arriving) is moved rather than remounted, and keeps a decision in progress.
  const entries: ReactNode[] = [];
  // A test run sits where it happened: before the first turn that came after it.
  let nextRequest = 0;
  const checkCardsBefore = (eventId: number) => {
    while (nextRequest < checkRequests.length && checkRequests[nextRequest].eventId < eventId) {
      const request = checkRequests[nextRequest++];
      if (runId && checksView)
        entries.push(
          <Bubble
            key={`checks:${request.eventId}`}
            side="ai"
            author="Tests"
            timestamp={request.timestamp}
          >
            <CheckRunCard runId={runId} request={request} view={checksView} />
          </Bubble>,
        );
    }
  };
  entries.push(...cards(head));
  messages.forEach((m, i) => {
    checkCardsBefore(m.id);
    entries.push(
      <Turn
        key={`turn:${m.id}`}
        message={m}
        turnVariables={turnVariables}
        ago={formatRelativeTime(m.timestamp, Date.now())}
      />,
    );
    entries.push(...cards(afterTurn.get(i)));
  });
  checkCardsBefore(Infinity);
  // Halt, steer and cleanup act on this run, and wait for any other action on
  // it, wherever in the dialog that was started.
  entries.push(
    <Bubble key="live" side="ai" author="AI" live={streaming}>
      {streaming && <LiveStream text={detail.progressText} />}
      {streaming && <BackgroundTasks tasks={detail.backgroundTasks} />}
      <HaltSteerControls
        run={view.run}
        workItemStatus={workItem.status}
        onHalt={() => detail.runLock.hold(runId, "halt", () => detail.handleHalt(runId))}
        onResumeSteer={(note) =>
          detail.runLock.hold(runId, "steer", () => detail.handleResumeSteer(runId, note))
        }
        onCleanupDone={() => detail.runLock.hold(runId, "abandon", detail.handleCleanupDone)}
        onCleanupBacklog={() => detail.runLock.hold(runId, "abandon", detail.handleCleanupBacklog)}
        blocked={detail.runLock.pendingOf(runId) !== null}
      />
    </Bubble>,
    ...cards(live),
    <PrDetails
      key="pr-details"
      workItem={workItem}
      detail={detail}
      runId={runId}
      onOpen={revealFromTop}
      cardIds={new Set(requests.map((request) => request.id))}
      onShowCard={showCard}
    />,
    asksRepository && (
      <ConfirmRepository
        key={`repository:${workItem.id}:${workItem.startBlock?.name ?? ""}`}
        workItemId={workItem.id}
        active={active}
        onConfirmed={detail.refetchWorkItem}
      />
    ),
    ...(asksToOpen || !feedback
      ? []
      : [
          <Bubble key="feedback" side="human">
            <FeedbackBanner
              workItem={workItem}
              runId={runId}
              run={view.run}
              detail={detail}
              prompt={feedbackPrompt}
              onShowRuns={onShowRuns}
            />
          </Bubble>,
        ]),
  );

  return (
    <div className="wiv2-thread" ref={threadRef}>
      {entries}
      {detail.movedOn && (
        <div className="preview-message preview-error wiv2-moved-on" role="alert">
          <p>{notDelivered(detail.movedOn)}</p>
          {detail.movedOn.text && (
            <blockquote className="wiv2-moved-on-text">{detail.movedOn.text}</blockquote>
          )}
          <button
            type="button"
            className="btn btn-sm btn-secondary"
            onClick={detail.dismissMovedOn}
          >
            Dismiss
          </button>
        </div>
      )}
      {view.error && (
        <div className="preview-message preview-error">
          The conversation could not be loaded: {view.error}
        </div>
      )}
      {elsewhere && <div className="wiv2-empty">{elsewhere}</div>}
      {isEmpty && <div className="wiv2-empty">No action required.</div>}
      {showJump && <JumpToBottomButton className="wiv2-jump-bottom" onClick={jumpToBottom} />}
    </div>
  );
}
