import { workItemService } from "../services/auth";
import { requestService } from "../services/requests";
import { WorkItemStatus, type AiRequest, type WorkItem } from "../types";
import { compareCreatedAt } from "../utils/createdAt";
import { parksItem } from "../utils/requests";
import { usePendingProposalCount, type ProposalCountKind } from "./usePendingProposalCount";

/** One thing waiting for a person: a pending request, or a run parked for them that no request explains. */
export type NeedsYouEntry =
  | {
      type: "request";
      id: string;
      at: string;
      /** Null for a request that concerns no repository (a global variable, a loop template). */
      repositoryId: string | null;
      request: AiRequest;
    }
  | { type: "parked"; id: string; at: string; repositoryId: string; item: WorkItem };

/**
 * Everything waiting for a person, newest first: every pending request, and every work item parked
 * in Needs you. An item parked by a pending request that parks it (open the pull request, answer a
 * waiting run) is that request's entry only, so it is counted once.
 */
export function needsYouEntries(requests: AiRequest[], parked: WorkItem[]): NeedsYouEntry[] {
  const parkedByRequest = new Set(requests.filter(parksItem).map((r) => r.workItemId));
  const entries: NeedsYouEntry[] = [
    ...requests.map((request) => ({
      type: "request" as const,
      id: `request:${request.id}`,
      at: request.createdAt,
      repositoryId: request.repositoryId,
      request,
    })),
    ...parked
      .filter((item) => !parkedByRequest.has(item.id))
      .map((item) => ({
        type: "parked" as const,
        id: `parked:${item.id}`,
        at: item.statusReasonAt ?? item.updatedAt ?? item.createdAt,
        repositoryId: item.repositoryId,
        item,
      })),
  ];
  return entries.sort((a, b) => compareCreatedAt(b.at, a.at) || (a.id < b.id ? -1 : 1));
}

// null until the server has answered, and after a read that fails, so the
// badge shows no number rather than a guessed one.
const needsYou: ProposalCountKind<NeedsYouEntry[] | null> = {
  key: "needs-you",
  read: async () => {
    const [requests, parked] = await Promise.all([
      requestService.list({ state: "pending" }),
      workItemService.getEveryInStatus(WorkItemStatus.HumanFeedback),
    ]);
    return needsYouEntries(requests, parked);
  },
  empty: null,
  hints: ["RequestCreated", "RequestDecided", "WorkItemStateChanged"],
};

/**
 * What waits for a person across the whole board, read on every (re)connect and again whenever a
 * request is made or decided or an item changes status, on the app's shared work-item hub.
 * Null until the server has answered.
 */
export function useNeedsYou(): NeedsYouEntry[] | null {
  return usePendingProposalCount(needsYou);
}

/** How many entries the Needs you list holds: the one number the header and the tab bar show. */
export function useNeedsYouCount(): number | null {
  return useNeedsYou()?.length ?? null;
}
