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
