import type { Locator } from "playwright/test";
import { expect, test } from "./support/app";
import { box, expectClearOfChat, expectNoSidewaysScroll, expectOnScreen } from "./support/geometry";

test.describe("work item form", () => {
  test.beforeEach(async ({ page }) => {
    await page.goto("/taskboard");
    await page.getByRole("button", { name: "New work item" }).first().click();
  });

  test(
    "Linked issue, Branch name and every action are on the screen, and nothing scrolls sideways",
    { tag: "@phone" },
    async ({ page }) => {
      const dialog = page.getByRole("dialog", { name: "New work item" });
      // Neither is behind a fold.
      await expect(dialog.getByLabel("Linked issue (optional)")).toBeVisible();
      await expect(dialog.getByLabel("Branch name (optional)")).toBeVisible();
      const actions = dialog.getByRole("button", {
        name: /^(Cancel|Save to backlog|Create and queue)$/,
      });
      await expect(actions).toHaveCount(3);
      await expectOnScreen(page, actions);
      await expectNoSidewaysScroll(page, dialog);
      await expectClearOfChat(page, actions);
      if (page.viewportSize()!.width < 768) {
        const rows = await Promise.all((await actions.all()).map(async (a) => (await box(a)).y));
        expect(new Set(rows).size).toBe(1);
      }
    },
  );

  test("Repository and Loop need no scrolling, and the footer keeps room for the chat button only while it lies over it", async ({
    page,
  }) => {
    const dialog = page.getByRole("dialog", { name: "New work item" });
    await expectOnScreen(page, dialog.getByLabel("Repository"));
    await expectOnScreen(page, dialog.getByRole("radiogroup", { name: "Loop" }));
    expect((await box(dialog.getByLabel("Description"))).height).toBeGreaterThan(300);

    const actions = dialog.getByRole("button", {
      name: /^(Cancel|Save to backlog|Create and queue)$/,
    });
    const last = dialog.getByRole("button", { name: "Create and queue" });
    const rightEdge = async (locator: Locator) => {
      const b = await box(locator);
      return b.x + b.width;
    };
    const contentEdge = () => rightEdge(dialog.locator(".wiv2-overview-aside:visible"));
    await expectClearOfChat(page, actions);
    expect(await rightEdge(last)).toBeLessThan((await contentEdge()) - 20);

    const chat = await box(page.locator(".chat-bubble-fab"));
    await page.mouse.move(chat.x + chat.width / 2, chat.y + chat.height / 2);
    await page.mouse.down();
    await page.mouse.move(300, 300, { steps: 5 });
    await page.mouse.up();

    await expect
      .poll(async () => Math.abs((await rightEdge(last)) - (await contentEdge())))
      .toBeLessThanOrEqual(1);
  });
});
