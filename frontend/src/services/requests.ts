import { api } from "./api";
import { announceRequestDecided } from "./requestDecisions";
import type {
  AiRequest,
  AiRequestState,
  EditProposalDependency,
  LoopTemplateChanges,
  LoopTemplateEdit,
  LoopTemplateProposal,
  OpenPrEdit,
  WorkItemEditChanges,
} from "../types";
import type { NeedsYouRequest } from "../utils/needsYou";

/** The status names the cards show, for the request states they come from. */
type RequestStatusName = "Pending" | "Approved" | "Rejected" | "Stale" | "Superseded";

/** What a list of requests is read for; a list needs a work item, a chat, a requesting item or `state: "pending"`. */
export interface RequestFilter {
  workItemId?: string;
  chatSessionId?: string;
  requestedByWorkItemId?: string;
  state?: AiRequestState;
  kind?: string;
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

/** What a decision that went through gives back, once whoever shows the request as pending has been told. */
function decided(id: string, request: AiRequest): AiRequest {
  announceRequestDecided(id);
  return request;
}

export const requestService = {
  /** Newest first. */
  list: async (filter: RequestFilter): Promise<AiRequest[]> => {
    const params = new URLSearchParams();
    if (filter.kind) params.set("kind", filter.kind);
    if (filter.workItemId) params.set("workItemId", filter.workItemId);
    if (filter.chatSessionId) params.set("chatSessionId", filter.chatSessionId);
    if (filter.requestedByWorkItemId)
      params.set("requestedByWorkItemId", filter.requestedByWorkItemId);
    if (filter.state) params.set("state", filter.state);
    return api.get<AiRequest[]>(`/requests?${params}`);
  },

  /** Every pending request as only what the Needs you number reads of it: no payload, requester or details, and no lookups behind it. */
  listPendingBrief: async (): Promise<NeedsYouRequest[]> =>
    api.get<NeedsYouRequest[]>("/requests?state=pending&brief=true"),

  /** With the loop template's whole proposed document. */
  get: async (id: string): Promise<AiRequest> => api.get<AiRequest>(`/requests/${id}`),

  /** With the title and description a person settled on, for a request to open a pull request they edited first. */
  approve: async (id: string, edit?: OpenPrEdit): Promise<AiRequest> =>
    decided(id, await api.post<AiRequest>(`/requests/${id}/approve`, edit ?? {})),

  reject: async (id: string, reason?: string): Promise<AiRequest> =>
    decided(id, await api.post<AiRequest>(`/requests/${id}/reject`, reason ? { reason } : {})),
};

function statusOf(request: AiRequest): RequestStatusName {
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
    (requester.kind === "run" && requester.workItemId === null && !requester.onAnotherServer) ||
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

/** What a work item edit request proposes and the item it was proposed against, naming each dependency by the title the server gave. */
export function editChangesOf(request: AiRequest): WorkItemEditChanges {
  const payload = request.payload as EditPayload;
  const snapshot = (request.snapshot ?? {}) as EditSnapshot;
  const titles = (request.details?.dependencyTitles ?? {}) as Record<string, string | null>;
  const named = (ids: string[] | null | undefined): EditProposalDependency[] | null =>
    ids ? ids.map((id) => ({ id, title: titles[id] ?? null })) : null;
  return {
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
