import { describe, expect, test } from "vite-plus/test";
import type { ActorPermissions } from "../types";
import { GRANT_PERMISSIONS } from "./actorPermissions";
import { buildAccessInstructions, formatTimeLeft, mcpUrl } from "./externalAccess";

const drivesWork: ActorPermissions = {
  createWorkItems: "allow",
  editWorkItems: "allow",
  manageRuns: "allow",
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
    expect(text).toContain("Manage runs: Allow");
    expect(text).toContain("Edit work items: Allow");
    expect(text).toContain("Scope: Own");
  });

  test("says what a read-only grant cannot do", () => {
    expect(buildAccessInstructions({ ...access, permissions: GRANT_PERMISSIONS })).toContain(
      "read-only",
    );
    expect(buildAccessInstructions(access)).not.toContain("read-only");
  });

  test("says a grant that manages runs can start and reorder work and one that does not cannot", () => {
    expect(buildAccessInstructions({ ...access, permissions: drivesWork })).toContain(
      "start, queue or reorder work items",
    );
    expect(buildAccessInstructions(access)).toContain("cannot start, queue, reorder");
  });

  test("says the answers of a grant that manages runs never refill the AI step budget", () => {
    const control = buildAccessInstructions({ ...access, permissions: drivesWork });
    expect(control).toContain("AI step limit");
    expect(buildAccessInstructions(access)).not.toContain("AI step limit");
  });

  test("describes control, merging and answering together, from Manage runs alone", () => {
    const manages = buildAccessInstructions({
      ...access,
      permissions: { ...GRANT_PERMISSIONS, manageRuns: "allow" },
    });
    expect(manages).toContain("start, queue or reorder work items");
    expect(manages).toContain("merge_pull_request");
    expect(manages).toContain("answer human-feedback stops (give input");
    expect(manages).toContain("AI step limit");

    const editOnly = buildAccessInstructions({
      ...access,
      permissions: { ...GRANT_PERMISSIONS, editWorkItems: "allow" },
    });
    expect(editOnly).toContain(
      "cannot start, queue, reorder, pause, resume, stop, merge or answer",
    );
    expect(editOnly).not.toContain("merge_pull_request");
    expect(editOnly).not.toContain("AI step limit");
  });

  test("says a variable or template change is always a request", () => {
    expect(buildAccessInstructions(access)).toContain(
      "Changing a global variable or a loop template is always a request",
    );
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
