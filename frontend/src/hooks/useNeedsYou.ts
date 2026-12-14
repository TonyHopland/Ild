import { workItemService } from "../services/auth";
import { requestService } from "../services/requests";
import { WorkItemStatus, type AiRequest, type WorkItem } from "../types";
import { compareCreatedAt } from "../utils/createdAt";
import { parksItem } from "../utils/requests";
import { usePendingRequestCount, type RequestCountKind } from "./usePendingRequestCount";

/** One thing waiting for a person: a pending request, or a run parked for them that no request explains. */
export type NeedsYouEntry =
  | {
      type: "request";
      id: string;
      at: string;
      /** Null when the request concerns no work item (a global variable or loop template change a chat or grant asked for). */
      repositoryId: string | null;
      request: AiRequest;
    }
  | { type: "parked"; id: string; at: string; repositoryId: string; item: WorkItem };

/**
 * Everything waiting for a person, newest first: every pending request, and every work item parked
 * in Needs you. An item parked by a pending request that parks it (open the pull request, merge it, answer a
 * waiting run) is that request's entry only, so it is counted once; a merge request explains the item only
 * while it waits to be merged.
 */
export function needsYouEntries(requests: AiRequest[], parked: WorkItem[]): NeedsYouEntry[] {
  const parking = requests.filter(parksItem);
  // A merge request explains only the merge wait; the run may have gone on to another wait (a Human node) that it does not.
  const explained = (item: WorkItem) =>
    parking.some(
      (r) =>
        r.workItemId === item.id &&
        (r.kind !== "merge" || item.humanFeedbackReason === "PR Awaiting Merge"),
    );
  const entries: NeedsYouEntry[] = [
    ...requests.map((request) => ({
      type: "request" as const,
      id: `request:${request.id}`,
      at: request.createdAt,
      repositoryId: request.repositoryId,
      request,
    })),
    ...parked
      .filter((item) => !explained(item))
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

/** What the Needs you list holds once read; "failed" when the server could not be read, null until it answers. */
export type NeedsYou = NeedsYouEntry[] | "failed" | null;

const needsYou: RequestCountKind<NeedsYou> = {
  key: "needs-you",
  read: async () => {
    try {
      const [requests, parked] = await Promise.all([
        requestService.list({ state: "pending" }),
        workItemService.getEveryInStatus(WorkItemStatus.HumanFeedback),
      ]);
      return needsYouEntries(requests, parked);
    } catch (err) {
      console.error(err);
      return "failed";
    }
  },
  empty: null,
  hints: ["RequestCreated", "RequestDecided", "WorkItemStateChanged"],
};

/**
 * What waits for a person across the whole board, read on every (re)connect and again whenever a
 * request is made or decided or an item changes status, on the app's shared work-item hub.
 */
export function useNeedsYou(): NeedsYou {
  return usePendingRequestCount(needsYou);
}

/** How many entries the Needs you list holds: the one number the header and the tab bar show; none until read, or when it cannot be. */
export function useNeedsYouCount(): number | null {
  const entries = useNeedsYou();
  return Array.isArray(entries) ? entries.length : null;
}
