import type { StoreTool, StoreToolList } from "../src/types";
import { expect, test } from "./support/app";

const terraform: StoreTool = {
  id: "tool-1",
  name: "terraform",
  kind: "ByName",
  spec: "terraform",
  script: null,
  binFolder: "",
  state: "Installed",
  installed: true,
  version: "1.9.0",
  error: null,
  log: null,
  path: "/opt/ild-user-tools/terraform/current",
  bytes: 1024,
  older: null,
};

test("removing a tool says when its files go", async ({ server, page }) => {
  server.on(
    "GET",
    "/store-tools",
    () =>
      ({
        enabled: true,
        tools: [terraform],
        languages: [],
        repositoryTools: [],
        agents: [],
        readAt: null,
        totalBytes: 0,
        totalIncomplete: false,
        cleanUp: null,
      }) satisfies StoreToolList,
  );
  await page.goto("/settings/tools");
  await page.getByRole("button", { name: "Remove" }).click();

  await expect(page.getByRole("dialog")).toContainText(
    "removed within about two hours, once no run or chat uses them",
  );
});
