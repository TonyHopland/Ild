import type { Locator, Page } from "playwright/test";
import { expect, test } from "./support/app";
import { box } from "./support/geometry";
import { chatSession } from "./support/data";

const node = (page: Page, label: string) => page.locator(".react-flow__node", { hasText: label });

const select = async (page: Page, labels: string[]) => {
  for (const label of labels) await node(page, label).click({ modifiers: ["ControlOrMeta"] });
};

/** The loop's first three nodes, framed in a collapsed group. */
const grouped = (server: { loops: { nodes: { label: string; config: object }[] }[] }) => {
  for (const member of server.loops[0].nodes.slice(0, 3))
    member.config = {
      ...member.config,
      __group: { id: "g1", name: "Delivery", collapsed: true },
    };
};

/** The node's centre is at the pointer, give or take what its own size differs from the default. */
async function expectAtPointer(dropped: Locator, pointer: { x: number; y: number }) {
  await expect
    .poll(async () => {
      const found = await dropped.boundingBox();
      if (!found) return "not dropped";
      const dx = found.x + found.width / 2 - pointer.x;
      const dy = found.y + found.height / 2 - pointer.y;
      return Math.abs(dx) < found.width / 4 && Math.abs(dy) < found.height / 4
        ? "at the pointer"
        : `${dx}, ${dy} away`;
    })
    .toBe("at the pointer");
}

