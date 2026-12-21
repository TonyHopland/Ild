import type { AiRequest, LoopRun, WorkItem } from "../../types";
import { compareCreatedAt } from "../../utils/createdAt";
import type { NeedsYouEntry } from "../../utils/needsYou";
import {
  FEEDBACK_REASON,
  feedbackReasonLabel,
  feedbackReasonTone,
  workItemStatusLabel,
  type Tone,
} from "../../utils/labels";
import { prStatusBadges } from "../../utils/prStatusBadges";
import { parksItem, requestKindLabel, requesterOf, requestSubjectOf } from "../../utils/requests";

export const HUMAN_INPUT_NEEDED = "Human Input Needed";
export const PR_AWAITING_MERGE = "PR Awaiting Merge";

/** A request that suggests a change (an edit, a variable, a template), as against one that parks a run for an answer. */
export function isAgentRequest(entry: NeedsYouEntry): boolean {
  return entry.type === "request" && !parksItem(entry.request);
}

const reasonOf = (item: WorkItem) => item.humanFeedbackReason ?? item.statusReason ?? null;

function requestKind(request: AiRequest): string {
  if (request.kind === "merge") return "PR ready to merge";
  if (request.kind === "answerRun") return "Question";
  return requestKindLabel(request.kind);
}

/** What kind of wait this is, in a word or two: Question, PR ready to merge, Node failed. */
export function kindOf(entry: NeedsYouEntry): { label: string; tone: Tone } {
  if (entry.type === "request")
    return { label: requestKind(entry.request), tone: isAgentRequest(entry) ? "accent" : "info" };
  const reason = reasonOf(entry.item);
  if (reason === HUMAN_INPUT_NEEDED) return { label: "Question", tone: "attention" };
  if (reason === PR_AWAITING_MERGE) return { label: "PR ready to merge", tone: "info" };
  return reason
    ? { label: feedbackReasonLabel(reason), tone: feedbackReasonTone(reason) }
    : { label: workItemStatusLabel(entry.item.status), tone: "muted" };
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
 * or when neither is known, why the item waits.
 */
export function summaryOf(entry: NeedsYouEntry, prompt: string | null): string {
  if (entry.type === "request") {
    const { request } = entry;
    return `${requestKindLabel(request.kind)}, asked by ${requesterOf(request).text}`;
  }
  const { item } = entry;
  const reason = reasonOf(item);
  if (reason === PR_AWAITING_MERGE && item.prStatus)
    return prStatusBadges(item.prStatus)
      .map((badge) => badge.label)
      .join(" · ");
  const line = prompt ? firstLine(prompt) : null;
  if (line) return line;
  if (reason === FEEDBACK_REASON.NodeFailed && item.currentNodeLabel)
    return `${item.currentNodeLabel} failed`;
  return reason ? feedbackReasonLabel(reason) : workItemStatusLabel(item.status);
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
