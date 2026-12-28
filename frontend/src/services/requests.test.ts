import { describe, expect, test, vi } from "vite-plus/test";
import { api } from "./api";
import { editChangesOf, loopTemplateFromRequest, requestService, requestStateOf } from "./requests";
import { makeEditProposal, makeLoopTemplateProposal } from "../test-support";
import { requestOfEdit, requestOfLoopTemplate } from "../test-support.requests";
import type { AiRequest } from "../types";

// What a request is read back into, for the cards that show it as a loop template proposal or a set of edits.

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
    expect(loopTemplateFromRequest(request({ state, superseded })).status).toBe(
      status === "Approved" ? "Applied" : status,
    );
  });

  test("a loop template request that was approved is Applied, as its card names it", () => {
    const approved = loopTemplateFromRequest(request({ state: "approved" }));
    expect(approved.status).toBe("Applied");
    expect(loopTemplateFromRequest(request({ state: "stale" })).status).toBe("Stale");
  });

  test("only a rejected request carries its reason as a rejection reason", () => {
    const reason = "Too vague.";
    expect(loopTemplateFromRequest(request({ state: "rejected", reason })).rejectionReason).toBe(
      reason,
    );
    expect(loopTemplateFromRequest(request({ state: "stale", reason })).rejectionReason).toBeNull();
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
        linkedIssueUrl: "https://example.test/i/1",
        dependencies: ["wi-6"],
      },
      rationale: "Because.",
      createdByLoopRunId: "run-1",
      createdByRunNodeId: "exec-1",
      requestedByWorkItemId: "wi-2",
    });

    expect(editChangesOf(requestOfEdit(proposal))).toMatchObject({
      proposed: proposal.proposed,
      snapshot: proposal.snapshot,
      rationale: "Because.",
    });
  });

  test("leaves out what the request did not propose and has no titles for unknown dependencies", () => {
    const shown = editChangesOf(
      request({
        payload: { title: "Only this", addDependencies: ["wi-9"], rationale: null },
        details: {},
      }),
    );

    expect(shown.proposed.description).toBeUndefined();
    expect(shown.proposed.removeDependencies).toBeNull();
    expect(shown.proposed.addDependencies).toEqual([{ id: "wi-9", title: null }]);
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

test("the requests an item's runs made are asked for by requestedByWorkItemId", async () => {
  const get = vi.spyOn(api, "get").mockResolvedValue([]);
  await requestService.list({ requestedByWorkItemId: "wi-1" });
  expect(get).toHaveBeenCalledWith("/requests?requestedByWorkItemId=wi-1");
  get.mockRestore();
});
