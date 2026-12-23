import { expect, test } from "./support/app";

test("a provider is configured in its CLI and the changes are saved", async ({ server, page }) => {
  const provider = server.providers[0];
  const path = `/aiproviders/${provider.id}/configure`;
  let exited = false;
  server.on("GET", `${path}/review`, () => ({
    pending: false,
    review: exited
      ? {
          id: "review-1",
          error: null,
          model: { from: provider.model, to: "picked-model" },
          servers: [],
          config: [],
          notKept: [],
          warnings: [],
          hasChanges: true,
        }
      : null,
  }));
  server.on("POST", `${path}/review/review-1/save`, () => {
    provider.model = "picked-model";
    return provider;
  });
  await page.routeWebSocket(new RegExp(`${path}\\?`), (socket) => {
    socket.onMessage(() => {
      if (exited) return;
      exited = true;
      void socket.close({ code: 1000, reason: "session ended" });
    });
  });

  await page.goto("/settings/ai-providers");
  const card = page.getByRole("region", { name: provider.name });
  await card.getByRole("button", { name: "Configure in CLI" }).first().click();
  const review = page.getByRole("dialog", { name: `Changes made in the CLI of ${provider.name}` });
  await expect(review).toContainText("picked-model");
  await review.getByRole("button", { name: "Save" }).click();

  await expect(review).toBeHidden();
  await expect(card).toContainText("picked-model");
});
