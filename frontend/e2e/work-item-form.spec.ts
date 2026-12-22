import { expect, test } from "./support/app";
import { expectNoSidewaysScroll, expectOnScreen } from "./support/geometry";

test.describe("work item form", () => {
  test.beforeEach(async ({ server, page }) => {
    server.tags = ["frontend", "urgent", "Feature loop", "Docs loop"];
    await page.goto("/taskboard");
    await page.getByRole("button", { name: "New work item" }).first().click();
  });

  test("shows Linked issue without opening More", { tag: "@phone" }, async ({ page }) => {
    test.fixme(true, "#104: Linked issue is folded under More");
    await expect(page.getByLabel("Linked issue (optional)")).toBeVisible();
  });

  test("the loop picker selects a loop", { tag: "@phone" }, async ({ page }) => {
    const loops = page.getByRole("radiogroup", { name: "Loop" });
    await loops.getByRole("radio", { name: /^Docs loop/ }).check();
    await expect(loops.getByRole("radio", { name: /Docs loop/ })).toBeChecked();
    await expect(loops.getByRole("radio", { name: /Feature loop/ })).not.toBeChecked();
  });

  test("the Tags field offers the tags in use, without loop names", async ({ page }) => {
    await page.getByLabel("Tags").click();
    await expect(page.locator(".prompt-suggestion-item")).toHaveText(["frontend", "urgent"]);
  });

  test("Save to backlog creates the item", { tag: "@phone" }, async ({ server, page }) => {
    const dialog = page.getByRole("dialog", { name: "New work item" });
    await dialog.getByLabel("Title").fill("Add the export button");
    await dialog.getByLabel("Repository").selectOption("repo-1");
    await dialog.getByRole("radio", { name: /^Feature loop/ }).check();
    await dialog.getByRole("button", { name: "Save to backlog" }).click();
    await expect(dialog).toBeHidden();
    expect(server.writes.filter((w) => w.call === "POST /workitems")).toMatchObject([
      {
        body: {
          title: "Add the export button",
          repositoryId: "repo-1",
          tags: ["Feature loop"],
        },
      },
    ]);
  });

  test(
    "every action is on the screen and nothing scrolls sideways",
    { tag: "@phone" },
    async ({ page }) => {
      test.fixme(
        page.viewportSize()!.width < 768,
        "#109 finding 6: the form's actions do not fit a phone",
      );
      const dialog = page.getByRole("dialog", { name: "New work item" });
      await expectOnScreen(
        page,
        dialog.getByRole("button", { name: /^(Cancel|Save to backlog|Create and queue)$/ }),
      );
      await expectNoSidewaysScroll(page, dialog);
    },
  );
});
