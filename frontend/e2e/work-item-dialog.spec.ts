import { graph, groupedGraph, runOf, visits, visitsOf, workItem } from "../src/test-fixtures/runs";
import { makeRequest } from "../src/test-support.requests";
import { EdgeType, LoopRunNodeStatus, LoopRunStatus, NodeType, WorkItemStatus } from "../src/types";
import type { Locator, Page } from "playwright/test";
import { expect, test, type FakeServer } from "./support/app";
import { ask } from "./support/ask";
import {
  box,
  expectClearOfChat,
  expectInside,
  expectNoSidewaysScroll,
  expectOnScreen,
  expectTouchable,
} from "./support/geometry";

const description = `## Goal\n\n${"The export button downloads every row of the table. ".repeat(20)}`;

test.describe("work item dialog, Overview", () => {
  test.beforeEach(async ({ server, page }) => {
    server.items = [
      workItem({
        status: WorkItemStatus.Backlog,
        description,
        currentLoopRunId: null,
        latestLoopRunId: null,
      }),
    ];
    await page.goto("/taskboard/wi-1");
  });

  test(
    "Edit belongs to the Overview and the footer stays put",
    { tag: "@phone" },
    async ({ page }) => {
      const dialog = page.getByRole("dialog", { name: "Work item details" });
      const footer = dialog.locator(".wiv2-footer");
      const edit = dialog.getByRole("button", { name: "Edit" });
      const move = footer.getByRole("button", { name: "Move to Work queue" });
      await expectInside(edit, footer);
      const [left, before] = [await box(edit), await box(move)];
      expect(left.y).toBe(before.y);
      expect(left.x + left.width).toBeLessThanOrEqual(before.x);
      await expectClearOfChat(page, footer.getByRole("button"));

      await dialog.getByRole("tab", { name: "History" }).click();

      await expect(edit).toBeHidden();
      const after = await box(move);
      // A phone's buttons share the row, so Move takes over Edit's room there.
      if (page.viewportSize()!.width < 768) {
        expect(after.x + after.width).toBeCloseTo(before.x + before.width, 0);
        expect(after.y).toBe(before.y);
      } else expect(after).toEqual(before);
    },
  );

  test("Edit keeps each column where the Overview has it", async ({ page }) => {
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    const columns = async () =>
      Promise.all(
        [".wiv2-overview-main", ".wiv2-overview-aside"].map(async (column) => {
          const { x, width } = await box(dialog.locator(`${column}:visible`));
          return { x, width };
        }),
      );
    await expect(dialog.locator(".wiv2-description")).toBeVisible();
    const viewed = await columns();
    const bar = async () => {
      const { y, height } = await box(dialog.locator(".wiv2-footer"));
      return { y, height };
    };
    const edit = dialog.getByRole("button", { name: "Edit" });
    const viewedBar = await bar();
    const { height } = await box(edit);

    await edit.click();

    await expect(dialog.getByLabel("Title")).toBeVisible();
    expect(await columns()).toEqual(viewed);
    expect(await bar()).toEqual(viewedBar);
    expect((await box(dialog.getByRole("button", { name: "Update" }))).height).toBe(height);
    const [main, aside] = [".wiv2-overview-main", ".wiv2-overview-aside"].map((c) =>
      dialog.locator(`${c}:visible`),
    );
    for (const label of ["Title", "Description"])
      await expect(main.getByLabel(label)).toBeVisible();
    await expect(main.getByRole("radiogroup", { name: "Loop" })).toBeVisible();
    for (const label of ["Repository", "Branch name (optional)", "Tags", "Linked issue (optional)"])
      await expect(aside.getByLabel(label)).toBeVisible();
  });

  test(
    "each attachment keeps its actions on one line, with Remove in one column",
    { tag: "@phone" },
    async ({ server, page }) => {
      const file = (id: string, fileName: string, contentType: string) => ({
        id,
        fileName,
        contentType,
        sizeBytes: 12_345,
        createdAt: "2026-06-01T10:00:00Z",
      });
      const long = "screenshot-of-the-export-dialog-with-every-option-expanded-".repeat(2);
      server.items[0].attachments = [
        file("a", "a.png", "image/png"),
        file("b", `${long}.png`, "image/png"),
        file("c", "b.log", "text/plain"),
        file("d", `${long}.log`, "text/plain"),
      ];
      server.items[0].agentUploadedAttachmentIds = ["b"];
      await page.reload();

      const rows = page.locator(".wiv2-attach-list-entry");
      await expect(rows).toHaveCount(4);
      const removeAt: number[] = [];
      for (const row of await rows.all()) {
        await expectInside(row.getByRole("button"), row);
        const tops = [];
        for (const button of await row.getByRole("button").all()) tops.push((await box(button)).y);
        expect(new Set(tops).size).toBe(1);
        removeAt.push((await box(row.getByRole("button", { name: /^Remove/ }))).x);
      }
      expect(new Set(removeAt).size).toBe(1);
    },
  );

  test(
    "Edit's buttons stay on the screen, and after a refused save on one row clear of the chat button",
    { tag: "@phone" },
    async ({ page }) => {
      await page.route("**/api/v1/workitems/wi-1", (route) =>
        route.request().method() === "PUT"
          ? route.fulfill({ status: 400, json: { error: "Limit reached." } })
          : route.fallback(),
      );
      const dialog = page.getByRole("dialog", { name: "Work item details" });
      await dialog.getByRole("button", { name: "Edit" }).click();
      const actions = dialog.getByRole("button", { name: /^(Delete|Cancel|Update)$/ });
      await expectOnScreen(page, actions);
      await expectNoSidewaysScroll(page, dialog);
      await dialog.getByRole("button", { name: "Update" }).click();
      await expect(dialog.getByRole("alert")).toContainText("Limit reached.");

      await expect(actions).toHaveCount(3);
      const rows = await Promise.all((await actions.all()).map(async (a) => (await box(a)).y));
      expect(new Set(rows).size).toBe(1);
      await expectClearOfChat(page, actions);
    },
  );

  test("the footer makes room on the left for a chat button moved there", async ({ page }) => {
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    await dialog.getByRole("button", { name: "Edit" }).click();
    const remove = dialog.getByRole("button", { name: "Delete" });
    const from = await box(page.getByRole("button", { name: "Open chat" }));
    const onto = await box(remove);

    await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
    await page.mouse.down();
    await page.mouse.move(onto.x + onto.width / 2, onto.y + onto.height / 2, { steps: 5 });
    await page.mouse.up();

    await expectClearOfChat(page, dialog.getByRole("button", { name: /^(Delete|Cancel|Update)$/ }));
    const update = await box(dialog.getByRole("button", { name: "Update" }));
    const content = await box(dialog.locator(".wiv2-overview-aside:visible"));
    expect(Math.abs(update.x + update.width - (content.x + content.width))).toBeLessThanOrEqual(1);
  });

  test(
    "the description fills its container's width, and nothing overflows horizontally",
    { tag: "@phone" },
    async ({ server, page }) => {
      const branch = `feature/${"export-every-row-of-the-table-".repeat(4)}`;
      server.items[0].branchNameOverride = branch;
      await page.reload();

      const dialog = page.getByRole("dialog", { name: "Work item details" });
      const container = await box(dialog.locator(".wiv2-overview-main:visible"));
      const text = await box(dialog.locator(".wiv2-description p"));
      expect(text.width).toBeGreaterThan(container.width * 0.95);
      await expectInside(dialog.getByText(branch), dialog.locator(".wiv2-overview-aside:visible"));
      await expectNoSidewaysScroll(page, dialog);
    },
  );
});

