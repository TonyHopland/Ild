import { graph, runOf, visits, workItem } from "../src/test-fixtures/runs";
import { LoopRunNodeStatus, LoopRunStatus, WorkItemStatus } from "../src/types";
import { expect, test } from "./support/app";
import { box } from "./support/geometry";

test.describe("network log link", () => {
  test("Network log of this run arrives at the log, filtered to the run", async ({
    server,
    page,
  }) => {
    server.items = [workItem({ status: WorkItemStatus.Done })];
    server.loops[0] = { ...server.loops[0], ...graph };
    server.runs = [
      runOf({
        status: LoopRunStatus.Completed,
        completedAt: "2026-06-01T11:00:00Z",
        currentNodeId: "cleanup",
        nodes: visits(["start", LoopRunNodeStatus.Succeeded]),
      }),
    ];
    server.networkLog = Array.from({ length: 40 }, (_, i) => ({
      id: `line-${i}`,
      host: `host-${i}.example.com`,
      port: 443,
      timestamp: "2026-06-01T10:00:00Z",
      decision: "Allowed",
      aiProviderId: null,
      runId: server.runs[0].id,
    }));
    // What sits above the log arrives after it, and grows.
    let arrive = () => {};
    const arrived = new Promise<void>((resolve) => (arrive = resolve));
    await page.route("**/api/v1/network/protected", async (route) => {
      await arrived;
      await route.fulfill({
        json: Array.from({ length: 12 }, (_, i) => ({
          id: `protected-${i}`,
          name: `Protected destination ${i}`,
          hosts: [`protected-${i}.example.com`],
          addresses: [],
          ranges: [],
          enabled: true,
        })),
      });
    });
    await page.goto("/taskboard/wi-1");
    await page.getByRole("tab", { name: /^Runs \(1\)/ }).click();
    await page.getByRole("button", { name: "Run actions" }).click();
    await page.getByRole("menuitem", { name: "Network log of this run" }).click();
    await expect(page.getByRole("cell", { name: "host-0.example.com:443" })).toBeAttached();

    arrive();

    const heading = page.getByRole("heading", { name: "Traffic log" });
    await expect(page.getByText("Protected destination 11")).toBeAttached();
    await expect(heading).toBeInViewport();
    await expect.poll(async () => (await box(heading)).y).toBeLessThan(200);
    await expect(
      page.getByRole("button", { name: `Remove the run filter ${server.runs[0].id}` }),
    ).toBeVisible();

    // Keys faster than the URL follows must all stay, and typing must not move the page.
    const before = await box(heading);
    const filter = page.getByLabel("Filter the traffic log by work item");
    await filter.pressSequentially("wi-1234567890");
    await expect(filter).toHaveValue("wi-1234567890");
    await expect(page).toHaveURL(/workItemId=wi-1234567890/);
    expect((await box(heading)).y).toBe(before.y);
  });
});
