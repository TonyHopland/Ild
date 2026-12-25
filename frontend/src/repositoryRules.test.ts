import { expect, test } from "vite-plus/test";

// Rules about the source itself that lint has no check for. Each failure says what to do instead.

const read = (files: Record<string, unknown>) => files as Record<string, string>;
const source = read(
  import.meta.glob(["./**/*.{ts,tsx}", "!./repositoryRules.test.ts"], {
    query: "?raw",
    import: "default",
    eager: true,
  }),
);
const e2e = read(
  import.meta.glob("../e2e/**/*.ts", { query: "?raw", import: "default", eager: true }),
);

test("every page has an end-to-end test", () => {
  const specs = Object.values(e2e).join("\n");
  const constants = source["./utils/constants.ts"];
  const pages = [...source["./App.tsx"].matchAll(/path="(\/[a-z-]+)/g)].map((match) => match[1]);
  const visited = (page: string) => {
    const constant = new RegExp(`(\\w+): "${page}"`).exec(constants)?.[1];
    return (
      specs.includes(`"${page}`) || (constant !== undefined && specs.includes(`ROUTES.${constant}`))
    );
  };

  expect(pages.length).toBeGreaterThan(5);
  expect(
    [...new Set(pages)].filter((page) => page !== "/login" && !visited(page)),
    "Add a spec to frontend/e2e that opens the page and checks what the operator sees",
  ).toEqual([]);
});

test("end-to-end tests wait for the page, never for time", () => {
  expect(
    Object.keys(e2e).filter((path) => /waitForTimeout|setTimeout\(/.test(e2e[path])),
    "Wait for UI state with expect(locator).toBeVisible() and the like",
  ).toEqual([]);
});

// Suppressions from before the rule that do not say why. Lower a count when you fix one; raise none.
const UNEXPLAINED: Record<string, number> = {
  "./components/ErrorBoundary.tsx": 1,
  "./components/TerminalView.tsx": 1,
  "./components/workitem-v2/ActionThread.tsx": 1,
  "./components/workitem-v2/EditPanel.tsx": 2,
  "./components/workitem-v2/FilesPanel.tsx": 1,
  "./components/workitem-v2/WorkItemModalV2.tsx": 1,
  "./components/workitem-v2/useWorkItemDetail.ts": 1,
  "./pages/NeedsYou/index.tsx": 1,
  "./pages/Repositories/index.tsx": 1,
};

test("a lint suppression says why the rule is wrong there", () => {
  const unexplained = Object.fromEntries(
    Object.entries({ ...source, ...e2e })
      .map(([path, text]) => [
        path,
        text
          .split("\n")
          .filter((line) =>
            /(?:eslint|oxlint)-disable(?!.* -- \S)|@ts-(?:ignore|nocheck)|@ts-expect-error\s*$/.test(
              line,
            ),
          ).length,
      ])
      .filter(([, count]) => count),
  );

  expect(
    unexplained,
    "Fix the warning. Where the rule really is wrong, end the comment with ` -- why`",
  ).toEqual(UNEXPLAINED);
});