test.describe("work item dialog, answers while the item is read again", () => {
  const claimSeenAt = (minute: number) => ({
    isMine: true,
    lapsed: null,
    holder: {
      name: "Example ILD",
      url: null,
      lastSeenAt: `2026-06-01T10:0${minute}:00Z`,
      expiresAt: `2026-06-01T10:1${minute}:00Z`,
    },
  });
  const frames = (page: Page) =>
    page.evaluate(
      () => new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done))),
    );

  /** Opens the dialog and notes, on every frame from then on, how many answers it shows and holds. */
  async function watchAnswers(server: FakeServer, page: Page) {
    ask(
      server,
      workItem({
        status: WorkItemStatus.HumanFeedback,
        humanFeedbackReason: "Human Input Needed",
        claim: claimSeenAt(0),
      }),
    );
    await page.goto("/taskboard/wi-1");
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    const answers = dialog.getByRole("button", { name: /^(Approve|Reject)$/ });
    await expect(answers).toHaveCount(2);
    const seen = await dialog.evaluateHandle((root) => {
      const seen: string[] = [];
      const note = () => {
        const buttons = [...root.querySelectorAll<HTMLButtonElement>(".wiv2-feedback button")];
        seen.push(`${buttons.length} shown, ${buttons.filter((b) => b.disabled).length} held`);
        requestAnimationFrame(note);
      };
      note();
      return seen;
    });
    return { answers, seen: async () => [...new Set(await seen.jsonValue())] };
  }

  /** Holds back the next reads of the run: resolves once one is asked for, and lets them go. */
  function holdRunRead(server: FakeServer) {
    let asked!: () => void;
    let release!: () => void;
    const wanted = new Promise<void>((resolve) => (asked = resolve));
    const released = new Promise<void>((resolve) => (release = resolve));
    server.on("GET", "/loopruns/*", async () => {
      asked();
      await released;
      return server.runs[0];
    });
    return { wanted, release };
  }

  test("they stay while only the claim's times have changed", async ({ server, page }) => {
    const { seen } = await watchAnswers(server, page);
    const read = holdRunRead(server);

    server.items[0] = { ...server.items[0], claim: claimSeenAt(1) };
    server.push("work-item", "WorkItemRunProgressed", { workItemId: "wi-1" });
    await read.wanted;
    await frames(page);
    read.release();
    await frames(page);

    expect(await seen()).toEqual(["2 shown, 0 held"]);
  });

  test("a pressed one stays held until the run asks again", async ({ server, page }) => {
    const { answers, seen } = await watchAnswers(server, page);
    const read = holdRunRead(server);

    await answers.filter({ hasText: "Approve" }).click();
    await read.wanted;
    await frames(page);
    read.release();
    await frames(page);

    for (const answer of await answers.all()) await expect(answer).toBeDisabled();
    expect(await seen()).toEqual(["2 shown, 0 held", "2 shown, 2 held"]);

    server.runs[0] = { ...server.runs[0], waitingRunNodeId: "exec-review-2" };
    server.push("work-item", "WorkItemRunProgressed", { workItemId: "wi-1" });
    for (const answer of await answers.all()) await expect(answer).toBeEnabled();
  });
});

