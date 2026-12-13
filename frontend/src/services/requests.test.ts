import { describe, expect, test } from "vite-plus/test";
import {
  editProposalFromRequest,
  globalVariableFromRequest,
  humanInputFromRequest,
  loopTemplateFromRequest,
  requestStateOf,
} from "./requests";
import {
  makeEditProposal,
  makeGlobalVariableProposal,
  makeLoopTemplateProposal,
} from "../test-support";
import {
  requestOfEdit,
  requestOfGlobalVariable,
  requestOfHumanInput,
  requestOfLoopTemplate,
} from "../test-support.requests";
import type { AiRequest, HumanInputProposal } from "../types";

// What each kind of request is shown as in the cards that still take a proposal.

function request(overrides: Partial<AiRequest> = {}): AiRequest {
  return {
    ...requestOfEdit(makeEditProposal()),
    ...overrides,
  };
}

describe("the status a request is shown with", () => {
  test.each([
    ["pending", false, "Pending"],
    ["approved", false, "Approved"],
    ["rejected", false, "Rejected"],
    ["stale", false, "Stale"],
    ["withdrawn", false, "Stale"],
    ["stale", true, "Superseded"],
  ] as const)("%s (superseded %s) is %s", (state, superseded, status) => {
    expect(editProposalFromRequest(request({ state, superseded })).status).toBe(status);
    expect(humanInputFromRequest(request({ state, superseded })).status).toBe(status);
    expect(globalVariableFromRequest(request({ state, superseded })).status).toBe(status);
  });

  test("a loop template request that was approved is Applied, as its card names it", () => {
    const approved = loopTemplateFromRequest(request({ state: "approved" }));
    expect(approved.status).toBe("Applied");
    expect(loopTemplateFromRequest(request({ state: "stale" })).status).toBe("Stale");
  });

  test("only a rejected request carries its reason as a rejection reason", () => {
    const reason = "Too vague.";
    expect(editProposalFromRequest(request({ state: "rejected", reason })).rejectionReason).toBe(
      reason,
    );
    expect(editProposalFromRequest(request({ state: "stale", reason })).rejectionReason).toBeNull();
  });

  test("a status filter by an old name asks for the state it came from", () => {
    expect(
      ["Pending", "Approved", "Applied", "Rejected", "Stale", "Superseded"].map(requestStateOf),
    ).toEqual(["pending", "approved", "approved", "rejected", "stale", "stale"]);
  });
});

describe("a work item edit request", () => {
  test("round-trips the proposal, naming its dependencies from the titles the server gave", () => {
    const proposal = makeEditProposal({
      id: "p-9",
      workItemId: "wi-3",
      proposed: {
        title: "Sharper",
        tags: ["a"],
        useExistingBranch: true,
        linkedIssueUrl: "",
        addDependencies: [{ id: "wi-5", title: "Five" }],
        removeDependencies: [{ id: "wi-6", title: null }],
      },
      snapshot: {
        title: "Old",
        description: "d",
        tags: ["a"],
        branchNameOverride: null,
        baseBranchOverride: null,
        useExistingBranch: false,
        linkedIssueUrl: "https://example.test/i/1",
        dependencies: ["wi-6"],
      },
      rationale: "Because.",
      createdByLoopRunId: "run-1",
      createdByRunNodeId: "exec-1",
      requestedByWorkItemId: "wi-2",
    });

    expect(editProposalFromRequest(requestOfEdit(proposal))).toMatchObject({
      id: "p-9",
      workItemId: "wi-3",
      status: "Pending",
      proposed: proposal.proposed,
      snapshot: proposal.snapshot,
      rationale: "Because.",
      createdByLoopRunId: "run-1",
      createdByChatSessionId: null,
      createdByRunNodeId: "exec-1",
      requestedByWorkItemId: "wi-2",
    });
  });

  test("leaves out what the request did not propose and has no titles for unknown dependencies", () => {
    const shown = editProposalFromRequest(
      request({
        payload: { title: "Only this", addDependencies: ["wi-9"], rationale: null },
        details: {},
      }),
    );

    expect(shown.proposed.description).toBeUndefined();
    expect(shown.proposed.removeDependencies).toBeNull();
    expect(shown.proposed.addDependencies).toEqual([{ id: "wi-9", title: null }]);
  });

  test("a chat's request names the chat and its reply", () => {
    const shown = editProposalFromRequest(
      requestOfEdit(makeEditProposal({ createdByChatSessionId: "chat-1", chatReplySequence: 4 })),
    );
    expect(shown.createdByChatSessionId).toBe("chat-1");
    expect(shown.createdByLoopRunId).toBeNull();
  });
});

