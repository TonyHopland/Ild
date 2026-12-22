import type { Locator, Page } from "playwright/test";
import { workItem } from "../src/test-fixtures/runs";
import { WorkItemStatus } from "../src/types";
import { ADMIN_ITEMS, NAV_ITEMS, ROUTES } from "../src/utils/constants";
import { expect, test } from "./support/app";

const heading = (name: string) => (page: Page) => page.getByRole("heading", { name }).first();
const text = (value: string) => (page: Page) => page.getByText(value).first();

// Something only the page at that path shows, and something it shows once its data has arrived.
const PAGES: Record<string, ((page: Page) => Locator)[]> = {
  // The Taskboard has no heading.
  [ROUTES.TASKBOARD]: [
    (page) => page.getByRole("button", { name: "New work item" }).first(),
    text("Add the export button"),
  ],
  [ROUTES.NEEDS_YOU]: [heading("Needs you"), text("Nothing needs you right now")],
  [ROUTES.CHAT]: [
    heading("AI Chat"),
    // The select that offers the providers; its closed options are never visible themselves.
    (page) =>
      page
        .getByRole("combobox")
        .filter({ has: page.getByRole("option", { name: /Example provider/ }) }),
  ],
  [ROUTES.LOOP_EDITOR]: [heading("Loop Editor"), text("Feature loop")],
  [ROUTES.ANALYTICS]: [heading("Analytics"), text("Total runs")],
  // The version from the health read; scoped, as the footer shows it too.
  [ROUTES.SETTINGS]: [
    heading("General"),
    (page) => page.locator(".settings-pane").getByText("ve2e-beta"),
  ],
  [ROUTES.REPOSITORIES]: [heading("Repositories"), text("ild-web")],
  [ROUTES.AI_PROVIDERS]: [heading("AI Providers"), text("Example provider")],
  [ROUTES.GLOBAL_VARIABLES]: [heading("Global variables")],
  "/settings/work-item-server": [heading("WorkItem Server"), heading("Connection")],
};

async function expectPage(page: Page, path: string) {
  for (const shown of PAGES[path]) await expect(shown(page)).toBeVisible();
  await expect(page.locator(".route-error")).toHaveCount(0);
}

test.describe("navigation", () => {
  test.beforeEach(({ server }) => {
    server.items = [workItem({ status: WorkItemStatus.Backlog })];
  });

  for (const { label, path } of NAV_ITEMS) {
    test(`the ${label} tab opens its page`, async ({ page }) => {
      await page.goto(path === ROUTES.TASKBOARD ? ROUTES.ANALYTICS : ROUTES.TASKBOARD);
      await page.getByRole("navigation").getByRole("link", { name: label }).click();
      await expect(page).toHaveURL(path);
      await expectPage(page, path);
    });
  }

  for (const { label, path } of ADMIN_ITEMS) {
    test(`Admin > ${label} opens its page`, async ({ page }) => {
      await page.goto(ROUTES.TASKBOARD);
      await page.getByRole("button", { name: "Admin" }).click();
      await page.getByRole("menuitem", { name: label }).click();
      await expect(page).toHaveURL(path);
      await expectPage(page, path);
    });
  }

  for (const [from, to] of [
    ["/repositories", ROUTES.REPOSITORIES],
    ["/remote-providers", ROUTES.REPOSITORIES],
    ["/ai-providers", ROUTES.AI_PROVIDERS],
    ["/global-variables", ROUTES.GLOBAL_VARIABLES],
    ["/work-item-server", "/settings/work-item-server"],
  ]) {
    test(`${from} redirects to ${to}`, async ({ page }) => {
      await page.goto(from);
      await expect(page).toHaveURL(to);
      await expectPage(page, to);
    });

    test(`${from} keeps its query string`, async ({ page }) => {
      await page.goto(`${from}?from=bookmark`);
      await expect(page).toHaveURL(`${to}?from=bookmark`);
    });
  }
});

test("the setup checklist's Add an AI provider opens the new provider form", async ({
  server,
  page,
}) => {
  server.setupChecklist = true;
  await page.goto(ROUTES.TASKBOARD);
  await page.getByRole("link", { name: "Add an AI provider" }).click();
  await expect(page.getByRole("heading", { name: "New Provider" })).toBeVisible();
});
