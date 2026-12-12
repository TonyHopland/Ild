import { issueCommentProposalService } from "../services/auth";
import MarkdownRenderer from "./MarkdownRenderer";
import ProposalDecision from "./ProposalDecision";
import type { IssueCommentProposal } from "../types";
import "./ProposalCard.css";

interface IssueCommentProposalCardProps {
  proposal: IssueCommentProposal;
  /**
   * Called once an approve or reject has settled, whatever its outcome, so the
   * owner re-reads; with the server's reason when it was refused (it was decided
   * first, or the link moved on).
   */
  onSettled: (refusal: string | null) => void;
}

function Source({ proposal }: { proposal: IssueCommentProposal }) {
  if (proposal.createdByChatSessionId) return <>a chat</>;
  if (proposal.createdByExternalGrantId) return <>an external agent</>;
  return <>a loop run</>;
}

/**
 * An agent's suggested comment for the issue a work item is linked to: the full
 * text, who suggested it, the issue it goes to — and, while it is pending,
 * Approve, which posts exactly that to the tracker, or Reject with an optional
 * reason. Once decided it stays, with who decided and the posted comment's link.
 * The text cannot be edited here.
 */
export default function IssueCommentProposalCard({
  proposal,
  onSettled,
}: IssueCommentProposalCardProps) {
  const status = proposal.status.toLowerCase();

  return (
    <div className={`proposal-card proposal-card--${status}`} data-testid="proposal-card">
      <div className="proposal-header">
        <span className="proposal-heading">Suggested comment on the linked issue</span>
        <span className={`proposal-status proposal-status--${status}`}>{proposal.status}</span>
      </div>

      <p className="proposal-source" data-testid="proposal-source">
        Suggested by <Source proposal={proposal} />{" "}
        <time dateTime={proposal.createdAt} title={new Date(proposal.createdAt).toLocaleString()}>
          {new Date(proposal.createdAt).toLocaleString()}
        </time>
        {" · for "}
        <a href={proposal.issueUrl} target="_blank" rel="noopener noreferrer">
          {proposal.issueUrl}
        </a>
      </p>

      <MarkdownRenderer content={proposal.body} />

      {proposal.status === "Pending" && (
        <p className="proposal-empty">Nothing is posted until you approve it.</p>
      )}

      {proposal.status === "Approved" && (
        <p className="proposal-reason">
          Posted by {proposal.decidedBy || "a person"}
          {proposal.postedCommentUrl && (
            <>
              {": "}
              <a href={proposal.postedCommentUrl} target="_blank" rel="noopener noreferrer">
                {proposal.postedCommentUrl}
              </a>
            </>
          )}
        </p>
      )}

      {proposal.status === "Rejected" && (
        <p className="proposal-reason">
          Rejected{proposal.decidedBy ? ` by ${proposal.decidedBy}` : ""}
          {proposal.rejectionReason ? `: ${proposal.rejectionReason}` : ""}
        </p>
      )}

      {proposal.status === "Superseded" && (
        <p className="proposal-reason">
          Not posted. A newer suggestion from the same source replaced this one.
        </p>
      )}

      {proposal.status === "Stale" && (
        <p className="proposal-reason">
          Not posted.{" "}
          {proposal.failureMessage ??
            "The work item's linked issue changed since it was suggested."}
        </p>
      )}

      <ProposalDecision
        pending={proposal.status === "Pending"}
        approve={() => issueCommentProposalService.approve(proposal.id)}
        reject={(reason) => issueCommentProposalService.reject(proposal.id, reason)}
        onSettled={onSettled}
      />
    </div>
  );
}
