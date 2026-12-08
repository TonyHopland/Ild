import { describe, expect, test } from "vite-plus/test";
import { buildAccessInstructions, formatTimeLeft, mcpUrl } from "./externalAccess";

describe("buildAccessInstructions", () => {
  const access = {
    baseUrl: "https://ild.example.com",
    token: "ildg_secret",
    expiresAt: "2030-01-01T12:00:00Z",
    scope: "Full" as const,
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

  test("says what a read-only grant cannot do", () => {
    expect(buildAccessInstructions({ ...access, scope: "ReadOnly" })).toContain("read-only");
    expect(buildAccessInstructions(access)).not.toContain("read-only");
  });

  test("says a Control grant can start and reorder work and a Full one cannot", () => {
    expect(buildAccessInstructions({ ...access, scope: "Control" })).toContain(
      "start, queue or reorder any work item",
    );
    expect(buildAccessInstructions(access)).toContain("cannot start work");
  });

  test("says a Control grant's answers never refill the AI step budget", () => {
    const control = buildAccessInstructions({ ...access, scope: "Control" });
    expect(control).toContain("AI step limit");
    expect(buildAccessInstructions(access)).not.toContain("AI step limit");
  });

  test("tells every grant how to wait for a change", () => {
    for (const scope of ["ReadOnly", "Full", "Control"] as const)
      expect(buildAccessInstructions({ ...access, scope })).toContain("wait_for_workitem_changes");
  });

  test("says a Control grant can read the worktree, review and CI of any item", () => {
    const control = buildAccessInstructions({ ...access, scope: "Control" });
    expect(control).toContain("get_worktree_diff");
    expect(control).toContain("pr.failedChecks");
    expect(buildAccessInstructions(access)).not.toContain("get_worktree_diff");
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