test(
  "on a phone, at the answers of a pull request, half the screen shows what they answer",
  { tag: "@phone" },
  async ({ server, page }) => {
    test.skip(page.viewportSize()!.width >= 768, "a phone layout");
    const title = "Export every row of the table, also the ones the filter hides from view";
    server.items = [
      workItem({
        title,
        status: WorkItemStatus.HumanFeedback,
        humanFeedbackReason: "PR Awaiting Merge",
        humanFeedbackActions: "Needs Work,OnFailure",
      }),
    ];
    server.loops[0] = {
      ...server.loops[0],
      nodes: [
        {
          id: "pr",
          type: NodeType.PR,
          label: "Pull request",
          config: { outputs: [{ name: "Needs Work", confirm: true }] },
        },
        { id: "build", type: NodeType.AI, label: "Develop", config: {} },
      ],
      edges: [
        {
          id: "e",
          sourceNodeId: "pr",
          targetNodeId: "build",
          edgeType: EdgeType.Custom,
          name: "Needs Work",
        },
      ],
    };
    server.runs = [
      runOf({
        status: LoopRunStatus.WaitingHuman,
        currentNodeId: "pr",
        waitingRunNodeId: "exec-pr",
      }),
    ];
    server.message = "The export button downloads every row of the table. ".repeat(40);
    server.prompt = "Does the export cover what the filter hides?\n\n".repeat(30);
    await page.goto("/taskboard/wi-1");
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    const heading = dialog.getByRole("heading", { name: title });
    const answers = dialog.getByRole("button", { name: /^(Merge|Needs Work|Reject)$/ });
    const field = dialog.getByRole("textbox");
    await expect(answers).toHaveCount(3);
    // The thread above the answers is read on its own, after them.
    await expect(dialog.getByText("The export button downloads")).toBeVisible();

    const tabs = await box(dialog.getByRole("tablist"));
    await expect
      .poll(async () => (await box(field)).y - (tabs.y + tabs.height))
      .toBeGreaterThanOrEqual(page.viewportSize()!.height / 2);
    await expectOnScreen(page, answers);
    await expectClearOfChat(page, answers);
    const panel = dialog.getByRole("tabpanel", { name: "Action" });
    const scrollers = () =>
      panel.evaluate((root) =>
        [...root.querySelectorAll("*")]
          .filter(
            (e) =>
              ["auto", "scroll"].includes(getComputedStyle(e).overflowY) &&
              e.scrollHeight > e.clientHeight + 1,
          )
          .map((e) => e.className),
      );
    expect(await scrollers()).toEqual([]);
    // Only the dialog's own 12px on each side lie between the screen and the answer box.
    expect((await box(panel)).width).toBe(page.viewportSize()!.width - 24);
    // Less a scrollbar, where the browser draws one that takes room. No gap beside a message.
    const usable = await panel.evaluate((e) => e.clientWidth);
    for (const bubble of [".wiv2-bubble-ai", ".wiv2-bubble-human"])
      expect((await box(panel.locator(bubble).filter({ visible: true }).first())).width).toBe(
        usable,
      );
    const titleHeight = (await box(heading)).height;
    const empty = await box(field);
    const [merge, needsWork, reject] = await Promise.all(
      ["Merge", "Needs Work", "Reject"].map((name) =>
        box(dialog.getByRole("button", { name, exact: true })),
      ),
    );
    expect(merge.width).toBeCloseTo(empty.width, 0);
    expect(needsWork.y).toBe(reject.y);
    expect(needsWork.y).toBeGreaterThanOrEqual(merge.y + merge.height);
    for (const answer of await answers.all())
      expect((await box(answer)).height).toBeGreaterThanOrEqual(44);
    expect(empty.height).toBe(44);

    await field.fill("One more line\n".repeat(3));
    const grown = (await box(field)).height;
    expect(grown).toBeGreaterThan(empty.height);
    await field.fill("One more line\n".repeat(30));
    expect((await box(field)).height).toBeGreaterThan(30 * 16);
    expect(await scrollers()).toEqual([]);
    expect(await field.evaluate((e) => e.scrollHeight - e.clientHeight)).toBeLessThanOrEqual(1);
    await field.fill("");

    const expectThumbSized = async (controls: Locator) => {
      for (const control of await controls.all())
        expect((await box(control)).height, await control.innerText()).toBeGreaterThanOrEqual(44);
    };
    const press = (name: string) => dialog.getByRole("button", { name, exact: true }).click();
    const confirmation = (name: string) =>
      dialog.getByRole("button", { name: new RegExp(`^(${name}|Cancel)$`) });
    await press("Merge");
    await expectThumbSized(confirmation("Confirm Merge"));
    await expectThumbSized(dialog.locator(".merge-confirm-option"));
    await press("Cancel");
    await press("Needs Work");
    await expectThumbSized(confirmation("Needs Work"));
    await press("Cancel");

    await dialog.getByRole("tab", { name: "Overview" }).click();
    expect((await box(heading)).height).toBe(titleHeight);
    expect(await heading.evaluate((e) => e.scrollWidth <= e.clientWidth)).toBe(true);

    server.items[0].humanFeedbackReason = "Node Failed";
    server.runs[0] = {
      ...server.runs[0],
      currentNodeId: "build",
      waitingRunNodeId: null,
      nodes: visits(["build", LoopRunNodeStatus.Failed]).map((n) => ({
        ...n,
        error: "Assertion failed in the export test\n".repeat(40),
      })),
    };
    await page.reload();
    await dialog.getByRole("tab", { name: "Action" }).click();
    await expectClearOfChat(page, dialog.getByRole("button", { name: /^(Retry|Resume) node$/ }));
    expect(await scrollers()).toEqual([]);
    await press("Retry node");
    await expectThumbSized(confirmation("Confirm retry"));
    await expectThumbSized(dialog.locator(".wiv2-footer .btn"));
  },
);

