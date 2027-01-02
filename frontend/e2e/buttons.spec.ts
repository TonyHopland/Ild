import type { Locator } from "playwright/test";
import { graph, item, reviewNode, visited } from "../src/test-fixtures/needsYou";
import { parkedRun } from "../src/test-fixtures/parkedNode";
import { runOf, visits, workItem } from "../src/test-fixtures/runs";
import { LoopRunNodeStatus, LoopRunStatus, WorkItemStatus } from "../src/types";
import { expect, test } from "./support/app";
import { expectReadableButtons } from "./support/geometry";

test.describe("button contrast", () => {
  test("work item dialog: every tab, its footer and the edit form", async ({ server, page }) => {
    // A worktree, so that no tab is disabled.
    server.items = [
      workItem({
        status: WorkItemStatus.Backlog,
        description: "Export.",
        worktreePath: "/work/tree",
      }),
    ];
    server.runs = [
      runOf({
        status: LoopRunStatus.Completed,
        nodes: visits(["start", LoopRunNodeStatus.Succeeded]),
      }),
    ];
    server.preview = { ...server.preview, configured: true };
    server.files = {
      ...server.files,
      files: [{ path: "README.md", changeStatus: "modified" }],
    };
    await page.goto("/taskboard/wi-1");
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    await expect(dialog.getByRole("button", { name: "Move to Work queue" })).toBeVisible();

    // Each tab with something it shows once it has loaded.
    const tabs: [RegExp, Locator][] = [
      [/^Overview/, dialog.getByText("Export.")],
      [/^Action/, dialog.getByRole("tabpanel", { name: /^Action/ })],
      [/^Runs/, dialog.getByRole("button", { name: "Enlarge" })],
      [/^Files/, dialog.getByRole("button", { name: "README.md" })],
      [/^Preview/, dialog.getByRole("button", { name: "Start Preview" })],
      [/^Container/, dialog.getByRole("button", { name: "Open Terminal" })],
      [/^History/, dialog.getByText("No history recorded for this item yet.")],
    ];
    await expect(dialog.getByRole("tab")).toHaveCount(tabs.length);
    for (const [name, content] of tabs) {
      await dialog.getByRole("tab", { name }).click();
      await expect(content).toBeVisible();
      await expectReadableButtons(dialog);
    }
    await dialog.getByRole("tab", { name: /^Overview/ }).click();
    await dialog.getByRole("button", { name: "Edit" }).click();
    await expect(dialog.getByRole("button", { name: "Update" })).toBeVisible();
    await expectReadableButtons(dialog);
  });

  test("work item dialog: the answers of a parked item", async ({ server, page }) => {
    server.items = [item("92")];
    server.loops[0] = { ...server.loops[0], ...graph(reviewNode) };
    server.runs = [
      parkedRun(reviewNode.id, {
        id: "run-92",
        workItemId: "92",
        loopTemplateId: "tmpl-1",
        nodes: visited("Triage", "Plan", "Review Proposal"),
      }),
    ];
    await page.goto("/taskboard/92");
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    await expect(dialog.getByRole("button", { name: "Approve" })).toBeVisible();
    await expectReadableButtons(dialog);
  });

  test("work item form", async ({ page }) => {
    await page.goto("/taskboard");
    await page.getByRole("button", { name: "New work item" }).first().click();
    const dialog = page.getByRole("dialog", { name: "New work item" });
    await expect(dialog.getByRole("button", { name: "Create and queue" })).toBeVisible();
    await expectReadableButtons(dialog);
  });
});
