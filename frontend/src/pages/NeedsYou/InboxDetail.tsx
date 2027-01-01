import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { Link } from "react-router";
import { ClippedText } from "../../components/ClippedText";
import MarkdownRenderer from "../../components/MarkdownRenderer";
import RequestCard from "../../components/RequestCard";
import type { RepositoryLookup } from "../../components/RequestContent";
import type { RequestDrafts } from "../../components/requestDrafts";
import type { AnswerDrafts } from "../../components/workitem-v2/answerDrafts";
import {
  askedMessageOf,
  FeedbackBanner,
  questionVisitOf,
} from "../../components/workitem-v2/panels";
import { useRunView } from "../../components/workitem-v2/useRunView";
import {
  useWorkItemDetail,
  type FeedbackOutputs,
} from "../../components/workitem-v2/useWorkItemDetail";
import { HeldNotice, LapseNotice } from "../../components/workitem-v2/ClaimNotice";
import { useNow } from "../../hooks/useNow";
import { useFeedbackPrompt } from "../../hooks/useRenderedPrompt";
import { requestService } from "../../services/requests";
import type { AiRequest, LoopRun, WorkItem } from "../../types";
import { workItemService } from "../../services/auth";
import { holderElsewhere, lapseOf } from "../../utils/claim";
import { ROUTES } from "../../utils/constants";
import { formatCost } from "../../utils/cost";
import { formatDurationMs } from "../../utils/duration";
import type { NeedsYouEntry } from "../../utils/needsYou";
import { feedbackReasonLabel } from "../../utils/labels";
import { isItemDeleted, requestKindLabel, workItemSubjectOf } from "../../utils/requests";
import { kindOf, pathOf, titleOf } from "./inboxEntry";

const noop = () => {};

/** A request's decision has settled: the request, the server's reason if it refused, whether it landed, and whether the request is still pending. */
export type RequestSettled = (
  request: AiRequest,
  refusal: string | null,
  decided: boolean,
  stillPending: boolean,
) => void;

const itemPath = (id: string) => `${ROUTES.TASKBOARD}/${encodeURIComponent(id)}`;

function Chip({ children }: { children: React.ReactNode }) {
  return <span className="needs-you-chip">{children}</span>;
}

/** Where the run is parked and how it got there: the nodes it visited, in order, and no more. */
function RunPath({ path }: { path: string[] }) {
  if (path.length === 0) return null;
  return (
    <div className="needs-you-path" aria-label="Where the run is">
      <span className="needs-you-label">Where the run is</span>
      <ol>
        {path.map((label, i) => (
          <li key={`${i}:${label}`}>
            {i === path.length - 1 ? <strong aria-current="step">{label}</strong> : label}
          </li>
        ))}
      </ol>
    </div>
  );
}

interface ReadView {
  item: WorkItem;
  run: LoopRun | null;
  outputs: FeedbackOutputs;
  prompt: string | null;
  asOf: string;
}

/** An item without a run to answer on this ILD: another one holds it, or did when it stopped answering. */
function ClaimDetail({
  item,
  repository,
  refresh,
}: {
  item: WorkItem;
  repository: string | null;
  refresh: () => Promise<boolean>;
}) {
  const holder = holderElsewhere(item);
  const lapse = lapseOf(item);
  const waitsFor = item.statusReason && feedbackReasonLabel(item.statusReason);
  return (
    <>
      <header className="needs-you-detail-head">
        <h2>
          <span className="needs-you-row-id">#{item.id}</span> {item.title}
        </h2>
        <p className="needs-you-detail-meta">
          {repository && <span>{repository}</span>}
          {item.branchName && <code>{item.branchName}</code>}
          <Link to={itemPath(item.id)}>Open work item</Link>
        </p>
      </header>
      {holder && <HeldNotice holder={holder} itemId={item.id} />}
      {holder && waitsFor && <p className="needs-you-waits-for">It waits there: {waitsFor}</p>}
      {lapse && (
        <LapseNotice
          item={item}
          lapse={lapse}
          onMove={async (status) => {
            await workItemService.transition(item.id, status);
            await refresh();
          }}
        />
      )}
    </>
  );
}