test(
  "PR details leads to each comment waiting for approval, also the second time",
  { tag: "@phone" },
  async ({ server, page }) => {
    const write = (id: string, line: number, requestState: "pending" | null) => ({
      id,
      kind: "reply" as const,
      targetId: id,
      body: "That compiles.",
      path: "src/Example.Application/Features/Exporting/SpreadsheetExportRequestHandler.cs",
      line,
      queuedAt: "2026-06-01T10:30:00Z",
      requestId: requestState && `req-${id}`,
      requestState,
    });
    server.items = [workItem({ prUrl: "https://example.com/owner/repo/pull/1" })];
    server.runs = [
      runOf({
        prQueuedWrites: [
          write("first", 10, "pending"),
          write("second", 20, "pending"),
          write("third", 30, null),
        ],
      }),
    ];
    server.requests = ["first", "second"].map((id) =>
      makeRequest({
        id: `req-${id}`,
        kind: "prComment",
        requester: { ...makeRequest().requester, id: runOf({}).id, runNodeId: id },
        payload: { kind: "reply", body: `The ${id} answer.` },
      }),
    );
    server.on("GET", "/loopruns/*/conversation", () => ({
      runId: runOf({}).id,
      messages: ["first", "second", "later", "latest"].map((id, at) => ({
        id: at + 1,
        runId: runOf({}).id,
        runNodeId: id,
        role: "ai",
        name: "Developer",
        text: "The export button downloads every row of the table.\n\n".repeat(15),
        timestamp: "2026-06-01T10:00:00Z",
      })),
      lastEventId: 4,
    }));
    await page.goto("/taskboard/wi-1");
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    await dialog.getByRole("tab", { name: "Action" }).click();
    const details = dialog.locator(".wiv2-pr-details");
    await expect(details.getByText("3 pending")).toBeVisible();
    await expect(details.locator(".wiv2-pr-approval li, .wiv2-pr-queue-item")).toHaveCount(3);
    const card = dialog.getByTestId("request-card").filter({ hasText: "The second answer." });
    const show = details.getByRole("button", { name: /^Show Reply · .*:20$/ });
    await expectTouchable(page, show);
    await expectNoSidewaysScroll(page, dialog);

    for (let press = 0; press < 2; press++) {
      await show.scrollIntoViewIfNeeded();
      await expect(card).not.toBeInViewport();
      await show.click();
      await expect(card).toBeFocused();
      const panel = dialog.getByRole("tabpanel", { name: "Action" });
      await expect
        .poll(async () => Math.abs((await box(card)).y - (await box(panel)).y))
        .toBeLessThan(2);
    }
  },
);

