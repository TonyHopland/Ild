import { heldBy, lapsedFrom } from "../src/test-fixtures/claims";
import { item } from "../src/test-fixtures/needsYou";
import { runOf, workItem } from "../src/test-fixtures/runs";
import { AiProviderOverrideMode, LoopRunStatus, WorkItemStatus, type WorkItem } from "../src/types";
import { expect, Refusal, test } from "./support/app";
import { ask } from "./support/ask";
import {
  expectClearOfChat,
  expectInside,
  expectNoSidewaysScroll,
  expectTouchable,
} from "./support/geometry";

const noRunHere: Partial<WorkItem> = {
  currentLoopRunId: null,
  latestLoopRunId: null,
  humanFeedbackReason: null,
  humanFeedbackActions: null,
  worktreePath: null,
};
// The longest an ILD can have.
const NAME = "the-machine-under-the-desk-in-the-attic-room-of-somebody".padEnd(100, "x");

test(
  "an item another ILD works on is marked on its card, and can only be read in its dialog",
  { tag: "@phone" },
  async ({ server, page }) => {
    server.items = [
      workItem({
        ...noRunHere,
        status: WorkItemStatus.Running,
        claim: heldBy(NAME, { url: "https://gaming.example" }),
      }),
    ];
    // The board's columns are at their narrowest just above the phone layout.
    if (page.viewportSize()!.width > 390) await page.setViewportSize({ width: 800, height: 900 });
    await page.goto("/taskboard");
    const card = page.locator("[data-work-item-id]");
    const column = page.getByRole("tab", { name: /^Running/ });
    await expect(card.or(column).first()).toBeVisible();
    if (await column.isVisible()) await column.click();
    await expectInside(card.getByText(`Claimed by ${NAME}`), card);

    await card.click();
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    await expectTouchable(page, dialog.getByRole("link", { name: NAME }));
    await expect(dialog.getByRole("button", { name: /^(Edit|Add|Link)/ })).toHaveCount(0);
    await expectNoSidewaysScroll(page, dialog);
    await dialog.getByRole("tab", { name: "Runs" }).click();
    await expect(dialog.getByText(`This run is on ${NAME}`).last()).toBeVisible();
    await expectNoSidewaysScroll(page, dialog);
  },
);

test(
  "Needs you counts an item whose ILD stopped answering, lists one another ILD holds apart, and requeues",
  { tag: "@phone" },
  async ({ server, page }) => {
    const pullRequest = "https://git.example.com/example/a-repository-with-a-long-name/pulls/1234";
    server.items = [
      item("61", {
        ...noRunHere,
        statusReason: `Gaming PC stopped answering. This item has a pull request: ${pullRequest}`,
        claim: lapsedFrom("Gaming PC"),
      }),
      item("62", { ...noRunHere, statusReason: "Human Input Needed", claim: heldBy("Gaming PC") }),
    ];
    await page.goto("/needs-you?item=parked:61");
    const detail = page.getByRole("region", { name: /Proposal 61/ });
    await expectTouchable(page, detail.getByRole("link", { name: pullRequest }));
    await expectTouchable(page, detail.getByRole("link", { name: "Open work item" }));
    await expect(page.getByRole("link", { name: /^Needs you/ }).first()).toContainText("1");
    const ways = detail.getByRole("button", { name: /^(Requeue|Move to Backlog|Mark as Done)$/ });
    await expect(ways).toHaveCount(3);
    await expectInside(ways, detail);
    await expectTouchable(page, ways);
    await expectClearOfChat(page, ways);
    await expectNoSidewaysScroll(page, detail.locator(".needs-you-scroll"));

    await ways.first().click();
    await expect(page.locator('[data-entry-id="parked:61"]')).toHaveCount(0);
    expect(server.writes).toContainEqual({
      call: "POST /workitems/61/transition",
      body: { targetStatus: WorkItemStatus.WorkQueue },
    });
    // On a phone the list may be behind the entry now shown.
    await expect(
      page.getByText("On other ILDs").or(page.getByText("It waits there")).first(),
    ).toBeAttached();
  },
);

