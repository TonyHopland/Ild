import { describe, expect, test } from "vite-plus/test";
import type { ActorPermissions } from "../types";
import { GRANT_PERMISSIONS } from "./actorPermissions";
import { buildAccessInstructions, formatTimeLeft, mcpUrl } from "./externalAccess";

const drivesWork: ActorPermissions = {
  actOnWorkItems: "allow",
  createWorkItems: "allow",
  controlRuns: "allow",
  answerRuns: "allow",
  changeGlobalVariables: "ask",
  changeLoopTemplates: "ask",
  scope: "own",
};
const createsOnly: ActorPermissions = { ...GRANT_PERMISSIONS, createWorkItems: "allow" };

describe("buildAccessInstructions", () => {
  const access = {
    baseUrl: "https://ild.example.com",
    token: "ildg_secret",
    expiresAt: "2030-01-01T12:00:00Z",
    permissions: createsOnly,
  };

  test("names the base URL, the token, both transports and the discovery document", () => {
    const text = buildAccessInstructions(access);

    expect(text).toContain("Base URL: https://ild.example.com");
    expect(text).toContain("Token: ildg_secret");
    expect(text).toContain('"Authorization: Bearer ildg_secret"');
    expect(text).toContain("https://ild.example.com/api/v1/agent/...");
    expect(text).toContain(mcpUrl(access.baseUrl));
    expect(text).toContain("https://ild.example.com/api/v1/agent/_about");
    expect(text).toContain("2030-01-01T12:00:00.000Z");
  });

  test("lists every permission and the scope the grant holds", () => {
    const text = buildAccessInstructions({ ...access, permissions: drivesWork });
    expect(text).toContain("Control runs: Allow");
    expect(text).toContain("Change variables: Ask");
    expect(text).toContain("Scope: Own");
  });

  test("says what a read-only grant cannot do", () => {
    expect(buildAccessInstructions({ ...access, permissions: GRANT_PERMISSIONS })).toContain(
      "read-only",
    );
    expect(buildAccessInstructions(access)).not.toContain("read-only");
  });

  test("says a grant that controls runs can start and reorder work and one that does not cannot", () => {
    expect(buildAccessInstructions({ ...access, permissions: drivesWork })).toContain(
      "start, queue or reorder work items",
    );
    expect(buildAccessInstructions(access)).toContain("cannot start, queue, reorder");
  });

  test("says the answers of a grant that controls runs never refill the AI step budget", () => {
    const control = buildAccessInstructions({ ...access, permissions: drivesWork });
    expect(control).toContain("AI step limit");
    expect(buildAccessInstructions(access)).not.toContain("AI step limit");
  });

  test("describes control and answering separately, each from its own permission", () => {
    const controlOnly = buildAccessInstructions({
      ...access,
      permissions: { ...GRANT_PERMISSIONS, controlRuns: "allow" },
    });
    expect(controlOnly).toContain("start, queue or reorder work items");
    expect(controlOnly).toContain("cannot answer human-feedback stops");
    expect(controlOnly).not.toContain("AI step limit");

    const answerOnly = buildAccessInstructions({
      ...access,
      permissions: { ...GRANT_PERMISSIONS, answerRuns: "allow" },
    });
    expect(answerOnly).toContain("cannot start, queue, reorder");
    expect(answerOnly).not.toContain("start, queue or reorder work items");
    expect(answerOnly).toContain("answer human-feedback stops (give input");
    expect(answerOnly).toContain("AI step limit");
  });

  test("describes merging from Act on work items, not from Control runs", () => {
    const controlOnly = buildAccessInstructions({
      ...access,
      permissions: { ...GRANT_PERMISSIONS, controlRuns: "allow" },
    });
    expect(controlOnly).toContain("cannot merge pull requests");
    expect(controlOnly).not.toContain("merge_pull_request");

    const actOnly = buildAccessInstructions({
      ...access,
      permissions: { ...GRANT_PERMISSIONS, actOnWorkItems: "allow" },
    });
    expect(actOnly).toContain("merge_pull_request");
    expect(actOnly).not.toContain("cannot merge pull requests");
  });

  test("tells every grant how a tool answers and where to read its permissions", () => {
    for (const permissions of [GRANT_PERMISSIONS, createsOnly, drivesWork]) {
      const text = buildAccessInstructions({ ...access, permissions });
      expect(text).toContain("get_permissions");
      expect(text).toContain("creates a request and answers that it is waiting");
      expect(text).not.toContain("propos");
    }
  });

  test("tells every grant how to wait for a change", () => {
    for (const permissions of [GRANT_PERMISSIONS, createsOnly, drivesWork])
      expect(buildAccessInstructions({ ...access, permissions })).toContain(
        "wait_for_workitem_changes",
      );
  });

  test("never offers any grant a worktree read", () => {
    for (const permissions of [GRANT_PERMISSIONS, createsOnly, drivesWork])
      expect(buildAccessInstructions({ ...access, permissions })).not.toContain(
        "get_worktree_diff",
      );
  });
});

describe("formatTimeLeft", () => {
  const now = Date.parse("2030-01-01T00:00:00Z");

  test.each([
    ["2029-12-31T23:59:00Z", "expired"],
    ["2030-01-01T00:00:30Z", "1 min left"],
    ["2030-01-01T00:45:00Z", "45 min left"],
    ["2030-01-01T02:05:00Z", "2 h 5 min left"],
    ["2030-01-03T03:00:00Z", "2 d 3 h left"],
  ])("%s reads %s", (expiresAt, expected) => {
    expect(formatTimeLeft(expiresAt, now)).toBe(expected);
  });
});
