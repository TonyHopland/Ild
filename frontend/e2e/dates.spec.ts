import type { Locator } from "playwright/test";
import { graph, runOf, visits, workItem } from "../src/test-fixtures/runs";
import { LoopRunNodeStatus, LoopRunStatus, WorkItemStatus } from "../src/types";
import { expect, test } from "./support/app";
import { box, expectInside, expectNoSidewaysScroll } from "./support/geometry";

const at = "2026-12-25T22:58:58Z";
const host = `${"very-long-subdomain.".repeat(6)}example.com`;
const long = "The build failed and the run is retrying the node. ".repeat(4);
const path = `/work/${"a-very-long-directory-name/".repeat(5)}file.ts`;

/** The text is drawn on one line, and none of it is cut off. */
async function expectOneLine(element: Locator) {
  await expect(element).toBeVisible();
  const { lines, cut } = await element.evaluate((e) => {
    const range = document.createRange();
    range.selectNodeContents(e);
    return {
      lines: new Set([...range.getClientRects()].map((r) => Math.round(r.top))).size,
      cut: e.scrollWidth > e.clientWidth + 1 && getComputedStyle(e).display !== "inline",
    };
  });
  expect({ lines, cut }).toEqual({ lines: 1, cut: false });
}

test.describe("dates", () => {
  // A long form of the date, which takes the most room.
  test.use({ locale: "en-US" });

  test("the traffic log shows every row's date without squeezing the host @phone", async ({
    server,
    page,
  }) => {
    server.networkLog = [host, host, "x.test", "x.test", "registry.npmjs.org"].map((name, i) => ({
      id: `line-${i}`,
      host: name,
      port: 443,
      timestamp: at,
      decision: "Blocked",
      aiProviderId: null,
    }));
    await page.clock.setFixedTime(new Date(at));
    await page.goto("/settings/network");

    const table = page.getByRole("table", { name: "Traffic log" });
    const row = table.getByRole("row").filter({ hasText: host });
    const when = row.getByRole("cell").first();
    await expect(when).toHaveText(/12\/25\/2026.*first at 12\/25\/2026/);
    const first = when.getByText("first at");
    await expectOneLine(first);
    await expectInside(first, when);
    expect((await box(row.getByRole("cell").nth(1))).width).toBeGreaterThanOrEqual(170);
    // A port broken over two lines reads as another port.
    const plain = table.getByRole("row").filter({ hasText: "registry.npmjs.org" });
    await expectOneLine(plain.getByText(":443"));
    // A repeat count stays beside its host, on the same line.
    const short = table.getByRole("row").filter({ hasText: "x.test" }).getByRole("cell").nth(1);
    const port = await box(short.getByText(":443"));
    const count = await box(short.getByText("×2"));
    expect(count.x - (port.x + port.width)).toBeLessThanOrEqual(10);
    expect(Math.abs(count.y + count.height / 2 - (port.y + port.height / 2))).toBeLessThan(5);
    // On a desktop the table fits its card; on a phone it scrolls inside it, never the page.
    const scroller = table.locator("..");
    const spare = await scroller.evaluate((e) => e.clientWidth - e.scrollWidth);
    if (page.viewportSize()!.width > 390) expect(spare).toBeGreaterThanOrEqual(0);
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(
      page.viewportSize()!.width,
    );
  });

  test("a log line tells its date without opening it @phone", async ({ server, page }) => {
    server.on("GET", "/logging/level", () => ({
      level: "Information",
      startupLevel: "Information",
      isOverride: false,
    }));
    server.on("GET", "/logging/entries", () => [
      { id: 1, timestamp: at, level: "Error", source: "ILD.Core.LoopEngine", message: long + path },
    ]);
    await page.goto("/settings/logging");

    const time = page.getByRole("listitem").locator("time");
    await expect(time).toHaveAttribute("title", /12\/25\/2026/);
    await expectOneLine(time);
    await expectNoSidewaysScroll(page, page.getByRole("list").filter({ has: time }));
  });

  test("a run's events show their date beside a readable message @phone", async ({
    server,
    page,
  }) => {
    server.items = [workItem({ status: WorkItemStatus.Done })];
    server.loops[0] = { ...server.loops[0], ...graph };
    server.runs = [
      runOf({
        status: LoopRunStatus.Completed,
        completedAt: at,
        currentNodeId: "cleanup",
        nodes: visits(["start", LoopRunNodeStatus.Succeeded]),
      }),
    ];
    server.on("GET", "/loopruns/*/events", ({ params: [runId] }) => ({
      entries: [long, path].map((payload, i) => ({
        id: i + 1,
        runId,
        runNodeId: "rn-1",
        eventType: "HumanFeedbackRequested",
        payload,
        timestamp: at,
      })),
      nextCursor: 0,
      hasMore: false,
    }));
    await page.goto("/taskboard/wi-1");
    await page.getByRole("tab", { name: /^Runs \(1\)/ }).click();
    await page.getByRole("button", { name: /Start/ }).first().click();
    await page.getByRole("button", { name: "Events" }).click();

    const dialog = page.getByRole("dialog");
    const times = dialog.locator("time.node-event-time");
    await expect(times).toHaveCount(2);
    for (const time of await times.all()) {
      await expect(time).toContainText("12/25/2026");
      await expectOneLine(time);
    }
    const message = dialog.getByText(path);
    expect((await box(message)).width).toBeGreaterThanOrEqual(250);
    await expectNoSidewaysScroll(page, dialog);
  });
});
