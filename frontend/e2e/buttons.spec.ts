import { item } from "../src/test-fixtures/needsYou";
import { runOf, visits, workItem } from "../src/test-fixtures/runs";
import { LoopRunNodeStatus, LoopRunStatus, WorkItemStatus } from "../src/types";
import { expect, test } from "./support/app";
import { expectReadableButtons } from "./support/geometry";

test.describe("button contrast", () => {
  test("work item dialog: every tab, its footer and the edit form", async ({ server, page }) => {
    server.items = [workItem({ status: WorkItemStatus.Backlog, description: "Export." })];
    server.runs = [
      runOf({
        status: LoopRunStatus.Completed,
        nodes: visits(["start", LoopRunNodeStatus.Succeeded]),
      }),
    ];
    await page.goto("/taskboard/wi-1");
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    await expect(dialog.getByRole("button", { name: "Move to Work queue" })).toBeVisible();
    for (const name of [/^Overview/, /^Action/, /^Runs/, /^History/]) {
      await dialog.getByRole("tab", { name }).click();
      await expectReadableButtons(dialog);
    }
    await dialog.getByRole("button", { name: "Edit" }).click();
    await expectReadableButtons(dialog);
  });

  test("work item dialog: the answers of a parked item", async ({ server, page }) => {
    server.items = [item("92")];
    await page.goto("/taskboard/92");
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    server.runs = [runOf({ id: "run-92", workItemId: "92" })];
    await expect(dialog.getByRole("tab", { name: /^Action/ })).toHaveAttribute(
      "aria-selected",
      "true",
    );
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
