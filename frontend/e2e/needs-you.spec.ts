import type { Page } from "playwright/test";
import { graph, item, node, TEMPLATE, visited } from "../src/test-fixtures/needsYou";
import { parkedRun } from "../src/test-fixtures/parkedNode";
import { LoopRunNodeStatus, NodeType, type WorkItem } from "../src/types";
import { expect, test, type FakeServer } from "./support/app";
import { box, expectOnScreen } from "./support/geometry";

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
  const areas = [".page-title", ".needs-you-filter", ".needs-you-list"];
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
      test.fixme(true, "#105: with nothing waiting, a message replaces the list and detail areas");
      park(server, item("92"));
      await page.goto("/needs-you");
      await expect(page.getByTestId("inbox-row")).toBeVisible();
      const one = await layout(page);
      server.items = [];
      await page.reload();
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
      const answers = detail.getByRole("button", { name: /^(Approve|Needs Work|Reject)$/ });
      await expect(answers).toHaveCount(3);
      // The detail scrolls, so only the width has to hold them.
      await expectOnScreen(page, answers, { scrolled: true });
    },
  );
});
