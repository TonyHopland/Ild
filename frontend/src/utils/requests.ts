import { ROUTES } from "./constants";
import type { AiRequest } from "../types";

/** What a request asks for, in the words every list and notification uses. */
const KIND_LABELS: Record<string, string> = {
  workItemEdit: "Edit a work item",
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
export const RUN_PARKING_KINDS: readonly string[] = ["openPr", "answerRun"];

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
  const link = request.kind === "globalVariable" ? `?globalProposal=${encodeURIComponent(request.id)}` : "";
  switch (requester.kind) {
    case "run":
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

/** The work item a request concerns, or where its run asked from: the one its card belongs to. */
export function requestTitle(request: AiRequest): string {
  const label = requestKindLabel(request.kind);
  return request.workItemId ? `${label} on #${request.workItemId}` : label;
}
