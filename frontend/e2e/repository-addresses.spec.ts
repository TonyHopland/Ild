import { expect, test } from "./support/app";
import { expectNoSidewaysScroll } from "./support/geometry";
import { repository } from "./support/data";

test(
  "a repository's address is named once, and a long local path does not widen the page",
  { tag: "@phone" },
  async ({ server, page }) => {
    server.on("GET", "/repositories/*/preview-env", () => ({}));
    server.on("GET", "/repositories", () => [
      { ...repository, address: "git.example.com/example/ild-web" },
      {
        ...repository,
        id: "repo-2",
        name: "local-copy",
        cloneUrl: `/srv/git/${"a-long-folder-name-".repeat(5)}local-copy`,
        address: null,
      },
    ]);
    await page.goto("/repositories");
    const row = page.locator(".repo-row").filter({ hasText: repository.name }).first();
    await expect(row).toBeVisible();
    await expect(page.getByText(/This clone URL gives no address/)).toBeVisible();
    await expectNoSidewaysScroll(page, page.locator(".settings-pane"));
    await expect(row.getByText(/git\.example\.com\/example\/ild-web/)).toHaveCount(1);
  },
);

test(
  "a repository's issues can be on another provider, named by project",
  { tag: "@phone" },
  async ({ server, page }) => {
    server.on("GET", "/repositories/*/preview-env", () => ({}));
    server.on("GET", "/repositories", () => [repository]);
    server.on("GET", "/remoteproviders", () => [
      { id: repository.remoteProviderId, name: "Forge", type: "Forgejo" },
      { id: "provider-2", name: "Backlog", type: "AzureDevOps" },
    ]);
    let saved: unknown;
    server.on("PUT", `/repositories/${repository.id}`, ({ body }) => {
      saved = body;
      return repository;
    });
    await page.goto("/repositories");
    const row = page.locator(".repo-row").filter({ hasText: repository.name });
    await row.getByRole("button", { name: "Edit" }).click();
    const dialog = page.getByRole("dialog");
    const project = dialog.getByLabel("Issue project");
    await expect(project).toHaveCount(0);

    await dialog.getByLabel("Issues").selectOption("provider-2");
    await project.fill("contoso/Backlog");
    // Saving keeps the stored code provider, so picking another here takes nothing from "Issues".
    await dialog.getByLabel("Remote Provider").selectOption("provider-2");
    await expect(dialog.getByLabel("Issues")).toHaveValue("provider-2");
    await expect(project).toHaveValue("contoso/Backlog");
    await expectNoSidewaysScroll(page, dialog.locator(".modal-body"));
    await dialog.getByRole("button", { name: "Update" }).click();

    await expect(dialog).toHaveCount(0);
    expect(saved).toMatchObject({ issueProviderId: "provider-2", issueProject: "contoso/Backlog" });
  },
);
