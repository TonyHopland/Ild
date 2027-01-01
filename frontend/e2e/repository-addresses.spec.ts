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

test("a repository's actions end where its provider's do", async ({ server, page }) => {
  server.on("GET", "/repositories/*/preview-env", () => ({}));
  server.on("GET", "/repositories", () => [repository]);
  server.on("GET", "/remoteproviders", () => [
    { id: repository.remoteProviderId, name: "Forge", type: "GitHub" },
  ]);
  await page.goto("/repositories");
  const rightEdge = async (scope: string) => {
    const box = await page
      .locator(scope)
      .getByRole("button", { name: "Edit" })
      .last()
      .boundingBox();
    return box!.x + box!.width;
  };
  const repositoryDelete = page.locator(".repo-row").getByRole("button", { name: "Delete" });
  await expect(repositoryDelete).toBeVisible();
  const deleteBox = (await repositoryDelete.boundingBox())!;

  expect(deleteBox.x + deleteBox.width).toBeCloseTo(await rightEdge(".provider-card-header"), 0);
});

test(
  "a repository's code can move to another provider and leave its issues behind",
  { tag: "@phone" },
  async ({ server, page }) => {
    server.on("GET", "/repositories/*/preview-env", () => ({}));
    server.on("GET", "/repositories", () => [repository]);
    server.on("GET", "/remoteproviders", () => [
      { id: repository.remoteProviderId, name: "Backlog", type: "AzureDevOps" },
      { id: "provider-2", name: "Forge", type: "GitHub" },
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
    const issues = dialog.getByLabel("Issues");
    const project = dialog.getByLabel("Issue project");
    await expect(project).toHaveCount(0);

    await issues.selectOption("provider-2");
    await dialog.getByLabel("Clone URL").fill("https://github.com/contoso/web.git");
    await dialog.getByLabel("Remote Provider").selectOption("provider-2");
    await expect(issues).toHaveValue("");
    await expect(project).toHaveCount(0);

    await issues.selectOption(repository.remoteProviderId);
    await project.fill("contoso/Backlog");
    await expectNoSidewaysScroll(page, dialog.locator(".modal-body"));
    await dialog.getByRole("button", { name: "Update" }).click();

    await expect(dialog).toHaveCount(0);
    expect(saved).toMatchObject({
      cloneUrl: "https://github.com/contoso/web.git",
      remoteProviderId: "provider-2",
      issueProviderId: repository.remoteProviderId,
      issueProject: "contoso/Backlog",
    });
  },
);