test.describe("work item dialog, Runs", () => {
  test.beforeEach(async ({ server, page }) => {
    // The map is fitted to the nodes the run visited, so the run visits every one.
    const steps = ["start", "plan", "unused", "build", "test", "cleanup"];
    server.items = [workItem({ status: WorkItemStatus.Done, description })];
    server.loops[0] = { ...server.loops[0], ...graph };
    server.runs = [
      runOf({
        status: LoopRunStatus.Completed,
        completedAt: "2026-06-01T11:00:00Z",
        currentNodeId: "cleanup",
        nodes: visits(
          ...steps.map((id): [string, LoopRunNodeStatus] => [id, LoopRunNodeStatus.Succeeded]),
        ),
      }),
    ];
    // As an operator does: the dialog opens on another tab, then Runs.
    await page.goto("/taskboard/wi-1");
    await expect(page.getByRole("tab", { name: "Overview" })).toHaveAttribute(
      "aria-selected",
      "true",
    );
    // The map is there, hidden, before the tab is opened.
    await expect(page.locator(".wiv2-run-map .loop-node")).toHaveCount(graph.nodes.length);
    await page.getByRole("tab", { name: /^Runs \(1\)/ }).click();
  });

  test("the run loop map is at least 200px high", async ({ page }) => {
    const map = page.getByRole("group", { name: "Loop map of this run" });
    await expect(map.locator(".loop-node")).toHaveCount(graph.nodes.length);
    expect((await box(map)).height).toBeGreaterThanOrEqual(200);
  });

  test("every node lies inside the map's visible area", { tag: "@phone" }, async ({ page }) => {
    const map = page.getByRole("group", { name: "Loop map of this run" });
    await expect(map.locator(".loop-node")).toHaveCount(graph.nodes.length);
    await expectInside(map.locator(".loop-node"), map);
  });

  test("a view the person panned stays put across tab switches and resizes", async ({ page }) => {
    const map = page.getByRole("group", { name: "Loop map of this run" });
    await expectInside(map.locator(".loop-node"), map);
    const first = map.locator(".loop-node").first();
    const fitted = await box(first);
    const area = await box(map);
    // An empty corner of the map, so the drag takes the view and not a node.
    await page.mouse.move(area.x + 10, area.y + area.height - 10);
    await page.mouse.down();
    await page.mouse.move(area.x + 90, area.y + area.height - 40, { steps: 5 });
    await page.mouse.up();
    const panned = await box(first);
    expect(panned.x).toBeGreaterThan(fitted.x + 50);
    await page.getByRole("tab", { name: "Overview" }).click();
    await page.getByRole("tab", { name: /^Runs \(1\)/ }).click();
    await expect(first).toBeVisible();
    expect(await box(first)).toEqual(panned);

    // A resize is what would fit the map again.
    const inMap = async () => {
      const [node, frame] = [await box(first), await box(map)];
      return { x: node.x - frame.x, y: node.y - frame.y, width: node.width, frame: frame.width };
    };
    const before = await inMap();
    const screen = page.viewportSize()!;
    await page.setViewportSize({ width: screen.width - 300, height: screen.height });
    await expect.poll(async () => (await inMap()).frame).toBeLessThan(before.frame);
    // The map learns its new size in one frame, so a fit would be drawn by the second.
    await page.evaluate(
      () => new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done))),
    );
    const after = await inMap();
    expect(after).toEqual({ ...before, frame: after.frame });
  });

  test(
    "the open ••• menu of a run lies inside the screen",
    { tag: "@phone" },
    async ({ server, page }) => {
      // A parked run has the buttons that wrap ••• towards the left of a phone.
      server.runs[0] = { ...server.runs[0], status: LoopRunStatus.WaitingHuman, completedAt: null };
      await page.reload();
      await page.getByRole("tab", { name: /^Runs \(1\)/ }).click();
      await page.getByRole("button", { name: "Run actions" }).click();
      const menu = page.getByRole("menu", { name: "Run actions" });
      await expectOnScreen(page, menu);
      await expectOnScreen(page, menu.getByRole("menuitem"));
    },
  );

  /** Reloads the Runs tab with a run through a loop that has closed groups. */
  async function showGroupedRun(server: FakeServer, page: Page) {
    server.loops[0] = { ...server.loops[0], ...groupedGraph };
    server.runs[0] = {
      ...server.runs[0],
      nodes: visitsOf(groupedGraph)(
        ["start", LoopRunNodeStatus.Succeeded],
        ["plan", LoopRunNodeStatus.Succeeded],
        ["build", LoopRunNodeStatus.Succeeded],
        ["test", LoopRunNodeStatus.Failed],
        ["cleanup", LoopRunNodeStatus.Succeeded],
      ),
    };
    await page.clock.install();
    await page.reload();
    await page.getByRole("tab", { name: /^Runs \(1\)/ }).click();
  }

  test("a view the person panned stays put when a group opens and closes", async ({
    server,
    page,
  }) => {
    await showGroupedRun(server, page);
    const map = page.getByRole("group", { name: "Loop map of this run" });
    await expectInside(map.locator(".loop-node"), map);
    const view = map.locator(".react-flow__viewport");
    const fitted = await view.getAttribute("style");
    const area = await box(map);
    await page.mouse.move(area.x + 10, area.y + area.height - 10);
    await page.mouse.down();
    await page.mouse.move(area.x + 60, area.y + area.height - 30, { steps: 5 });
    await page.mouse.up();
    await expect(view).not.toHaveAttribute("style", fitted!);
    const panned = await view.getAttribute("style");
    // A fit would follow the measuring of what is shown, and be drawn a frame later.
    const settled = () =>
      page.evaluate(
        () => new Promise((done) => requestAnimationFrame(() => requestAnimationFrame(done))),
      );

    await map.getByRole("button", { name: "Expand group Development" }).click();
    await expect(map.locator(".loop-node").filter({ hasText: "Build" })).toBeVisible();
    await settled();
    await expect(view).toHaveAttribute("style", panned!);
    await map.getByRole("button", { name: "Collapse group Development" }).click();
    await expect(map.locator(".loop-node").filter({ hasText: "Build" })).toBeHidden();
    await settled();
    await expect(view).toHaveAttribute("style", panned!);
  });

  test(
    "a tapped box opens with room made for it, and a node in it can be selected",
    { tag: "@phone" },
    async ({ server, page }) => {
      await showGroupedRun(server, page);
      const map = page.getByRole("group", { name: "Loop map of this run" });
      const group = map.getByTestId("loop-group-dev");
      const marked = map.locator(".loop-edge[data-hl=visited]");
      await expect(group).toHaveAttribute("data-hl", "visited");
      await expect(marked).toHaveCount(3);

      const phone = page.viewportSize()!.width < 768;
      const press = (target: Locator) => (phone ? target.tap() : target.click());
      await press(group);
      await expect(group).toHaveClass(/loop-group-expanded/);
      // A pointer left over a line would highlight it instead of the path.
      await page.mouse.move(0, 0);
      // Everything that is not a member lies clear of the opened frame.
      const others = map.locator(
        '.react-flow__node:is([data-id=start], [data-id=plan], [data-id=cleanup], [data-id="group:spare"])',
      );
      await expect(others).toHaveCount(4);
      await expect
        .poll(async () => {
          const frame = await box(group);
          const under: string[] = [];
          for (const other of await others.all()) {
            const b = await box(other);
            if (
              b.x < frame.x + frame.width &&
              frame.x < b.x + b.width &&
              b.y < frame.y + frame.height &&
              frame.y < b.y + b.height
            )
              under.push((await other.textContent())!);
          }
          return under;
        })
        .toEqual([]);
      // Fitted again to what the run visited, and the lines into and inside the group are marked.
      await expectInside(map.locator(".loop-node[data-hl]"), map);
      await expect(marked).toHaveCount(4);

      const row = page.locator(".wiv2-node").filter({ hasText: "Run tests" });
      await expect(row).not.toBeInViewport({ ratio: 1 });
      // Two taps within half a second are a double tap, which zooms.
      await page.clock.fastForward(1000);
      await press(map.locator(".loop-node").filter({ hasText: "Run tests" }));
      await expect(row).toBeInViewport({ ratio: 1 });
    },
  );

  test("Enlarge opens and closes the large map", async ({ page }) => {
    const enlarged = page.getByRole("dialog", { name: "Loop map of this run, enlarged" });
    await page.getByRole("button", { name: "Enlarge" }).click();
    const large = await box(enlarged);
    expect(large.width).toBeGreaterThan(page.viewportSize()!.width * 0.8);
    expect(large.height).toBeGreaterThan(page.viewportSize()!.height * 0.8);
    await expect(enlarged.locator(".loop-node")).toHaveCount(graph.nodes.length);
    await enlarged.getByRole("button", { name: "Close map" }).click();
    await expect(enlarged).toBeHidden();
  });
});

