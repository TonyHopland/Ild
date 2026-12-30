import type { Page } from "playwright/test";
import { expect, Refusal, test, type FakeServer } from "./support/app";
import { chatMessage, chatSession } from "./support/data";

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
    await expect.poll(() => stored[KEY]).toBe(forest);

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
    const cached = () => page.evaluate(() => localStorage.getItem("ild.theme"));

    await page.getByRole("button", { name: "Customize colours" }).click();
    const before = await cached();
    await page.getByLabel("Background").fill("#200030");
    await expect(background(page)).toHaveCSS("background-color", "rgb(32, 0, 48)");
    expect(await cached()).toBe(before);
    await page.getByRole("button", { name: "Cancel" }).click();
    await expect(background(page)).toHaveCSS("background-color", DEFAULT_BG);
    expect(await cached()).toBe(before);
    expect(stored[KEY]).toBeUndefined();

    await page.getByRole("button", { name: "Customize colours" }).click();
    await page.getByLabel("Background").fill("#200030");
    await page.getByRole("button", { name: "Save" }).click();
    await expect(page.getByRole("button", { name: "Custom (Default)" })).toBeVisible();
    await expect.poll(() => stored[KEY]).toContain('"bg":"#200030"');

    await page.getByRole("button", { name: "Customize colours" }).click();
    await page.getByRole("button", { name: "Reset to Default" }).click();
    await expect(background(page)).toHaveCSS("background-color", DEFAULT_BG);
    // Leaving the page drops the preview for the saved theme.
    await page.getByRole("navigation").getByRole("link", { name: "Analytics" }).click();
    await expect(background(page)).toHaveCSS("background-color", "rgb(32, 0, 48)");

    await page.goto("/settings/user");
    await page.getByRole("button", { name: "Customize colours" }).click();
    await page.getByRole("button", { name: "Reset to Default" }).click();
    await page.getByRole("button", { name: "Save" }).click();
    await expect(page.getByRole("button", { name: "Default" })).toHaveAttribute(
      "aria-pressed",
      "true",
    );
    await expect.poll(() => stored[KEY]).toBe(JSON.stringify({ v: 1, preset: "default" }));
    await expect(background(page)).toHaveCSS("background-color", DEFAULT_BG);
  });
});

test("the loop canvas follows the chosen theme, not the operating system's", async ({
  server,
  page,
}) => {
  keepPreferences(server, { [KEY]: forest });
  await page.emulateMedia({ colorScheme: "light" });
  await page.goto("/loop-editor");
  await page.getByText("Feature loop").first().click();

  await expect(page.locator(".react-flow")).toHaveCSS("color-scheme", "dark");
});

test("an open terminal takes the server's theme over the cached one, without reconnecting", async ({
  server,
  page,
}) => {
  let answer!: () => void;
  const asked = new Promise<void>((resolve) => (answer = resolve));
  await page.route("**/api/v1/preferences", async (route) => {
    await asked;
    await route.fulfill({ json: { [KEY]: forest } });
  });
  server.on("GET", `/aiproviders/${server.providers[0].id}/configure/review`, () => ({
    pending: false,
    review: null,
  }));
  let connections = 0;
  await page.routeWebSocket(/\/configure\?/, (socket) => {
    connections++;
    socket.send("shell ready");
  });
  await page.goto("/settings/ai-providers");
  const card = page.getByRole("region", { name: server.providers[0].name });
  await card.getByRole("button", { name: "Configure in CLI" }).first().click();
  const screen = page.locator(".xterm-scrollable-element");
  await expect(page.locator(".pt-screen")).toContainText("shell ready");
  await expect(screen).toHaveCSS("background-color", "rgb(15, 15, 31)");

  answer();

  await expect(screen).not.toHaveCSS("background-color", "rgb(15, 15, 31)");
  await expect(background(page)).toHaveCSS("background-color", FOREST_BG);
  expect(connections).toBe(1);
});

test("markdown in the user's own chat bubble reads in the light theme", async ({
  server,
  page,
}) => {
  keepPreferences(server, { [KEY]: JSON.stringify({ v: 1, preset: "light" }) });
  const text = "## Heading\n\n[link](https://example.com)\n\n> quoted\n\n|a|\n|-|\n|1|\n|2|";
  server.chats = [{ ...chatSession(), messages: [chatMessage(1, text)] }];
  await page.goto("/chat/chat-1");

  const bubble = page.locator(".chat-msg-user");
  const colour = await bubble.evaluate((el) => getComputedStyle(el).color);
  for (const part of ["h2", "a", "blockquote", "th"]) {
    await expect(bubble.locator(part)).toHaveCSS("color", colour);
  }
  await expect(bubble.locator("tr:nth-child(even)")).toHaveCSS(
    "background-color",
    "rgba(0, 0, 0, 0)",
  );
});
