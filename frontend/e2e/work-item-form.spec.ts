import { expect, test } from "./support/app";
import { DEFAULT_WORK_ITEM_PERMISSIONS } from "../src/utils/permissions";
import { box, expectNoSidewaysScroll, expectOnScreen } from "./support/geometry";

test.describe("work item form", () => {
  test.beforeEach(async ({ server, page }) => {
    server.tags = ["frontend", "urgent"];
    await page.goto("/taskboard");
    await page.getByRole("button", { name: "New work item" }).first().click();
  });

  test("shows Linked issue without opening More", { tag: "@phone" }, async ({ page }) => {
    await expect(page.getByLabel("Linked issue (optional)")).toBeVisible();
  });

  test("the loop picker selects a loop", { tag: "@phone" }, async ({ page }) => {
    const loops = page.getByRole("radiogroup", { name: "Loop" });
    await loops.getByRole("radio", { name: /^Docs loop/ }).check();
    await expect(loops.getByRole("radio", { name: /Docs loop/ })).toBeChecked();
    await expect(loops.getByRole("radio", { name: /Feature loop/ })).not.toBeChecked();
  });

  test("the Tags field offers the suggested tags", async ({ page }) => {
    const field = page.getByLabel("Tags");
    // The field takes its suggestions when it is typed in, so ask again until the tags have loaded.
    await expect(async () => {
      await field.fill("u");
      await field.fill("");
      await expect(page.locator(".prompt-suggestion-item")).toHaveText(["frontend", "urgent"], {
        timeout: 500,
      });
    }).toPass();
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
          startInBacklog: true,
        },
      },
    ]);
  });

  test("a permission changed after queueing failed is saved before the item is queued", async ({
    server,
    page,
  }) => {
    server.defaultPermissions = { ...DEFAULT_WORK_ITEM_PERMISSIONS, merge: "allow" };
    // The form took the repository's defaults when the page loaded.
    await page.reload();
    await page.getByRole("button", { name: "New work item" }).first().click();
    await page.route(
      "**/api/v1/workitems/*/transition",
      (route) => route.fulfill({ status: 400, json: { error: "Limit reached." } }),
      { times: 1 },
    );
    const dialog = page.getByRole("dialog", { name: "New work item" });
    await dialog.getByLabel("Title").fill("Add the export button");
    await dialog.getByLabel("Repository").selectOption("repo-1");
    await dialog.getByRole("radio", { name: /^Feature loop/ }).check();
    await dialog.getByRole("button", { name: "Create and queue" }).click();
    await expect(dialog.getByRole("alert")).toContainText("Created, but not queued");

    await dialog.getByRole("button", { name: "Change" }).click();
    const merge = dialog.getByRole("radiogroup", { name: "Merge PR" });
    await expect(merge.getByRole("radio", { name: "Allow" })).toBeChecked();
    await merge.getByRole("radio", { name: "Ask" }).check();
    await dialog.getByRole("button", { name: "Create and queue" }).click();
    await expect(dialog).toBeHidden();

    expect(server.writes.map((w) => w.call)).toEqual([
      "POST /workitems",
      "PUT /workitems/wi-new/permissions",
      "PUT /workitems/wi-new",
      "POST /workitems/wi-new/transition",
    ]);
    expect(server.writes[1].body).toMatchObject({ merge: "ask" });
  });

  test(
    "every action is on the screen and nothing scrolls sideways",
    { tag: "@phone" },
    async ({ page }) => {
      const dialog = page.getByRole("dialog", { name: "New work item" });
      const actions = dialog.getByRole("button", {
        name: /^(Cancel|Save to backlog|Create and queue)$/,
      });
      await expect(actions).toHaveCount(3);
      await expectOnScreen(page, actions);
      await expectNoSidewaysScroll(page, dialog);
      const chat = await box(page.locator(".chat-bubble-fab"));
      for (const action of await actions.all()) {
        const b = await box(action);
        const clear =
          b.x + b.width <= chat.x ||
          b.x >= chat.x + chat.width ||
          b.y + b.height <= chat.y ||
          b.y >= chat.y + chat.height;
        expect(clear, (await action.textContent())!).toBe(true);
      }
    },
  );

  test("Repository and Loop are on the screen without scrolling", async ({ page }) => {
    const dialog = page.getByRole("dialog", { name: "New work item" });
    await expectOnScreen(page, dialog.getByLabel("Repository"));
    await expectOnScreen(page, dialog.getByRole("radiogroup", { name: "Loop" }));
    const description = await box(dialog.getByLabel("Description"));
    expect(description.height).toBeGreaterThan(300);
  });
});