test(
  "a move refused because another ILD took the item says so where it was pressed and shows the item as taken",
  { tag: "@phone" },
  async ({ server, page }) => {
    const mine = workItem({ ...noRunHere, status: WorkItemStatus.Backlog });
    server.items = [mine];
    server.on("POST", "/workitems/wi-1/transition", () => {
      Object.assign(mine, { status: WorkItemStatus.Running, claim: heldBy("Gaming PC") });
      return new Refusal(409, { error: "Claimed by Gaming PC", claimedBy: "Gaming PC" });
    });
    await page.goto("/taskboard/wi-1");
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    await dialog.getByRole("button", { name: "Move to Work queue" }).click();

    await expect(dialog.getByRole("note")).toContainText("Claimed by Gaming PC, last seen");
    await expect(dialog.getByRole("alert")).toHaveText("Claimed by Gaming PC");
    await expect(dialog.getByRole("button", { name: "Move to Work queue" })).toHaveCount(0);
  },
);

test(
  "the Runs tab says where the work of a run is that lost its item, once the item has moved on",
  { tag: "@phone" },
  async ({ server, page }) => {
    const worktreePath = `/data/worktrees/${"a-long-repository-name-".repeat(6)}`;
    server.items = [workItem({ ...noRunHere, status: WorkItemStatus.Ready })];
    server.runs = [
      runOf({
        status: LoopRunStatus.Cancelled,
        completedAt: "2026-06-01T11:00:00Z",
        historyKeptUntil: "2026-06-15T11:00:00Z",
        workKept: true,
        worktreePath,
        branchName: "ild/wi-1-run-1",
      }),
    ];
    await page.goto("/taskboard/wi-1");
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    await dialog.getByRole("tab", { name: "Runs" }).click();

    await expectInside(dialog.getByText(worktreePath), dialog);
    await expectNoSidewaysScroll(page, dialog);
  },
);

test("a branch name the current run cannot have is not left on the work item", async ({
  server,
  page,
}) => {
  const refusal = "The branch feature/x is in use by #WI-2";
  server.items = [workItem({ status: WorkItemStatus.HumanFeedback })];
  server.runs = [runOf({ status: LoopRunStatus.WaitingHuman })];
  server.on("GET", "/loopruns/*/branch", () => ({ eligible: true }));
  server.on("POST", "/loopruns/*/branch", () => new Refusal(409, { error: refusal }));
  await page.goto("/taskboard/wi-1");
  const dialog = page.getByRole("dialog", { name: "Work item details" });
  await dialog.getByRole("tab", { name: "Overview" }).click();
  await dialog.getByRole("button", { name: "Edit" }).click();
  await dialog.getByLabel("Branch name (optional)").fill("feature/x");
  await dialog.getByLabel("Also rename the current run's branch").check();
  await dialog.getByRole("button", { name: "Update" }).click();

  await expect(dialog.getByRole("alert")).toContainText(refusal);
  expect(server.writes.filter((w) => w.call.startsWith("PUT /workitems/"))).toEqual([]);
});

test(
  "the name of this ILD fits General, with the warning about another one of that name",
  { tag: "@phone" },
  async ({ server, page }) => {
    server.on("GET", "/instance", () => ({
      name: NAME,
      nameFromEnvironment: true,
      url: null,
      sameName: [{ name: NAME, lastSeenAt: new Date().toISOString() }],
    }));
    await page.goto("/settings");
    const pane = page.locator(".settings-pane");
    await expect(pane.getByText(/^Another ILD is also called/)).toBeVisible();
    await expectInside(pane.getByLabel("Name", { exact: true }), pane);
    await expectNoSidewaysScroll(page, pane);
  },
);

