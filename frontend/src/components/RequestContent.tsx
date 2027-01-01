import { useEffect, useState } from "react";
import { Link } from "react-router";
import { editChangesOf, loopTemplateFromRequest } from "../services/requests";
import { ROUTES } from "../utils/constants";
import { repositoryName } from "../utils/repositoryName";
import { workItemStatusLabel } from "../utils/labels";
import { deleteWorkItemQuestion, workItemTitleOf } from "../utils/requests";
import { repositoryService } from "../services/auth";
import { outputLabel } from "./feedbackAnswers";
import { DescriptionDiff, TagsChange } from "./FieldChanges";
import LoopTemplateChangeList from "./LoopTemplateChangeList";
import LoopTemplateEditList from "./LoopTemplateEditList";
import { ClippedText } from "./ClippedText";
import MarkdownRenderer from "./MarkdownRenderer";
import type { AiRequest, EditProposalDependency, LoopTemplateProposal, Repository } from "../types";
import "./LoopTemplateChanges.css";

/** Where the Loop Editor opens a loop template request as its unsaved working copy. */
function reviewPath(request: Pick<AiRequest, "id">, templateId: string) {
  return `${ROUTES.LOOP_EDITOR}/${encodeURIComponent(templateId)}?request=${encodeURIComponent(request.id)}`;
}

/** What a kind adds to the card around its content. */
export interface RequestSlot {
  /** What the request asks, below the heading. */
  content: React.ReactNode;
  /** What Approve says when the kind is not just "Approve". */
  approveLabel?: string;
  /** What the Reject confirmation says, when the kind does more than tell whoever asked. */
  rejectConfirm?: string;
  /** The placeholder of the Reject reason, when the kind does not take a reason why not. */
  rejectPlaceholder?: string;
  /** What Approve's number key asks to be confirmed with; without it the key approves at once. */
  keyConfirm?: string;
  /** For an approval that destroys something: what it asks to be confirmed with, on a click as on its key. */
  destroys?: string;
  /** More actions beside Approve and Reject. */
  extraActions?: React.ReactNode;
  /** What an approved request came to, shown with who decided. */
  outcome?: React.ReactNode;
}

const Rationale = ({ text }: { text: unknown }) =>
  typeof text === "string" && text ? <p className="proposal-rationale">{text}</p> : null;

const Empty = ({ children }: { children: React.ReactNode }) => (
  <p className="proposal-empty">{children}</p>
);

function OverrideChange({ before, after }: { before: string | null; after: string }) {
  return (
    <div className="edit-proposal-values">
      <span className="edit-proposal-old">{before || "(none)"}</span>
      <span aria-hidden="true">→</span>
      {after === "" ? (
        <span className="edit-proposal-new edit-proposal-cleared">cleared</span>
      ) : (
        <span className="edit-proposal-new">{after}</span>
      )}
    </div>
  );
}

function DependencyChanges({
  added,
  removed,
}: {
  added: EditProposalDependency[];
  removed: EditProposalDependency[];
}) {
  const line = (verb: string, dependency: EditProposalDependency) => (
    <li key={`${verb}${dependency.id}`}>
      {verb} dependency: #{dependency.id}
      {dependency.title != null && <> {dependency.title}</>}
    </li>
  );
  return (
    <ul className="edit-proposal-dependencies">
      {added.map((d) => line("Add", d))}
      {removed.map((d) => line("Remove", d))}
    </ul>
  );
}

function EditContent({ request }: { request: AiRequest }) {
  const { proposed, snapshot, rationale } = editChangesOf(request);
  const addedDependencies = proposed.addDependencies ?? [];
  const removedDependencies = proposed.removeDependencies ?? [];
  return (
    <>
      <Rationale text={rationale} />
      <dl className="edit-proposal-fields">
        {proposed.title != null && (
          <>
            <dt>Title</dt>
            <dd>
              <div className="edit-proposal-values">
                <span className="edit-proposal-old">{snapshot.title || "(none)"}</span>
                <span aria-hidden="true">→</span>
                <span className="edit-proposal-new">{proposed.title}</span>
              </div>
            </dd>
          </>
        )}
        {proposed.description != null && (
          <>
            <dt>Description</dt>
            <dd>
              <DescriptionDiff before={snapshot.description ?? ""} after={proposed.description} />
            </dd>
          </>
        )}
        {proposed.tags != null && (
          <>
            <dt>Tags</dt>
            <dd>
              <TagsChange before={snapshot.tags ?? []} after={proposed.tags} />
            </dd>
          </>
        )}
        {proposed.branchNameOverride != null && (
          <>
            <dt>Custom branch</dt>
            <dd>
              <OverrideChange
                before={snapshot.branchNameOverride}
                after={proposed.branchNameOverride}
              />
            </dd>
          </>
        )}
        {proposed.baseBranchOverride != null && (
          <>
            <dt>Base branch</dt>
            <dd>
              <OverrideChange
                before={snapshot.baseBranchOverride}
                after={proposed.baseBranchOverride}
              />
            </dd>
          </>
        )}
        {proposed.linkedIssueUrl != null && (
          <>
            <dt>Linked issue</dt>
            <dd>
              <OverrideChange
                before={snapshot.linkedIssueUrl ?? null}
                after={proposed.linkedIssueUrl}
              />
            </dd>
          </>
        )}
        {(addedDependencies.length > 0 || removedDependencies.length > 0) && (
          <>
            <dt>Dependencies</dt>
            <dd>
              <DependencyChanges added={addedDependencies} removed={removedDependencies} />
            </dd>
          </>
        )}
      </dl>
    </>
  );
}

