import { expect, test } from "./support/app";
import { expectClearOfChat, expectUncovered } from "./support/geometry";

test(
  "the environment password banner leaves New work item clear of the chat button",
  { tag: "@phone" },
  async ({ server, page }) => {
    server.on("GET", "/auth/me", () => ({
      id: "operator",
      username: "operator",
      usesEnvironmentPassword: true,
    }));
    await page.goto("/taskboard");
    const banner = page.locator(".env-password-banner");
    await expect(banner).toBeVisible();

    const create = page.getByRole("button", { name: "New work item" });
    await expectClearOfChat(page, create);
    await expectUncovered(create);
    await expectClearOfChat(page, banner.getByRole("button", { name: "Dismiss" }));
  },
);
