import { expect, test } from "./support/app";

test.describe("loop editor", () => {
  test("a new loop stays open after its first save", async ({ server, page }) => {
    await page.goto("/loop-editor");
    await page.getByRole("button", { name: "New Template" }).click();
    await page.getByLabel("Template name").fill("Release loop");
    const canvas = page.locator(".react-flow__pane");
    for (const [type, x] of [
      ["Start", 250],
      ["Cleanup", 650],
    ] as const)
      await page
        .locator(".palette-item", { hasText: type })
        .dragTo(canvas, { targetPosition: { x, y: 300 } });
    const nodes = page.locator(".react-flow__node");
    await nodes
      .filter({ hasText: "Start" })
      .getByTestId("source-handle-success")
      .dragTo(nodes.filter({ hasText: "Cleanup" }).getByTestId("target-handle"));
    await page.getByRole("button", { name: "Connect" }).click();
    await page.getByRole("button", { name: "Save", exact: true }).click();
    await page.getByRole("button", { name: "Save changes" }).click();
    await expect(page).toHaveURL("/loop-editor/tmpl-new");
    await expect(page.getByRole("heading", { name: "Release loop" })).toBeVisible();
    await expect(nodes).toHaveCount(2);
    expect(server.writes.map((w) => w.call)).toContain("POST /looptemplates");
  });

  test("three selected nodes can be grouped", async ({ page }) => {
    await page.goto("/loop-editor/tmpl-1");
    const group = page.getByRole("button", { name: /^Group/ });
    for (const label of ["Plan", "Build", "Run tests"])
      await page
        .locator(".react-flow__node", { hasText: label })
        .click({ modifiers: ["ControlOrMeta"] });
    await expect(page.locator(".react-flow__node.selected")).toHaveCount(3);
    await group.click();
    await page.getByLabel("Group name").fill("Delivery");
    await page.getByRole("button", { name: "Create group" }).click();
    const frame = page.locator(".loop-group");
    await expect(frame).toBeVisible();
    await expect(frame).toContainText("Delivery");
  });

  test("Undo layout appears only after Tidy up", async ({ page }) => {
    test.fixme(true, "#106: Undo layout is always shown, only disabled before Tidy up");
    await page.goto("/loop-editor/tmpl-1");
    const undo = page.getByRole("button", { name: "Undo layout" });
    await expect(page.getByRole("button", { name: "Tidy up" })).toBeVisible();
    await expect(undo).toBeHidden();
    await page.getByRole("button", { name: "Tidy up" }).click();
    await expect(undo).toBeVisible();
  });
});