function DeleteContent({ request }: { request: AiRequest }) {
  const asked = request.snapshot as { status?: string } | null;
  const now = request.details as { status?: string | null } | null;
  const status = now?.status ?? asked?.status;
  return (
    <>
      <Rationale text={request.payload.rationale} />
      {status && <p className="request-subject">Status: {workItemStatusLabel(status)}</p>}
    </>
  );
}

function GlobalVariableContent({ request }: { request: AiRequest }) {
  const payload = request.payload as { name?: string; value?: string; rationale?: string };
  const snapshot = (request.snapshot ?? {}) as { exists?: boolean; value?: string | null };
  const exists = snapshot.exists === true;
  return (
    <>
      <Rationale text={payload.rationale} />
      {!exists && <p className="gv-proposal-new">New variable</p>}
      <DescriptionDiff before={exists ? (snapshot.value ?? "") : ""} after={payload.value ?? ""} />
    </>
  );
}

function LoopTemplateContent({ proposal }: { proposal: LoopTemplateProposal }) {
  return (
    <>
      <p className="request-subject">Made against version {proposal.baseVersion}</p>
      <Rationale text={proposal.rationale} />
      <LoopTemplateChangeList changes={proposal.changes} />
      <LoopTemplateEditList proposal={proposal} />
    </>
  );
}

function AnswerContent({
  request,
  connectedOutputs,
}: {
  request: AiRequest;
  connectedOutputs?: readonly string[];
}) {
  const payload = request.payload as { output?: string; text?: string; rationale?: string };
  return (
    <>
      <p className="request-subject">
        Answer: <strong>{outputLabel(payload.output ?? "")}</strong>
      </p>
      {request.state === "pending" &&
        connectedOutputs &&
        !connectedOutputs.includes(payload.output ?? "") && (
          <p role="alert" className="proposal-error">
            {`'${payload.output ?? ""}' isn't connected from this node. Approving will be refused and nothing is sent.`}
          </p>
        )}
      <Rationale text={payload.rationale} />
      {payload.text ? (
        <ClippedText text={payload.text} render={(shown) => <MarkdownRenderer content={shown} />} />
      ) : (
        <Empty>No comment</Empty>
      )}
    </>
  );
}

function ExternalLink({ href }: { href: string }) {
  return (
    <a href={href} target="_blank" rel="noopener noreferrer">
      {href}
    </a>
  );
}

function IssueCommentContent({ request }: { request: AiRequest }) {
  const payload = request.payload as { issueUrl?: string; body?: string };
  return (
    <>
      {payload.issueUrl && (
        <p className="request-subject">
          For <ExternalLink href={payload.issueUrl} />
        </p>
      )}
      <MarkdownRenderer content={payload.body ?? ""} />
      {request.state === "pending" && <Empty>Nothing is posted until you approve it.</Empty>}
    </>
  );
}

/** A pull request's text as asked for or as approved. */
interface OpenPrPayload {
  branch?: string;
  target?: string;
  title?: string;
  body?: string;
}

export function openPrPayloadOf(request: AiRequest): OpenPrPayload {
  return request.payload as OpenPrPayload;
}

function OpenPrText({ payload }: { payload: OpenPrPayload }) {
  return (
    <>
      <p>
        <strong>{payload.title}</strong>
      </p>
      {payload.body ? <MarkdownRenderer content={payload.body} /> : <Empty>No description</Empty>}
    </>
  );
}