test(
  "a WorkItem Server older than this ILD is named on the board and in the settings until it is updated",
  { tag: "@phone" },
  async ({ server, page }) => {
    const problem = "The WorkItem Server is older than this ILD. Update it first.";
    server.on("GET", "/settings", () => [{ key: "scheduler.problem", value: problem }]);
    server.items = [workItem({ status: WorkItemStatus.Backlog })];
    await page.goto("/settings/work-item-server");
    await expect(page.locator(".settings-pane").getByRole("alert")).toContainText(problem);

    await page.goto("/taskboard");
    const notice = page.locator(".taskboard-page").getByRole("alert");
    await expect(notice).toContainText(problem);
    await expectInside(notice, page.locator(".taskboard-page"));
    server.push("work-item", "SchedulerStateChanged", {
      isPaused: false,
      maxConcurrent: 5,
      serverProblem: null,
    });
    await expect(notice).toHaveCount(0);
  },
);

test(
  "an answer being typed when another ILD takes the item stays readable, and closing asks first",
  { tag: "@phone" },
  async ({ server, page }) => {
    const asked = item("92");
    ask(server, asked);
    await page.goto("/taskboard/92");
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    await dialog.getByRole("textbox").fill("Split the second step");

    Object.assign(asked, {
      ...noRunHere,
      status: WorkItemStatus.Running,
      claim: heldBy(NAME),
    });
    server.push("work-item", "WorkItemStateChanged", {
      workItemId: "92",
      newStatus: WorkItemStatus.Running,
    });

    const notice = dialog.getByRole("alert");
    await expect(notice).toContainText(`Not delivered: claimed by ${NAME}`);
    await expect(notice).toContainText("Split the second step");
    await expectNoSidewaysScroll(page, dialog);
    await dialog.getByRole("button", { name: "Close", exact: true }).click();
    await expect(page.getByText("Discard unsaved changes?")).toBeVisible();
  },
);

test(
  "the longest name of an ILD wraps inside its row in Needs you",
  { tag: "@phone" },
  async ({ server, page }) => {
    server.items = [item("62", { ...noRunHere, claim: heldBy(NAME) })];
    await page.goto("/needs-you");
    const row = page.locator('[data-entry-id="parked:62"]');
    await expectInside(row.getByText(`Claimed by ${NAME}`), row);
  },
);

test("a card shows neither an old reason to wait nor a date the server does not know", async ({
  server,
  page,
}) => {
  const running = { ...noRunHere, status: WorkItemStatus.Running };
  server.items = [
    workItem({ ...running, id: "wi-1", humanFeedbackReason: "Claimed by Office PC" }),
    workItem({
      ...running,
      id: "wi-2",
      claim: heldBy("Gaming PC", { lastSeenAt: null, expiresAt: null }),
    }),
  ];
  await page.goto("/taskboard");
  const held = page.locator('[data-work-item-id="wi-2"]');
  await expect(held).toContainText("Claimed by Gaming PC");
  await expect(held).not.toContainText("Last seen");
  await expect(page.locator('[data-work-item-id="wi-1"]')).not.toContainText("Claimed by");

  await held.click();
  await expect(page.getByRole("dialog").getByRole("note")).toHaveText(
    "Claimed by Gaming PCYou can read it here, but not change it.",
  );
});

test("a pinned AI agent this ILD does not have is named in the form and kept when only its use changes", async ({
  server,
  page,
}) => {
  server.items = [
    workItem({
      ...noRunHere,
      status: WorkItemStatus.Backlog,
      aiProviderOverride: AiProviderOverrideMode.OverrideAll,
      aiProviderOverrideId: null,
      agentIsMissing: true,
    }),
  ];
  await page.goto("/taskboard/wi-1");
  const dialog = page.getByRole("dialog", { name: "Work item details" });
  await dialog.getByRole("button", { name: "Edit" }).click();
  await expect(dialog.getByLabel("Agent", { exact: true }).locator("option:checked")).toHaveText(
    "An agent this ILD does not have",
  );
  await dialog.getByLabel("AI agent override").selectOption(AiProviderOverrideMode.OverrideDefault);
  await dialog.getByRole("button", { name: "Update" }).click();
  await expect
    .poll(() => server.writes.find((w) => w.call === "PUT /workitems/wi-1")?.body)
    .toEqual({ aiProviderOverride: AiProviderOverrideMode.OverrideDefault });
});
