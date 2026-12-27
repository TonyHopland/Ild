import LoopTemplateChangeList from "../../../components/LoopTemplateChangeList";
import LoopTemplateEditList from "../../../components/LoopTemplateEditList";
import { Link } from "react-router";
import RequestDecision from "../../../components/RequestDecision";
import { loopTemplateProposalService } from "../../../services/auth";
import type { LoopTemplateProposal } from "../../../types";
import { ROUTES } from "../../../utils/constants";
import "../../../components/RequestCard.css";
import "../../../components/LoopTemplateChanges.css";

/** Who asked, worded as the request cards word it, linked while it still exists and is the viewer's to open. */
function LoopTemplateProposalSource({ proposal }: { proposal: LoopTemplateProposal }) {
  const { source } = proposal;
  if (source.kind === "run" && source.workItemId)
    return (
      <Link to={`${ROUTES.TASKBOARD}/${encodeURIComponent(source.workItemId)}`}>
        Run on #{source.workItemId}
      </Link>
    );
  if (source.kind === "run") return <>A run on another WorkItem Server</>;
  if (source.kind === "chat" && source.chatSessionId && source.linkable)
    return <Link to={`${ROUTES.CHAT}/${encodeURIComponent(source.chatSessionId)}`}>A chat</Link>;
  if (source.kind === "chat") return <>Another user's chat</>;
  if (source.kind === "external") return <>External agent “{source.grantName ?? "unknown"}”</>;
  return <>A deleted run or chat</>;
}

interface ProposalReviewBannerProps {
  proposal: LoopTemplateProposal;
  /** Back to the saved version; the proposal stays as it is. */
  onDiscard: () => void;
  /** The proposal was rejected here. */
  onRejected: () => void;
  /** A reject was refused (decided or gone stale first): re-read the proposal. */
  onRefused: () => void;
}

/**
 * Over the Loop Editor while a Loop Template Proposal is the unsaved working
 * copy: why it was proposed, where it came from and what it changes, with
 * Discard and, while it is still pending, Reject. Saving goes through the
 * editor's own Save. Once the proposal is no longer pending it says so, and a
 * save is an ordinary save.
 */
export default function ProposalReviewBanner({
  proposal,
  onDiscard,
  onRejected,
  onRefused,
}: ProposalReviewBannerProps) {
  const pending = proposal.status === "Pending";
  return (
    <section className="proposal-card proposal-review-banner" aria-label="Proposal under review">
      <div className="proposal-header proposal-review-header">
        <span>
          Reviewing a proposed change, made against version {proposal.baseVersion}. It is not saved
          until you save it.
        </span>
        <span className="proposal-source proposal-review-source">
          Asked by <LoopTemplateProposalSource proposal={proposal} />
        </span>
      </div>
      <p className="proposal-rationale">{proposal.rationale}</p>
      {!pending && (
        <p className="proposal-review-closed" role="status">
          {proposal.status === "Stale"
            ? `This proposal is Stale: the template was saved after it was made${proposal.latestVersion ? ` (it is now version ${proposal.latestVersion})` : ""}, so it can no longer be applied. Saving now saves your copy as a new version in place of that one, and anything it changed is lost.`
            : `This proposal is no longer pending (${proposal.status}). Saving now saves your copy as an ordinary new version.`}
        </p>
      )}
      <LoopTemplateChangeList changes={proposal.changes} />
      <LoopTemplateEditList proposal={proposal} />
      <div className="proposal-review-actions">
        <RequestDecision
          pending={pending}
          extraActions={
            <button type="button" className="btn btn-secondary btn-sm" onClick={onDiscard}>
              Discard
            </button>
          }
          extraActionsPlacement="first"
          extraActionsOnlyWhilePending={false}
          reject={(reason) => loopTemplateProposalService.reject(proposal.id, reason)}
          onSettled={(refusal, decided) => {
            if (decided) onRejected();
            else if (refusal !== null) onRefused();
          }}
        />
      </div>
    </section>
  );
}