function OpenPrContent({ request }: { request: AiRequest }) {
  const payload = openPrPayloadOf(request);
  const approved = request.approvedPayload as OpenPrPayload | null | undefined;
  return (
    <>
      <p className="request-subject">
        <code>{payload.branch}</code> → <code>{payload.target}</code>
      </p>
      <OpenPrText payload={payload} />
      {approved && (
        <div className="open-pr-approved-as" data-testid="open-pr-approved-as">
          <p className="proposal-reason">Approved as:</p>
          <OpenPrText payload={approved} />
        </div>
      )}
      {request.state === "pending" && (
        <Empty>Nothing is committed, pushed or opened until you approve it.</Empty>
      )}
    </>
  );
}

function MergeContent({ request }: { request: AiRequest }) {
  const payload = request.payload as { prUrl?: string; headSha?: string; deleteBranch?: boolean };
  return (
    <>
      {payload.prUrl && (
        <p className="request-subject">
          <ExternalLink href={payload.prUrl} />
        </p>
      )}
      {payload.headSha && (
        <p>
          At commit <code>{payload.headSha.slice(0, 12)}</code>
          {payload.deleteBranch ? ", then the branch is deleted" : ""}
        </p>
      )}
    </>
  );
}

const PR_WRITE_LABELS: Record<string, string> = {
  reply: "Reply to a review comment",
  resolve: "Resolve a review thread",
  comment: "Comment on the pull request",
  artifact: "Publish a report on the pull request",
};

function PrCommentContent({ request }: { request: AiRequest }) {
  const payload = request.payload as {
    kind?: string;
    target?: string | null;
    body?: string | null;
  };
  return (
    <>
      <p className="request-subject">
        {PR_WRITE_LABELS[payload.kind ?? ""] ?? payload.kind}
        {payload.target ? <>: {payload.target}</> : null}
      </p>
      {payload.body ? <MarkdownRenderer content={payload.body} /> : null}
    </>
  );
}

/** A kind without a view of its own: what it says of itself, and its plain fields. */
function GenericContent({ request }: { request: AiRequest }) {
  const fields = Object.entries(request.payload).filter(
    ([name, value]) =>
      name !== "rationale" && ["string", "number", "boolean"].includes(typeof value),
  );
  return (
    <>
      <Rationale text={request.payload.rationale} />
      {fields.length > 0 && (
        <dl className="edit-proposal-fields">
          {fields.map(([name, value]) => (
            <div key={name}>
              <dt>{name}</dt>
              <dd>{String(value)}</dd>
            </div>
          ))}
        </dl>
      )}
    </>
  );
}

function Chips({ label, values }: { label: string; values: string[] | null | undefined }) {
  if (!values || values.length === 0) return null;
  return (
    <p className="request-chips">
      {label}:{" "}
      {values.map((v) => (
        <span key={v} className="dependency-tag">
          {v}
        </span>
      ))}
    </p>
  );
}

/** The repositories a card names, as read: `failed` when they could not be, so a name is never guessed. */
export interface RepositoryLookup {
  repositories: readonly Repository[];
  loaded: boolean;
  failed: boolean;
}

/** Reads the repositories for a card whose owner does not hand them in. */
function useRepositoryLookup(enabled: boolean): RepositoryLookup {
  const [lookup, setLookup] = useState<RepositoryLookup>({
    repositories: [],
    loaded: false,
    failed: false,
  });
  useEffect(() => {
    if (!enabled) return;
    let active = true;
    repositoryService
      .getEvery()
      .then((repositories) => active && setLookup({ repositories, loaded: true, failed: false }))
      .catch(() => active && setLookup({ repositories: [], loaded: false, failed: true }));
    return () => {
      active = false;
    };
  }, [enabled]);
  return lookup;
}

const BranchRow = ({ label, branch }: { label: string; branch: string }) => (
  <>
    <dt>{label}</dt>
    <dd>
      <code>{branch}</code>
    </dd>
  </>
);

