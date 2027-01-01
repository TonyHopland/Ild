import { ROUTES } from "./constants";
import type { AiRequest } from "../types";

/** What a request asks for, in the words every list and notification uses. */
const KIND_LABELS: Record<string, string> = {
  workItemEdit: "Edit a work item",
  workItemDelete: "Delete a work item",
  globalVariable: "Change a global variable",
  loopTemplate: "Change a loop template",
  answerRun: "Answer a waiting run",
  issueComment: "Comment on the linked issue",
  openPr: "Open the pull request",
  merge: "Merge the pull request",
  prComment: "Write on the pull request",
  createWorkItem: "Create a work item",
  controlRun: "Control a run",
};

export function requestKindLabel(kind: string): string {
  return KIND_LABELS[kind] ?? kind;
}

/** The request kinds whose approval lets a run that is parked for a person go on. */
const RUN_PARKING_KINDS: readonly string[] = ["openPr", "answerRun", "merge"];

/** Whether a request is one that parks its work item in Needs you while it is pending. */
export function parksItem(request: Pick<AiRequest, "kind" | "workItemId">): boolean {
  return request.workItemId !== null && RUN_PARKING_KINDS.includes(request.kind);
}

/** Who asked, by name, and where to open them when the reader may. */
export interface RequesterName {
  text: string;
  to: string | null;
}

export function requesterOf(request: AiRequest): RequesterName {
  const { requester } = request;
  const link =
    request.kind === "globalVariable" ? `?globalRequest=${encodeURIComponent(request.id)}` : "";
  switch (requester.kind) {
    case "run":
      if (requester.onAnotherServer) return { text: "A run on another WorkItem Server", to: null };
      return requester.workItemId
        ? {
            text: `Run on #${requester.workItemId}`,
            to: `${ROUTES.TASKBOARD}/${encodeURIComponent(requester.workItemId)}${link}`,
          }
        : { text: "A deleted run", to: null };
    case "chat":
      if (requester.ownerName === null) return { text: "A deleted chat", to: null };
      return requester.linkable
        ? {
            text: requester.detail ? `Chat “${requester.detail}”` : "A chat",
            to: `${ROUTES.CHAT}/${encodeURIComponent(requester.id)}${link}`,
          }
        : { text: "Another user's chat", to: null };
    default:
      return { text: `External agent “${requester.grantName ?? "unknown"}”`, to: null };
  }
}

/** What a request is about, the most visible text of its card, and where to open it when it can. */
export interface RequestSubject {
  text: string;
  to: string | null;
}

/**
 * The subject of a request: the proposed title of a new work item, the name of a variable or
 * template, or the work item's number and title (the number alone when its title could not be
 * read). Null when it has none, or, with `itemKnown` (the work item's own Action tab), when only the item would be named.
 */
export function requestSubjectOf(request: AiRequest, itemKnown = false): RequestSubject | null {
  const payload = request.payload as { title?: string; name?: string };
  const details = (request.details ?? {}) as { templateName?: string | null };
  switch (request.kind) {
    case "createWorkItem":
      if (payload.title) return { text: payload.title, to: null };
      break;
    case "globalVariable":
      if (payload.name) return { text: payload.name, to: null };
      break;
    case "loopTemplate":
      return { text: details.templateName || "Template since deleted", to: null };
  }
  return itemKnown ? null : workItemSubjectOf(request);
}

/** What a person is asked before a work item is deleted. */
export function deleteWorkItemQuestion(title: string): string {
  return `Are you sure you want to delete "${title}"?`;
}

/** The title of the item a request concerns; a deletion still has the one it was asked with once the item is gone. */
export function workItemTitleOf(request: AiRequest): string | null {
  if (request.workItemTitle || request.kind !== "workItemDelete") return request.workItemTitle;
  return (request.snapshot as { title?: string } | null)?.title ?? null;
}

/** Whether a deletion request's item is gone, so that nothing leads to it. */
export function isItemDeleted(request: AiRequest): boolean {
  return (
    request.kind === "workItemDelete" &&
    request.state !== "pending" &&
    (request.state === "approved" || !request.workItemTitle)
  );
}

/** The work item a request concerns, as its number and title, linking to it while there is one. */
export function workItemSubjectOf(request: AiRequest): RequestSubject | null {
  if (!request.workItemId) return null;
  const title = workItemTitleOf(request);
  return {
    text: title ? `#${request.workItemId} ${title}` : `#${request.workItemId}`,
    to: isItemDeleted(request)
      ? null
      : `${ROUTES.TASKBOARD}/${encodeURIComponent(request.workItemId)}`,
  };
}
