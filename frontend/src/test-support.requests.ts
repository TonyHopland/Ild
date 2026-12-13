// Requests as the server shows them, built from the proposal shapes the cards take, so a fake
// server can answer `GET /api/v1/requests` for each kind with the fixtures the tests already have.
import type {
  AiRequest,
  AiRequestState,
  GlobalVariableProposal,
  HumanInputProposal,
  LoopTemplateProposal,
  WorkItemEditProposal,
} from "./types";

type ProposalStatus = "Pending" | "Approved" | "Applied" | "Rejected" | "Stale" | "Superseded";

const stateOf = (status: ProposalStatus): AiRequestState =>
  status === "Pending"
    ? "pending"
    : status === "Approved" || status === "Applied"
      ? "approved"
      : status === "Rejected"
        ? "rejected"
        : "stale";

interface Origin {
  createdByLoopRunId: string | null;
  createdByChatSessionId: string | null;
  createdByExternalGrantId?: string | null;
  createdByRunNodeId?: string | null;
  chatReplySequence?: number | null;
}

function requesterOf(
  origin: Origin,
  source?: {
    kind: string;
    workItemId: string | null;
    linkable: boolean;
    grantName?: string | null;
  },
  workItemId: string | null = null,
): AiRequest["requester"] {
  const kind = origin.createdByLoopRunId
    ? "run"
    : origin.createdByChatSessionId
      ? "chat"
      : origin.createdByExternalGrantId
        ? "grant"
        : "run";
  return {
    kind,
    id:
      origin.createdByLoopRunId ??
      origin.createdByChatSessionId ??
      origin.createdByExternalGrantId ??
      "run-x",
    detail: null,
    workItemId: source?.workItemId ?? workItemId,
    runNodeId: origin.createdByRunNodeId ?? null,
    chatReplySequence: origin.chatReplySequence ?? null,
    ownerName: source?.kind === "chat" ? "owner" : null,
    grantName: source?.grantName ?? null,
    linkable: source?.linkable ?? false,
  };
}

function base(
  proposal: {
    id: string;
    status: ProposalStatus;
    rejectionReason: string | null;
    createdAt: string;
    decidedAt: string | null;
  },
  fields: Pick<AiRequest, "kind" | "workItemId" | "requester" | "payload" | "snapshot" | "details">,
): AiRequest {
  return {
    id: proposal.id,
    repositoryId: null,
    state: stateOf(proposal.status),
    superseded: proposal.status === "Superseded",
    decidedBy: null,
    decidedAt: proposal.decidedAt,
    reason: proposal.rejectionReason,
    outcome: null,
    failureMessage: null,
    createdAt: proposal.createdAt,
    ...fields,
  };
}

export function requestOfEdit(p: WorkItemEditProposal): AiRequest {
  const titles: Record<string, string | null> = {};
  for (const d of [...(p.proposed.addDependencies ?? []), ...(p.proposed.removeDependencies ?? [])])
    titles[d.id] = d.title;
  const { addDependencies, removeDependencies, ...proposed } = p.proposed;
  return base(p, {
    kind: "workItemEdit",
    workItemId: p.workItemId,
    requester: requesterOf(p, undefined, p.requestedByWorkItemId ?? null),
    payload: {
      ...proposed,
      addDependencies: addDependencies?.map((d) => d.id),
      removeDependencies: removeDependencies?.map((d) => d.id),
      rationale: p.rationale,
    },
    snapshot: { ...p.snapshot },
    details: { dependencyTitles: titles },
  });
}

export function requestOfHumanInput(p: HumanInputProposal): AiRequest {
  return {
    ...base(p, {
      kind: "answerRun",
      workItemId: p.workItemId,
      requester: requesterOf(p),
      payload: {
        runId: p.runId,
        runNodeId: p.runNodeId,
        output: p.output,
        text: p.text,
        rationale: p.rationale,
      },
      snapshot: null,
      details: null,
    }),
    decidedBy: p.decidedBy ? { kind: "human", name: p.decidedBy } : null,
  };
}

export function requestOfGlobalVariable(p: GlobalVariableProposal): AiRequest {
  return base(p, {
    kind: "globalVariable",
    workItemId: p.source.workItemId,
    requester: requesterOf(p, p.source),
    payload: { name: p.name, value: p.value, rationale: p.rationale },
    snapshot: { exists: p.variableExists, value: p.currentValue },
    details: null,
  });
}

/** `withDocument` is for a request read on its own: a list leaves the document out. */
export function requestOfLoopTemplate(p: LoopTemplateProposal, withDocument = false): AiRequest {
  return base(p, {
    kind: "loopTemplate",
    workItemId: p.source.workItemId,
    requester: requesterOf(p, p.source),
    payload: {
      loopTemplateId: p.templateId,
      baseVersion: p.baseVersion,
      edits: p.edits,
      rationale: p.rationale,
      ...(withDocument ? { document: p.document } : {}),
    },
    snapshot: null,
    details: {
      templateName: p.templateName,
      templateExists: p.templateExists,
      latestVersion: p.latestVersion,
      changes: p.changes,
      appliedVersion: p.appliedVersion,
      editedBeforeSave: p.editedBeforeSave,
    },
  });
}

/** A pending request from a run on work item `wi-1`, of the kind and with the parts a test gives. */
export function makeRequest(overrides: Partial<AiRequest> = {}): AiRequest {
  return {
    id: "r-1",
    kind: "workItemEdit",
    workItemId: "wi-1",
    repositoryId: null,
    requester: {
      kind: "run",
      id: "run-1",
      detail: null,
      workItemId: "wi-1",
      runNodeId: null,
      chatReplySequence: null,
      ownerName: null,
      grantName: null,
      linkable: true,
    },
    payload: { title: "A sharper title" },
    snapshot: { title: "A title" },
    details: null,
    state: "pending",
    superseded: false,
    decidedBy: null,
    decidedAt: null,
    reason: null,
    outcome: null,
    failureMessage: null,
    createdAt: "2026-09-26T10:00:00Z",
    ...overrides,
  };
}
