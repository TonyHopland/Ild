import { api } from "./api";
import type {
  AiRequest,
  AiRequestState,
  EditProposalDependency,
  GlobalVariableProposal,
  HumanInputProposal,
  LoopTemplateChanges,
  LoopTemplateEdit,
  LoopTemplateProposal,
  WorkItemEditProposal,
} from "../types";

/** The proposal status names the cards show, for the request states they come from. */
type ProposalStatusName = "Pending" | "Approved" | "Rejected" | "Stale" | "Superseded";

/** What a list of requests is read for; a list needs a work item, a chat, a grant, a requesting item or `pending`. */
export interface RequestFilter {
  workItemId?: string;
  chatSessionId?: string;
  requestedByWorkItemId?: string;
  state?: AiRequestState;
  kind: string;
}

/** The old status names a caller may still filter by, as the request state they ask for. */
export function requestStateOf(status: string): AiRequestState {
  switch (status) {
    case "Pending":
      return "pending";
    case "Approved":
    case "Applied":
      return "approved";
    case "Rejected":
      return "rejected";
    default:
      return "stale";
  }
}

export const requestService = {
  /** Newest first. */
  list: async (filter: RequestFilter): Promise<AiRequest[]> => {
    const params = new URLSearchParams({ kind: filter.kind });
    if (filter.workItemId) params.set("workItemId", filter.workItemId);
    if (filter.chatSessionId) params.set("chatSessionId", filter.chatSessionId);
    if (filter.requestedByWorkItemId)
      params.set("requestedByWorkItemId", filter.requestedByWorkItemId);
    if (filter.state) params.set("state", filter.state);
    return api.get<AiRequest[]>(`/requests?${params}`);
  },

  /** With the loop template's whole proposed document. */
  get: async (id: string): Promise<AiRequest> => api.get<AiRequest>(`/requests/${id}`),

  approve: async (id: string): Promise<AiRequest> =>
    api.post<AiRequest>(`/requests/${id}/approve`, {}),

  reject: async (id: string, reason?: string): Promise<AiRequest> =>
    api.post<AiRequest>(`/requests/${id}/reject`, reason ? { reason } : {}),
};

function statusOf(request: AiRequest): ProposalStatusName {
  if (request.superseded) return "Superseded";
  switch (request.state) {
    case "approved":
      return "Approved";
    case "rejected":
      return "Rejected";
    case "pending":
      return "Pending";
    default:
      return "Stale";
  }
}

const rejectionOf = (request: AiRequest) => (request.state === "rejected" ? request.reason : null);

const fromRun = (request: AiRequest) =>
  request.requester.kind === "run" ? request.requester.id : null;
const fromChat = (request: AiRequest) =>
  request.requester.kind === "chat" ? request.requester.id : null;
const fromGrant = (request: AiRequest) =>
  request.requester.kind === "grant" ? request.requester.id : null;

/** Where it came from, as the cards link it; "deleted" once the run or chat that asked is gone. */
function sourceOf(request: AiRequest) {
  const { requester } = request;
  const gone =
    (requester.kind === "run" && requester.workItemId === null) ||
    (requester.kind === "chat" && requester.ownerName === null);
  return {
    kind: (gone
      ? "deleted"
      : requester.kind === "run"
        ? "run"
        : requester.kind === "chat"
          ? "chat"
          : "external") as "run" | "chat" | "external" | "deleted",
    workItemId: requester.workItemId,
    chatSessionId: requester.kind === "chat" ? requester.id : null,
    grantId: requester.kind === "grant" ? requester.id : null,
    grantName: requester.grantName,
    linkable: requester.linkable,
  };
}

interface EditPayload {
  title?: string | null;
  description?: string | null;
  tags?: string[] | null;
  branchNameOverride?: string | null;
  baseBranchOverride?: string | null;
  useExistingBranch?: boolean | null;
  linkedIssueUrl?: string | null;
  addDependencies?: string[] | null;
  removeDependencies?: string[] | null;
  rationale?: string | null;
}

interface EditSnapshot {
  title?: string | null;
  description?: string | null;
  tags?: string[] | null;
  branchNameOverride?: string | null;
  baseBranchOverride?: string | null;
  useExistingBranch?: boolean | null;
  linkedIssueUrl?: string | null;
  dependencies?: string[] | null;
}

