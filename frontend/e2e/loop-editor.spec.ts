import type { Locator, Page } from "playwright/test";
import { expect, test } from "./support/app";
import { box } from "./support/geometry";
import { chatSession } from "./support/data";
import { EdgeType, NodeType, type LoopTemplate } from "../src/types";

const node = (page: Page, label: string) => page.locator(".react-flow__node", { hasText: label });

const selected = (page: Page) => page.locator(".react-flow__node.selected");

const tool = (page: Page, name: string) =>
  page.locator(".node-palette").getByRole("button", { name, exact: true });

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

const line = (page: Page, id: string) => page.locator(`.react-flow__edge[data-id="${id}"]`);

/** As a click on the line itself, wherever its path runs. */
const clickLine = (page: Page, id: string) => line(page, id).dispatchEvent("click");

const save = async (page: Page) => {
  await page.getByRole("button", { name: "Save", exact: true }).click();
  await page.getByRole("button", { name: "Save changes" }).click();
};

/** Plan and Build in a collapsed group, both with a failure edge to "Never visited". */
const merged = (server: { loops: LoopTemplate[] }) => {
  const feature = server.loops[0];
  for (const member of feature.nodes.filter((n) => ["plan", "build"].includes(n.id)))
    member.config = {
      ...member.config,
      __group: { id: "g1", name: "Delivery", collapsed: true },
    };
  feature.edges = [
    ...feature.edges,
    {
      id: "e-side-2",
      sourceNodeId: "build",
      targetNodeId: "unused",
      edgeType: EdgeType.OnFailure,
    },
  ];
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

  test("Shift+click selects nodes and removes one, and the rest can be grouped", async ({
    page,
  }) => {
    await page.goto("/loop-editor/tmpl-1");
    for (const label of ["Plan", "Build", "Run tests"])
      await node(page, label).click({ modifiers: ["Shift"] });
    await expect(selected(page)).toHaveCount(3);
    for (const label of ["Plan", "Build", "Run tests"]) {
      const card = node(page, label).locator(".loop-node");
      await expect(card).toHaveCSS("outline-style", "solid");
      await expect(card).toHaveCSS("opacity", "1");
    }
    await node(page, "Build").click({ modifiers: ["Shift"] });
    await expect(node(page, "Build").locator(".loop-node")).toHaveCSS("outline-style", "none");
    await expect(selected(page)).toHaveCount(2);
    await expect(page.getByRole("dialog")).toHaveCount(0);

    await tool(page, "Group").click();
    await expect(page.locator(".loop-group-prompt")).toContainText("2 nodes");
    await page.getByLabel("Group name").fill("Delivery");
    await page.getByRole("button", { name: "Create group" }).click();
    const frame = page.locator(".loop-group");
    await expect(frame).toContainText("Delivery");
    await expect(frame).toContainText("2 nodes");
    await expect(page.locator(".loop-group-prompt")).toHaveCount(0);
  });

  test("a Shift+click that slips a few pixels toggles the node and leaves it in place", async ({
    page,
  }) => {
    await page.goto("/loop-editor/tmpl-1");
    await node(page, "Plan").click({ modifiers: ["Shift"] });
    const slip = async () => {
      const at = await box(node(page, "Build"));
      await page.keyboard.down("Shift");
      await page.mouse.move(at.x + at.width / 2, at.y + at.height / 2);
      await page.mouse.down();
      await page.mouse.move(at.x + at.width / 2 + 3, at.y + at.height / 2 + 3);
      await page.mouse.up();
      await page.keyboard.up("Shift");
      return at;
    };
    const before = await slip();
    await expect(selected(page)).toHaveCount(2);
    expect(await box(node(page, "Build"))).toEqual(before);
    await slip();
    await expect(selected(page)).toHaveCount(1);
    expect(await box(node(page, "Build"))).toEqual(before);
    await expect(page.getByRole("dialog")).toHaveCount(0);
  });

  test("Ctrl/Cmd+click selects nodes, and the delete key removes a selected one", async ({
    page,
  }) => {
    await page.goto("/loop-editor/tmpl-1");
    await select(page, ["Plan", "Build"]);
    await expect(selected(page)).toHaveCount(2);
    await select(page, ["Build"]);
    await expect(selected(page)).toHaveCount(1);
    await expect(page.getByRole("dialog")).toHaveCount(0);
    const count = await page.locator(".react-flow__node").count();
    await page.keyboard.press("Backspace");
    await expect(page.locator(".react-flow__node")).toHaveCount(count - 1);
    await expect(node(page, "Plan")).toHaveCount(0);
  });

  test("Shift+drag selects with a box, and Shift+click then removes a node from it", async ({
    page,
  }) => {
    await page.goto("/loop-editor/tmpl-1");
    const pane = await box(page.locator(".react-flow__pane"));
    await expect(node(page, "Plan")).toBeVisible();
    await page.keyboard.down("Shift");
    await page.mouse.move(pane.x + 5, pane.y + pane.height / 4);
    await page.mouse.down();
    // Within 40px of an edge React Flow pans for as long as the drag lasts, which can carry "Plan" off the canvas.
    await page.mouse.move(pane.x + pane.width - 60, pane.y + pane.height - 60, { steps: 5 });
    await page.mouse.up();
    await page.keyboard.up("Shift");
    await expect(node(page, "Plan")).toHaveClass(/selected/);
    const count = await selected(page).count();
    expect(count).toBeGreaterThan(1);

    await node(page, "Plan").click({ modifiers: ["Shift"] });
    await expect(selected(page)).toHaveCount(count - 1);
    await expect(node(page, "Plan")).not.toHaveClass(/selected/);
    await expect(page.getByRole("dialog")).toHaveCount(0);

    await tool(page, "Group").click();
    await expect(page.getByLabel("Group name")).toBeVisible();
    await expect(page.locator(".loop-group-prompt")).toContainText(`${count - 1} nodes`);
  });

  test("the toolbar's buttons never move or change width", async ({ page }) => {
    await page.goto("/loop-editor/tmpl-1");
    await expect(node(page, "Plan")).toBeVisible();
    const buttons = () =>
      Promise.all(
        ["Tidy up", "Undo layout", "Group", "Find"].map(async (name) => {
          const { x, y, width } = await box(tool(page, name));
          return { name, x, y, width };
        }),
      );
    const initial = await buttons();
    await expect(tool(page, "Undo layout")).toBeDisabled();
    await expect(tool(page, "Group")).toBeEnabled();

    await node(page, "Plan").click({ modifiers: ["Shift"] });
    await expect(selected(page)).toHaveCount(1);
    expect(await buttons()).toEqual(initial);
    for (const label of ["Build", "Run tests"])
      await node(page, label).click({ modifiers: ["Shift"] });
    await expect(selected(page)).toHaveCount(3);
    expect(await buttons()).toEqual(initial);
    await tool(page, "Group").click();
    await expect(page.getByLabel("Group name")).toBeVisible();
    expect(await buttons()).toEqual(initial);

    await tool(page, "Tidy up").click();
    await expect(tool(page, "Undo layout")).toBeEnabled();
    expect(await buttons()).toEqual(initial);
    await tool(page, "Undo layout").click();
    await expect(tool(page, "Undo layout")).toBeDisabled();
    expect(await buttons()).toEqual(initial);
  });

  test("Group with too few nodes says how to select, below the toolbar", async ({ page }) => {
    await page.goto("/loop-editor/tmpl-1");
    const message = page.getByRole("status").filter({ hasText: "Shift+click the nodes" });
    const toolbar = page.locator(".node-palette");
    await expect(node(page, "Plan")).toBeVisible();
    const before = await box(toolbar);

    await tool(page, "Group").click();
    await expect(message).toHaveText(
      "Shift+click the nodes you want to group, or Shift+drag around them.",
    );
    expect(await box(toolbar)).toEqual(before);
    expect((await box(message)).y).toBeGreaterThan(before.y + before.height);
    await page.getByRole("button", { name: "Dismiss" }).click();
    await expect(message).toHaveCount(0);

    await tool(page, "Group").click();
    await page.keyboard.press("Escape");
    await expect(message).toHaveCount(0);

    await tool(page, "Group").click();
    await node(page, "Plan").click({ modifiers: ["Shift"] });
    await expect(message).toBeVisible();
    await node(page, "Build").click({ modifiers: ["Shift"] });
    await expect(message).toHaveCount(0);
    await expect(page.getByLabel("Group name")).toHaveCount(0);

    await tool(page, "Group").click();
    await expect(page.getByLabel("Group name")).toBeFocused();
    await node(page, "Build").click({ modifiers: ["Shift"] });
    await expect(message).toBeVisible();
    await expect(page.getByLabel("Group name")).toHaveCount(0);
  });

  test("Group says when the selected nodes are already in a group", async ({ page }) => {
    await page.goto("/loop-editor/tmpl-1");
    await select(page, ["Plan", "Build"]);
    await tool(page, "Group").click();
    await page.getByLabel("Group name").fill("Delivery");
    await page.getByRole("button", { name: "Create group" }).click();
    await expect(page.locator(".loop-group")).toContainText("Delivery");
    await select(page, ["Plan", "Build"]);

    const message = page.getByRole("status").filter({ hasText: "already" });
    await tool(page, "Group").click();
    await expect(message).toHaveText("The selected nodes are already in a group.");
    await node(page, "Run tests").click({ modifiers: ["Shift"] });
    await expect(message).toHaveText(
      "Some selected nodes are already in a group. Shift+click the nodes you want to group, or Shift+drag around them.",
    );
    // Selected nodes a closed group hides are not spoken of.
    await page.getByRole("button", { name: "Collapse group Delivery" }).click();
    await expect(page.getByRole("status").filter({ hasText: "Shift+click the nodes" })).toHaveText(
      "Shift+click the nodes you want to group, or Shift+drag around them.",
    );
  });

  test("Undo layout is disabled again once a node is moved by hand", async ({ page }) => {
    await page.goto("/loop-editor/tmpl-1");
    const undo = tool(page, "Undo layout");
    await tool(page, "Tidy up").click();
    await undo.click();
    await expect(undo).toBeDisabled();
    await expect(page.locator(".loop-editor-header")).toContainText("Saved");

    await tool(page, "Tidy up").click();
    await expect(undo).toBeEnabled();
    // Tidy up ends by animating the view, which can start after the hover: a press then lands on
    // the empty canvas and pans it. Such a miss leaves Undo enabled, so drag until the node is hit.
    await expect(async () => {
      await node(page, "Plan").hover();
      const moved = await box(node(page, "Plan"));
      await page.mouse.down();
      await page.mouse.move(moved.x + moved.width / 2 + 60, moved.y + moved.height / 2 + 70, {
        steps: 4,
      });
      await page.mouse.up();
      await expect(undo).toBeDisabled({ timeout: 1000 });
    }).toPass();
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
    await expect(tool(page, "Group")).toBeDisabled();
    await expect(tool(page, "Undo layout")).toBeDisabled();
    await expect(tool(page, "Tidy up")).toBeDisabled();
    await expect(tool(page, "Find")).toBeEnabled();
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

  test("a line for several connections can't be deleted, a line for one can", async ({
    server,
    page,
  }) => {
    merged(server);
    await page.goto("/loop-editor/tmpl-1");
    // The two failure edges are one line, under the first one's id.
    await expect(line(page, "e-side")).toBeAttached();
    await expect(line(page, "e-side-2")).toHaveCount(0);
    // A line into the box that stands for one connection.
    await clickLine(page, "e-start");
    await expect(line(page, "e-start")).toHaveClass(/selected/);
    await page.keyboard.press("Backspace");
    await expect(line(page, "e-start")).toHaveCount(0);

    await clickLine(page, "e-side");
    await page.keyboard.press("Backspace");
    await page.keyboard.press("Delete");

    await page.getByRole("button", { name: "Expand group Delivery" }).click();
    await expect(line(page, "e-side")).toBeAttached();
    await expect(line(page, "e-side-2")).toBeAttached();
  });

  test("an edge picked inside a group is let go when the group closes", async ({
    server,
    page,
  }) => {
    merged(server);
    await page.goto("/loop-editor/tmpl-1");
    await page.getByRole("button", { name: "Expand group Delivery" }).click();
    await clickLine(page, "e-plan");
    await expect(page.locator(".edge-info-value").first()).toBeVisible();
    await page.getByRole("button", { name: "Collapse group Delivery" }).click();
    await expect(page.locator(".edge-info-value")).toHaveCount(0);
    await page.keyboard.press("Delete");
    await page.keyboard.press("Backspace");
    await page.getByRole("button", { name: "Expand group Delivery" }).click();
    await expect(line(page, "e-plan")).toBeAttached();
  });

  test("Delete in node search keeps the selected connection", async ({ page }) => {
    await page.goto("/loop-editor/tmpl-1");
    await clickLine(page, "e-plan");
    await expect(page.locator(".edge-delete-panel")).toBeVisible();

    await page.keyboard.press("ControlOrMeta+f");
    await page.keyboard.type("Plan");
    await page.keyboard.press("Home");
    await page.keyboard.press("Delete");
    await expect(page.getByRole("searchbox", { name: "Find a node" })).toHaveValue("lan");
    await expect(line(page, "e-plan")).toBeAttached();
    await expect(page.locator(".edge-delete-panel")).toBeVisible();

    await page.locator(".loop-canvas-container").focus();
    await page.keyboard.press("Delete");
    await expect(line(page, "e-plan")).toHaveCount(0);
  });

  test("deleting a node removes every connection to a collapsed group", async ({
    server,
    page,
  }) => {
    merged(server);
    await page.goto("/loop-editor/tmpl-1");
    await select(page, ["Never visited"]);
    await page.keyboard.press("Backspace");
    await expect(node(page, "Never visited")).toHaveCount(0);
    await save(page);

    await expect
      .poll(() => server.writes.map((w) => w.call))
      .toContain("PUT /looptemplates/tmpl-1");
    const { body } = server.writes.find((w) => w.call === "PUT /looptemplates/tmpl-1")!;
    expect(body.edges.map((edge: { id: string }) => edge.id)).toEqual([
      "e-start",
      "e-plan",
      "e-build",
      "e-pass",
      "e-fail",
    ]);
  });

  test("a text cleared in a node's settings is saved as empty", async ({ server, page }) => {
    const fields = [
      { type: NodeType.Human, key: "prompt", field: "Human Prompt" },
      { type: NodeType.Prompt, key: "prompt", field: "Prompt" },
      { type: NodeType.PR, key: "prDescriptionTemplate", field: "PR Description Template" },
    ];
    const loop = server.loops[1];
    loop.nodes.push(
      ...fields.map(({ type, key }, i) => ({
        id: type,
        type,
        label: `${type} step`,
        config: { [key]: "Old text", __pos: { x: 300, y: i * 160 } },
      })),
    );
    const chain = ["start", ...fields.map(({ type }) => type), "cleanup"];
    loop.edges = chain.slice(1).map((target, i) => ({
      id: `e${i}`,
      sourceNodeId: chain[i],
      targetNodeId: target,
      edgeType: EdgeType.OnSuccess,
    }));
    await page.goto("/loop-editor/tmpl-2");
    for (const { type, field } of fields) {
      await node(page, `${type} step`).click();
      await page.getByRole("textbox", { name: field, exact: true }).fill("");
      await page.locator(".node-settings-btn-save").click();
    }
    await save(page);

    await expect
      .poll(() => server.writes.map((w) => w.call))
      .toContain("PUT /looptemplates/tmpl-2");
    const { body } = server.writes.find((w) => w.call === "PUT /looptemplates/tmpl-2")!;
    for (const { type, key } of fields) {
      const saved = body.nodes.find((n: { id: string }) => n.id === type);
      expect(saved.config[key], type).toBe("");
    }
  });

  test("a node pushed aside is put back after save and reload", async ({ server, page }) => {
    merged(server);
    // Under where the open group's frame will be, and clear of its closed box.
    server.loops[0].nodes.find((n) => n.id === "unused")!.config = { __pos: { x: 440, y: 160 } };
    await page.goto("/loop-editor/tmpl-1");
    const pushed = node(page, "Never visited");
    const home = /translate\(440px, 160px\)/;
    await expect(pushed).toHaveAttribute("style", home);
    await page.getByRole("button", { name: "Expand group Delivery" }).click();
    await expect(pushed).not.toHaveAttribute("style", home);
    await expect(page.locator(".loop-editor-header")).toContainText("Saved");
    await save(page);
    await expect.poll(() => server.loops[0].version).toBe(4);

    await page.reload();
    await expect(page.locator(".loop-group")).toHaveClass(/loop-group-expanded/);
    await expect(page.locator(".loop-editor-header")).toContainText("Saved");
    await page.getByRole("button", { name: "Collapse group Delivery" }).click();
    await expect(pushed).toHaveAttribute("style", home);
    await expect(page.locator(".loop-editor-header")).toContainText("Saved");
  });

  test("a pushed node moved by hand stays there when the group closes", async ({
    server,
    page,
  }) => {
    merged(server);
    server.loops[0].nodes.find((n) => n.id === "unused")!.config = { __pos: { x: 440, y: 160 } };
    await page.goto("/loop-editor/tmpl-1");
    await page.getByRole("button", { name: "Expand group Delivery" }).click();
    const pushed = node(page, "Never visited");
    await pushed.hover();
    const at = await box(pushed);
    await page.mouse.down();
    await page.mouse.move(at.x + at.width / 2 + 40, at.y + at.height / 2 + 120, { steps: 4 });
    await page.mouse.up();
    const put = await pushed.getAttribute("style");
    const transform = /translate\([^)]*\)/.exec(put!)![0];
    await page.getByRole("button", { name: "Collapse group Delivery" }).click();
    await expect.poll(async () => await pushed.getAttribute("style")).toContain(transform);
  });
});