test("a card dropped on the Work queue without a loop goes back and says why", async ({
  server,
  page,
}) => {
  server.items = [
    workItem({ status: WorkItemStatus.Backlog, currentLoopRunId: null, latestLoopRunId: null }),
  ];
  await page.route("**/api/v1/workitems/*/transition", (route) =>
    route.fulfill({ status: 400, json: { error: "Pick a loop first." } }),
  );
  await page.goto("/taskboard");
  const column = (status: string) => page.locator(`.taskboard-column[data-status="${status}"]`);
  const card = column("Backlog").getByText(server.items[0].title);

  await card.dragTo(column("WorkQueue"));

  await expect(page.getByText("Pick a loop first.")).toBeVisible();
  await expect(card).toBeVisible();
});

test("an agent opens in the run's terminal from the Container tab", async ({ server, page }) => {
  server.items = [workItem({ status: WorkItemStatus.HumanFeedback, worktreePath: "/work/tree" })];
  server.runs = [
    runOf({
      status: LoopRunStatus.WaitingHuman,
      nodes: visits(["start", LoopRunNodeStatus.Succeeded]),
    }),
  ];
  server.answerAgentTerminalOptions({
    agents: [
      {
        id: "agent-1",
        name: "Claude",
        cli: "Claude Code",
        unavailableReason: null,
        sessions: [],
      },
    ],
    preselectedAgentId: "agent-1",
    unavailableReason: null,
  });
  const opened: URL[] = [];
  await page.routeWebSocket(/\/agent-terminal\?/, (socket) => {
    opened.push(new URL(socket.url()));
    socket.send("agent ready");
  });
  await page.goto("/taskboard/wi-1");
  await page.getByRole("tab", { name: "Container" }).click();
  await page.getByRole("button", { name: "Open agent" }).click();

  await page.getByRole("button", { name: "Open", exact: true }).click();

  const terminal = page.getByRole("group", { name: /Agent terminal for Claude/ });
  await expect(terminal).toContainText("agent ready");
  await expectInside(terminal, page.getByRole("tabpanel", { name: "Container" }));
  expect((await box(terminal)).height).toBeGreaterThan(200);
  // One socket per open: a second would be refused while the first holds the run.
  expect(opened.map((url) => url.searchParams.get("agentId"))).toEqual(["agent-1"]);
});

