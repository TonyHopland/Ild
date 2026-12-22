import { expect, test } from "./support/app";
import { expectInside, expectNoSidewaysScroll, expectOnScreen } from "./support/geometry";

test.describe("page headers", () => {
  test("AI Providers keeps New Provider on the screen", { tag: "@phone" }, async ({ page }) => {
    await page.goto("/settings/ai-providers");
    const create = page.getByRole("button", { name: "+ New Provider" });
    await expectOnScreen(page, create);
    await expectNoSidewaysScroll(page, page.locator(".settings-pane"));

    await page.getByRole("button", { name: "Installed agent CLIs" }).click();
    await expectOnScreen(page, page.getByRole("dialog", { name: "Installed agent CLIs" }), {
      scrolled: true,
    });
  });

  test("the Loop Editor's header buttons lie inside it", { tag: "@phone" }, async ({ page }) => {
    await page.goto("/loop-editor/tmpl-1");
    const header = page.locator(".loop-editor-header");
    await expect(header.getByRole("button", { name: "Save", exact: true })).toBeVisible();
    await expectInside(header.getByRole("button"), header);
    await expectNoSidewaysScroll(page, page.locator(".route-content, main").first());
  });
});
