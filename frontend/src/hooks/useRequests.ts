import { anyOf, boardHint, useProposalList, type ProposalListKind } from "./useProposalList";
import { requestService, type RequestFilter } from "../services/requests";
import type { AiRequest } from "../types";

const requests: ProposalListKind<"list", AiRequest> = {
  key: "requests",
  // The filter travels as the list's id, so a filter written inline keeps one subscription and read.
  read: (_mode, filter) => requestService.list(JSON.parse(filter) as RequestFilter),
  // A hint names the item a request concerns (none for some kinds), not the run or chat that asked, so only a list of
  // one item's requests can tell which hints are its own.
  hint: (_mode, filter) => {
    const { workItemId, requestedByWorkItemId, chatSessionId } = JSON.parse(
      filter,
    ) as RequestFilter;
    const onlyThisItem = Boolean(workItemId) && !requestedByWorkItemId && !chatSessionId;
    const aboutThisList = (payload: { workItemId: string | null }) =>
      !onlyThisItem || payload.workItemId === null || payload.workItemId === workItemId;
    return anyOf([
      boardHint("RequestCreated", aboutThisList),
      boardHint("RequestDecided", aboutThisList),
    ]);
  },
};

/**
 * The requests a filter names, newest first, kept current by snapshot reads: on every
 * (re)connect once the hub group is joined, on a request hint about it, and on `refresh`.
 * All are heard on the app's shared work-item hub.
 */
export function useRequests(filter: RequestFilter) {
  const { proposals, refresh } = useProposalList(requests, "list", JSON.stringify(filter));
  return { requests: proposals, refresh };
}
