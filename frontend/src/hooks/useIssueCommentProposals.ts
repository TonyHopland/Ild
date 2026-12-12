import { boardHint, useProposalList, type ProposalListKind } from "./useProposalList";
import { issueCommentProposalService } from "../services/auth";
import type { IssueCommentProposal } from "../types";

const issueCommentProposals: ProposalListKind<"item", IssueCommentProposal> = {
  key: "issue-comment",
  read: (_mode, workItemId) => issueCommentProposalService.list(workItemId),
  hint: (_mode, workItemId) =>
    boardHint("IssueCommentProposalsChanged", (payload) => payload.workItemId === workItemId),
};

/**
 * The comments suggested for one work item's linked issue, whichever run or chat
 * made them, kept current by snapshot reads: on every (re)connect once the hub
 * group is joined, on a hint for this work item, and on `refresh`.
 */
export function useIssueCommentProposals(workItemId: string) {
  return useProposalList(issueCommentProposals, "item", workItemId);
}
