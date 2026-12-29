import { workItem } from "../src/test-fixtures/runs";
import { WorkItemStatus } from "../src/types";
import { expect, test } from "./support/app";
import { box } from "./support/geometry";

test("a dragged card sees which columns take it, and only those get it", async ({
  server,
  page,
}) => {
  server.items = [
    workItem({
      status: WorkItemStatus.Backlog,
      currentLoopRunId: null,
      latestLoopRunId: null,
      moves: [
        { column: WorkItemStatus.Running, allowed: false, reason: "Move it to the queue first." },
        { column: WorkItemStatus.WorkQueue, allowed: true },
      ],
    }),
  ];
  const sent: unknown[] = [];
  page.on("request", (request) => {
    if (request.method() === "POST" && request.url().includes("/api/v1/workitems/")) {
      sent.push(request.postDataJSON());
    }
  });
  await page.goto("/taskboard");
  const column = (status: string) => page.locator(`.taskboard-column[data-status="${status}"]`);
  const card = column("Backlog").getByText(server.items[0].title);
  const from = await box(card);
  const running = await box(column("Running"));
  const queue = await box(column("WorkQueue"));

  await page.mouse.move(from.x + 10, from.y + 5);
  await page.mouse.down();
  await page.mouse.move(running.x + running.width / 2, running.y + 100, { steps: 5 });

  await expect(column("Running")).toHaveCSS("opacity", "0.4");
  await expect(column("WorkQueue")).toHaveCSS("opacity", "1");
  expect(await box(column("Running"))).toEqual(running);
  expect(await box(column("WorkQueue"))).toEqual(queue);
  await page.mouse.up();
  await expect(column("Running")).toHaveCSS("opacity", "1");

  const moved = page.waitForRequest("**/api/v1/workitems/*/transition");
  await card.dragTo(column("WorkQueue"));
  await moved;
  // The refused drop sent nothing before this.
  expect(sent).toEqual([{ targetStatus: WorkItemStatus.WorkQueue }]);
});
