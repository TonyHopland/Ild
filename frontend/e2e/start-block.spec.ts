import { workItem } from "../src/test-fixtures/runs";
import { WorkItemStatus } from "../src/types";
import { expect, test } from "./support/app";
import { expectInside, expectNoSidewaysScroll } from "./support/geometry";

test(
  "a Ready item this ILD cannot start says why on its card and what to do in its dialog",
  { tag: "@phone" },
  async ({ server, page }) => {
    const address = "dev.azure.com/example-org/a-project-with-a-long-name/example-web";
    server.items = [
      workItem({
        status: WorkItemStatus.Ready,
        repositoryId: null,
        repositoryAddress: address,
        startBlock: { kind: "severalRepositoriesMatch" },
        repositoryParallelismHold: { inProgress: 1, limit: 1 },
        currentLoopRunId: null,
        latestLoopRunId: null,
      }),
    ];
    // The board's columns are at their narrowest just above the phone layout.
    if (page.viewportSize()!.width > 390) await page.setViewportSize({ width: 800, height: 900 });
    await page.goto("/taskboard");
    const column = page.getByRole("tab", { name: /Work queue/ });
    const card = page.locator("[data-work-item-id]");
    await expect(card.or(column).first()).toBeVisible();
    if (await column.isVisible()) await column.click();

    const label = card.getByText("Several repositories match");
    await expect(label).toBeVisible();
    await expect(card.getByText(address)).toBeVisible();
    await expectInside(label.or(card.getByText(address)), card);
    expect(await card.evaluate((e) => e.scrollWidth - e.clientWidth)).toBeLessThanOrEqual(0);

    await card.click();
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    await expect(dialog.getByText(/^Remove the duplicate/)).toBeVisible();
    await expect(dialog.getByRole("button", { name: /^Start/ })).toHaveCount(0);
    await expectNoSidewaysScroll(page, dialog);
  },
);

test(
  "the Work queue says how many items cannot start here, and a loop's name fits its card and dialog",
  { tag: "@phone" },
  async ({ server, page }) => {
    const name = "a-loop-that-somebody-gave-a-rather-long-name-without-spaces";
    const queued = (id: string, more: Parameters<typeof workItem>[0]) =>
      workItem({
        id,
        status: WorkItemStatus.Ready,
        repositoryId: "repo-1",
        currentLoopRunId: null,
        latestLoopRunId: null,
        ...more,
      });
    server.items = [
      queued("wi-1", { loopName: name, startBlock: { kind: "missingLoop", name } }),
      queued("wi-2", { startBlock: { kind: "noLoopSet" } }),
      queued("wi-3", { loopName: "Feature loop" }),
    ];
    if (page.viewportSize()!.width > 390) await page.setViewportSize({ width: 800, height: 900 });
    await page.goto("/taskboard");
    const cards = page.locator("[data-work-item-id]");
    const column = page.getByRole("tab", { name: /Work queue/ });
    await expect(cards.or(column).first()).toBeVisible();
    if (await column.isVisible()) await column.click();

    await expect(page.getByText("2 cannot start here")).toBeVisible();
    await expectInside(
      page.getByText("2 cannot start here"),
      page.locator('.taskboard-column[data-status="WorkQueue"]'),
    );
    const label = cards.first().getByText(`Missing loop: ${name}`);
    await expectInside(label, cards.first());

    await cards.first().click();
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    await expect(dialog.getByText(/^Create or unarchive a loop/)).toBeVisible();
    await expectInside(dialog.getByText(`Missing loop: ${name}`), dialog);
    await expectNoSidewaysScroll(page, dialog);
  },
);
