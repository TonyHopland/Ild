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

const name = (path: string) => path.split("/").pop()!.replace(".tsx", "");

// Components from before the rule. Take one out when it gets a story; add none.
const WITHOUT_STORY = new Set([
  "Accordion",
  "ActionThread",
  "AdapterConfigFields",
  "AgentTerminal",
  "AiProviderTagField",
  "AttachmentImage",
  "AttachmentPicker",
  "BackgroundTasks",
  "ChatBubble",
  "ChatComposer",
  "ChatConversation",
  "ChatInbox",
  "ChatRename",
  "ChatTranscript",
  "ConnectionTest",
  "ContainerStats",
  "DialogFooter",
  "EdgeArrow",
  "ErrorBoundary",
  "FailedNodeActions",
  "FieldChanges",
  "FilesPanel",
  "FoldedList",
  "Footer",
  "HaltSteerControls",
  "Header",
  "HistoryPanel",
  "Icon",
  "ImageLightbox",
  "ItemPermissionsPanel",
  "JumpToBottomButton",
  "LineDiffView",
  "LiveStream",
  "LoopGroupNode",
  "LoopRunTerminal",
  "LoopTemplateChangeList",
  "LoopTemplateEditList",
  "MarkdownRenderer",
  "MenuButton",
  "MobileNav",
  "NodeActionButtons",
  "NodeEventsSection",
  "OpenPrEditForm",
  "PreviewDataDelete",
  "PromptEditor",
  "ProviderTerminal",
  "RelativeTime",
  "RequestContent",
  "RequestDecision",
  "RestorePodButton",
  "RunChecks",
  "RunDetailSections",
  "RunLoopMap",
  "SchedulerChip",
  "Sheet",
  "TagAutocomplete",
  "TaskboardColumn",
  "TerminalView",
  "WorkItemCard",
  "WorkItemModalV2",
  "WorkItemPicker",
]);

test("every component has a story", () => {
  const stories = Object.entries(source)
    .filter(([path]) => path.endsWith(".stories.tsx"))
    .map(([, text]) => text)
    .join("\n");
  const missing = Object.keys(source)
    .filter((path) => /^\.\/components\/.*\/?[A-Z]\w*\.tsx$/.test(path))
    .map(name)
    .filter((component) => !new RegExp(`/${component}"`).test(stories));

  expect(
    missing.filter((component) => !WITHOUT_STORY.has(component)),
    "Write Component.stories.tsx next to the component, one story per state that matters (empty, loading, error, long content, narrow)",
  ).toEqual([]);
  expect(
    [...WITHOUT_STORY].filter((component) => !missing.includes(component)),
    "These have a story now, or are gone: take them out of WITHOUT_STORY",
  ).toEqual([]);
});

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
