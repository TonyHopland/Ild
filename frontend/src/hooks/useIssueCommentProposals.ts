import { boardHint, useProposalList, type ProposalListKind } from "./useProposalList";
import { issueCommentProposalService } from "../services/auth";
import type { IssueCommentProposal } from "../types";

const issueCommentProposals: ProposalListKind<"item", IssueCommentProposal> = {
  key: "issue-comment",
  read: (_mode, workItemId) => issueCommentProposalService.list(workItemId),
  hint: (_mode, workItemId) => {
    const aboutThisItem = (payload: { kind: string; workItemId: string | null }) =>
      payload.kind === "issueComment" && payload.workItemId === workItemId;
    const hints = [
      boardHint("RequestCreated", aboutThisItem),
      boardHint("RequestDecided", aboutThisItem),
    ];
    return {
      chatSessionId: null,
      listen: (hub, changed) => {
        const stops = hints.map((hint) => hint.listen(hub, changed));
        return () => stops.forEach((stop) => stop());
      },
    };
  },
};

/**
 * The comments requested for one work item's linked issue, whichever run or chat
 * made them, kept current by snapshot reads: on every (re)connect once the hub
 * group is joined, on a hint for this work item, and on `refresh`.
 */
export function useIssueCommentProposals(workItemId: string) {
  return useProposalList(issueCommentProposals, "item", workItemId);
}
