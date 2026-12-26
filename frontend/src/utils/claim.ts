import { WorkItemStatus, type ClaimHolder, type ClaimLapse, type WorkItem } from "../types";
import { feedbackReasonLabel, isFeedbackReason } from "./labels";

/** How often what shows an item of another ILD is read again: its heartbeats are not announced. */
export const CLAIM_REFRESH_MS = 60_000;

/** The other ILD that holds the item, which is read-only here meanwhile; null when this ILD or none holds it. */
export function holderElsewhere(item: Pick<WorkItem, "claim">): ClaimHolder | null {
  return item.claim && !item.claim.isMine ? item.claim.holder : null;
}

/**
 * The claim on the item that timed out, while that is still what a person has to know about it. This
 * ILD's own is not, when it takes the item back by itself or still has the run.
 */
export function lapseOf(
  item: Pick<WorkItem, "claim" | "status" | "currentLoopRunId">,
): ClaimLapse | null {
  const lapse = item.claim?.holder ? null : (item.claim?.lapsed ?? null);
  if (!lapse?.wasMine) return lapse;
  return item.status === WorkItemStatus.HumanFeedback && !item.currentLoopRunId ? lapse : null;
}

export const claimedBy = (name: string) => `Claimed by ${name}`;

export const runIsOn = (name: string) => `This run is on ${name}`;

/** Said where an item's run would show, when the run is or was on another ILD; null when it is not. */
export function runElsewhere(
  item: Pick<WorkItem, "claim" | "status" | "currentLoopRunId">,
): string | null {
  const holder = holderElsewhere(item);
  if (holder) return runIsOn(holder.name);
  const lapse = lapseOf(item);
  return lapse && !lapse.wasMine ? `This run was on ${lapse.name}` : null;
}

export const stoppedAnswering = (lapse: ClaimLapse) =>
  `${lapse.wasMine ? "This ILD" : lapse.name} stopped answering`;

/** What the item waited for when its ILD stopped answering, or what the server says about it. */
export function lapseReason(item: Pick<WorkItem, "statusReason">, lapse: ClaimLapse) {
  const said = `${lapse.name} stopped answering.`;
  const reason = item.statusReason ?? "";
  const rest = (reason.startsWith(said) ? reason.slice(said.length) : reason).trim();
  return isFeedbackReason(rest) ? `It waited for you: ${feedbackReasonLabel(rest)}` : rest || null;
}

/** The item's page on the ILD that holds it, when that one says where it is. */
export function itemUrlOn(holder: ClaimHolder, itemId: string): string | null {
  if (!holder.url || !/^https?:\/\//i.test(holder.url)) return null;
  return `${holder.url.replace(/\/+$/, "")}/taskboard/${encodeURIComponent(itemId)}`;
}