async function expectViewOnly(page: Page, group: Locator) {
  await expect(group).toHaveClass(/loop-group-expanded/);
  await expect(page.getByRole("button", { name: /More actions for group/ })).toHaveCount(0);
}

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
    const hint = page.getByText("Select nodes (Shift+drag) to group them");
    const group = page.getByRole("button", { name: /^Group/ });
    await expect(hint).toBeVisible();
    await select(page, ["Plan"]);
    await expect(group).toHaveCount(0);
    await expect(hint).toHaveCount(0);
    await select(page, ["Build", "Run tests"]);
    await expect(page.locator(".react-flow__node.selected")).toHaveCount(3);
    await expect(group).toHaveText("Group 3 nodes");
    await group.click();
    await page.getByLabel("Group name").fill("Delivery");
    await page.getByRole("button", { name: "Create group" }).click();
    const frame = page.locator(".loop-group");
    await expect(frame).toBeVisible();
    await expect(frame).toContainText("Delivery");
  });

  test("nodes selected with Shift+drag can be grouped", async ({ page }) => {
    await page.goto("/loop-editor/tmpl-1");
    const pane = await box(page.locator(".react-flow__pane"));
    await expect(node(page, "Plan")).toBeVisible();
    await page.keyboard.down("Shift");
    await page.mouse.move(pane.x + 5, pane.y + pane.height / 4);
    await page.mouse.down();
    await page.mouse.move(pane.x + pane.width - 5, pane.y + pane.height - 5, { steps: 5 });
    await page.mouse.up();
    await page.keyboard.up("Shift");
    await expect(page.getByRole("button", { name: /^Group \d+ nodes$/ })).toBeVisible();
  });

  test("Undo layout appears only after Tidy up", async ({ page }) => {
    await page.goto("/loop-editor/tmpl-1");
    const undo = page.getByRole("button", { name: "Undo layout" });
    await expect(page.getByRole("button", { name: "Tidy up" })).toBeVisible();
    await expect(undo).toBeHidden();
    await page.getByRole("button", { name: "Tidy up" }).click();
    await expect(undo).toBeVisible();
    await undo.click();
    await expect(undo).toBeHidden();
    await expect(page.locator(".loop-editor-header")).toContainText("Saved");

    await page.getByRole("button", { name: "Tidy up" }).click();
    await expect(undo).toBeVisible();
    // Hovering waits for the node to stop moving: Tidy up ends by fitting the view.
    await node(page, "Plan").hover();
    const moved = await box(node(page, "Plan"));
    await page.mouse.down();
    await page.mouse.move(moved.x + moved.width / 2 + 60, moved.y + moved.height / 2 + 70, {
      steps: 4,
    });
    await page.mouse.up();
    await expect(undo).toBeHidden();
  });

  test("Ctrl+F finds a node before the canvas is touched", async ({ page }) => {
    await page.goto("/loop-editor/tmpl-1");
    await expect(node(page, "Plan")).toBeVisible();
    await page.keyboard.press("ControlOrMeta+f");
    await expect(page.getByRole("searchbox", { name: "Find a node" })).toBeFocused();
  });

  for (const zoom of [0, 2]) {
    test(`a dropped node lands at the pointer, zoomed in ${zoom} times`, async ({ page }) => {
      await page.goto("/loop-editor/tmpl-1");
      await expect(node(page, "Plan")).toBeVisible();
      const viewport = page.locator(".react-flow__viewport");
      for (let i = 0; i < zoom; i++) {
        const before = await viewport.getAttribute("style");
        await page.getByRole("button", { name: "Zoom In" }).click();
        await expect(viewport).not.toHaveAttribute("style", before!);
      }
      const pane = await box(page.locator(".react-flow__pane"));
      const at = { x: Math.round(pane.width * 0.6), y: Math.round(pane.height * 0.75) };
      await page
        .locator(".palette-item", { hasText: "Human" })
        .dragTo(page.locator(".react-flow__pane"), { targetPosition: at });

      await expectAtPointer(node(page, "Human"), { x: pane.x + at.x, y: pane.y + at.y });
    });
  }

  test("an old version has the loop's name, and its group opens", async ({ server, page }) => {
    grouped(server);
    server.versions = [1];
    await page.goto("/loop-editor/tmpl-1");
    await page.getByRole("button", { name: "Versions", exact: true }).click();
    await page.locator(".version-history-item", { hasText: "v1" }).click();
    const header = page.locator(".loop-editor-header");
    await expect(header.getByRole("heading", { name: "Feature loop" })).toBeVisible();
    await expect(header.locator(".loop-editor-header-version")).toHaveText("v1");

    await page.getByRole("button", { name: "Expand group Delivery" }).click();
    await expectViewOnly(page, page.locator(".loop-group"));

    // Two loose nodes, which an editable loop would offer to group.
    const loose = server.loops[0].nodes.slice(3, 5).map((member) => member.label);
    await select(page, loose);
    await expect(page.locator(".react-flow__node.selected")).toHaveCount(2);
    await expect(page.getByRole("button", { name: /^Group/ })).toHaveCount(0);
  });

  test("the first node dropped on a new loop stays at the pointer", async ({ page }) => {
    await page.goto("/loop-editor");
    await page.getByRole("button", { name: "New Template" }).click();
    const pane = page.locator(".react-flow__pane");
    const frame = await box(pane);
    const at = { x: 250, y: 300 };
    await page.locator(".palette-item", { hasText: "Start" }).dragTo(pane, { targetPosition: at });

    // Visible once measured, which is when a queued fit would move the view.
    await expectAtPointer(node(page, "Start"), { x: frame.x + at.x, y: frame.y + at.y });
    await expect(page.locator(".react-flow__viewport")).toHaveAttribute(
      "style",
      /translate\(0px, 0px\) scale\(1\)/,
    );
  });

  test("a document applied to an empty canvas is fitted into view", async ({ server, page }) => {
    server.chats = [chatSession()];
    await page.goto("/loop-editor");
    await page.getByRole("button", { name: "New Template" }).click();
    await page.getByRole("button", { name: "Open chat" }).click();
    await page.getByRole("button", { name: "Chat list" }).click();
    await page.getByText("Release notes").click();
    await expect.poll(() => server.invoked("SubscribeToChat")).toBe(true);

    const farAway = (id: string, type: string, x: number) => ({
      id,
      type,
      label: `Far ${type}`,
      config: { __pos: { x, y: 4000 } },
    });
    const document = JSON.stringify({
      $schema: "ild-loop-template/v2",
      name: "From chat",
      description: "",
      recoveryPolicy: "AutoResume",
      nodes: [farAway("a", "Start", 4000), farAway("b", "Cleanup", 4400)],
      edges: [],
    });
    // Sent until the editor's own hub connection is there to hear it.
    await expect(async () => {
      server.push("chat", "ChatLoopUpdate", { chatSessionId: "chat-1", document });
      await expect(node(page, "Far Start")).toBeAttached({ timeout: 500 });
    }).toPass();

    await expect(node(page, "Far Start")).toBeInViewport();
    await expect(node(page, "Far Cleanup")).toBeInViewport();
  });

  test("a group opens on a phone", { tag: "@phone" }, async ({ server, page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    grouped(server);
    await page.goto("/loop-editor/tmpl-1");
    // The box itself, not only its button.
    await page.locator(".loop-group-count").click();
    await expectViewOnly(page, page.locator(".loop-group"));
    await page.getByRole("button", { name: "Collapse group Delivery" }).click();
    await expect(page.locator(".loop-group")).toHaveClass(/loop-group-collapsed/);
  });
});
