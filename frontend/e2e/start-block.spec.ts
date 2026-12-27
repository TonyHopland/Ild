import { workItem } from "../src/test-fixtures/runs";
import { WorkItemStatus, type RepositoryQuestion } from "../src/types";
import { expect, test } from "./support/app";
import {
  box,
  expectClearOfChat,
  expectInside,
  expectNoSidewaysScroll,
  expectOnScreen,
  expectTouchable,
} from "./support/geometry";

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
        startBlock: {
          kind: "severalRepositoriesMatch",
          reason: `Several repositories of this ILD have the address ${address}. Leave it on only one of them.`,
        },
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
    await expect(dialog.getByText(/^Several repositories of this ILD/)).toBeVisible();
    await expectTouchable(page, dialog.getByRole("link", { name: "Open Repositories" }));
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
      queued("wi-1", {
        loopName: name,
        startBlock: { kind: "missingLoop", name, reason: `This ILD has no loop named "${name}".` },
      }),
      queued("wi-2", { startBlock: { kind: "noLoopSet", reason: "No loop set." } }),
      queued("wi-3", {
        loopName: "Feature loop",
        concurrencyLimitHold: { inUse: 4, limit: 4, waitingForPerson: 4 },
      }),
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
    await expectInside(cards.last().getByText(/^Waiting for a free slot/), cards.last());
    const label = cards.first().getByText(`Missing loop: ${name}`);
    await expectInside(label, cards.first());

    await cards.first().click();
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    await expect(dialog.getByText(/^This ILD has no loop named/)).toBeVisible();
    await expectInside(dialog.getByText(`Missing loop: ${name}`), dialog);
    await expectNoSidewaysScroll(page, dialog);
  },
);

test(
  "choosing a repository for an unmatched address takes the bullet off every card that names it",
  { tag: "@phone" },
  async ({ server, page }) => {
    const address = "dev.azure.com/example-org/a-project-with-a-long-name/ild-web";
    const phone = page.viewportSize()!.width <= 390;
    const former = "dev.azure.com/example-org/a-project-with-a-long-name/ild-web-before-its-rename";
    server.items = ["wi-1", "wi-2"].map((id) =>
      workItem({
        id,
        title: `Add the export button ${id}`,
        status: WorkItemStatus.Ready,
        repositoryId: null,
        startBlock: { kind: "missingRepository", name: former, reason: "No repository has it." },
        currentLoopRunId: null,
        latestLoopRunId: null,
      }),
    );
    server.on(
      "GET",
      "/workitems/*/repository-question",
      () =>
        ({
          address: former,
          suggestedRepositoryId: null,
          otherItems: 1,
          otherIlds: true,
          repositories: [
            { id: "repo-2", name: "docs", address: null },
            { id: "repo-1", name: "ild-web", address },
          ],
        }) satisfies RepositoryQuestion,
    );
    server.on("POST", "/workitems/*/repository-question", ({ body }) => {
      for (const item of server.items)
        Object.assign(item, { ...body, repositoryAddress: address, startBlock: null });
      server.push("work-item", "WorkItemBoardReordered", { workItemId: null });
      return { written: server.items.length };
    });
    await page.goto("/taskboard");
    const cards = page.locator("[data-work-item-id]");
    const column = page.getByRole("tab", { name: /Work queue/ });
    await expect(cards.or(column).first()).toBeVisible();
    if (await column.isVisible()) await column.click();
    await expect(cards.getByText("Missing repository")).toHaveCount(2);

    await cards.first().click();
    const dialog = page.getByRole("dialog", { name: "Work item details" });
    await expect(dialog.getByRole("tab", { name: "Overview" })).toHaveAttribute(
      "aria-selected",
      "true",
    );
    await dialog.getByRole("tab", { name: "Action" }).click();
    const repository = dialog.getByRole("combobox", { name: /^Which repository/ });
    const confirm = dialog.getByRole("button", { name: "Confirm" });
    await expect(dialog.getByRole("form").getByText(former)).toBeVisible();
    await expect(repository).toHaveValue("");
    const settings = dialog.getByRole("link", { name: /Settings → Repositories/ });
    await repository.selectOption("repo-1");
    await expect(dialog.getByText("No action required.")).toHaveCount(0);
    await expectOnScreen(page, repository.or(confirm));
    await settings.scrollIntoViewIfNeeded();
    await expectOnScreen(page, settings);
    await expectNoSidewaysScroll(page, dialog);
    if (phone) {
      for (const control of [repository, confirm, settings])
        expect((await box(control)).height).toBeGreaterThanOrEqual(44);
      await expectClearOfChat(page, repository.or(confirm));
      await expect(dialog.getByText(address, { exact: true })).toBeVisible();
    }

    await confirm.click();
    await expect(repository).toHaveCount(0);
    expect(server.writes).toContainEqual({
      call: "POST /workitems/wi-1/repository-question",
      body: { repositoryId: "repo-1", replacedAddress: former },
    });
    await dialog.getByRole("button", { name: "Close" }).click();
    await expect(cards).toHaveCount(2);
    await expect(cards.getByText("Missing repository")).toHaveCount(0);
  },
);
