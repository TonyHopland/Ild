import type { Page } from "playwright/test";
import {
  AGO,
  graph,
  item,
  node,
  reviewNode,
  TEMPLATE,
  visited,
} from "../src/test-fixtures/needsYou";
import { parkedRun } from "../src/test-fixtures/parkedNode";
import { LoopRunNodeStatus, NodeType, type WorkItem } from "../src/types";
import { expect, Refusal, test, type FakeServer } from "./support/app";
import { ask, PLAN } from "./support/ask";
import { box, expectClearOfChat, expectOnScreen } from "./support/geometry";

const check = node("review", "Run checks", NodeType.Check, {
  outputs: [{ name: "OnSuccess" }, { name: "Needs Work" }],
});

function park(server: FakeServer, parked: WorkItem) {
  server.items = [parked];
  server.loops[0] = { ...server.loops[0], ...graph(check) };
  server.runs = [
    parkedRun("review", {
      id: parked.currentLoopRunId!,
      workItemId: parked.id,
      ...TEMPLATE,
      loopTemplateId: "tmpl-1",
      // The visit the run waits at, with the Check node's report as its output.
      waitingRunNodeId: "exec-check",
      nodes: [
        ...visited("Triage", "Plan"),
        {
          ...visited("Run checks")[0],
          id: "exec-check",
          nodeType: NodeType.Check,
          status: LoopRunNodeStatus.WaitingHuman,
          output: "The same checks (unit) failed again.\n\n- unit: failed",
        },
      ],
    }),
  ];
}

/** Where the page's areas stand. A phone shows the list alone until an entry is picked. */
async function layout(page: Page) {
  const areas = [".needs-you-filters", ".needs-you-list"];
  if (page.viewportSize()!.width >= 768) areas.push(".needs-you-detail");
  const boxes = [];
  for (const area of areas) boxes.push(await box(page.locator(`.needs-you ${area}`)));
  return boxes;
}