function ParkedDetail({
  item,
  repository,
  drafts,
  refresh,
  onRetry,
}: {
  item: WorkItem;
  repository: string | null;
  drafts: AnswerDrafts;
  refresh: () => Promise<boolean>;
  onRetry: () => void;
}) {
  const detail = useWorkItemDetail(item, noop, drafts, refresh);
  const runId = item.currentLoopRunId ?? null;
  const view = useRunView(runId, detail.runLock.settledOf(runId), {
    isCurrent: true,
    run: detail.currentRun,
  });
  const prompt = useFeedbackPrompt(item);
  // The item with its run, outputs and prompt as they stood when its read last settled. They stay on
  // screen while the item is read again, so the text box is replaced only when the run turns out to ask something else.
  const read =
    detail.feedbackOutputs.status !== "loading" &&
    detail.outputsAreCurrent &&
    (view.run !== null || !runId);
  // The run on screen may be older than the item: the answers are held until it is read again, or
  // text typed would go to the question before. A refresh that leaves the run where it was holds nothing.
  const asOf = JSON.stringify([item.currentLoopRunId, item.updatedAt, item.statusReasonAt]);
  const lastRead = useRef<ReadView | null>(null);
  if (read)
    lastRead.current = { item, run: view.run, outputs: detail.feedbackOutputs, prompt, asOf };
  const shown = lastRead.current;
  const held = !read && shown?.asOf !== asOf;
  const failedRead = !read && detail.feedbackOutputs.status === "error";
  const run = shown?.run ?? null;
  const shownRunId = shown?.item.currentLoopRunId ?? null;
  const visit = shown && run ? questionVisitOf(shown.item, run) : "";
  const readRunId = run?.id;
  useLayoutEffect(() => {
    if (readRunId) drafts.waitsAt(readRunId, visit, item.id);
  }, [drafts, readRunId, visit, item.id]);
  const question = shownRunId ? drafts.questionOf(shownRunId) : null;
  const note = question !== null && shownRunId ? drafts.read(shownRunId) : null;
  const latest = [...view.messages].reverse().find((message) => message.role === "ai");
  const loop = detail.templates.find((template) => template.id === run?.loopTemplateId);
  const branch = item.branchName ?? run?.branchName;
  const cost = formatCost(run?.totalCostUsd);
  const now = useNow(60_000);
  const running = run ? formatDurationMs(now - Date.parse(run.startedAt)) : null;
  const chatDraft = `About #${item.id} ${item.title}: `;
  const previewState = item.previewState ?? "stopped";
  // The banner below already shows a message the waiting node's prompt repeats.
  const repeated =
    latest &&
    shown &&
    askedMessageOf(shown.item, shownRunId, run, shown.prompt)?.includes(latest.text.trim());

  return (
    <>
      <header className="needs-you-detail-head">
        <h2>
          <span className="needs-you-row-id">#{item.id}</span> {item.title}
        </h2>
        <p className="needs-you-detail-meta">
          {repository && <span>{repository}</span>}
          {loop && run && (
            <span>
              {loop.name} v{run.templateVersion}
            </span>
          )}
          {branch && <code>{branch}</code>}
          <Link to={itemPath(item.id)}>Open work item</Link>
          {item.prUrl && (
            <a href={item.prUrl} target="_blank" rel="noopener noreferrer">
              Open PR
            </a>
          )}
        </p>
      </header>
      {run && <RunPath path={pathOf(run)} />}
      <div className="needs-you-chips">
        {cost && <Chip>{cost} so far</Chip>}
        {running && <Chip>{running} running</Chip>}
        {item.worktreePath && (
          <>
            <Link className="needs-you-chip" to={`${itemPath(item.id)}?tab=files`}>
              Files
            </Link>
            <Link className="needs-you-chip" to={`${itemPath(item.id)}?tab=preview`}>
              Preview: {previewState}
            </Link>
          </>
        )}
        <Link
          className="needs-you-chip"
          to={ROUTES.CHAT}
          state={{ startForm: true, draft: chatDraft }}
        >
          Ask about this in chat
        </Link>
      </div>
      {latest && !repeated && (
        <div className="needs-you-message">
          <span className="needs-you-label">{latest.name || "Agent"} said</span>
          <div className="conversation-message-content">
            <ClippedText
              text={latest.text}
              render={(shown) => <MarkdownRenderer content={shown} />}
            />
          </div>
        </div>
      )}
      <div className="needs-you-answer">
        {shown && (
          <FeedbackBanner
            key={`${shownRunId}|${visit}`}
            workItem={shown.item}
            runId={shownRunId}
            run={run}
            detail={{ ...detail, feedbackOutputs: shown.outputs }}
            prompt={shown.prompt}
            shortcuts
            held={held}
            note={
              question === null || note === null
                ? undefined
                : {
                    value: note.input,
                    sending: note.loading,
                    update: (change) => drafts.update(question, change),
                  }
            }
          />
        )}
        {failedRead ? (
          <div className="needs-you-error" role="alert">
            <p>
              {shown
                ? "The run could not be read again."
                : "The run could not be read, so it cannot be answered here."}
            </p>
            <button type="button" className="btn btn-sm btn-secondary" onClick={onRetry}>
              Try again
            </button>
          </div>
        ) : (
          !shown && <p className="needs-you-empty">Loading...</p>
        )}
      </div>
    </>
  );
}