/** A work item edit request, read back into the proposal its card shows. */
export function editProposalFromRequest(request: AiRequest): WorkItemEditProposal {
  const payload = request.payload as EditPayload;
  const snapshot = (request.snapshot ?? {}) as EditSnapshot;
  const titles = (request.details?.dependencyTitles ?? {}) as Record<string, string | null>;
  const named = (ids: string[] | null | undefined): EditProposalDependency[] | null =>
    ids ? ids.map((id) => ({ id, title: titles[id] ?? null })) : null;
  return {
    id: request.id,
    workItemId: request.workItemId ?? "",
    status: statusOf(request),
    proposed: {
      title: payload.title,
      description: payload.description,
      tags: payload.tags,
      branchNameOverride: payload.branchNameOverride,
      baseBranchOverride: payload.baseBranchOverride,
      useExistingBranch: payload.useExistingBranch,
      addDependencies: named(payload.addDependencies),
      removeDependencies: named(payload.removeDependencies),
      linkedIssueUrl: payload.linkedIssueUrl,
    },
    snapshot: {
      title: snapshot.title ?? null,
      description: snapshot.description ?? null,
      tags: snapshot.tags ?? null,
      branchNameOverride: snapshot.branchNameOverride ?? null,
      baseBranchOverride: snapshot.baseBranchOverride ?? null,
      useExistingBranch: snapshot.useExistingBranch,
      dependencies: snapshot.dependencies,
      linkedIssueUrl: snapshot.linkedIssueUrl,
    },
    rationale: payload.rationale ?? null,
    rejectionReason: rejectionOf(request),
    createdByLoopRunId: fromRun(request),
    createdByChatSessionId: fromChat(request),
    createdByRunNodeId: request.requester.runNodeId,
    chatReplySequence: request.requester.chatReplySequence,
    requestedByWorkItemId: request.requester.workItemId,
    createdAt: request.createdAt,
    decidedAt: request.decidedAt,
  };
}

/** A human input request (an answer for a parked run), read back into the proposal its card shows. */
export function humanInputFromRequest(request: AiRequest): HumanInputProposal {
  const payload = request.payload as {
    runId?: string;
    runNodeId?: string;
    output?: string;
    text?: string;
    rationale?: string;
  };
  return {
    id: request.id,
    workItemId: request.workItemId ?? "",
    runId: payload.runId ?? "",
    runNodeId: payload.runNodeId ?? "",
    output: payload.output ?? "",
    text: payload.text ?? "",
    rationale: payload.rationale ?? "",
    status: statusOf(request),
    rejectionReason: rejectionOf(request),
    decidedBy: request.decidedBy?.name ?? null,
    createdAt: request.createdAt,
    decidedAt: request.decidedAt,
    createdByLoopRunId: fromRun(request),
    createdByChatSessionId: fromChat(request),
    createdByExternalGrantId: fromGrant(request),
  };
}

/** A global variable request, read back into the proposal its card shows. */
export function globalVariableFromRequest(request: AiRequest): GlobalVariableProposal {
  const payload = request.payload as { name?: string; value?: string; rationale?: string };
  const snapshot = (request.snapshot ?? {}) as { exists?: boolean; value?: string | null };
  const exists = snapshot.exists === true;
  return {
    id: request.id,
    name: payload.name ?? "",
    value: payload.value ?? "",
    rationale: payload.rationale ?? "",
    status: statusOf(request),
    rejectionReason: rejectionOf(request),
    createdAt: request.createdAt,
    decidedAt: request.decidedAt,
    // The variable as it was when asked: a request goes stale if it changed, so this is its current value while pending.
    snapshotUpdatedAt: exists ? request.createdAt : null,
    currentValue: exists ? (snapshot.value ?? "") : null,
    variableExists: exists,
    createdByLoopRunId: fromRun(request),
    createdByRunNodeId: request.requester.runNodeId,
    createdByChatSessionId: fromChat(request),
    createdByExternalGrantId: fromGrant(request),
    chatReplySequence: request.requester.chatReplySequence,
    source: sourceOf(request),
  };
}

/** A loop template request, read back into the proposal its card and the editor's review show. */
export function loopTemplateFromRequest(request: AiRequest): LoopTemplateProposal {
  const payload = request.payload as {
    loopTemplateId?: string;
    baseVersion?: number;
    edits?: LoopTemplateEdit[] | null;
    rationale?: string;
    document?: string | null;
  };
  const details = (request.details ?? {}) as {
    templateName?: string | null;
    templateExists?: boolean;
    latestVersion?: number | null;
    changes?: LoopTemplateChanges | null;
    appliedVersion?: number | null;
    editedBeforeSave?: boolean;
  };
  const status = statusOf(request);
  return {
    id: request.id,
    templateId: payload.loopTemplateId ?? "",
    templateName: details.templateName ?? null,
    templateExists: details.templateExists ?? true,
    baseVersion: payload.baseVersion ?? 0,
    latestVersion: details.latestVersion ?? null,
    rationale: payload.rationale ?? "",
    status: status === "Approved" ? "Applied" : status,
    editedBeforeSave: details.editedBeforeSave ?? false,
    appliedVersion: details.appliedVersion ?? null,
    rejectionReason: rejectionOf(request),
    createdAt: request.createdAt,
    decidedAt: request.decidedAt,
    createdByLoopRunId: fromRun(request),
    createdByRunNodeId: request.requester.runNodeId,
    createdByChatSessionId: fromChat(request),
    createdByExternalGrantId: fromGrant(request),
    chatReplySequence: request.requester.chatReplySequence,
    source: sourceOf(request),
    changes: details.changes ?? null,
    edits: payload.edits ?? null,
    document: payload.document ?? null,
  };
}
