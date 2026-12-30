import type { Page } from "playwright/test";
import { expect, Refusal, test, type FakeServer } from "./support/app";

const KEY = "appearance.theme";
const DEFAULT_BG = "rgb(19, 19, 28)";
const FOREST_BG = "rgb(14, 22, 18)";

const forest = JSON.stringify({ v: 1, preset: "forest" });
const background = (page: Page) => page.locator("html");

/** The server keeps what is saved, so a reload reads it back. */
function keepPreferences(server: FakeServer, stored: Record<string, string> = {}) {
  server.on("GET", "/preferences", () => stored);
  server.on("PUT", "/preferences/*", ({ params: [key], body }) => {
    stored[key] = body.value;
    return null;
  });
  server.on("GET", "/auth/sessions", () => []);
  return stored;
}

test.describe("theme", () => {
  test("a picked theme applies at once and stays over a reload, without a flash @phone", async ({
    server,
    page,
  }) => {
    const stored = keepPreferences(server);
    await page.goto("/settings/user");
    await expect(background(page)).toHaveCSS("background-color", DEFAULT_BG);

    await page.getByRole("button", { name: "Forest" }).click();

    await expect(background(page)).toHaveCSS("background-color", FOREST_BG);
    expect(stored[KEY]).toBe(forest);

    // With the app's scripts held back, only index.html's own script can have set the colour.
    await page.route(/\/assets\/.*\.js$/, (route) => route.abort());
    await page.reload();
    await expect(page.locator("#root")).toBeEmpty();
    expect(await page.evaluate(() => document.documentElement.style.getPropertyValue("--bg"))).toBe(
      "#0e1612",
    );
  });

  test("the login page shows the cached theme", async ({ server, page }) => {
    keepPreferences(server, { [KEY]: forest });
    await page.goto("/settings/user");
    await expect(background(page)).toHaveCSS("background-color", FOREST_BG);

    server.on("GET", "/auth/me", () => new Refusal(401, { error: "Signed out" }));
    await page.reload();

    await expect(page).toHaveURL("/login");
    await expect(background(page)).toHaveCSS("background-color", FOREST_BG);
  });

  test("custom colours preview, cancel, save and reset", async ({ server, page }) => {
    const stored = keepPreferences(server);
    await page.goto("/settings/user");

    await page.getByRole("button", { name: "Customize colours" }).click();
    await page.getByLabel("Background").fill("#200030");
    await expect(background(page)).toHaveCSS("background-color", "rgb(32, 0, 48)");
    await page.getByRole("button", { name: "Cancel" }).click();
    await expect(background(page)).toHaveCSS("background-color", DEFAULT_BG);
    expect(stored[KEY]).toBeUndefined();

    await page.getByRole("button", { name: "Customize colours" }).click();
    await page.getByLabel("Background").fill("#200030");
    await page.getByRole("button", { name: "Save" }).click();
    await expect(page.getByRole("button", { name: "Custom (Default)" })).toBeVisible();
    expect(JSON.parse(stored[KEY]).colors.bg).toBe("#200030");

    await page.getByRole("button", { name: "Customize colours" }).click();
    await page.getByRole("button", { name: "Reset to Default" }).click();
    await expect(background(page)).toHaveCSS("background-color", DEFAULT_BG);
    // Leaving the page drops the preview for the saved theme.
    await page.getByRole("navigation").getByRole("link", { name: "Analytics" }).click();
    await expect(background(page)).toHaveCSS("background-color", "rgb(32, 0, 48)");
  });
});