function RequestDetail({
  entry,
  repository,
  repositories,
  drafts,
  onSettled,
}: {
  entry: Extract<NeedsYouEntry, { type: "request" }>;
  repository: string | null;
  repositories: RepositoryLookup;
  drafts: RequestDrafts;
  onSettled: RequestSettled;
}) {
  const { request } = entry;
  return (
    <>
      <header className="needs-you-detail-head">
        <h2>{titleOf(entry)}</h2>
        <p className="needs-you-detail-meta">
          <span>{requestKindLabel(request.kind)}</span>
          {repository && <span>{repository}</span>}
          {request.workItemId && !isItemDeleted(request) && (
            <Link to={itemPath(request.workItemId)}>Open work item</Link>
          )}
        </p>
      </header>
      <RequestCard
        request={request}
        repositories={repositories}
        drafts={drafts}
        shortcuts
        onSettled={(...outcome) => onSettled(request, ...outcome)}
      />
    </>
  );
}

/** A link to something that is not on the list: says so, and leads to the item it was about. */
function NoLongerWaiting({ id }: { id: string }) {
  const separator = id.indexOf(":");
  const kind = id.slice(0, separator);
  const key = id.slice(separator + 1);
  const [request, setRequest] = useState<AiRequest | null>(null);
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    if (kind !== "request") return;
    let active = true;
    requestService
      .get(key)
      .then((found) => {
        if (active) setRequest(found);
      })
      // A request that does not exist has no item to lead to.
      .catch((error: { status?: number }) => {
        if (active && error.status !== 404) setFailed(true);
      });
    return () => {
      active = false;
    };
  }, [kind, key]);
  const workItemId = kind === "parked" ? key : request?.workItemId;
  const deleted = request && isItemDeleted(request) ? workItemSubjectOf(request) : null;
  return (
    <p className="needs-you-empty">
      This item is no longer waiting for you. {deleted && `It was about ${deleted.text}.`}
      {!deleted && workItemId && <Link to={itemPath(workItemId)}>Open #{workItemId}</Link>}
      {failed && "Which item it was about could not be read."}
    </p>
  );
}

/**
 * The selected row in full: what is asked, where the run is, and the buttons that answer it.
 * With nothing selected, what to do about that.
 */
export default function InboxDetail({
  entry,
  staleId,
  unselectedNote,
  repository,
  repositories,
  drafts,
  requestDrafts,
  refresh,
  onRequestSettled,
  onBack,
  onClickCapture,
}: {
  entry: NeedsYouEntry | null;
  /** The address's item, when it is not waiting. */
  staleId: string | null;
  /** Said when nothing is selected. */
  unselectedNote: string | null;
  repository: string | null;
  repositories: RepositoryLookup;
  drafts: AnswerDrafts;
  requestDrafts: RequestDrafts;
  /** Reads the list again; resolves to false when it could not be read. */
  refresh: () => Promise<boolean>;
  onRequestSettled: RequestSettled;
  onBack: () => void;
  /** Sees a click on the entry before the entry does. */
  onClickCapture?: React.MouseEventHandler;
}) {
  // A new view reads the run again; the drafts are the page's and stay.
  const [attempt, setAttempt] = useState(0);
  return (
    <section
      className="needs-you-detail"
      aria-label={entry ? `${kindOf(entry).label}: ${titleOf(entry)}` : "Selected item"}
    >
      <button type="button" className="btn btn-sm btn-ghost needs-you-back" onClick={onBack}>
        ← Back to the list
      </button>
      <div className="needs-you-scroll" onClickCapture={onClickCapture}>
        {staleId ? (
          <NoLongerWaiting key={staleId} id={staleId} />
        ) : !entry ? (
          unselectedNote && <p className="needs-you-empty">{unselectedNote}</p>
        ) : entry.type === "parked" && (holderElsewhere(entry.item) || lapseOf(entry.item)) ? (
          <ClaimDetail key={entry.id} item={entry.item} repository={repository} refresh={refresh} />
        ) : entry.type === "parked" ? (
          <ParkedDetail
            key={`${entry.id}:${attempt}`}
            item={entry.item}
            repository={repository}
            drafts={drafts}
            refresh={refresh}
            onRetry={() => setAttempt((n) => n + 1)}
          />
        ) : (
          <RequestDetail
            key={entry.id}
            entry={entry}
            repository={repository}
            repositories={repositories}
            drafts={requestDrafts}
            onSettled={onRequestSettled}
          />
        )}
      </div>
    </section>
  );
}
