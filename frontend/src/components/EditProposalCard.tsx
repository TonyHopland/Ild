import { Link } from "react-router";
import { workItemService } from "../services/auth";
import { DescriptionDiff, TagsChange } from "./FieldChanges";
import ProposalDecision from "./ProposalDecision";
import type { EditProposalDependency, WorkItemEditProposal } from "../types";
import "./ProposalCard.css";
import "./EditProposalCard.css";

interface EditProposalCardProps {
  proposal: WorkItemEditProposal;
  /** Called once an approve or reject has settled, whatever its outcome, so the owner re-reads. */
  onSettled: () => void;
}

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

function Source({ proposal }: { proposal: WorkItemEditProposal }) {
  if (proposal.createdByChatSessionId) return <>Chat</>;
  if (proposal.requestedByWorkItemId)
    return (
      <>
        Loop run on{" "}
        <Link to={`/taskboard/${proposal.requestedByWorkItemId}`}>
          #{proposal.requestedByWorkItemId}
        </Link>
      </>
    );
  return null;
}

export default function EditProposalCard({ proposal, onSettled }: EditProposalCardProps) {
  const { proposed, snapshot } = proposal;
  const addedDependencies = proposed.addDependencies ?? [];
  const removedDependencies = proposed.removeDependencies ?? [];
  return (
    <div
      className={`proposal-card proposal-card--${proposal.status.toLowerCase()}`}
      data-testid="proposal-card"
    >
      <div className="proposal-header">
        <span className="proposal-heading">Proposed edit to #{proposal.workItemId}</span>
        <span className={`proposal-status proposal-status--${proposal.status.toLowerCase()}`}>
          {proposal.status}
        </span>
      </div>

      <p className="proposal-source" data-testid="proposal-source">
        Proposed by <Source proposal={proposal} />{" "}
        <time dateTime={proposal.createdAt} title={new Date(proposal.createdAt).toLocaleString()}>
          {new Date(proposal.createdAt).toLocaleString()}
        </time>
      </p>

      {proposal.rationale && <p className="proposal-rationale">{proposal.rationale}</p>}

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
        {proposed.issueUrl != null && (
          <>
            <dt>Linked issue</dt>
            <dd>
              <OverrideChange before={snapshot.issueUrl ?? null} after={proposed.issueUrl} />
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

      {proposal.status === "Rejected" && proposal.rejectionReason && (
        <p className="proposal-reason">Reason: {proposal.rejectionReason}</p>
      )}

      <ProposalDecision
        pending={proposal.status === "Pending"}
        approve={async () => {
          const approved = await workItemService.approveEditProposal(
            proposal.workItemId,
            proposal.id,
          );
          if (approved.error) throw new Error(approved.error);
        }}
        reject={(reason) =>
          workItemService.rejectEditProposal(proposal.workItemId, proposal.id, reason)
        }
        onSettled={onSettled}
      />
    </div>
  );
}