function CreateWorkItemContent({
  request,
  repositories: provided,
}: {
  request: AiRequest;
  repositories?: RepositoryLookup;
}) {
  const payload = request.payload as {
    title?: string;
    description?: string;
    repositoryId?: string;
    tags?: string[] | null;
    dependencies?: string[] | null;
    branchNameOverride?: string | null;
    baseBranchOverride?: string | null;
    issueUrl?: string | null;
    rationale?: string;
  };
  const own = useRepositoryLookup(provided === undefined);
  const { repositories, loaded, failed } = provided ?? own;
  const repository = payload.repositoryId
    ? repositoryName(payload.repositoryId, repositories, loaded)
    : null;
  const base = payload.baseBranchOverride;
  const chosen = repositories.find((r) => r.id === payload.repositoryId);
  const defaultBase = chosen && (chosen.defaultBranch?.trim() || "main");
  const showBase = !!base && (failed || (loaded && base !== defaultBase));
  return (
    <>
      <Rationale text={payload.rationale} />
      {failed ? (
        <p className="request-subject">The repository could not be read.</p>
      ) : (
        repository && <p className="request-subject">In {repository}</p>
      )}
      {(showBase || payload.branchNameOverride) && (
        <dl className="edit-proposal-fields request-branches">
          {showBase && <BranchRow label="Base branch" branch={base} />}
          {payload.branchNameOverride && (
            <BranchRow label="Branch name" branch={payload.branchNameOverride} />
          )}
        </dl>
      )}
      {payload.description ? (
        <MarkdownRenderer content={payload.description} />
      ) : (
        <Empty>No description</Empty>
      )}
      <Chips label="Tags" values={payload.tags} />
      <Chips label="Depends on" values={payload.dependencies?.map((d) => `#${d}`)} />
      {payload.issueUrl && (
        <p>
          Linked issue: <ExternalLink href={payload.issueUrl} />
        </p>
      )}
    </>
  );
}

const CONTROL_RUN_LABELS: Record<string, string> = {
  start: "Start the run",
  queue: "Put the work item in the queue",
  pause: "Pause the run",
  resume: "Resume the run",
  stop: "Stop the run",
};

function ControlRunContent({ request }: { request: AiRequest }) {
  const payload = request.payload as {
    action?: string;
    aboveId?: string | null;
    belowId?: string | null;
    rationale?: string;
  };
  const action = payload.action ?? "";
  const place = payload.aboveId
    ? `below #${payload.aboveId}`
    : payload.belowId
      ? `above #${payload.belowId}`
      : "in the queue";
  return (
    <>
      <Rationale text={payload.rationale} />
      <p className="request-subject">
        {action === "reorder"
          ? `Move the work item ${place}`
          : (CONTROL_RUN_LABELS[action] ?? action)}
      </p>
    </>
  );
}

/** The slot a request's kind fills in its card: what it asks, in the kind's own terms. */
export function slotOf(
  request: AiRequest,
  repositories?: RepositoryLookup,
  connectedOutputs?: readonly string[],
): RequestSlot {
  switch (request.kind) {
    case "workItemEdit":
      return { content: <EditContent request={request} /> };
    case "workItemDelete":
      return {
        content: <DeleteContent request={request} />,
        approveLabel: "Delete work item",
        destroys: deleteWorkItemQuestion(workItemTitleOf(request) ?? `#${request.workItemId}`),
      };
    case "globalVariable":
      return { content: <GlobalVariableContent request={request} /> };
    case "loopTemplate": {
      const proposal = loopTemplateFromRequest(request);
      return {
        content: <LoopTemplateContent proposal={proposal} />,
        approveLabel: "Approve and save",
        extraActions: (
          <Link className="btn btn-secondary btn-sm" to={reviewPath(request, proposal.templateId)}>
            Review
          </Link>
        ),
        outcome:
          request.state === "approved" && proposal.appliedVersion != null ? (
            <>
              Saved as version {proposal.appliedVersion}
              {proposal.editedBeforeSave ? ", with edits made in the Loop Editor." : ", as is."}
            </>
          ) : undefined,
      };
    }
    case "answerRun":
      return { content: <AnswerContent request={request} connectedOutputs={connectedOutputs} /> };
    case "issueComment":
      return {
        content: <IssueCommentContent request={request} />,
        outcome:
          request.state === "approved" && request.outcome ? (
            <>
              Posted: <ExternalLink href={request.outcome} />
            </>
          ) : undefined,
      };
    case "openPr":
      return {
        content: <OpenPrContent request={request} />,
        rejectConfirm:
          "The pull request is not opened, and the run continues along OnFailure with your reason as feedback.",
        rejectPlaceholder: "What should be fixed?",
      };
    case "merge":
      return {
        content: <MergeContent request={request} />,
        keyConfirm: "The pull request is merged as soon as you confirm.",
      };
    case "prComment":
      return { content: <PrCommentContent request={request} /> };
    case "createWorkItem":
      return { content: <CreateWorkItemContent request={request} repositories={repositories} /> };
    case "controlRun":
      return { content: <ControlRunContent request={request} /> };
    default:
      return { content: <GenericContent request={request} /> };
  }
}