test("a run that no editor can attach to is not offered VS Code", async ({ server, page }) => {
  server.items = [workItem({ status: WorkItemStatus.HumanFeedback, worktreePath: "/work/tree" })];
  server.runs = [
    runOf({
      status: LoopRunStatus.WaitingHuman,
      canOpenInEditor: false,
      nodes: visits(["start", LoopRunNodeStatus.Succeeded]),
    }),
  ];
  await page.goto("/taskboard/wi-1");

  await page.getByRole("tab", { name: "Container" }).click();

  const panel = page.getByRole("tabpanel", { name: "Container" });
  await expect(panel.getByRole("button", { name: "Open Terminal" })).toBeVisible();
  await expect(panel.getByRole("button", { name: "Open agent" })).toBeVisible();
  await expect(panel.getByRole("button", { name: "Open in VS Code" })).toHaveCount(0);
  await expect(panel.getByText("Dev Containers extension")).toHaveCount(0);
});

test(
  "the file editor's line numbers stay level with their lines to the end of a long file",
  { tag: "@phone" },
  async ({ server, page }) => {
    server.items = [workItem({ status: WorkItemStatus.HumanFeedback, worktreePath: "/work/tree" })];
    server.runs = [
      runOf({
        status: LoopRunStatus.WaitingHuman,
        nodes: visits(["start", LoopRunNodeStatus.Succeeded]),
      }),
    ];
    server.files = {
      worktreePath: "/work/tree",
      files: [{ path: "long.ts", changeStatus: "none" }],
    };
    const lines = Array.from({ length: 1200 }, (_, i) => `const value${i} = ${i};`);
    lines[5] = `// ${"a very long line ".repeat(60)}`;
    server.on("GET", "/workitems/*/files/content", () => ({
      path: "long.ts",
      changeStatus: "none",
      content: `${lines.join("\n")}\n`,
      diff: null,
      isBinary: false,
      imageMimeType: null,
      imageBase64: null,
    }));
    await page.goto("/taskboard/wi-1");
    await page.getByRole("tab", { name: "Files" }).click();
    await page.getByRole("button", { name: "long.ts" }).click();
    const codeStart = (await box(page.locator(".wiv2-code-text").first())).x;

    await page.getByRole("button", { name: "Edit", exact: true }).click();

    const editor = page.getByRole("textbox", { name: "Contents of long.ts" });
    const textStart = await editor.evaluate(
      (e) => e.getBoundingClientRect().left + parseFloat(getComputedStyle(e).paddingLeft),
    );
    expect(textStart).toBeCloseTo(codeStart, 0);

    // The wheel is turned over the numbers, which must not be in its way.
    const numbers = await box(page.locator(".wiv2-code-editor-gutter"));
    await page.mouse.move(numbers.x + numbers.width / 2, numbers.y + numbers.height / 2);
    await page.mouse.wheel(0, 100_000);

    // A textarea's lines cannot be measured, so the last one is placed from its scroll position;
    // 1201 is the empty line the trailing newline leaves.
    await expect
      .poll(() =>
        editor.evaluate((e) => {
          // Not the computed line-height, which layout rounds: over 1201 lines that adds up.
          const line = e.scrollHeight / 1201;
          const lastLine = e.getBoundingClientRect().top + 1200.5 * line - e.scrollTop;
          const numbers = e.previousElementSibling!.firstElementChild!.firstChild as Text;
          const range = document.createRange();
          range.setStart(numbers, numbers.length - "1201".length);
          range.setEnd(numbers, numbers.length);
          const lastNumber = range.getBoundingClientRect();
          return {
            scrolledToEnd: e.scrollTop > 0 && e.scrollHeight - e.scrollTop - e.clientHeight < 1,
            level: Math.abs(lastNumber.top + lastNumber.height / 2 - lastLine) < 2,
          };
        }),
      )
      .toEqual({ scrolledToEnd: true, level: true });
  },
);