describe("a human input request", () => {
  const proposal: HumanInputProposal = {
    id: "hp-1",
    workItemId: "wi-1",
    runId: "run-1",
    runNodeId: "exec-1",
    output: "OnSuccess",
    text: "Ship it.",
    rationale: "Tests pass.",
    status: "Pending",
    rejectionReason: null,
    decidedBy: null,
    createdAt: "2026-10-01T10:00:00Z",
    decidedAt: null,
    createdByLoopRunId: null,
    createdByChatSessionId: "chat-1",
  };

  test("round-trips the suggestion pinned to its run and visit", () => {
    expect(humanInputFromRequest(requestOfHumanInput(proposal))).toMatchObject(proposal);
  });

  test("shows who decided and why it was rejected", () => {
    const shown = humanInputFromRequest({
      ...requestOfHumanInput({ ...proposal, status: "Rejected", rejectionReason: "No." }),
      decidedBy: { kind: "human", name: "ada" },
    });
    expect(shown).toMatchObject({ status: "Rejected", rejectionReason: "No.", decidedBy: "ada" });
  });
});

describe("a global variable request", () => {
  test("takes the variable as it was asked against for its current value", () => {
    const shown = globalVariableFromRequest(requestOfGlobalVariable(makeGlobalVariableProposal()));
    expect(shown).toMatchObject({
      name: "review_rules",
      currentValue: "Keep reviews short.\nName the file.",
      variableExists: true,
      createdByLoopRunId: "run-1",
      createdByRunNodeId: "exec-1",
      source: { kind: "run", workItemId: "wi-1", linkable: true },
    });
  });

  test("one for a variable that did not exist is a new variable", () => {
    const shown = globalVariableFromRequest(
      requestOfGlobalVariable(
        makeGlobalVariableProposal({
          currentValue: null,
          variableExists: false,
          snapshotUpdatedAt: null,
        }),
      ),
    );
    expect(shown).toMatchObject({
      currentValue: null,
      variableExists: false,
      snapshotUpdatedAt: null,
    });
  });

  test.each([
    [
      "a chat that is still there",
      { createdByLoopRunId: null, createdByChatSessionId: "chat-1" },
      { kind: "chat", workItemId: null, chatSessionId: "chat-1", linkable: false },
      "chat",
    ],
    [
      "a grant",
      { createdByLoopRunId: null, createdByExternalGrantId: "g-1" },
      {
        kind: "external",
        workItemId: null,
        chatSessionId: null,
        linkable: false,
        grantName: "Claude",
      },
      "external",
    ],
    [
      "a run that is gone",
      { createdByLoopRunId: "run-9" },
      { kind: "deleted", workItemId: null, chatSessionId: null, linkable: false },
      "deleted",
    ],
  ] as const)("its source is %s", (_name, origin, source, kind) => {
    const shown = globalVariableFromRequest(
      requestOfGlobalVariable(makeGlobalVariableProposal({ ...origin, source })),
    );
    expect(shown.source.kind).toBe(kind);
  });
});

describe("a loop template request", () => {
  test("round-trips the proposal with what the server worked out for showing it", () => {
    const proposal = makeLoopTemplateProposal({
      status: "Applied",
      appliedVersion: 4,
      editedBeforeSave: true,
      latestVersion: 4,
    });
    expect(loopTemplateFromRequest(requestOfLoopTemplate(proposal))).toMatchObject({
      id: "lp-1",
      templateId: "tpl-1",
      templateName: "Release Loop",
      baseVersion: 3,
      latestVersion: 4,
      status: "Applied",
      appliedVersion: 4,
      editedBeforeSave: true,
      changes: proposal.changes,
      document: null,
    });
  });

  test("has the whole document only when the request was read on its own", () => {
    const proposal = makeLoopTemplateProposal({ document: '{"nodes":[]}' });
    expect(loopTemplateFromRequest(requestOfLoopTemplate(proposal)).document).toBeNull();
    expect(loopTemplateFromRequest(requestOfLoopTemplate(proposal, true)).document).toBe(
      '{"nodes":[]}',
    );
  });

  test("keeps an Edit List and a template that has since been deleted", () => {
    const edits = [{ op: "setNodeField", nodeId: "n-1", field: "label", value: "Lint" }] as const;
    const shown = loopTemplateFromRequest(
      requestOfLoopTemplate(
        makeLoopTemplateProposal({
          edits: [...edits],
          templateName: null,
          templateExists: false,
          latestVersion: null,
          changes: null,
        }),
      ),
    );
    expect(shown).toMatchObject({
      edits,
      templateName: null,
      templateExists: false,
      latestVersion: null,
      changes: null,
    });
  });
});
