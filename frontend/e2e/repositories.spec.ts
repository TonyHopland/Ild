import { missingDetails } from "../src/test-fixtures/missingDetails";
import { expect, test } from "./support/app";
import { expectNoSidewaysScroll, expectOnScreen } from "./support/geometry";

test(
  "filling in missing details keeps its buttons and a refusal on the screen under a long list",
  { tag: "@phone" },
  async ({ server, page }) => {
    server.missingDetails = missingDetails({
      total: 1,
      repositories: [
        { id: "repo-1", name: "ild-web", address: "git.example.com/example/ild-web", items: 1 },
      ],
      loops: [{ name: "Feature loop", items: 1 }],
      unmapped: {
        total: 50,
        items: Array.from({ length: 50 }, (_, i) => ({
          id: `${i + 1}`,
          title: "Remove the export button from every page that shows the table",
        })),
      },
    });
    await page.route("**/api/v1/repositories/address-fill", (route) =>
      route.request().method() === "POST"
        ? route.fulfill({ status: 502, json: { error: "The WorkItem Server did not answer." } })
        : route.fallback(),
    );
    await page.goto("/settings/repositories");
    await page.getByRole("button", { name: "Fill in missing details" }).click();

    const dialog = page.getByRole("dialog", { name: "Fill in missing details" });
    await expectOnScreen(page, dialog.getByRole("button"));
    await dialog.getByRole("button", { name: "Fill in 1 work item" }).click();
    await expect(dialog.getByRole("alert")).toHaveText("The WorkItem Server did not answer.");
    await expectOnScreen(page, dialog.getByRole("alert").or(dialog.getByRole("button")));
    await expectNoSidewaysScroll(page, dialog);
  },
);
