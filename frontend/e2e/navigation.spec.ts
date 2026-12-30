import type { Locator, Page } from "playwright/test";
import { workItem } from "../src/test-fixtures/runs";
import { WorkItemStatus } from "../src/types";
import { NAV_ITEMS, ROUTES } from "../src/utils/constants";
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
  [ROUTES.USER_SETTINGS]: [heading("User"), heading("Profile")],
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

  test("each tab opens its page", async ({ page }) => {
    // Not the first tab's page, so that every click is a change of page.
    await page.goto(ROUTES.ANALYTICS);
    for (const { label, path } of NAV_ITEMS)
      await test.step(label, async () => {
        await page.getByRole("navigation").getByRole("link", { name: label }).click();
        await expect(page).toHaveURL(path);
        await expectPage(page, path);
      });
  });

  test("User settings in the username menu opens its page", async ({ server, page }) => {
    server.on("GET", "/auth/sessions", () => []);
    await page.goto(ROUTES.TASKBOARD);
    await page.getByRole("button", { name: "operator" }).click();
    await page.getByRole("menuitem", { name: "User settings" }).click();
    await expect(page).toHaveURL(ROUTES.USER_SETTINGS);
    await expectPage(page, ROUTES.USER_SETTINGS);
  });

  test("the Settings sections outside the tabs open", async ({ page }) => {
    for (const path of [
      ROUTES.REPOSITORIES,
      ROUTES.AI_PROVIDERS,
      ROUTES.GLOBAL_VARIABLES,
      "/settings/work-item-server",
    ]) {
      await page.goto(path);
      await expectPage(page, path);
    }
  });

  // Which old address goes where is in Settings.test.tsx; this is the built app following one.
  test("an old address redirects and keeps its query string", async ({ page }) => {
    await page.goto("/remote-providers?from=bookmark");
    await expect(page).toHaveURL(`${ROUTES.REPOSITORIES}?from=bookmark`);
    await expectPage(page, ROUTES.REPOSITORIES);
  });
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
