import type { AiRequest, WorkItem, WorkItemClaim } from "../types";
import { holderElsewhere } from "./claim";
import { compareCreatedAt } from "./createdAt";
import { parksItem } from "./requests";
import { FEEDBACK_REASON } from "./labels";

/** What the Needs you rules read of a request: the whole request on the page, only this for the number alone. */
export interface NeedsYouRequest {
  id: string;
  kind: string;
  workItemId: string | null;
  createdAt: string;
  /** The page's request carries it; the short form leaves it out. */
  repositoryId?: string | null;
}

/** What the Needs you rules read of a work item parked for a person. */
export interface NeedsYouParked {
  id: string;
  humanFeedbackReason?: string | null;
  statusReasonAt?: string | null;
  updatedAt?: string | null;
  createdAt: string;
  repositoryId: string | null;
  claim?: WorkItemClaim | null;
}

/** One thing waiting for a person: a pending request, or a run parked for them that no request explains. */
export type NeedsYouEntry<
  R extends NeedsYouRequest = AiRequest,
  P extends NeedsYouParked = WorkItem,
> =
  | {
      type: "request";
      id: string;
      at: string;
      /** Null when the request concerns no work item (a global variable or loop template change a chat or grant asked for). */
      repositoryId: string | null;
      request: R;
      /** The parked item this request is the entry for. */
      item?: P;
    }
  | { type: "parked"; id: string; at: string; repositoryId: string | null; item: P };

/** Whether another ILD holds the item, so that a person answers it there. */
export const waitsElsewhere = (entry: NeedsYouEntry<NeedsYouRequest, NeedsYouParked>): boolean =>
  entry.type === "parked" && holderElsewhere(entry.item) !== null;

/** How many entries wait for a person on this ILD. */
export const countNeedsYou = (entries: NeedsYouEntry<NeedsYouRequest, NeedsYouParked>[]): number =>
  entries.filter((entry) => !waitsElsewhere(entry)).length;

/**
 * Everything waiting for a person, newest first: every pending request, and every work item parked
 * in Needs you. An item parked by a pending request that parks it (open the pull request, merge it, answer a
 * waiting run) is that request's entry only, so it is counted once; a merge request explains the item only
 * while it waits to be merged. The page lists these and the badge counts them, from the whole request and item
 * or from the short form of each, so this is the one place the rule is written. An item another ILD holds
 * waits there: it is listed apart (`waitsElsewhere`) and not counted, and requests on it cannot be decided here.
 */
export function needsYouEntries<R extends NeedsYouRequest, P extends NeedsYouParked>(
  allRequests: R[],
  parked: P[],
): NeedsYouEntry<R, P>[] {
  const elsewhere = new Set(parked.filter(holderElsewhere).map((item) => item.id));
  const requests = allRequests.filter((r) => !r.workItemId || !elsewhere.has(r.workItemId));
  const parking = requests.filter(parksItem);
  // A merge request explains only the merge wait; the run may have gone on to another wait (a Human node) that it does not.
  const explains = (r: R, item: P) =>
    r.workItemId === item.id &&
    (r.kind !== "merge" || item.humanFeedbackReason === FEEDBACK_REASON.PrAwaitingMerge);
  const explained = (item: P) => parking.some((r) => explains(r, item));
  const entries: NeedsYouEntry<R, P>[] = [
    ...requests.map((request) => ({
      type: "request" as const,
      id: `request:${request.id}`,
      at: request.createdAt,
      repositoryId: request.repositoryId ?? null,
      request,
      item: parksItem(request) ? parked.find((item) => explains(request, item)) : undefined,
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
