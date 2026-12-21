import { describe, expect, test } from "vite-plus/test";
import {
  DEFAULT_WORK_ITEM_PERMISSIONS,
  permissionStateLabel,
  summarizePermissions,
} from "../permissions";

describe("permissionStateLabel", () => {
  test("names the two states and calls anything else unknown", () => {
    expect(permissionStateLabel("allow")).toBe("Allow");
    expect(permissionStateLabel("ask")).toBe("Ask");
    expect(permissionStateLabel("deny")).toBe("Unknown");
    expect(permissionStateLabel("")).toBe("Unknown");
  });
});

describe("summarizePermissions", () => {
  test("says what is allowed and what asks first, for the defaults", () => {
    expect(summarizePermissions(DEFAULT_WORK_ITEM_PERMISSIONS)).toBe(
      "Opens PRs · comments on the PR · creates follow-up items. Asks you before merging or commenting on the issue.",
    );
  });

  test("names a single ask without a conjunction", () => {
    expect(summarizePermissions({ ...DEFAULT_WORK_ITEM_PERMISSIONS, issueComments: "allow" })).toBe(
      "Opens PRs · comments on the PR · comments on the issue · creates follow-up items. Asks you before merging.",
    );
  });

  test("leaves out the asking sentence when everything is allowed", () => {
    expect(
      summarizePermissions({
        openPr: "allow",
        merge: "allow",
        prComments: "allow",
        issueComments: "allow",
        createWorkItems: "allow",
      }),
    ).toBe(
      "Opens PRs · merges PRs · comments on the PR · comments on the issue · creates follow-up items.",
    );
  });

  test("says everything asks when nothing is allowed", () => {
    expect(
      summarizePermissions({
        openPr: "ask",
        merge: "ask",
        prComments: "ask",
        issueComments: "ask",
        createWorkItems: "ask",
      }),
    ).toBe("Asks you before doing anything.");
  });
});
