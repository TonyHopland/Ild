import { expect, test } from "./support/app";
import { expectNoSidewaysScroll, expectOnScreen, expectTouchable } from "./support/geometry";
import { repository } from "./support/data";

const others = Array.from({ length: 8 }, (_, i) => `git.example.com/older/ild-web-${i}`);

test(
  "a repository's address is named once, its other addresses need no scrolling, and a move is answered by finger",
  { tag: "@phone" },
  async ({ server, page }) => {
    server.on("GET", "/repositories/*/preview-env", () => ({}));
    server.on("GET", "/repositories", () => [
      { ...repository, address: "git.example.com/example/ild-web", otherAddresses: others },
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

    await row.getByRole("button", { name: "Edit" }).click();
    const dialog = page.getByRole("dialog", { name: "Edit Repository" });
    const addresses = dialog.getByLabel("Other addresses");
    await expect(addresses).toHaveValue(others.join("\n"));
    expect(await addresses.evaluate((e) => e.scrollHeight - e.clientHeight)).toBeLessThanOrEqual(0);
    await expectNoSidewaysScroll(page, dialog);

    await dialog.getByLabel(/^Clone URL/).fill("https://git.example.com/moved/ild-web.git");
    await dialog.getByRole("button", { name: "Update" }).click();
    const answers = page
      .getByRole("dialog")
      .last()
      .getByRole("button", { name: /^(Cancel|No, another one|Yes, the same)$/ });
    await expect(answers).toHaveCount(3);
    await expectOnScreen(page, answers);
    await expectTouchable(page, answers);
  },
);