test.describe("needs you", () => {
  test(
    "the layout is the same with zero items and with one",
    { tag: "@phone" },
    async ({ server, page }) => {
      park(server, item("92"));
      await page.goto("/needs-you");
      await expect(page.getByTestId("inbox-row")).toBeVisible();
      const one = await layout(page);
      server.items = [];
      // Not a reload: the address now names the item that is gone.
      await page.goto("/needs-you");
      await expect(page.getByTestId("inbox-row")).toHaveCount(0);
      expect(await layout(page)).toEqual(one);
    },
  );

  test(
    "a run parked on Checks Failing Unchanged offers the node's outputs",
    {
      tag: "@phone",
    },
    async ({ server, page }) => {
      park(
        server,
        item("92", {
          humanFeedbackReason: "Checks Failing Unchanged",
          humanFeedbackActions: "OnSuccess,Needs Work,OnFailure",
        }),
      );
      await page.goto("/needs-you?item=parked:92");
      const detail = page.getByRole("region", { name: /Proposal 92/ });
      await expect(detail.getByRole("button", { name: "Needs Work" })).toBeVisible();
      await expect(detail.locator(".wiv2-check-report")).toContainText("- unit: failed");
      await expect(detail.getByRole("link", { name: "Open work item" })).toHaveAttribute(
        "href",
        "/taskboard/92",
      );
      const answers = detail.getByRole("button", { name: /^(Approve|Needs Work|Reject)$/ });
      await expect(answers).toHaveCount(3);
      // The detail scrolls, so only the width has to hold them.
      await expectOnScreen(page, answers, { scrolled: true });
    },
  );

  test("the item that opened by itself stays open, and is answered, when another arrives", async ({
    server,
    page,
  }) => {
    ask(server, item("92"));
    await page.goto("/taskboard");
    await page.getByRole("link", { name: /Needs you/ }).click();
    const approve = page.locator(".needs-you-detail").getByRole("button", { name: "Approve" });
    await expect(approve).toBeVisible();
    await expect(page).toHaveURL(/item=parked(:|%3A)92/);

    ask(server, item("92"), item("93", { statusReasonAt: AGO(1) }));
    server.push("work-item", "WorkItemStateChanged", { workItemId: "93" });
    const rows = page.getByTestId("inbox-row");
    await expect(rows.first()).toHaveAttribute("data-entry-id", "parked:93");
    await expect(page.getByRole("region", { name: /Proposal 92/ })).toBeVisible();
    await page.keyboard.press((await approve.locator("kbd").textContent())!);
    await expect.poll(() => server.writes.map((w) => w.call)).toHaveLength(1);
    expect(server.writes[0].call).toContain("/workitems/92/");

    // The automatic choice replaced the address, so Back leaves the page.
    await page.goBack();
    await expect(page).toHaveURL(/\/taskboard$/);
  });

  test(
    "on a phone the page opens on the list, also when another item arrives",
    { tag: "@phone" },
    async ({ server, page }) => {
      test.skip(page.viewportSize()!.width >= 768, "a phone layout");
      ask(server, item("92"));
      await page.goto("/needs-you");
      const rows = page.getByTestId("inbox-row");
      const detail = page.locator(".needs-you-detail");
      await expect(rows).toHaveCount(1);
      await expect(detail).toBeHidden();

      ask(server, item("92"), item("93", { statusReasonAt: AGO(1) }));
      server.push("work-item", "WorkItemStateChanged", { workItemId: "93" });
      await expect(rows).toHaveCount(2);
      await expect(detail).toBeHidden();
      expect(page.url()).not.toContain("item=");

      await rows.first().click();
      await expect(detail.getByRole("button", { name: "Approve" })).toBeVisible();
    },
  );

  /** A pull request and a variable change, both waiting to be decided. */
  function twoRequests(server: FakeServer) {
    const request = (id: string, kind: string, payload: object, minutesAgo: number) => ({
      id,
      kind,
      state: "pending",
      requester: { kind: "externalGrant", id: "g", grantName: "Example" },
      workItemId: null,
      workItemTitle: null,
      repositoryId: null,
      payload,
      details: null,
      createdAt: AGO(minutesAgo),
    });
    server.requests = [
      request("pr", "openPr", { branch: "b", target: "main", title: "Title", body: "Body" }, 5),
      request("gv", "globalVariable", { name: "STYLE", value: "x" }, 30),
    ];
  }

  test("a reason for rejecting has the app's field style and survives switching rows, without taking the keys", async ({
    server,
    page,
  }) => {
    twoRequests(server);
    await page.goto("/needs-you?item=request:pr");
    const card = page.getByTestId("request-card");
    const reason = card.getByRole("textbox", { name: /Rejection reason/ });
    await card.getByRole("button", { name: "Reject" }).click();
    await expect(reason).toBeFocused();
    await expect(reason).toHaveCSS("background-color", "rgb(36, 36, 54)");
    await reason.fill("Not yet");
    await page.locator('[data-entry-id="request:gv"]').click();
    await expect(reason).toHaveCount(0);
    await page.locator('[data-entry-id="request:pr"]').click();
    await expect(reason).toHaveValue("Not yet");
    await expect(reason).not.toBeFocused();
    await page.keyboard.press("j");
    await expect(card).toHaveAttribute("data-request-kind", "globalVariable");
    await page.keyboard.press("k");
    await expect(reason).toHaveValue("Not yet");

    await card.getByRole("dialog").getByRole("button", { name: "Reject" }).click();
    await expect
      .poll(() => server.writes)
      .toEqual([{ call: "POST /requests/pr/reject", body: { reason: "Not yet" } }]);
  });

  test("a long paste as the reason for rejecting is never cut unsaid", async ({ server, page }) => {
    twoRequests(server);
    const pasted = `${"word ".repeat(600)}the end`;
    const paste = async (id: string) => {
      await page.locator(`[data-entry-id="request:${id}"]`).click();
      const card = page.getByTestId("request-card");
      await card.getByRole("button", { name: "Reject" }).click();
      const reason = card.getByRole("textbox", { name: /Rejection reason/ });
      // Typed in as one edit, as a paste is, so a length limit on the box would apply.
      await page.keyboard.insertText(pasted);
      await expect(reason).toHaveValue(pasted);
      return card;
    };
    await page.goto("/needs-you?item=request:pr");

    const other = await paste("gv");
    await expect(other.getByRole("alert")).toContainText("at most 2,000 are allowed");
    await expect(other.getByRole("dialog").getByRole("button", { name: "Reject" })).toBeDisabled();

    const pr = await paste("pr");
    await expect(pr.getByRole("alert")).toHaveCount(0);
    await pr.getByRole("dialog").getByRole("button", { name: "Reject" }).click();
    await expect
      .poll(() => server.writes)
      .toEqual([{ call: "POST /requests/pr/reject", body: { reason: pasted } }]);
  });

  test("a reason stays, with why, when its rejection fails and a list without the request lands", async ({
    server,
    page,
  }) => {
    twoRequests(server);
    const [pr, other] = server.requests;
    const why = "The WorkItem Server could not be reached.";
    server.on(
      "POST",
      "/requests/pr/reject",
      () => new Refusal(409, { error: why, request: { state: "pending" } }),
    );
    await page.goto("/needs-you?item=request:pr");
    const card = page.getByTestId("request-card");
    const reason = card.getByRole("textbox", { name: /Rejection reason/ });
    await card.getByRole("button", { name: "Reject" }).click();
    await reason.fill("Not yet");
    await card.getByRole("dialog").getByRole("button", { name: "Reject" }).click();
    await expect(card.getByRole("alert")).toHaveText(why);

    // A read made while the request was being delivered, and so read as rejected, lands late.
    const row = page.locator('[data-entry-id="request:pr"]');
    server.requests = [other];
    server.push("work-item", "RequestDecided", { requestId: "pr" });
    await expect(row).toHaveCount(0);
    server.requests = [pr, other];
    server.push("work-item", "RequestCreated", { requestId: "pr" });
    await row.click();

    await expect(reason).toHaveValue("Not yet");
    await expect(card.getByRole("alert")).toHaveText(why);
  });

  test("the agent's message shows once, above the answer field", async ({ server, page }) => {
    ask(server, item("92"));
    await page.goto("/needs-you");
    const detail = page.getByRole("region", { name: /Proposal 92/ });
    await expect(detail.getByRole("button", { name: "Approve" })).toBeVisible();
    await expect(detail.getByText(PLAN)).toHaveCount(1);
    const asked = await box(detail.getByText(PLAN));
    const field = await box(detail.locator("textarea"));
    expect(asked.y + asked.height).toBeLessThanOrEqual(field.y);
    expect(field.y - (asked.y + asked.height)).toBeLessThan(60);
    await expect(detail.getByRole("button", { name: /Back to the list/ })).toHaveCount(0);
  });

  test(
    "on a phone the filter and the answers lie on screen, clear of the chat button",
    { tag: "@phone" },
    async ({ server, page }) => {
      test.skip(page.viewportSize()!.width >= 768, "a phone layout");
      server.repositoryName = "an-extraordinarily-long-repository-name-that-goes-on-and-on-and-on";
      ask(server, item("92"));
      await page.goto("/needs-you?item=parked:92");
      const detail = page.getByRole("region", { name: /Proposal 92/ });
      const answers = detail.getByRole("button", { name: /^(Approve|Needs Work|Reject)$/ });
      await expect(answers).toHaveCount(3);
      const question = detail.locator(".feedback-scroll .markdown-container");
      expect((await box(question)).width).toBeGreaterThanOrEqual(330);
      await expectOnScreen(page, answers, { scrolled: true });
      await expectClearOfChat(page, answers);
      await expectClearOfChat(page, detail.locator("textarea"));
      await expect(detail.locator("kbd:visible")).toHaveCount(0);
      await detail.getByRole("button", { name: /Back to the list/ }).click();
      await page.getByRole("button", { name: "Filters" }).click();
      const repositories = page.getByRole("combobox", { name: "Filter by repository" });
      await expect(repositories).toContainText("extraordinarily");
      // The sheet slides up, so this waits for it to arrive.
      await expect(repositories).toBeInViewport({ ratio: 1 });
    },
  );

  test(
    "on a phone Back stays in view while a long item scrolls, with the filters out of the way",
    { tag: "@phone" },
    async ({ server, page }) => {
      test.skip(page.viewportSize()!.width >= 768, "a phone layout");
      ask(server, item("92"));
      server.prompt = `${PLAN}\n\n`.repeat(30);
      await page.goto("/needs-you");
      const search = page.getByRole("searchbox", { name: "Search work items" });
      await search.fill("Proposal");
      await page.getByTestId("inbox-row").click();
      const detail = page.locator(".needs-you-detail");
      await expect(detail.getByRole("button", { name: "Approve" })).toBeVisible();
      await expect(search).toHaveCount(0);

      const scroll = detail.locator(".needs-you-scroll");
      await scroll.evaluate((e) => (e.scrollTop = e.scrollHeight));
      expect(await scroll.evaluate((e) => e.scrollTop)).toBeGreaterThan(0);
      const back = detail.getByRole("button", { name: /Back to the list/ });
      await expectOnScreen(page, back);
      const backBox = await box(back);
      expect(backBox.height).toBeGreaterThanOrEqual(44);
      const scrollBox = await box(scroll);
      expect(scrollBox.y).toBeGreaterThanOrEqual(backBox.y + backBox.height);

      // The item's box is the only one that scrolls, and it reaches the page's end.
      const scrolling = await page
        .locator(".app-main")
        .evaluate((main) =>
          [main, ...main.querySelectorAll("*")]
            .filter(
              (e) =>
                ["auto", "scroll"].includes(getComputedStyle(e).overflowY) &&
                e.scrollHeight > e.clientHeight + 1,
            )
            .map((e) => e.className),
        );
      expect(scrolling).toEqual(["needs-you-scroll"]);
      const main = await box(page.locator(".app-main"));
      const padding = await page
        .locator(".app-main")
        .evaluate((e) => parseFloat(getComputedStyle(e).paddingBottom));
      expect(main.y + main.height - (scrollBox.y + scrollBox.height)).toBeLessThanOrEqual(
        padding + 1,
      );

      await back.click();
      await expect(search).toHaveValue("Proposal");
    },
  );

  test(
    "on a phone many long answers scroll with the page, not in a box of their own",
    { tag: "@phone" },
    async ({ server, page }) => {
      test.skip(page.viewportSize()!.width >= 768, "a phone layout");
      const names = ["Narrow the scope", "Widen the scope", "Ask for another design proposal"];
      const outputs = [...names, ...names.map((name) => `${name} and start over from triage`)];
      ask(server, item("92", { humanFeedbackActions: ["OnSuccess", ...outputs].join() }));
      server.loops[0] = {
        ...server.loops[0],
        ...graph({
          ...reviewNode,
          config: { outputs: [{ name: "OnSuccess" }, ...outputs.map((name) => ({ name }))] },
        }),
      };
      server.prompt = `${PLAN}\n\n`.repeat(30);
      await page.goto("/needs-you?item=parked:92");
      const detail = page.getByRole("region", { name: /Proposal 92/ });
      const answers = detail.locator(".feedback-actions > button");
      await expect(answers).toHaveCount(outputs.length + 1);
      await expectOnScreen(page, answers, { scrolled: true });
      await expectClearOfChat(page, answers);
      for (const answer of await answers.all())
        expect((await box(answer)).height).toBeGreaterThanOrEqual(44);
      const inner = await page
        .locator(".needs-you-detail .needs-you-scroll")
        .evaluate((pane) =>
          [...pane.querySelectorAll("*")]
            .filter(
              (e) =>
                ["auto", "scroll"].includes(getComputedStyle(e).overflowY) &&
                e.scrollHeight > e.clientHeight + 1,
            )
            .map((e) => e.className),
        );
      expect(inner).toEqual([]);

      server.requests = [
        {
          id: "edit",
          kind: "workItemEdit",
          state: "pending",
          requester: { kind: "externalGrant", id: "g", grantName: "Example" },
          workItemId: "92",
          workItemTitle: "Proposal 92",
          repositoryId: null,
          payload: { description: "One more line of the new description.\n".repeat(40) },
          snapshot: { description: "" },
          details: null,
          createdAt: AGO(5),
        },
      ];
      await page.goto("/needs-you?item=request:edit");
      const diff = page.locator(".needs-you-detail .edit-proposal-diff");
      await expect(diff).toContainText("new description");
      expect(await diff.evaluate((e) => e.scrollHeight - e.clientHeight)).toBeLessThanOrEqual(1);
    },
  );

  test(
    "on a phone the setup checklist's Dismiss scrolls clear of the chat button",
    { tag: "@phone" },
    async ({ server, page }) => {
      test.skip(page.viewportSize()!.width >= 768, "a phone layout");
      server.setupChecklist = true;
      await page.goto("/taskboard");
      const dismiss = page.getByRole("button", { name: /^Dismiss/ });
      await dismiss.evaluate((e) => {
        for (let p = e.parentElement; p; p = p.parentElement) p.scrollTop = p.scrollHeight;
      });
      await expectClearOfChat(page, dismiss);
    },
  );

  test("number keys and J stay in the chat once its text is clicked", async ({ server, page }) => {
    ask(server, item("92"), item("93", { statusReasonAt: AGO(30) }));
    await page.goto("/needs-you?item=parked:92");
    const approve = page.locator(".needs-you-detail").getByRole("button", { name: "Approve" });
    await expect(approve).toBeVisible();
    const key = (await approve.locator("kbd").textContent())!;
    await page.getByRole("button", { name: "Open chat" }).click();
    const chat = page.getByRole("dialog", { name: "AI chat" });
    await chat.locator(".chat-panel-title").click();
    await expect(chat).toBeFocused();

    await page.keyboard.press(key);
    await page.keyboard.press("j");
    // A browser draws a clicked element's focus outline only once a key is pressed.
    await expect(chat).toBeFocused();
    await expect(chat).toHaveCSS("outline-style", "none");
    await expect(page).toHaveURL(/item=parked(:|%3A)92/);
    expect(server.writes).toEqual([]);

    // Another answer than the chat was sent, so one that leaked from it cannot pass for this one.
    await page.locator(".needs-you-detail h2").click();
    const reject = page.locator(".needs-you-detail").getByRole("button", { name: "Reject" });
    await page.keyboard.press((await reject.locator("kbd").textContent())!);
    await expect.poll(() => server.writes.map((w) => w.call)).toHaveLength(1);
    expect(server.writes[0].call).toContain("/workitems/92/human-feedback/reject");
  });
});
