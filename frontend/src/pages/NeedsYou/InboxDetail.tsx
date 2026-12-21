import { Link } from "react-router";
import { ClippedText } from "../../components/ClippedText";
import MarkdownRenderer from "../../components/MarkdownRenderer";
import RequestCard from "../../components/RequestCard";
import type { RepositoryLookup } from "../../components/RequestContent";
import { FeedbackBanner } from "../../components/workitem-v2/panels";
import { useRunView } from "../../components/workitem-v2/useRunView";
import { useWorkItemDetail } from "../../components/workitem-v2/useWorkItemDetail";
import { useNow } from "../../hooks/useNow";
import { useFeedbackPrompt } from "../../hooks/useRenderedPrompt";
import type { AiRequest, WorkItem } from "../../types";
import { ROUTES } from "../../utils/constants";
import { formatCost } from "../../utils/cost";
import { formatDurationMs } from "../../utils/duration";
import type { NeedsYouEntry } from "../../utils/needsYou";
import { requestKindLabel } from "../../utils/requests";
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

function ParkedDetail({ item, repository }: { item: WorkItem; repository: string | null }) {
  const detail = useWorkItemDetail(item, noop);
  const runId = item.currentLoopRunId ?? null;
  const view = useRunView(runId, detail.runLock.settledOf(runId), {
    isCurrent: true,
    run: detail.currentRun,
  });
  const prompt = useFeedbackPrompt(item);
  const { run } = view;
  const latest = [...view.messages].reverse().find((message) => message.role === "ai");
  const loop = detail.templates.find((template) => template.id === run?.loopTemplateId);
  const branch = item.branchName ?? run?.branchName;
  const cost = formatCost(run?.totalCostUsd);
  const now = useNow(60_000);
  const running = run ? formatDurationMs(now - Date.parse(run.startedAt)) : null;
  const chatDraft = `About #${item.id} ${item.title}: `;
  const previewState = item.previewState ?? "stopped";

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
          <Link to={itemPath(item.id)}>Open</Link>
        </p>
      </header>
      {run && <RunPath path={pathOf(run)} />}
      {latest && (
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
      <div className="needs-you-answer">
        <FeedbackBanner
          workItem={item}
          runId={runId}
          run={run}
          detail={detail}
          prompt={prompt}
          shortcuts
        />
      </div>
    </>
  );
}

function RequestDetail({
  entry,
  repository,
  repositories,
  onSettled,
}: {
  entry: Extract<NeedsYouEntry, { type: "request" }>;
  repository: string | null;
  repositories: RepositoryLookup;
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
          {request.workItemId && <Link to={itemPath(request.workItemId)}>Open</Link>}
        </p>
      </header>
      <RequestCard
        request={request}
        repositories={repositories}
        onSettled={(...outcome) => onSettled(request, ...outcome)}
      />
    </>
  );
}

/** The selected row in full: what is asked, where the run is, and the buttons that answer it. */
export default function InboxDetail({
  entry,
  repository,
  repositories,
  onRequestSettled,
  onBack,
}: {
  entry: NeedsYouEntry;
  repository: string | null;
  repositories: RepositoryLookup;
  onRequestSettled: RequestSettled;
  onBack: () => void;
}) {
  return (
    <section className="needs-you-detail" aria-label={`${kindOf(entry).label}: ${titleOf(entry)}`}>
      <div className="needs-you-scroll">
        <button type="button" className="btn btn-sm btn-ghost needs-you-back" onClick={onBack}>
          ← Back to the list
        </button>
        {entry.type === "parked" ? (
          <ParkedDetail key={entry.id} item={entry.item} repository={repository} />
        ) : (
          <RequestDetail
            key={entry.id}
            entry={entry}
            repository={repository}
            repositories={repositories}
            onSettled={onRequestSettled}
          />
        )}
      </div>
    </section>
  );
}
