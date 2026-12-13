import { Link } from "react-router";
import { editProposalFromRequest, loopTemplateFromRequest } from "../services/requests";
import { ROUTES } from "../utils/constants";
import { outputLabel } from "./feedbackAnswers";
import { DescriptionDiff, TagsChange } from "./FieldChanges";
import LoopTemplateChangeList from "./LoopTemplateChangeList";
import LoopTemplateEditList from "./LoopTemplateEditList";
import MarkdownRenderer from "./MarkdownRenderer";
import type { AiRequest, EditProposalDependency, LoopTemplateProposal } from "../types";
import "./LoopTemplateChanges.css";

/** Where the Loop Editor opens a loop template request as its unsaved working copy. */
export function reviewPath(request: Pick<AiRequest, "id">, templateId: string) {
  return `${ROUTES.LOOP_EDITOR}/${encodeURIComponent(templateId)}?proposal=${encodeURIComponent(request.id)}`;
}

/** What a kind adds to the card around its content. */
export interface RequestSlot {
  /** What the request asks, below the heading. */
  content: React.ReactNode;
  /** What Approve says when the kind is not just "Approve". */
  approveLabel?: string;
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
  const { proposed, snapshot, rationale } = editProposalFromRequest(request);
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
        {proposed.useExistingBranch != null && (
          <>
            <dt>Continue existing branch</dt>
            <dd>
              <div className="edit-proposal-values">
                <span className="edit-proposal-old">
                  {snapshot.useExistingBranch ? "yes" : "no"}
                </span>
                <span aria-hidden="true">→</span>
                <span className="edit-proposal-new">
                  {proposed.useExistingBranch ? "yes" : "no"}
                </span>
              </div>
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

function GlobalVariableContent({ request }: { request: AiRequest }) {
  const payload = request.payload as { name?: string; value?: string; rationale?: string };
  const snapshot = (request.snapshot ?? {}) as { exists?: boolean; value?: string | null };
  const exists = snapshot.exists === true;
  return (
    <>
      <p className="request-subject">
        <code>{payload.name}</code>
      </p>
      <Rationale text={payload.rationale} />
      {!exists && <p className="gv-proposal-new">New variable</p>}
      <DescriptionDiff before={exists ? (snapshot.value ?? "") : ""} after={payload.value ?? ""} />
    </>
  );
}

function LoopTemplateContent({ proposal }: { proposal: LoopTemplateProposal }) {
  return (
    <>
      <p className="request-subject">
        {proposal.templateName ? (
          <strong>{proposal.templateName}</strong>
        ) : (
          "Template since deleted"
        )}
        , made against version {proposal.baseVersion}
      </p>
      <Rationale text={proposal.rationale} />
      <LoopTemplateChangeList changes={proposal.changes} />
      <LoopTemplateEditList proposal={proposal} />
    </>
  );
}

function AnswerContent({ request }: { request: AiRequest }) {
  const payload = request.payload as { output?: string; text?: string; rationale?: string };
  return (
    <>
      <p className="request-subject">
        Answer: <strong>{outputLabel(payload.output ?? "")}</strong>
      </p>
      <Rationale text={payload.rationale} />
      {payload.text ? <MarkdownRenderer content={payload.text} /> : <Empty>No comment</Empty>}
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

function OpenPrContent({ request }: { request: AiRequest }) {
  const payload = request.payload as {
    branch?: string;
    target?: string;
    title?: string;
    body?: string;
  };
  return (
    <>
      <p className="request-subject">
        <code>{payload.branch}</code> → <code>{payload.target}</code>
      </p>
      <p>
        <strong>{payload.title}</strong>
      </p>
      {payload.body ? <MarkdownRenderer content={payload.body} /> : <Empty>No description</Empty>}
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

/** The slot a request's kind fills in its card: what it asks, in the kind's own terms. */
export function slotOf(request: AiRequest): RequestSlot {
  switch (request.kind) {
    case "workItemEdit":
      return { content: <EditContent request={request} /> };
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
              {proposal.editedBeforeSave ? ", with edits made in the Loop Editor" : ", as is"}.
            </>
          ) : undefined,
      };
    }
    case "answerRun":
      return { content: <AnswerContent request={request} /> };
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
      return { content: <OpenPrContent request={request} /> };
    case "merge":
      return { content: <MergeContent request={request} /> };
    case "prComment":
      return { content: <PrCommentContent request={request} /> };
    default:
      return { content: <GenericContent request={request} /> };
  }
}
