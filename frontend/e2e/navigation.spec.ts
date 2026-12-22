import type { Locator, Page } from "playwright/test";
import { ADMIN_ITEMS, NAV_ITEMS, ROUTES } from "../src/utils/constants";
import { expect, test } from "./support/app";

const heading = (name: string) => (page: Page) => page.getByRole("heading", { name }).first();

// Something only the page at that path shows.
const PAGES: Record<string, (page: Page) => Locator> = {
  // The Taskboard has no heading.
  [ROUTES.TASKBOARD]: (page) => page.getByRole("button", { name: "New work item" }).first(),
  [ROUTES.NEEDS_YOU]: heading("Needs you"),
  [ROUTES.CHAT]: heading("AI Chat"),
  [ROUTES.LOOP_EDITOR]: heading("Loop Editor"),
  [ROUTES.ANALYTICS]: heading("Analytics"),
  [ROUTES.SETTINGS]: heading("General"),
  [ROUTES.REPOSITORIES]: heading("Repositories"),
  [ROUTES.AI_PROVIDERS]: heading("AI Providers"),
  [ROUTES.GLOBAL_VARIABLES]: heading("Global variables"),
  "/settings/work-item-server": heading("WorkItem Server"),
};

test.describe("navigation", () => {
  for (const { label, path } of NAV_ITEMS) {
    test(`the ${label} tab opens its page`, async ({ page }) => {
      await page.goto(path === ROUTES.TASKBOARD ? ROUTES.ANALYTICS : ROUTES.TASKBOARD);
      await page.getByRole("navigation").getByRole("link", { name: label }).click();
      await expect(page).toHaveURL(path);
      await expect(PAGES[path](page)).toBeVisible();
      await expect(page.locator(".route-error")).toHaveCount(0);
    });
  }

  for (const { label, path } of ADMIN_ITEMS) {
    test(`Admin > ${label} opens its page`, async ({ page }) => {
      await page.goto(ROUTES.TASKBOARD);
      await page.getByRole("button", { name: "Admin" }).click();
      await page.getByRole("menuitem", { name: label }).click();
      await expect(page).toHaveURL(path);
      await expect(PAGES[path](page)).toBeVisible();
      await expect(page.locator(".route-error")).toHaveCount(0);
    });
  }

  for (const [from, to] of [
    ["/repositories", ROUTES.REPOSITORIES],
    ["/remote-providers", ROUTES.REPOSITORIES],
    ["/ai-providers", ROUTES.AI_PROVIDERS],
    ["/global-variables", ROUTES.GLOBAL_VARIABLES],
    ["/work-item-server", "/settings/work-item-server"],
  ]) {
    const keepsQuery = !["/global-variables", "/work-item-server"].includes(from);

    test(`${from} redirects to ${to}`, async ({ page }) => {
      await page.goto(from);
      await expect(page).toHaveURL(to);
      await expect(PAGES[to](page)).toBeVisible();
      await expect(page.locator(".route-error")).toHaveCount(0);
    });

    test(`${from} keeps its query string`, async ({ page }) => {
      test.fixme(!keepsQuery, `${from} drops the query string when it redirects`);
      await page.goto(`${from}?from=bookmark`);
      await expect(page).toHaveURL(`${to}?from=bookmark`);
    });
  }
});
