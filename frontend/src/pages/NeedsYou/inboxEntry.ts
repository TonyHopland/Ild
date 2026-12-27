import type { LoopRun, WorkItem, WorkItemPrStatus } from "../../types";
import {
  claimedBy,
  holderElsewhere,
  lapseOf,
  lapseReason,
  stoppedAnswering,
} from "../../utils/claim";
import { compareCreatedAt } from "../../utils/createdAt";
import type { NeedsYouEntry } from "../../utils/needsYou";
import {
  FEEDBACK_REASON,
  feedbackReasonLabel,
  feedbackReasonTone,
  isFeedbackReason,
  workItemStatusLabel,
  type Tone,
} from "../../utils/labels";
import { prStatusBadges } from "../../utils/prStatusBadges";
import { parksItem, requestKindLabel, requesterOf, requestSubjectOf } from "../../utils/requests";

/** A request that suggests a change (an edit, a variable, a template), as against one that parks a run for an answer. */
export function isAgentRequest(entry: NeedsYouEntry): boolean {
  return entry.type === "request" && !parksItem(entry.request);
}

const reasonOf = (item: WorkItem) => item.humanFeedbackReason ?? item.statusReason ?? null;

/** "Ready" only for a pull request whose state is known and that nothing known keeps from merging. */
function mergeLabel(status: WorkItemPrStatus | null | undefined): string {
  return status && !status.mergeRefusal ? "PR ready to merge" : "PR waiting for merge";
}

function requestKind({ request, item }: Extract<NeedsYouEntry, { type: "request" }>): string {
  if (request.kind === "merge") return mergeLabel(item?.prStatus);
  if (request.kind === "answerRun") return "Question";
  return requestKindLabel(request.kind);
}

/** A parked item's reason when it is free text, too long for a pill. */
export function freeReasonOf(entry: NeedsYouEntry): string | null {
  if (entry.type !== "parked" || lapseOf(entry.item)) return null;
  const reason = reasonOf(entry.item);
  return reason && !isFeedbackReason(reason) ? reason : null;
}

/** What kind of wait this is, in a word or two: Question, PR ready to merge, Node failed. */
export function kindOf(entry: NeedsYouEntry): { label: string; tone: Tone } {
  if (entry.type === "request")
    return { label: requestKind(entry), tone: isAgentRequest(entry) ? "accent" : "info" };
  const holder = holderElsewhere(entry.item);
  if (holder) return { label: claimedBy(holder.name), tone: "muted" };
  if (lapseOf(entry.item)) return { label: "Stopped answering", tone: "attention" };
  const reason = reasonOf(entry.item);
  if (reason === FEEDBACK_REASON.HumanInputNeeded) return { label: "Question", tone: "attention" };
  if (reason === FEEDBACK_REASON.PrAwaitingMerge)
    return { label: mergeLabel(entry.item.prStatus), tone: "info" };
  if (!reason) return { label: workItemStatusLabel(entry.item.status), tone: "muted" };
  return freeReasonOf(entry)
    ? { label: "Waiting for you", tone: "attention" }
    : { label: feedbackReasonLabel(reason), tone: feedbackReasonTone(reason) };
}

export function titleOf(entry: NeedsYouEntry): string {
  if (entry.type === "parked") return entry.item.title;
  const { request } = entry;
  return request.workItemTitle ?? requestSubjectOf(request)?.text ?? requestKindLabel(request.kind);
}

export function idOf(entry: NeedsYouEntry): string | null {
  const id = entry.type === "parked" ? entry.item.id : entry.request.workItemId;
  return id ? `#${id}` : null;
}

/** The first line worth reading of a message: no heading or list marks, no blank lines. */
function firstLine(text: string): string | null {
  const line = text
    .split("\n")
    .map((l) => l.replace(/^[\s#>*\-+]+/, "").trim())
    .find(Boolean);
  return line ?? null;
}

/**
 * One line saying what is asked: the parked node's prompt, the pull request's state,
 * or when neither is known, why the item waits. A free-text reason is given whole.
 * Null when there is nothing to add to the kind of wait.
 */
export function summaryOf(entry: NeedsYouEntry, prompt: string | null): string | null {
  if (entry.type === "request") {
    const { request } = entry;
    return `${requestKindLabel(request.kind)}, asked by ${requesterOf(request).text}`;
  }
  const { item } = entry;
  const lapse = lapseOf(item);
  if (lapse) return [stoppedAnswering(lapse), lapseReason(item, lapse)].filter(Boolean).join(". ");
  const free = freeReasonOf(entry);
  if (free) return free;
  const reason = reasonOf(item);
  if (reason === FEEDBACK_REASON.PrAwaitingMerge && item.prStatus)
    return prStatusBadges(item.prStatus)
      .map((badge) => badge.label)
      .join(" · ");
  const line = prompt ? firstLine(prompt) : null;
  if (line) return line;
  if (reason === FEEDBACK_REASON.NodeFailed && item.currentNodeLabel)
    return `${item.currentNodeLabel} failed`;
  if (reason === FEEDBACK_REASON.PrAwaitingMerge) return null;
  const why = reason ? feedbackReasonLabel(reason) : workItemStatusLabel(item.status);
  return why === kindOf(entry).label ? null : why;
}

const SHOWN_STEPS = 4;

/**
 * The nodes a run went through to get where it waits, oldest first, a node run again straight
 * after itself shown once. Older steps give way to an ellipsis so the path stays one line.
 */
export function pathOf(run: LoopRun): string[] {
  const visited = [...run.nodes]
    .sort((a, b) => compareCreatedAt(a.startedAt ?? "", b.startedAt ?? ""))
    .map((node) => node.nodeLabel)
    .filter((label, i, labels) => i === 0 || labels[i - 1] !== label);
  return visited.length > SHOWN_STEPS + 1
    ? ["…", ...visited.slice(visited.length - SHOWN_STEPS)]
    : visited;
}
