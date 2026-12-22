import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, fireEvent, cleanup, act, within, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import WorkItemModalV2 from "./WorkItemModalV2";
import { pressEscapeUntil, deferred, settle, stubRunChecks } from "../../test-support";
import {
  WorkItemStatus,
  WorkItem,
  LoopRun,
  LoopRunStatus,
  LoopRunNodeStatus,
  LoopTemplate,
  RecoveryPolicy,
  AiProvider,
  type ApiError,
} from "../../types";
import * as signalRHook from "../../hooks/useSignalR";
import * as authServices from "../../services/auth";
import { requestService } from "../../services/requests";
import { stageParkedNode } from "../../test-support.parkedNode";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";
import { openAppLink, vscodeAttachUri } from "../../utils/vscodeAttachUri";

// The real terminal spins up an xterm instance and a WebSocket, neither of which
// jsdom provides. Stub it with a marker that echoes the props the modal passes so
// the tab wiring (open/close, embedded rendering, session persistence) can be
// asserted without a live PTY.
vi.mock("../LoopRunTerminal", () => ({
  default: ({
    loopRunId,
    embedded,
    onClose,
  }: {
    loopRunId: string;
    embedded?: boolean;
    onClose: () => void;
  }) => (
    <div
      data-testid="embedded-terminal"
      data-loop-run-id={loopRunId}
      data-embedded={String(!!embedded)}
    >
      <button type="button" onClick={onClose}>
        terminal-close
      </button>
    </div>
  ),
}));

vi.mock("../../utils/vscodeAttachUri", async (importOriginal) => ({
  ...(await importOriginal<typeof import("../../utils/vscodeAttachUri")>()),
  openAppLink: vi.fn(),
}));

beforeEach(stubRunChecks);

afterEach(() => {
  vi.useRealTimers();
  cleanup();
  vi.restoreAllMocks();
  localStorage.clear();
});

function makeWorkItem(overrides: Partial<WorkItem> = {}): WorkItem {
  return {
    id: "wi-1",
    title: "Test Work Item",
    description: "A **test** item",
    status: WorkItemStatus.Ready,
    priority: 0,
    tags: ["build"],
    loopTemplateId: "tmpl-1",
    loopTemplateVersion: "v1",
    repositoryId: "repo-1",
    prUrl: null,
    pullRequestBranch: null,
    humanFeedbackReason: null,
    humanFeedbackActions: null,
    createdAt: "2025-01-01T00:00:00Z",
    startedAt: null,
    completedAt: null,
    currentLoopRunId: null,
    // A run that is the item's current one is also its latest.
    latestLoopRunId: overrides.currentLoopRunId ?? null,
    dependencyIds: [],
    dependentIds: [],
    ...overrides,
  };
}

function makeRun(overrides: Partial<LoopRun> = {}): LoopRun {
  return {
    id: "run-1",
    workItemId: "wi-1",
    loopTemplateId: "tmpl-1",
    templateVersion: 1,
    status: LoopRunStatus.Completed,
    currentNodeId: null,
    isPaused: false,
    nodeExecutionCount: 2,
    startedAt: "2025-01-02T00:00:00Z",
    completedAt: "2025-01-02T01:00:00Z",
    nodes: [
      {
        id: "rn-1",
        nodeId: "n-1",
        nodeLabel: "Implement",
        status: LoopRunNodeStatus.Succeeded,
        effectiveInput: JSON.stringify({ prompt: "do the thing" }),
        output: "done",
        error: null,
        startedAt: "2025-01-02T00:00:00Z",
        completedAt: "2025-01-02T00:30:00Z",
        executionCount: 1,
      },
    ],
    ...overrides,
  };
}

function makeTemplate(overrides: Partial<LoopTemplate> = {}): LoopTemplate {
  return {
    id: "tmpl-1",
    name: "build-loop",
    description: "",
    version: 1,
    recoveryPolicy: RecoveryPolicy.AutoResume,
    nodes: [],
    edges: [],
    createdAt: "2025-01-01T00:00:00Z",
    updatedAt: "2025-01-01T00:00:00Z",
    isArchived: false,
    ...overrides,
  };
}

function mockServices(runs: LoopRun[] = [makeRun()]) {
  vi.spyOn(signalRHook, "useSignalR").mockReturnValue({
    on: vi.fn(),
    off: vi.fn(),
    invoke: vi.fn(),
    connectionState: "connected",
  });
  vi.spyOn(authServices.repositoryService, "getAll").mockResolvedValue([
    {
      id: "repo-1",
      name: "my-repo",
      remoteProviderId: "rp-1",
      cloneUrl: "",
      defaultBranch: null,
      worktreesPath: null,
      defaultIntakeStatus: WorkItemStatus.Backlog,
      createdAt: "2025-01-01T00:00:00Z",
    },
  ]);
  vi.spyOn(authServices.loopTemplateService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.aiProviderService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getRuns").mockResolvedValue(runs);
  vi.spyOn(authServices.workItemService, "getDependencies").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getHistory").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.loopRunService, "getById").mockResolvedValue(runs[0] ?? makeRun());
  vi.spyOn(authServices.loopRunService, "getContainerStats").mockResolvedValue({
    state: "stopped",
  });
  vi.spyOn(authServices.loopRunService, "getConversation").mockImplementation(async (runId) => ({
    runId,
    messages: [],
    lastEventId: null,
  }));
  vi.spyOn(authServices.workItemService, "getById").mockImplementation(async (id: string) =>
    makeWorkItem({ id, branchUrl: null }),
  );
}

async function renderDialog(
  workItem: WorkItem,
  props: Partial<React.ComponentProps<typeof WorkItemModalV2>> = {},
) {
  let result!: ReturnType<typeof render>;
  await act(async () => {
    result = render(
      <MemoryRouter>
        <WorkItemModalV2 workItem={workItem} onClose={vi.fn()} onSave={vi.fn()} {...props} />
      </MemoryRouter>,
      { wrapper: WorkItemHubProvider },
    );
    await Promise.resolve();
  });
  return result;
}

async function rerenderDialog(
  rerender: ReturnType<typeof render>["rerender"],
  workItem: WorkItem,
  props: Partial<React.ComponentProps<typeof WorkItemModalV2>> = {},
) {
  await act(async () => {
    rerender(
      <MemoryRouter>
        <WorkItemModalV2 workItem={workItem} onClose={vi.fn()} onSave={vi.fn()} {...props} />
      </MemoryRouter>,
    );
    await Promise.resolve();
  });
}

// "On a tab" means both halves: the tab is selected and the panel it controls
// is the only one not hidden.
/**
 * A Runs-tab run action: a button in the run header, or an item behind its ⋯
 * menu (opened here when it is shut).
 */
async function findRunAction(name: RegExp): Promise<HTMLElement> {
  await screen.findByRole("button", { name: "Run actions" });
  const direct = screen.queryByRole("button", { name });
  if (direct) return direct;
  const menu = screen.getByRole("button", { name: "Run actions" });
  if (menu.getAttribute("aria-expanded") !== "true") fireEvent.click(menu);
  return screen.getByRole("menuitem", { name });
}

/** The same, read synchronously (the run header is already on screen). */
function runAction(name: RegExp): HTMLElement {
  const direct = screen.queryByRole("button", { name });
  if (direct) return direct;
  const menu = screen.getByRole("button", { name: "Run actions" });
  if (menu.getAttribute("aria-expanded") !== "true") fireEvent.click(menu);
  return screen.getByRole("menuitem", { name });
}

function expectOnTab(name: string | RegExp) {
  const tab = screen.getByRole("tab", { name });
  expect(tab.getAttribute("aria-selected")).toBe("true");
  const visible = screen.getAllByRole("tabpanel", { hidden: true }).filter((p) => !p.hidden);
  expect(visible.map((p) => p.id)).toEqual([tab.getAttribute("aria-controls")]);
}

describe("WorkItemModalV2", () => {
  test("renders header, tabs and overview", async () => {
    mockServices();
    await renderDialog(makeWorkItem());

    expect(screen.getByText("Test Work Item")).toBeTruthy();
    expect(screen.getByRole("tab", { name: "Overview" })).toBeTruthy();
    expect(screen.getByRole("tab", { name: "Action" })).toBeTruthy();
    expect(screen.getByRole("tab", { name: /Runs/ })).toBeTruthy();
    // The conversation lives in the Action tab's thread, not a tab of its own.
    expect(screen.queryByRole("tab", { name: /Conversation/ })).toBeNull();
    expect(screen.getByRole("tab", { name: /Preview/ })).toBeTruthy();
    // Overview shows the description by default.
    expect(screen.getByText("Description")).toBeTruthy();
  });

  const OPENING_TAB_CASES: Array<{
    name: string;
    status: WorkItemStatus;
    item?: Partial<WorkItem>;
    tab: string | RegExp;
  }> = [
    { name: "a Backlog item", status: WorkItemStatus.Backlog, tab: "Overview" },
    { name: "a WorkQueue item", status: WorkItemStatus.WorkQueue, tab: "Overview" },
    { name: "a Ready item", status: WorkItemStatus.Ready, tab: "Overview" },
    {
      name: "a Done item",
      status: WorkItemStatus.Done,
      item: { currentLoopRunId: "run-1" },
      tab: "Overview",
    },
    {
      name: "a Running item",
      status: WorkItemStatus.Running,
      item: { currentLoopRunId: "run-1" },
      tab: /Action/,
    },
    {
      name: "a WaitingForIld item",
      status: WorkItemStatus.WaitingForIld,
      item: { currentLoopRunId: "run-1" },
      tab: /Action/,
    },
    {
      name: "a HumanFeedback item with a reason",
      status: WorkItemStatus.HumanFeedback,
      item: { humanFeedbackReason: "PR Awaiting Merge", currentLoopRunId: "run-1" },
      tab: /Action/,
    },
    {
      name: "a HumanFeedback item with no reason",
      status: WorkItemStatus.HumanFeedback,
      item: { humanFeedbackReason: null, currentLoopRunId: "run-1" },
      tab: /Action/,
    },
  ];

  test.each(OPENING_TAB_CASES)("$name opens on $tab", async ({ status, item, tab }) => {
    mockServices();
    await renderDialog(makeWorkItem({ ...item, status }));

    expectOnTab(tab);
  });

  test.each(["files", "preview"])("a link asking for %s opens on that tab", async (tab) => {
    mockServices();
    await renderDialog(makeWorkItem({ worktreePath: "/work/tree" }), { requestedTab: tab });

    expectOnTab(new RegExp(tab, "i"));
  });

  test("a link asking for a tab that is not Files or Preview opens as usual", async () => {
    mockServices();
    await renderDialog(makeWorkItem(), { requestedTab: "container" });

    expectOnTab("Overview");
  });

  test("switching to a different item re-applies its opening tab whatever was selected", async () => {
    mockServices();
    const { rerender } = await renderDialog(
      makeWorkItem({ id: "wi-1", status: WorkItemStatus.Ready }),
    );
    expectOnTab("Overview");

    await rerenderDialog(
      rerender,
      makeWorkItem({ id: "wi-2", status: WorkItemStatus.Running, currentLoopRunId: "run-1" }),
    );
    expectOnTab(/Action/);

    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Runs/ }));
      await Promise.resolve();
    });
    await rerenderDialog(
      rerender,
      makeWorkItem({ id: "wi-3", status: WorkItemStatus.WaitingForIld, currentLoopRunId: "run-2" }),
    );
    expectOnTab(/Action/);

    await rerenderDialog(rerender, makeWorkItem({ id: "wi-4", status: WorkItemStatus.Done }));
    expectOnTab("Overview");
  });

  test("a status change on the open item does not move the selected tab", async () => {
    mockServices();
    const { rerender } = await renderDialog(
      makeWorkItem({ id: "wi-1", status: WorkItemStatus.Ready }),
    );
    expectOnTab("Overview");

    await rerenderDialog(
      rerender,
      makeWorkItem({ id: "wi-1", status: WorkItemStatus.Running, currentLoopRunId: "run-1" }),
    );
    expectOnTab("Overview");

    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Action/ }));
      await Promise.resolve();
    });
    await rerenderDialog(
      rerender,
      makeWorkItem({ id: "wi-1", status: WorkItemStatus.Done, currentLoopRunId: "run-1" }),
    );
    expectOnTab(/Action/);
  });

  test("a running item opens on an Action tab without the indicator", async () => {
    mockServices();
    await renderDialog(makeWorkItem({ status: WorkItemStatus.Running, currentLoopRunId: "run-1" }));

    expectOnTab("Action");
    expect(screen.queryByRole("tab", { name: "Action, needs you" })).toBeNull();
  });

  test("arrow keys move selection and focus along the tab strip", async () => {
    mockServices();
    await renderDialog(makeWorkItem());

    const overview = screen.getByRole("tab", { name: "Overview" });
    overview.focus();

    await act(async () => {
      fireEvent.keyDown(overview, { key: "End" });
      await Promise.resolve();
    });
    const history = screen.getByRole("tab", { name: "History" });
    expect(history.getAttribute("aria-selected")).toBe("true");
    expect(document.activeElement).toBe(history);

    await act(async () => {
      fireEvent.keyDown(history, { key: "Home" });
      await Promise.resolve();
    });
    expect(screen.getByRole("tab", { name: "Overview" }).getAttribute("aria-selected")).toBe(
      "true",
    );
  });

  // The tab strip scrolls sideways once the tabs outgrow the dialog, so a tab
  // reached by keyboard can be off to the side. jsdom does no layout and has no
  // scrollIntoView, so stub it to observe that the strip follows focus.
  test("keyboard navigation scrolls the newly focused tab into view", async () => {
    mockServices();
    await renderDialog(makeWorkItem());

    const scrollIntoView = vi.fn();
    for (const tab of screen.getAllByRole("tab")) {
      tab.scrollIntoView = scrollIntoView;
    }

    const overview = screen.getByRole("tab", { name: "Overview" });
    overview.focus();
    await act(async () => {
      fireEvent.keyDown(overview, { key: "End" });
      await Promise.resolve();
    });

    expect(scrollIntoView).toHaveBeenCalledWith({ block: "nearest", inline: "nearest" });
  });

  test("runs tab shows run list and inline node timeline", async () => {
    mockServices();
    await renderDialog(makeWorkItem());

    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Runs/ }));
      await Promise.resolve();
    });

    expect(screen.getByText(/\d+ steps?/)).toBeTruthy();
    expect(screen.getByText("Implement")).toBeTruthy();

    // Expanding a node reveals its input and output.
    await act(async () => {
      fireEvent.click(screen.getByText("Implement"));
      await Promise.resolve();
    });
    expect(screen.getByText("do the thing")).toBeTruthy();
    expect(screen.getByText("done")).toBeTruthy();
  });

  test("runs tab retry button sends a waiting run back to a node and refreshes", async () => {
    mockServices([
      makeRun({ status: LoopRunStatus.WaitingHuman, completedAt: null, currentNodeId: "n-1" }),
    ]);
    const retrySpy = vi
      .spyOn(authServices.loopRunService, "retryFromNode")
      .mockResolvedValue(undefined);
    const getRunsSpy = vi.spyOn(authServices.workItemService, "getRuns");
    await renderDialog(
      makeWorkItem({ status: WorkItemStatus.HumanFeedback, currentLoopRunId: "run-1" }),
    );

    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Runs/ }));
      await Promise.resolve();
    });

    const retryButton = await screen.findByRole("button", { name: "Retry from this node" });
    expect((retryButton as HTMLButtonElement).disabled).toBe(false);

    // getRuns is called once on mount; the retry should trigger a refresh.
    const callsBeforeRetry = getRunsSpy.mock.calls.length;

    await act(async () => {
      fireEvent.click(retryButton);
      await Promise.resolve();
    });

    expect(retrySpy).toHaveBeenCalledWith("run-1", "rn-1");
    expect(getRunsSpy.mock.calls.length).toBeGreaterThan(callsBeforeRetry);
  });

  test("runs tab retry is disabled while the run is actively executing", async () => {
    // A running, non-paused run cannot be retried — its node is shown but the
    // retry button is disabled.
    const runningRun = makeRun({
      status: LoopRunStatus.Running,
      completedAt: null,
      currentNodeId: "n-1",
      nodes: [
        {
          id: "rn-1",
          nodeId: "n-1",
          nodeLabel: "Implement",
          status: LoopRunNodeStatus.Succeeded,
          effectiveInput: JSON.stringify({ prompt: "do the thing" }),
          output: "done",
          error: null,
          startedAt: "2025-01-02T00:00:00Z",
          completedAt: "2025-01-02T00:30:00Z",
          executionCount: 1,
        },
      ],
    });
    mockServices([runningRun]);
    const retrySpy = vi
      .spyOn(authServices.loopRunService, "retryFromNode")
      .mockResolvedValue(undefined);
    await renderDialog(makeWorkItem({ status: WorkItemStatus.Running, currentLoopRunId: "run-1" }));

    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Runs/ }));
      await Promise.resolve();
    });

    const retryButton = await screen.findByRole("button", { name: "Retry from this node" });
    expect((retryButton as HTMLButtonElement).disabled).toBe(true);

    await act(async () => {
      fireEvent.click(retryButton);
      await Promise.resolve();
    });
    expect(retrySpy).not.toHaveBeenCalled();
  });

  test("overview shows work item metadata", async () => {
    mockServices();
    await renderDialog(makeWorkItem());

    // Repository name resolves from the mocked repository service.
    expect(await screen.findByText("my-repo")).toBeTruthy();
    expect(screen.getByText("Dependencies")).toBeTruthy();
  });

  test("neither the header nor the overview shows the item's priority", async () => {
    mockServices();
    await renderDialog(makeWorkItem({ priority: 7 }));

    expect(await screen.findByText("my-repo")).toBeTruthy();
    expect(document.body.textContent).not.toMatch(/priority/i);
  });

  test("overview links each dependency to its work item page", async () => {
    mockServices();
    vi.spyOn(authServices.workItemService, "getDependencies").mockResolvedValue([
      makeWorkItem({ id: "wi-2", title: "Dep item" }),
    ]);
    await renderDialog(makeWorkItem({ dependencyIds: ["wi-2"] }));

    const overview = document.getElementById("wiv2-panel-overview") as HTMLElement;
    const link = await within(overview).findByRole("link", { name: "Dep item" });
    expect(link.getAttribute("href")).toBe("/taskboard/wi-2");
    expect(
      within(overview).getByRole("button", { name: "Remove dependency Dep item" }),
    ).toBeTruthy();
  });

  test("overview shows None when the item has no dependencies", async () => {
    mockServices();
    await renderDialog(makeWorkItem());

    const overview = document.getElementById("wiv2-panel-overview") as HTMLElement;
    const row = within(overview).getByText("Dependencies").closest(".wiv2-meta-row") as HTMLElement;
    expect(await within(row).findByText("None")).toBeTruthy();
    expect(within(row).queryByRole("link")).toBeNull();
  });

  const LOOP_ROW_CASES: Array<{
    name: string;
    run: Partial<LoopRun>;
    preparingContainer?: boolean;
    status: WorkItemStatus;
    loopRow: { contains: string[]; lacks: string[] } | null;
  }> = [
    {
      name: "overview shows the loop name and current node while the item is mid run",
      run: { status: LoopRunStatus.Running, completedAt: null, currentNodeId: "n-1" },
      status: WorkItemStatus.Running,
      // The current node label is shown beside the loop name.
      loopRow: { contains: ["build-loop", "Implement"], lacks: [] },
    },
    {
      name: "overview shows Preparing container in place of the node while the container is made",
      run: { status: LoopRunStatus.Running, completedAt: null, currentNodeId: "n-1" },
      status: WorkItemStatus.Running,
      preparingContainer: true,
      loopRow: { contains: ["build-loop", "Preparing container"], lacks: ["Implement"] },
    },
    {
      name: "overview shows the loop name without a node when the run has no current node",
      run: { status: LoopRunStatus.Running, completedAt: null, currentNodeId: null },
      status: WorkItemStatus.Running,
      loopRow: { contains: ["build-loop"], lacks: ["·"] },
    },
    {
      name: "overview hides the loop row when the item is not mid run",
      run: { currentNodeId: "n-1" },
      status: WorkItemStatus.Done,
      loopRow: null,
    },
  ];

  test.each(LOOP_ROW_CASES)("$name", async ({ run, status, loopRow, preparingContainer }) => {
    mockServices([makeRun(run)]);
    vi.spyOn(authServices.loopTemplateService, "getAll").mockResolvedValue([
      makeTemplate({ id: "tmpl-1", name: "build-loop" }),
    ]);
    await renderDialog(makeWorkItem({ status, currentLoopRunId: "run-1", preparingContainer }));

    if (loopRow) {
      const row = (await screen.findByText("Loop")).parentElement;
      for (const text of loopRow.contains) expect(row?.textContent).toContain(text);
      for (const text of loopRow.lacks) expect(row?.textContent).not.toContain(text);
    } else {
      // Overview is rendered (repository name resolves) but the loop row is absent.
      expect(await screen.findByText("my-repo")).toBeTruthy();
      expect(screen.queryByText("Loop")).toBeNull();
    }
  });

  test("overview push branch button commits and pushes, then shows the branch", async () => {
    mockServices();
    const pushSpy = vi
      .spyOn(authServices.workItemService, "pushBranch")
      .mockResolvedValue({ branch: "ild/wi-1-run-1" });
    await renderDialog(
      makeWorkItem({ branchName: "ild/wi-1-run-1", worktreePath: "/tmp/wt/wi-1" }),
    );

    const pushButton = screen.getByRole("button", { name: "Push branch" });

    await act(async () => {
      fireEvent.click(pushButton);
      await Promise.resolve();
    });

    expect(pushSpy).toHaveBeenCalledWith("wi-1");
    expect(screen.getByText("Pushed ild/wi-1-run-1 to origin.")).toBeTruthy();
  });

  test("overview push branch button surfaces the error when the push fails", async () => {
    mockServices();
    vi.spyOn(authServices.workItemService, "pushBranch").mockRejectedValue({
      message: "Failed to push branch 'ild/wi-1-run-1': no upstream",
    });
    await renderDialog(
      makeWorkItem({ branchName: "ild/wi-1-run-1", worktreePath: "/tmp/wt/wi-1" }),
    );

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Push branch" }));
      await Promise.resolve();
    });

    expect(screen.getByText("Failed to push branch 'ild/wi-1-run-1': no upstream")).toBeTruthy();
  });

  const NO_WORKTREE_BUTTON_CASES = [
    { name: "overview hides push branch button when there is no worktree", button: "Push branch" },
    { name: "overview hides pull branch button when there is no worktree", button: "Pull branch" },
  ];

  test.each(NO_WORKTREE_BUTTON_CASES)("$name", async ({ button }) => {
    mockServices();
    await renderDialog(makeWorkItem({ branchName: "ild/wi-1-run-1", worktreePath: null }));

    expect(screen.queryByRole("button", { name: button })).toBeNull();
  });

  test("overview pull branch button reports what the pull integrated", async () => {
    mockServices();
    const pullSpy = vi.spyOn(authServices.workItemService, "pullBranch").mockResolvedValue({
      outcome: "Updated",
      success: true,
      branch: "ild/wi-1-run-1",
      message: "Rebased 'ild/wi-1-run-1' onto origin/ild/wi-1-run-1, picking up 2 new commits.",
      files: [],
    });
    await renderDialog(
      makeWorkItem({ branchName: "ild/wi-1-run-1", worktreePath: "/tmp/wt/wi-1" }),
    );

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Pull branch" }));
      await Promise.resolve();
    });

    expect(pullSpy).toHaveBeenCalledWith("wi-1");
    expect(
      screen.getByText(
        "Rebased 'ild/wi-1-run-1' onto origin/ild/wi-1-run-1, picking up 2 new commits.",
      ),
    ).toBeTruthy();
  });

  test("overview pull branch button surfaces a blocked pull as an error", async () => {
    mockServices();
    // A dirty worktree resolves (HTTP 200) with success: false — the outcome,
    // not the transport, is what makes it an error to the user.
    vi.spyOn(authServices.workItemService, "pullBranch").mockResolvedValue({
      outcome: "DirtyWorktree",
      success: false,
      branch: "ild/wi-1-run-1",
      message: "Cannot pull 'ild/wi-1-run-1': the worktree has uncommitted changes to src/App.tsx.",
      files: ["src/App.tsx"],
    });
    await renderDialog(
      makeWorkItem({ branchName: "ild/wi-1-run-1", worktreePath: "/tmp/wt/wi-1" }),
    );

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Pull branch" }));
      await Promise.resolve();
    });

    expect(
      screen.getByText(
        "Cannot pull 'ild/wi-1-run-1': the worktree has uncommitted changes to src/App.tsx.",
      ),
    ).toBeTruthy();
  });

  // The branch link comes only from the single work item read, and only for
  // the item and branch name the dialog is showing right now.
  const LINKED_BRANCH = "ild/wi-1-run-1";
  const LINKED_BRANCH_URL = "https://git.example.com/acme/app/src/branch/ild/wi-1-run-1";

  function branchItem(overrides: Partial<WorkItem> = {}): WorkItem {
    return makeWorkItem({ branchName: LINKED_BRANCH, worktreePath: "/tmp/wt/wi-1", ...overrides });
  }

  function expectPlainBranch(name: string) {
    expect(screen.queryByRole("link", { name })).toBeNull();
    expect(screen.getByText(name)).toBeTruthy();
  }

  test("overview links a pushed branch to its forge", async () => {
    mockServices();
    const getById = vi
      .spyOn(authServices.workItemService, "getById")
      .mockResolvedValue(branchItem({ branchUrl: LINKED_BRANCH_URL }));
    await renderDialog(branchItem());

    const link = await screen.findByRole("link", { name: LINKED_BRANCH });
    expect(getById).toHaveBeenCalledWith("wi-1");
    expect(link.getAttribute("href")).toBe(LINKED_BRANCH_URL);
    expect(link.getAttribute("target")).toBe("_blank");
    expect(link.getAttribute("rel")).toBe("noopener noreferrer");
    expect(link.classList.contains("pr-link")).toBe(true);
    expect(screen.getByRole("button", { name: "Push branch" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "Pull branch" })).toBeTruthy();
  });

  test("overview says why the worktree cannot be read when the run's pod is gone", async () => {
    mockServices();
    const lost = "The run pod no longer exists. Retry the node.";
    vi.spyOn(authServices.workItemService, "getById").mockResolvedValue(
      branchItem({ branchUrl: null, worktreeProblem: lost }),
    );
    await renderDialog(branchItem());

    expect((await screen.findByRole("alert")).textContent).toBe(lost);
    expectPlainBranch(LINKED_BRANCH);
  });

  const UNLINKED_BRANCH_CASES: { name: string; read: () => Promise<WorkItem> }[] = [
    {
      name: "the branch is not pushed",
      read: async () => branchItem({ branchUrl: null }),
    },
    { name: "the read carries no branchUrl", read: async () => branchItem() },
    {
      name: "the read failed",
      read: () => Promise.reject({ message: "boom" }),
    },
    { name: "the read is still pending", read: () => new Promise<WorkItem>(() => {}) },
    {
      name: "the read was for a different branch",
      read: async () => branchItem({ branchName: "ild/wi-1-run-0", branchUrl: LINKED_BRANCH_URL }),
    },
    {
      name: "the url is not a web url",
      read: async () => branchItem({ branchUrl: "javascript:alert(1)" }),
    },
  ];

  test.each(UNLINKED_BRANCH_CASES)(
    "overview shows the branch as plain text when $name",
    async ({ read }) => {
      mockServices();
      const getById = vi.spyOn(authServices.workItemService, "getById").mockImplementation(read);
      await renderDialog(branchItem());

      await waitFor(() => expect(getById).toHaveBeenCalledWith("wi-1"));
      await settle();

      expectPlainBranch(LINKED_BRANCH);
      expect(screen.queryByRole("link", { name: /ild\// })).toBeNull();
    },
  );

  test("overview links the branch once Push branch has pushed it", async () => {
    mockServices();
    const getById = vi
      .spyOn(authServices.workItemService, "getById")
      .mockResolvedValueOnce(branchItem({ branchUrl: null }))
      .mockResolvedValue(branchItem({ branchUrl: LINKED_BRANCH_URL }));
    vi.spyOn(authServices.workItemService, "pushBranch").mockResolvedValue({
      branch: LINKED_BRANCH,
    });
    await renderDialog(branchItem());
    await waitFor(() => expect(getById).toHaveBeenCalledTimes(1));
    await settle();
    expectPlainBranch(LINKED_BRANCH);

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Push branch" }));
      await Promise.resolve();
    });

    const link = await screen.findByRole("link", { name: LINKED_BRANCH });
    expect(link.getAttribute("href")).toBe(LINKED_BRANCH_URL);
    expect(screen.getByText(`Pushed ${LINKED_BRANCH} to origin.`)).toBeTruthy();
  });

  test("overview keeps the link when the read from before the push answers last", async () => {
    mockServices();
    const beforePush = deferred<WorkItem>();
    const afterPush = deferred<WorkItem>();
    const getById = vi
      .spyOn(authServices.workItemService, "getById")
      .mockReturnValueOnce(beforePush.promise)
      .mockReturnValueOnce(afterPush.promise);
    vi.spyOn(authServices.workItemService, "pushBranch").mockResolvedValue({
      branch: LINKED_BRANCH,
    });
    await renderDialog(branchItem());
    await waitFor(() => expect(getById).toHaveBeenCalledTimes(1));

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Push branch" }));
      await Promise.resolve();
    });
    await waitFor(() => expect(getById).toHaveBeenCalledTimes(2));

    afterPush.resolve(branchItem({ branchUrl: LINKED_BRANCH_URL }));
    expect(await screen.findByRole("link", { name: LINKED_BRANCH })).toBeTruthy();

    beforePush.resolve(branchItem({ branchUrl: null }));
    await settle();

    expect(screen.getByRole("link", { name: LINKED_BRANCH }).getAttribute("href")).toBe(
      LINKED_BRANCH_URL,
    );
  });

  test("overview drops the link when the latest read fails", async () => {
    mockServices();
    const getById = vi
      .spyOn(authServices.workItemService, "getById")
      .mockResolvedValueOnce(branchItem({ branchUrl: LINKED_BRANCH_URL }))
      .mockRejectedValueOnce({ message: "boom" });
    vi.spyOn(authServices.workItemService, "pushBranch").mockResolvedValue({
      branch: LINKED_BRANCH,
    });
    await renderDialog(branchItem());
    expect(await screen.findByRole("link", { name: LINKED_BRANCH })).toBeTruthy();

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Push branch" }));
      await Promise.resolve();
    });
    await waitFor(() => expect(getById).toHaveBeenCalledTimes(2));
    await settle();

    expectPlainBranch(LINKED_BRANCH);
  });

  test("overview ignores a late read for the branch the item used to have", async () => {
    mockServices();
    const oldRead = deferred<WorkItem>();
    const newRead = deferred<WorkItem>();
    const getById = vi
      .spyOn(authServices.workItemService, "getById")
      .mockReturnValueOnce(oldRead.promise)
      .mockReturnValueOnce(newRead.promise);
    const { rerender } = await renderDialog(branchItem());
    await waitFor(() => expect(getById).toHaveBeenCalledTimes(1));

    await rerenderDialog(
      rerender,
      branchItem({ branchName: "ild/wi-1-run-2", currentLoopRunId: "run-2" }),
    );
    await waitFor(() => expect(getById).toHaveBeenCalledTimes(2));

    newRead.resolve(branchItem({ branchName: "ild/wi-1-run-2", branchUrl: null }));
    await settle();
    oldRead.resolve(branchItem({ branchUrl: LINKED_BRANCH_URL }));
    await settle();

    expectPlainBranch("ild/wi-1-run-2");
    expect(screen.queryByRole("link", { name: /ild\// })).toBeNull();
  });

  test("overview ignores a late read for another item", async () => {
    mockServices();
    const reads: Record<string, ReturnType<typeof deferred<WorkItem>>> = {
      "wi-1": deferred<WorkItem>(),
      "wi-2": deferred<WorkItem>(),
    };
    const getById = vi
      .spyOn(authServices.workItemService, "getById")
      .mockImplementation((id: string) => reads[id].promise);
    const { rerender } = await renderDialog(branchItem());
    await waitFor(() => expect(getById).toHaveBeenCalledWith("wi-1"));

    await rerenderDialog(rerender, branchItem({ id: "wi-2", title: "Other item" }));
    await waitFor(() => expect(getById).toHaveBeenCalledWith("wi-2"));

    reads["wi-1"].resolve(branchItem({ branchUrl: LINKED_BRANCH_URL }));
    await settle();

    expectPlainBranch(LINKED_BRANCH);

    reads["wi-2"].resolve(branchItem({ id: "wi-2", branchUrl: null }));
    await settle();

    expectPlainBranch(LINKED_BRANCH);
  });

  test("feedback pane lives in the Action tab while waiting on a human", async () => {
    mockServices();
    stageParkedNode();
    await renderDialog(
      makeWorkItem({
        status: WorkItemStatus.HumanFeedback,
        humanFeedbackReason: "Human Input Needed",
        currentLoopRunId: "run-1",
      }),
    );

    // An item waiting on a human opens straight to the Action tab, where the
    // feedback pane and its controls are immediately visible.
    expect(screen.getByRole("tab", { name: /Action/ }).getAttribute("aria-selected")).toBe("true");
    expect(screen.getByRole("tab", { name: "Overview" }).getAttribute("aria-selected")).toBe(
      "false",
    );
    const actionPanel = document.getElementById("wiv2-panel-action");
    expect(actionPanel).not.toBeNull();
    expect((actionPanel as HTMLElement).hasAttribute("hidden")).toBe(false);
    expect(within(actionPanel as HTMLElement).getByText("Waiting for you")).toBeTruthy();
    expect(
      await within(actionPanel as HTMLElement).findByRole("button", { name: "Approve" }),
    ).toBeTruthy();
    expect(within(actionPanel as HTMLElement).getByRole("button", { name: "Reject" })).toBeTruthy();
    // Attachments belong to the work item and are handled from the Overview.
    expect((actionPanel as HTMLElement).querySelector('input[type="file"]')).toBeNull();

    // The feedback card closes the thread, on the human side.
    const card = within(actionPanel as HTMLElement).getByText("Waiting for you");
    expect(card.closest(".wiv2-bubble-row-human")).not.toBeNull();
  });

  test("Action tab shows the indicator when the item needs human action", async () => {
    mockServices();
    await renderDialog(
      makeWorkItem({
        status: WorkItemStatus.HumanFeedback,
        humanFeedbackReason: "Human Input Needed",
        currentLoopRunId: "run-1",
      }),
    );

    expect(screen.getByRole("tab", { name: "Action, needs you" })).toBeTruthy();
  });

  test("Action tab has no indicator and shows an empty state when there is nothing in it", async () => {
    mockServices();
    await renderDialog(makeWorkItem());

    expect(screen.getByRole("tab", { name: "Action" })).toBeTruthy();
    expect(screen.queryByRole("tab", { name: "Action, needs you" })).toBeNull();

    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: "Action" }));
      await Promise.resolve();
    });
    expect(screen.getByText("No action required.")).toBeTruthy();
  });

  test("live progress stream lives in the Action tab for a running item", async () => {
    mockServices([makeRun({ status: LoopRunStatus.Running, completedAt: null })]);
    await renderDialog(makeWorkItem({ status: WorkItemStatus.Running, currentLoopRunId: "run-1" }));

    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Action/ }));
      await Promise.resolve();
    });

    const actionPanel = document.getElementById("wiv2-panel-action");
    expect(within(actionPanel as HTMLElement).getByText("Live Output")).toBeTruthy();
    // The live stream is no longer duplicated in the Overview panel.
    const overviewPanel = document.getElementById("wiv2-panel-overview");
    expect(within(overviewPanel as HTMLElement).queryByText("Live Output")).toBeNull();
  });

  test("halt AI node button lives in the Action tab for a running AI node", async () => {
    const runningRun = makeRun({
      status: LoopRunStatus.Running,
      completedAt: null,
      currentNodeId: "n-1",
      nodes: [
        {
          id: "rn-1",
          nodeId: "n-1",
          nodeLabel: "Implement",
          nodeType: "AI",
          status: LoopRunNodeStatus.Running,
          effectiveInput: JSON.stringify({ prompt: "do the thing" }),
          output: null,
          error: null,
          startedAt: "2025-01-02T00:00:00Z",
          completedAt: null,
          executionCount: 1,
        },
      ],
    });
    mockServices([runningRun]);
    await renderDialog(makeWorkItem({ status: WorkItemStatus.Running, currentLoopRunId: "run-1" }));

    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Action/ }));
      await Promise.resolve();
    });

    // The Halt button now lives in the Action panel, not the Overview panel.
    const actionPanel = document.getElementById("wiv2-panel-action");
    const haltButton = within(actionPanel as HTMLElement).getByRole("button", {
      name: "Halt AI node",
    });
    const overviewPanel = document.getElementById("wiv2-panel-overview");
    expect(
      within(overviewPanel as HTMLElement).queryByRole("button", { name: "Halt AI node" }),
    ).toBeNull();

    // The halt control sits beneath the live view, not above it.
    const liveOutput = within(actionPanel as HTMLElement).getByText("Live Output");
    expect(liveOutput.compareDocumentPosition(haltButton) & Node.DOCUMENT_POSITION_FOLLOWING).toBe(
      Node.DOCUMENT_POSITION_FOLLOWING,
    );
  });

  test("a fresh copy of the item does not read its run's conversation again, nor its detail for the Action tab", async () => {
    mockServices([makeRun({ status: LoopRunStatus.Completed })]);
    const item = makeWorkItem({ status: WorkItemStatus.Done, latestLoopRunId: "run-1" });
    const { rerender } = await renderDialog(item);
    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: "Action" }));
      await Promise.resolve();
    });
    const runReads = vi.mocked(authServices.loopRunService.getById).mock.calls.length;
    const conversationReads = vi.mocked(authServices.loopRunService.getConversation).mock.calls
      .length;

    await rerenderDialog(rerender, { ...item });
    await rerenderDialog(rerender, { ...item });

    // The Runs tab reads its run once per copy; the Action tab reads nothing.
    expect(vi.mocked(authServices.loopRunService.getById).mock.calls.length).toBeLessThanOrEqual(
      runReads + 2,
    );
    expect(vi.mocked(authServices.loopRunService.getConversation).mock.calls.length).toBe(
      conversationReads,
    );
  });

  test("a halt from the Action tab reads the halted run again", async () => {
    const runningRun = makeRun({
      status: LoopRunStatus.Running,
      completedAt: null,
      nodes: [
        {
          id: "rn-1",
          nodeId: "n-1",
          nodeLabel: "Implement",
          nodeType: "AI",
          status: LoopRunNodeStatus.Running,
          effectiveInput: null,
          output: null,
          error: null,
          startedAt: "2025-01-02T00:00:00Z",
          completedAt: null,
          executionCount: 1,
        },
      ],
    });
    mockServices([runningRun]);
    vi.spyOn(authServices.loopRunService, "halt").mockResolvedValue();
    const halted = makeRun({
      status: LoopRunStatus.WaitingHuman,
      isHalted: true,
      completedAt: null,
    });
    const item = makeWorkItem({ status: WorkItemStatus.Running, currentLoopRunId: "run-1" });
    // As on the board: the item the dialog saves is the one it is shown next.
    const view = await renderDialog(item, {
      onSave: (saved) =>
        view.rerender(
          <MemoryRouter>
            <WorkItemModalV2 workItem={saved} onClose={vi.fn()} onSave={vi.fn()} />
          </MemoryRouter>,
        ),
    });
    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Action/ }));
      await Promise.resolve();
    });
    const actionPanel = document.getElementById("wiv2-panel-action") as HTMLElement;
    vi.mocked(authServices.loopRunService.getById).mockResolvedValue(halted);
    vi.mocked(authServices.workItemService.getById).mockResolvedValue({ ...item });

    await act(async () => {
      fireEvent.click(within(actionPanel).getByRole("button", { name: "Halt AI node" }));
    });

    expect(await within(actionPanel).findByRole("button", { name: /Resume/ })).toBeTruthy();
  });

  test("halted run shows the steer-and-resume window in the Action tab", async () => {
    const haltedRun = makeRun({
      status: LoopRunStatus.WaitingHuman,
      completedAt: null,
      currentNodeId: "n-1",
      isHalted: true,
      nodes: [
        {
          id: "rn-1",
          nodeId: "n-1",
          nodeLabel: "Implement",
          nodeType: "AI",
          status: LoopRunNodeStatus.Interrupted,
          effectiveInput: JSON.stringify({ prompt: "do the thing" }),
          output: null,
          error: null,
          startedAt: "2025-01-02T00:00:00Z",
          completedAt: null,
          executionCount: 1,
        },
      ],
    });
    mockServices([haltedRun]);
    await renderDialog(
      makeWorkItem({
        status: WorkItemStatus.HumanFeedback,
        humanFeedbackReason: "Run Halted",
        currentLoopRunId: "run-1",
      }),
    );

    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Action/ }));
      await Promise.resolve();
    });

    const actionPanel = document.getElementById("wiv2-panel-action");
    expect(within(actionPanel as HTMLElement).getByText(/Halted — steer/)).toBeTruthy();
    expect(within(actionPanel as HTMLElement).getByRole("button", { name: "Resume" })).toBeTruthy();
    // The steer window is no longer rendered in the Overview panel.
    const overviewPanel = document.getElementById("wiv2-panel-overview");
    expect(within(overviewPanel as HTMLElement).queryByText(/Halted — steer/)).toBeNull();
  });

  test("footer never shows a Mark Merged button, even when a PR URL is set", async () => {
    mockServices();
    await renderDialog(
      makeWorkItem({
        status: WorkItemStatus.HumanFeedback,
        currentLoopRunId: "run-1",
        prUrl: "https://forgejo.example.com/repo/pull/42",
      }),
    );

    expect(screen.queryByRole("button", { name: "Mark Merged" })).toBeNull();
  });

  // WI-203 "PR disappears". prUrl is projected from the item's *current* run,
  // and a finished run is not current — so moving an item to Done empties prUrl
  // and the Overview panel falls back to "No PR linked" even though PRs were
  // opened against it. The panel has to render the item's PR history instead:
  // every PR ever opened, newest first, for as long as the item exists.
  function prLinksInOverview(): string[] {
    const overview = document.getElementById("wiv2-panel-overview") as HTMLElement;
    return [...overview.querySelectorAll("a")]
      .map((a) => a.getAttribute("href"))
      .filter((href): href is string => !!href && href.includes("/pulls/"));
  }

  test("a Done item still links the PR its finished run opened", async () => {
    mockServices();
    await renderDialog(
      makeWorkItem({
        status: WorkItemStatus.Done,
        // The run that opened it is Completed, so it is no longer the current
        // run and prUrl is empty — the history is the only source left.
        prUrl: null,
        currentLoopRunId: null,
        pullRequests: [
          {
            url: "https://forgejo.example.com/repo/pulls/42",
            runId: "run-1",
            merged: true,
            createdAt: "2025-01-02T00:00:00Z",
          },
        ],
      }),
    );

    expect(prLinksInOverview()).toEqual(["https://forgejo.example.com/repo/pulls/42"]);
    const overview = document.getElementById("wiv2-panel-overview") as HTMLElement;
    expect(within(overview).queryByText("No PR linked")).toBeNull();
  });

  test("every PR opened against the item is listed, newest first", async () => {
    mockServices();
    await renderDialog(
      makeWorkItem({
        status: WorkItemStatus.Done,
        prUrl: null,
        currentLoopRunId: null,
        // Three attempts, three runs, three PRs (ADR-0008: one PR per run).
        // A single field cannot hold this — it has to render as a list.
        pullRequests: [
          { url: "https://forgejo.example.com/repo/pulls/12", runId: "run-3", merged: true },
          { url: "https://forgejo.example.com/repo/pulls/11", runId: "run-2", merged: false },
          { url: "https://forgejo.example.com/repo/pulls/10", runId: "run-1", merged: false },
        ],
      }),
    );

    expect(prLinksInOverview()).toEqual([
      "https://forgejo.example.com/repo/pulls/12",
      "https://forgejo.example.com/repo/pulls/11",
      "https://forgejo.example.com/repo/pulls/10",
    ]);
  });

  test("a repository id that matches no repository reads Unknown repository, with the id on hover", async () => {
    mockServices();
    await renderDialog(makeWorkItem({ repositoryId: "33b2fcb6-gone" }));

    const overview = document.getElementById("wiv2-panel-overview") as HTMLElement;
    await waitFor(() => expect(within(overview).getByText("Unknown repository")).toBeTruthy());
    expect(within(overview).getByText("Unknown repository").getAttribute("title")).toBe(
      "33b2fcb6-gone",
    );
    expect(within(overview).queryByText("33b2fcb6-gone")).toBeNull();
  });

  test("a known repository is shown by name", async () => {
    mockServices();
    await renderDialog(makeWorkItem());

    const overview = document.getElementById("wiv2-panel-overview") as HTMLElement;
    await waitFor(() => expect(within(overview).getByText("my-repo")).toBeTruthy());
  });

  describe("base branch row", () => {
    function overviewOf() {
      return document.getElementById("wiv2-panel-overview") as HTMLElement;
    }
    function baseRow() {
      return within(overviewOf()).getByText("Base branch").closest(".wiv2-meta-row") as HTMLElement;
    }
    function repoWithDefault(defaultBranch: string | null) {
      vi.spyOn(authServices.repositoryService, "getAll").mockResolvedValue([
        {
          id: "repo-1",
          name: "my-repo",
          remoteProviderId: "rp-1",
          cloneUrl: "",
          defaultBranch,
          worktreesPath: null,
          defaultIntakeStatus: WorkItemStatus.Backlog,
          createdAt: "2025-01-01T00:00:00Z",
        },
      ]);
    }

    test("an override is shown trimmed and is not marked as the repository default", async () => {
      mockServices();
      repoWithDefault("develop");
      await renderDialog(makeWorkItem({ baseBranchOverride: "  release/1.2  " }));

      await waitFor(() => expect(within(overviewOf()).getByText("my-repo")).toBeTruthy());
      const row = baseRow();
      expect(row.querySelector(".detail-value")?.textContent).toBe("release/1.2");
      expect(row.textContent).not.toContain("develop");
      expect(row.textContent).not.toContain("repository default");
    });

    test("an override is shown for a repository that is unknown", async () => {
      mockServices();
      await renderDialog(
        makeWorkItem({ repositoryId: "repo-gone", baseBranchOverride: "release/1.2" }),
      );
      await settle();

      expect(baseRow().textContent).toContain("release/1.2");
      expect(baseRow().textContent).not.toContain("repository default");
    });

    test("an override is shown before the repository list has loaded", async () => {
      mockServices();
      vi.spyOn(authServices.repositoryService, "getAll").mockReturnValue(new Promise(() => {}));
      await renderDialog(makeWorkItem({ baseBranchOverride: "release/1.2" }));

      expect(baseRow().textContent).toContain("release/1.2");
    });

    test.each([null, "", "   "])(
      "a blank override (%j) falls back to the repository default, marked as such",
      async (override) => {
        mockServices();
        repoWithDefault(" develop ");
        await renderDialog(makeWorkItem({ baseBranchOverride: override }));

        await waitFor(() => expect(within(overviewOf()).getByText("Base branch")).toBeTruthy());
        expect(baseRow().textContent).toContain("develop");
        expect(baseRow().textContent).toContain("repository default");
      },
    );

    test.each([null, "  "])(
      "a repository with default branch %j resolves to main, marked as the default",
      async (defaultBranch) => {
        mockServices();
        repoWithDefault(defaultBranch);
        await renderDialog(makeWorkItem());

        await waitFor(() => expect(within(overviewOf()).getByText("Base branch")).toBeTruthy());
        expect(baseRow().textContent).toContain("main");
        expect(baseRow().textContent).toContain("repository default");
      },
    );

    test("with no override and an unknown repository no row is shown", async () => {
      mockServices();
      await renderDialog(makeWorkItem({ repositoryId: "repo-gone" }));
      await settle();

      expect(within(overviewOf()).queryByText("Base branch")).toBeNull();
    });

    test("with no override and the repository list not loaded no row is shown", async () => {
      mockServices();
      vi.spyOn(authServices.repositoryService, "getAll").mockReturnValue(new Promise(() => {}));
      await renderDialog(makeWorkItem());
      await settle();

      expect(within(overviewOf()).queryByText("Base branch")).toBeNull();
    });

    test("the row follows the work item when its override changes", async () => {
      mockServices();
      repoWithDefault("develop");
      const { rerender } = await renderDialog(makeWorkItem({ baseBranchOverride: "release/1.2" }));
      await waitFor(() => expect(baseRow().textContent).toContain("release/1.2"));

      await rerenderDialog(rerender, makeWorkItem({ baseBranchOverride: "release/2.0" }));
      expect(baseRow().textContent).toContain("release/2.0");
      expect(baseRow().textContent).not.toContain("release/1.2");

      await rerenderDialog(rerender, makeWorkItem({ baseBranchOverride: null }));
      expect(baseRow().textContent).toContain("develop");
      expect(baseRow().textContent).toContain("repository default");
    });
  });

  test("items waiting on this one are listed under Blocks, by title", async () => {
    mockServices();
    vi.spyOn(authServices.workItemService, "getAll").mockResolvedValue([
      makeWorkItem({ id: "wi-9", title: "Waiting item" }),
    ]);
    await renderDialog(makeWorkItem({ dependentIds: ["wi-9", "wi-404"] }));

    const overview = document.getElementById("wiv2-panel-overview") as HTMLElement;
    await waitFor(() => expect(within(overview).getByText("Blocks")).toBeTruthy());
    expect(within(overview).getByRole("link", { name: "Waiting item" })).toBeTruthy();
    // One not among the loaded items is shown by its number, not guessed at.
    expect(within(overview).getByRole("link", { name: "#wi-404" })).toBeTruthy();
  });

  test("an item nothing waits on has no Blocks row", async () => {
    mockServices();
    await renderDialog(makeWorkItem());

    const overview = document.getElementById("wiv2-panel-overview") as HTMLElement;
    expect(within(overview).queryByText("Blocks")).toBeNull();
  });

  test("an item that never had a PR still shows the empty state", async () => {
    mockServices();
    await renderDialog(
      makeWorkItem({ status: WorkItemStatus.Done, prUrl: null, pullRequests: [] }),
    );

    const overview = document.getElementById("wiv2-panel-overview") as HTMLElement;
    expect(prLinksInOverview()).toEqual([]);
    expect(within(overview).getByText("No PR linked")).toBeTruthy();
  });

  test("edit button switches to the inline edit form", async () => {
    mockServices();
    await renderDialog(makeWorkItem());

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Edit" }));
      await Promise.resolve();
    });

    expect(screen.getByLabelText("Title")).toBeTruthy();
    expect((screen.getByLabelText("Title") as HTMLInputElement).value).toBe("Test Work Item");
  });

  test("without a worktree Files and Preview stay in the strip but do not open", async () => {
    mockServices();
    await renderDialog(makeWorkItem());

    for (const name of ["Files", "Preview"]) {
      const tab = screen.getByRole("tab", { name });
      expect(tab.getAttribute("aria-disabled")).toBe("true");
      expect(tab.getAttribute("title")).toMatch(/no worktree yet/i);
      fireEvent.click(tab);
      expectOnTab("Overview");
    }
  });

  test("once the item's run has ended and its worktree is gone, Files and Preview no longer say one is coming", async () => {
    const ended = makeRun({
      status: LoopRunStatus.Cancelled,
      hasLocalGitState: false,
      historyKeptUntil: "2025-01-16T01:00:00Z",
    });
    mockServices([ended]);
    await renderDialog(
      makeWorkItem({
        status: WorkItemStatus.HumanFeedback,
        humanFeedbackReason: "Run cancelled",
        currentLoopRunId: ended.id,
        startedAt: ended.startedAt,
        completedAt: ended.completedAt,
      }),
    );

    for (const name of ["Files", "Preview"]) {
      const tab = screen.getByRole("tab", { name });
      await waitFor(() => expect(tab.getAttribute("title")).not.toMatch(/once a run has started/i));
      expect(tab.getAttribute("title")).toMatch(/worktree/i);
      expect(tab.getAttribute("aria-disabled")).toBe("true");
    }
  });

  test("with a worktree Files and Preview open as usual", async () => {
    mockServices();
    await renderDialog(makeWorkItem({ worktreePath: "/worktrees/repo/wi-1" }));

    const files = screen.getByRole("tab", { name: "Files" });
    expect(files.getAttribute("aria-disabled")).toBeNull();
    await act(async () => {
      fireEvent.click(files);
      await Promise.resolve();
    });
    expectOnTab("Files");
  });

  test("Edit sits in the footer, which is drawn even with no other action, and Delete is not in the detail view", async () => {
    mockServices();
    await renderDialog(makeWorkItem({ status: WorkItemStatus.Done }));

    const editButton = screen.getByRole("button", { name: "Edit" });
    expect(editButton.closest(".wiv2-footer")).not.toBeNull();
    expect(document.querySelectorAll(".wiv2-footer button")).toHaveLength(1);
    expect(document.querySelector(".wiv2-header")!.textContent).not.toContain("Edit");
    expect(screen.getAllByRole("button", { name: "Close" })).toHaveLength(1);
    expect(screen.getByRole("button", { name: "Close" }).closest(".wiv2-header")).not.toBeNull();
    expect(screen.queryByRole("button", { name: "Delete" })).toBeNull();
  });

  test("Delete is shown inside the edit view and confirming it deletes the item", async () => {
    mockServices();
    const deleteSpy = vi.spyOn(authServices.workItemService, "delete").mockResolvedValue(undefined);
    const onClose = vi.fn();
    const onDelete = vi.fn();
    await renderDialog(makeWorkItem(), { onClose, onDelete });

    // No Delete button until the edit view is open.
    expect(screen.queryByRole("button", { name: "Delete" })).toBeNull();

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Edit" }));
      await Promise.resolve();
    });

    const deleteButton = screen.getByRole("button", { name: "Delete" });
    expect(deleteButton.closest(".wiv2-footer")).not.toBeNull();

    await act(async () => {
      fireEvent.click(deleteButton);
      await Promise.resolve();
    });

    // Deleting goes through the confirmation dialog.
    const confirmDialog = screen.getByRole("dialog", { name: "Delete Work Item" });
    expect(within(confirmDialog).getByText(/Are you sure you want to delete/)).toBeTruthy();

    await act(async () => {
      fireEvent.click(within(confirmDialog).getByRole("button", { name: "Delete" }));
      await Promise.resolve();
    });

    expect(deleteSpy).toHaveBeenCalledWith("wi-1");
    expect(onDelete).toHaveBeenCalledWith("wi-1");
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  test("editing sends the chosen AI provider override mode and target to update", async () => {
    mockServices();
    const provider: AiProvider = {
      id: "ai-2",
      name: "gpt-fast",
      type: "openai",
      baseUrl: "",
      apiKey: "",
      model: "gpt",
      isDefault: false,
      parallelism: 0,
      createdAt: "2025-01-01T00:00:00Z",
    };
    vi.spyOn(authServices.aiProviderService, "getAll").mockResolvedValue([provider]);
    const updateSpy = vi
      .spyOn(authServices.workItemService, "update")
      .mockImplementation(async (_id, data) => makeWorkItem(data as Partial<WorkItem>));

    await renderDialog(makeWorkItem({ status: WorkItemStatus.Backlog }));

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Edit" }));
      await Promise.resolve();
    });

    // Default is "no override"; the provider picker only appears once a real
    // override mode is chosen.
    expect(screen.queryByLabelText("Provider")).toBeNull();

    await act(async () => {
      fireEvent.change(screen.getByLabelText("AI provider override"), {
        target: { value: "OverrideAll" },
      });
      await Promise.resolve();
    });

    await act(async () => {
      fireEvent.change(screen.getByLabelText("Provider"), { target: { value: "ai-2" } });
      await Promise.resolve();
    });

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
      await Promise.resolve();
    });

    expect(updateSpy).toHaveBeenCalledTimes(1);
    expect(updateSpy.mock.calls[0][1]).toMatchObject({
      aiProviderOverride: "OverrideAll",
      aiProviderOverrideId: "ai-2",
    });
  });

  test("editing the branch name saves it and warns — without blocking — when it is taken", async () => {
    mockServices();
    const updateSpy = vi
      .spyOn(authServices.workItemService, "update")
      .mockImplementation(async (_id, data) => makeWorkItem(data as Partial<WorkItem>));
    const checkSpy = vi.spyOn(authServices.workItemService, "checkBranchName").mockResolvedValue({
      error: null,
      warning: "Branch `feature/foo` already exists on origin.",
    });

    await renderDialog(makeWorkItem({ status: WorkItemStatus.Backlog }));

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Edit" }));
      await Promise.resolve();
    });

    vi.useFakeTimers();
    await act(async () => {
      fireEvent.change(screen.getByLabelText("Branch name (optional)"), {
        target: { value: "feature/foo" },
      });
      await Promise.resolve();
    });
    expect(checkSpy).not.toHaveBeenCalled();

    await act(async () => {
      vi.advanceTimersByTime(400);
    });
    expect(checkSpy).toHaveBeenCalled();
    expect(screen.getByText(/already exists on origin/)).toBeTruthy();

    // A taken name is advice, not a refusal: Update still goes through.
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
      await Promise.resolve();
    });

    expect(updateSpy).toHaveBeenCalledTimes(1);
    expect(updateSpy.mock.calls[0][1]).toMatchObject({ branchNameOverride: "feature/foo" });
  });

  test("editing the base branch saves it, and clearing it sends the empty string", async () => {
    mockServices();
    const updateSpy = vi
      .spyOn(authServices.workItemService, "update")
      .mockImplementation(async (_id, data) => makeWorkItem(data as Partial<WorkItem>));

    await renderDialog(
      makeWorkItem({ status: WorkItemStatus.Backlog, baseBranchOverride: "release/1.0" }),
    );

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Edit" }));
      await Promise.resolve();
    });

    const field = screen.getByLabelText("Base branch (optional)") as HTMLInputElement;
    expect(field.value).toBe("release/1.0");

    // Emptying the field is a deliberate "back to the repository default", which
    // the server only reads as a clear when the empty string actually arrives.
    await act(async () => {
      fireEvent.change(field, { target: { value: "" } });
      await Promise.resolve();
    });

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
      await Promise.resolve();
    });

    expect(updateSpy).toHaveBeenCalledTimes(1);
    expect(updateSpy.mock.calls[0][1]).toMatchObject({ baseBranchOverride: "" });
  });

  test("a Backlog item moves to the Work queue from the footer, which a phone cannot drag", async () => {
    mockServices();
    const transition = vi
      .spyOn(authServices.workItemService, "transition")
      .mockResolvedValue(undefined as never);
    const moved = makeWorkItem({ status: WorkItemStatus.WorkQueue });
    vi.spyOn(authServices.workItemService, "getById").mockResolvedValue(moved);
    const onSave = vi.fn();
    await renderDialog(makeWorkItem({ status: WorkItemStatus.Backlog }), { onSave });

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Move to Work queue" }));
      await Promise.resolve();
    });

    expect(transition).toHaveBeenCalledWith("wi-1", WorkItemStatus.WorkQueue);
    await waitFor(() => expect(onSave).toHaveBeenCalledWith(moved));
  });

  test("the dialog stays open while a move is on its way, and a refusal clears once the item changes", async () => {
    mockServices();
    let finish!: () => void;
    vi.spyOn(authServices.workItemService, "transition").mockReturnValue(
      new Promise<void>((_, reject) => (finish = () => reject(new Error("Not allowed.")))),
    );
    const onClose = vi.fn();
    const item = makeWorkItem({ status: WorkItemStatus.Backlog });
    const { rerender } = await renderDialog(item, { onClose });

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Move to Work queue" }));
      await Promise.resolve();
    });
    fireEvent.keyDown(document.body, { key: "Escape" });
    expect(onClose).not.toHaveBeenCalled();

    await act(async () => finish());
    expect((await screen.findByRole("alert")).textContent).toBe("Not allowed.");

    await act(async () => {
      rerender(
        <MemoryRouter>
          <WorkItemModalV2
            workItem={{ ...item, status: WorkItemStatus.WorkQueue }}
            onClose={onClose}
            onSave={vi.fn()}
          />
        </MemoryRouter>,
      );
      await Promise.resolve();
    });
    expect(screen.queryByText("Not allowed.")).toBeNull();
  });

  test("a refused move says so in the footer, and only Backlog items offer it", async () => {
    mockServices();
    vi.spyOn(authServices.workItemService, "transition").mockRejectedValue(
      new Error("Not allowed."),
    );
    await renderDialog(makeWorkItem({ status: WorkItemStatus.Backlog }));

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Move to Work queue" }));
      await Promise.resolve();
    });
    expect((await screen.findByRole("alert")).textContent).toBe("Not allowed.");
    cleanup();

    await renderDialog(makeWorkItem({ status: WorkItemStatus.Ready }));
    expect(screen.queryByRole("button", { name: "Move to Work queue" })).toBeNull();
  });

  test("a Ready item its repository's limit holds back says why and starts anyway from the footer", async () => {
    mockServices();
    const started = makeWorkItem({
      status: WorkItemStatus.Running,
      repositoryParallelismHold: null,
    });
    const startAnyway = vi
      .spyOn(authServices.workItemService, "startAnyway")
      .mockResolvedValue(started);
    const onSave = vi.fn();
    await renderDialog(
      makeWorkItem({
        status: WorkItemStatus.Ready,
        repositoryParallelismHold: { inProgress: 1, limit: 1 },
      }),
      { onSave },
    );

    expect(
      screen.getByText("Waiting: repository parallelism limit (1/1 in progress)"),
    ).toBeTruthy();
    await act(async () => {
      fireEvent.click(
        screen.getByRole("button", { name: "Start anyway (ignore repository limit)" }),
      );
      await Promise.resolve();
    });

    expect(startAnyway).toHaveBeenCalledTimes(1);
    expect(startAnyway).toHaveBeenCalledWith("wi-1");
    await waitFor(() => expect(onSave).toHaveBeenCalledWith(started));
  });

  test("Start anyway is disabled and the dialog stays open while it is on its way, and a refusal shows until the item changes", async () => {
    mockServices();
    let refuse!: () => void;
    const startAnyway = vi.spyOn(authServices.workItemService, "startAnyway").mockReturnValue(
      new Promise<WorkItem>(
        // Rejected the way the API client rejects a refused request.
        (_, reject) =>
          (refuse = () =>
            reject({
              status: 409,
              message: "ILD is at its concurrency limit.",
            } satisfies ApiError)),
      ),
    );
    const onClose = vi.fn();
    const item = makeWorkItem({
      status: WorkItemStatus.Ready,
      repositoryParallelismHold: { inProgress: 2, limit: 1 },
    });
    const { rerender } = await renderDialog(item, { onClose });
    const button = screen.getByRole("button", { name: "Start anyway (ignore repository limit)" });

    await act(async () => {
      fireEvent.click(button);
      await Promise.resolve();
    });
    expect((button as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(button);
    expect(startAnyway).toHaveBeenCalledTimes(1);
    fireEvent.keyDown(document.body, { key: "Escape" });
    expect(onClose).not.toHaveBeenCalled();

    await act(async () => refuse());
    expect((await screen.findByRole("alert")).textContent).toBe("ILD is at its concurrency limit.");
    expect(
      (
        screen.getByRole("button", {
          name: "Start anyway (ignore repository limit)",
        }) as HTMLButtonElement
      ).disabled,
    ).toBe(false);

    await rerenderDialog(rerender, { ...item, status: WorkItemStatus.Running });
    expect(screen.queryByText("ILD is at its concurrency limit.")).toBeNull();
  });

  test("neither the hold nor Start anyway shows for a Ready item the repository limit is not holding", async () => {
    mockServices();
    await renderDialog(makeWorkItem({ status: WorkItemStatus.Ready }));

    expect(document.body.textContent).not.toContain("repository parallelism limit");
    expect(
      screen.queryByRole("button", { name: "Start anyway (ignore repository limit)" }),
    ).toBeNull();
  });

  test("while the scheduler is paused a Ready item starts now from the footer", async () => {
    mockServices();
    const started = makeWorkItem({ status: WorkItemStatus.Running });
    const startAnyway = vi
      .spyOn(authServices.workItemService, "startAnyway")
      .mockResolvedValue(started);
    const onSave = vi.fn();
    await renderDialog(makeWorkItem({ status: WorkItemStatus.Ready }), {
      schedulerPaused: true,
      onSave,
    });

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Start now (scheduler paused)" }));
      await Promise.resolve();
    });

    expect(startAnyway).toHaveBeenCalledTimes(1);
    expect(startAnyway).toHaveBeenCalledWith("wi-1");
    await waitFor(() => expect(onSave).toHaveBeenCalledWith(started));
  });

  test("Start now is disabled and the dialog stays open while it is on its way, and a refusal shows until the item changes", async () => {
    mockServices();
    let refuse!: () => void;
    const startAnyway = vi.spyOn(authServices.workItemService, "startAnyway").mockReturnValue(
      new Promise<WorkItem>(
        (_, reject) =>
          (refuse = () =>
            reject({
              status: 409,
              message: "ILD is at its concurrency limit.",
            } satisfies ApiError)),
      ),
    );
    const onClose = vi.fn();
    const item = makeWorkItem({ status: WorkItemStatus.Ready });
    const { rerender } = await renderDialog(item, { onClose, schedulerPaused: true });
    const button = screen.getByRole("button", { name: "Start now (scheduler paused)" });

    await act(async () => {
      fireEvent.click(button);
      await Promise.resolve();
    });
    expect((button as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(button);
    expect(startAnyway).toHaveBeenCalledTimes(1);
    fireEvent.keyDown(document.body, { key: "Escape" });
    expect(onClose).not.toHaveBeenCalled();

    await act(async () => refuse());
    expect((await screen.findByRole("alert")).textContent).toBe("ILD is at its concurrency limit.");
    expect(
      (screen.getByRole("button", { name: "Start now (scheduler paused)" }) as HTMLButtonElement)
        .disabled,
    ).toBe(false);

    await rerenderDialog(
      rerender,
      { ...item, status: WorkItemStatus.Running },
      { schedulerPaused: true },
    );
    expect(screen.queryByText("ILD is at its concurrency limit.")).toBeNull();
  });

  test("Start now gives way to Start anyway for a Ready item the repository limit is holding", async () => {
    mockServices();
    await renderDialog(
      makeWorkItem({
        status: WorkItemStatus.Ready,
        repositoryParallelismHold: { inProgress: 1, limit: 1 },
      }),
      { schedulerPaused: true },
    );

    expect(screen.queryByRole("button", { name: "Start now (scheduler paused)" })).toBeNull();
    expect(
      screen.getAllByRole("button", { name: "Start anyway (ignore repository limit)" }),
    ).toHaveLength(1);
  });

  test("Delete stays out of the footer even when cleanup buttons are present", async () => {
    mockServices();
    await renderDialog(
      makeWorkItem({
        status: WorkItemStatus.HumanFeedback,
        humanFeedbackReason: "PR Closed",
        currentLoopRunId: "run-1",
      }),
    );

    // The cleanups are buttons in the footer, with nothing to open first; Delete is not among them.
    const footer = screen
      .getByRole("button", { name: "Clean up → Backlog" })
      .closest(".wiv2-footer");
    expect(
      within(footer as HTMLElement).getByRole("button", { name: "Clean up → Done" }),
    ).toBeTruthy();
    expect(
      within(footer as HTMLElement).getByRole("button", { name: "Clean up → Backlog" }),
    ).toBeTruthy();
    expect(
      within(footer as HTMLElement).queryByRole("button", { name: "More actions" }),
    ).toBeNull();
    expect(within(footer as HTMLElement).queryByRole("button", { name: "Delete" })).toBeNull();
  });

  test("an item left waiting on a run that was cancelled offers the cleanups, and one still waiting does not", async () => {
    const waiting = {
      status: WorkItemStatus.HumanFeedback,
      humanFeedbackReason: "Human Input Needed",
      humanFeedbackActions: "OnSuccess,OnFailure",
      currentLoopRunId: "run-1",
    };
    mockServices([makeRun({ id: "run-1", status: LoopRunStatus.Cancelled })]);
    await renderDialog(makeWorkItem(waiting));

    const backlog = await screen.findByRole("button", { name: "Clean up → Backlog" });
    expect(backlog.closest(".wiv2-footer")).not.toBeNull();

    cleanup();
    mockServices([
      makeRun({
        id: "run-1",
        status: LoopRunStatus.WaitingHuman,
        waitingRunNodeId: "exec-1",
        completedAt: null,
      }),
    ]);
    await renderDialog(makeWorkItem(waiting));

    expect(screen.queryByRole("button", { name: "Clean up → Backlog" })).toBeNull();
  });

  test("an Escape typed in the chat over the dialog is the chat's, and leaves the work item open", async () => {
    mockServices();
    const onClose = vi.fn();
    await renderDialog(makeWorkItem(), { onClose });
    const chat = document.createElement("div");
    chat.className = "chat-panel";
    chat.innerHTML = `<textarea aria-label="Chat message"></textarea>`;
    document.body.appendChild(chat);

    fireEvent.keyDown(screen.getByLabelText("Chat message"), { key: "Escape" });
    expect(onClose).not.toHaveBeenCalled();

    fireEvent.keyDown(document.body, { key: "Escape" });
    expect(onClose).toHaveBeenCalledTimes(1);
    chat.remove();
  });

  test("Escape closes immediately when there are no unsaved changes", async () => {
    mockServices();
    const onClose = vi.fn();
    await renderDialog(makeWorkItem(), { onClose });

    await pressEscapeUntil(() => {
      expect(onClose).toHaveBeenCalledTimes(1);
    });

    expect(screen.queryByText(/Discard unsaved changes/)).toBeNull();
  });

  test("Escape with unsaved edits prompts to discard instead of closing", async () => {
    mockServices();
    const onClose = vi.fn();
    await renderDialog(makeWorkItem(), { onClose });

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Edit" }));
      await Promise.resolve();
    });
    await act(async () => {
      fireEvent.change(screen.getByLabelText("Title"), { target: { value: "Changed title" } });
      await Promise.resolve();
    });
    // Escape on a dirty edit leaves the dialog open and asks before discarding.
    await pressEscapeUntil(() => {
      expect(screen.getByText(/Discard unsaved changes/)).toBeTruthy();
    });
    expect(onClose).not.toHaveBeenCalled();

    // Confirming the discard finally closes.
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Discard" }));
      await Promise.resolve();
    });
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  test("Escape with a file staged in the edit prompts to discard", async () => {
    mockServices();
    const onClose = vi.fn();
    await renderDialog(makeWorkItem(), { onClose });

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Edit" }));
      await Promise.resolve();
    });
    await act(async () => {
      fireEvent.change(document.querySelector('input[type="file"]') as HTMLInputElement, {
        target: { files: [new File(["x"], "shot.png", { type: "image/png" })] },
      });
      await Promise.resolve();
    });

    // A staged file is an unsaved change like any typed one — closing must ask
    // before throwing it away.
    await pressEscapeUntil(() => {
      expect(screen.getByText(/Discard unsaved changes/)).toBeTruthy();
    });
    expect(onClose).not.toHaveBeenCalled();
  });

  test("an edit whose reread fails after the uploads is not reported as a failed save", async () => {
    mockServices();
    const item = makeWorkItem({ status: WorkItemStatus.Backlog });
    vi.spyOn(authServices.workItemService, "update").mockResolvedValue(item);
    vi.spyOn(authServices.workItemService, "getById").mockRejectedValue({
      message: "WorkItemServer unreachable",
    });
    const upload = vi.spyOn(authServices.workItemService, "uploadAttachment").mockResolvedValue([]);
    await renderDialog(item);

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Edit" }));
      await Promise.resolve();
    });
    await act(async () => {
      fireEvent.change(document.querySelector('input[type="file"]') as HTMLInputElement, {
        target: { files: [new File(["x"], "shot.png", { type: "image/png" })] },
      });
      await Promise.resolve();
    });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
      await Promise.resolve();
    });

    // The save and the upload are done; only the refresh afterwards failed, so
    // the edit closes rather than telling the human to save again.
    await waitFor(() => expect(upload).toHaveBeenCalledTimes(1));
    await waitFor(() => expect(screen.queryByRole("button", { name: "Update" })).toBeNull());
    expect(screen.queryByText(/Failed to save/)).toBeNull();
  });

  test("a file staged while the save is in flight is uploaded, not discarded", async () => {
    mockServices();
    const item = makeWorkItem({ status: WorkItemStatus.Backlog });
    let releaseUpdate!: (value: WorkItem) => void;
    const updating = new Promise<WorkItem>((resolve) => {
      releaseUpdate = resolve;
    });
    vi.spyOn(authServices.workItemService, "update").mockReturnValue(updating);
    vi.spyOn(authServices.workItemService, "getById").mockResolvedValue(item);
    const upload = vi.spyOn(authServices.workItemService, "uploadAttachment").mockResolvedValue([]);
    await renderDialog(item);

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Edit" }));
      await Promise.resolve();
    });
    await act(async () => {
      fireEvent.change(screen.getByLabelText("Title"), { target: { value: "Changed title" } });
      await Promise.resolve();
    });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
      await Promise.resolve();
    });

    // Nothing was staged when Update was pressed; this file arrives while the
    // save request is still out, and the close must not throw it away.
    await act(async () => {
      fireEvent.change(document.querySelector('input[type="file"]') as HTMLInputElement, {
        target: { files: [new File(["x"], "late.png", { type: "image/png" })] },
      });
      await Promise.resolve();
    });
    await act(async () => {
      releaseUpdate(item);
      await Promise.resolve();
    });

    await waitFor(() => expect(upload).toHaveBeenCalledTimes(1));
    expect((upload.mock.calls[0][1] as File).name).toBe("late.png");
    await waitFor(() => expect(screen.queryByRole("button", { name: "Update" })).toBeNull());
  });

  test("expanded run node survives a tab switch (panels stay mounted)", async () => {
    mockServices();
    await renderDialog(makeWorkItem());

    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Runs/ }));
      await Promise.resolve();
    });
    await act(async () => {
      fireEvent.click(screen.getByText("Implement"));
      await Promise.resolve();
    });
    expect(screen.getByText("done")).toBeTruthy();

    // Hop to another tab and back — the node should still be expanded without
    // re-clicking, because the panel was not unmounted.
    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: "Overview" }));
      await Promise.resolve();
    });
    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Runs/ }));
      await Promise.resolve();
    });
    expect(screen.getByText("done")).toBeTruthy();
  });

  const CONTAINER_TAB_CASES: Array<{ name: string; worktreePath: string | null; shown: boolean }> =
    [
      {
        name: "shows a Container tab only once the run has a worktree",
        worktreePath: "/tmp/wt/wi-1",
        shown: true,
      },
      {
        name: "hides the Container tab when the run has no worktree",
        worktreePath: null,
        shown: false,
      },
    ];

  test.each(CONTAINER_TAB_CASES)("$name", async ({ worktreePath, shown }) => {
    mockServices();
    await renderDialog(makeWorkItem({ currentLoopRunId: "run-1", worktreePath }));
    if (shown) expect(screen.getByRole("tab", { name: /Container/ })).toBeTruthy();
    else expect(screen.queryByRole("tab", { name: /Container/ })).toBeNull();
  });

  test("the Container tab shows the container stats and reads them only while it is open", async () => {
    mockServices();
    const stats = vi.spyOn(authServices.loopRunService, "getContainerStats").mockResolvedValue({
      state: "running",
      cpuCores: 1,
      cpuLimitCores: 4,
    });
    await renderDialog(makeWorkItem({ currentLoopRunId: "run-1", worktreePath: "/tmp/wt/wi-1" }));
    expect(stats).not.toHaveBeenCalled();

    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Container/ }));
      await Promise.resolve();
    });

    expect(stats).toHaveBeenCalledWith("run-1");
    expect(await screen.findByText("1 / 4 CPU · 25%")).toBeTruthy();
    expect(screen.getByRole("button", { name: "Open Terminal" })).toBeTruthy();
  });

  test("opens the terminal in its tab and keeps the session mounted across tab switches", async () => {
    mockServices();
    await renderDialog(makeWorkItem({ currentLoopRunId: "run-1", worktreePath: "/tmp/wt/wi-1" }));

    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Container/ }));
      await Promise.resolve();
    });
    // The tab opens on a prompt, not a live session.
    expect(screen.getByRole("button", { name: "Open Terminal" })).toBeTruthy();
    expect(screen.queryByTestId("embedded-terminal")).toBeNull();

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Open Terminal" }));
      await Promise.resolve();
    });
    const term = screen.getByTestId("embedded-terminal");
    // Rendered inline inside the tab, wired to the current run.
    expect(term.getAttribute("data-embedded")).toBe("true");
    expect(term.getAttribute("data-loop-run-id")).toBe("run-1");

    // Navigating to another tab must not tear down the session — the panel is
    // only hidden, so the same terminal node stays mounted.
    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: "Overview" }));
      await Promise.resolve();
    });
    const stillThere = screen.getByTestId("embedded-terminal");
    expect(stillThere).toBe(term);
    expect(stillThere.closest("[role='tabpanel']")?.hasAttribute("hidden")).toBe(true);
  });

  async function openTerminalTab() {
    await renderDialog(
      makeWorkItem({ currentLoopRunId: "run-1", worktreePath: "/ild-run/run1/repo" }),
    );
    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Container/ }));
      await Promise.resolve();
    });
  }

  test("Open in VS Code asks for the run's container and opens VS Code attached to it", async () => {
    mockServices();
    vi.mocked(openAppLink).mockClear();
    const openInEditor = vi
      .spyOn(authServices.loopRunService, "openInEditor")
      .mockResolvedValue({ containerName: "ild-run-run1", folder: "/ild-run/run1/repo" });
    await openTerminalTab();

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Open in VS Code" }));
      await Promise.resolve();
    });

    expect(openInEditor).toHaveBeenCalledWith("run-1");
    expect(openAppLink).toHaveBeenCalledWith(vscodeAttachUri("ild-run-run1", "/ild-run/run1/repo"));
  });

  test("Open in VS Code shows why it could not open, and goes where runs have no container", async () => {
    mockServices();
    vi.mocked(openAppLink).mockClear();
    const openInEditor = vi
      .spyOn(authServices.loopRunService, "openInEditor")
      .mockRejectedValueOnce({
        status: 400,
        message: "Run has no live worktree.",
      } satisfies ApiError)
      .mockRejectedValueOnce({ status: 409, message: "No container." } satisfies ApiError);
    await openTerminalTab();

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Open in VS Code" }));
      await Promise.resolve();
    });
    expect(screen.getByRole("alert").textContent).toBe("Run has no live worktree.");

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Open in VS Code" }));
      await Promise.resolve();
    });
    expect(openInEditor).toHaveBeenCalledTimes(2);
    expect(screen.queryByRole("button", { name: "Open in VS Code" })).toBeNull();
    expect(screen.getByRole("button", { name: "Open Terminal" })).toBeTruthy();
    expect(openAppLink).not.toHaveBeenCalled();
  });

  test("losing the worktree while on the Container tab falls back to Overview, even when running", async () => {
    mockServices();
    const running = { status: WorkItemStatus.Running, currentLoopRunId: "run-1" };
    const { rerender } = await renderDialog(
      makeWorkItem({ ...running, worktreePath: "/tmp/wt/wi-1" }),
    );
    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Container/ }));
      await Promise.resolve();
    });
    expectOnTab(/Container/);

    await rerenderDialog(rerender, makeWorkItem({ ...running, worktreePath: null }));

    expect(screen.queryByRole("tab", { name: /Container/ })).toBeNull();
    expectOnTab("Overview");
  });

  test("switching from the Container tab to a running item with no worktree opens on Action", async () => {
    mockServices();
    const running = { status: WorkItemStatus.Running, currentLoopRunId: "run-1" };
    const { rerender } = await renderDialog(
      makeWorkItem({ ...running, id: "wi-1", worktreePath: "/tmp/wt/wi-1" }),
    );
    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Container/ }));
      await Promise.resolve();
    });
    expectOnTab(/Container/);

    await rerenderDialog(rerender, makeWorkItem({ ...running, id: "wi-2", worktreePath: null }));

    expectOnTab(/Action/);
  });

  test("closing the terminal tears down the session and returns to the open prompt", async () => {
    mockServices();
    await renderDialog(makeWorkItem({ currentLoopRunId: "run-1", worktreePath: "/tmp/wt/wi-1" }));

    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Container/ }));
      await Promise.resolve();
    });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Open Terminal" }));
      await Promise.resolve();
    });
    expect(screen.getByTestId("embedded-terminal")).toBeTruthy();

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "terminal-close" }));
      await Promise.resolve();
    });
    expect(screen.queryByTestId("embedded-terminal")).toBeNull();
    expect(screen.getByRole("button", { name: "Open Terminal" })).toBeTruthy();
  });
});

async function renderCreateDialog(
  props: Partial<React.ComponentProps<typeof WorkItemModalV2>> = {},
) {
  await act(async () => {
    render(
      <MemoryRouter>
        <WorkItemModalV2 workItem={null} onClose={vi.fn()} onSave={vi.fn()} {...props} />
      </MemoryRouter>,
      { wrapper: WorkItemHubProvider },
    );
    await Promise.resolve();
  });
}

describe("WorkItemModalV2 creation", () => {
  test("with a null work item shows the creation form instead of the tabs", async () => {
    mockServices();
    await renderCreateDialog();

    expect(screen.getByText("New work item")).toBeTruthy();
    // A brand-new item has no runs/conversation/live state, so the tabbed detail
    // view is dropped entirely.
    expect(screen.queryByRole("tab", { name: "Overview" })).toBeNull();
    // The form starts empty and offers Create — not Update — with no Delete.
    expect((screen.getByLabelText("Title") as HTMLInputElement).value).toBe("");
    expect(screen.getByRole("button", { name: "Save to backlog" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Update" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Delete" })).toBeNull();
  });

  test("Create without a title or repository says so beside each and creates nothing", async () => {
    mockServices();
    const createSpy = vi.spyOn(authServices.workItemService, "create");
    await renderCreateDialog();

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Save to backlog" }));
    });

    expect(screen.getByText("Give it a title.")).toBeTruthy();
    expect(screen.getByText("Pick the repository it is for.")).toBeTruthy();
    expect(screen.getByLabelText("Title").getAttribute("aria-invalid")).toBe("true");
    expect(document.activeElement).toBe(screen.getByLabelText("Title"));
    expect(createSpy).not.toHaveBeenCalled();

    fireEvent.change(screen.getByLabelText("Title"), { target: { value: "Something" } });
    expect(screen.queryByText("Give it a title.")).toBeNull();
  });

  test("the rarely used fields start folded under Advanced", async () => {
    mockServices();
    await renderCreateDialog();

    const advanced = screen.getByText(/^More/).closest("details")!;
    expect(advanced.open).toBe(false);
    expect(advanced.contains(screen.getByLabelText("Branch name (optional)"))).toBe(true);
  });

  test("submitting the form creates the work item, reports it and closes", async () => {
    mockServices();
    const created = makeWorkItem({ id: "wi-new", title: "Fresh item" });
    const createSpy = vi.spyOn(authServices.workItemService, "create").mockResolvedValue(created);
    const onSave = vi.fn();
    const onClose = vi.fn();
    await renderCreateDialog({ onSave, onClose });

    // The repository options load from the mocked service before they can be picked.
    await screen.findByRole("option", { name: "my-repo" });
    expect(screen.queryByLabelText(/priority/i)).toBeNull();

    await act(async () => {
      fireEvent.change(screen.getByLabelText("Title"), { target: { value: "Fresh item" } });
      fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-1" } });
      fireEvent.change(screen.getByLabelText(/Tags/), { target: { value: "build, deploy" } });
      await Promise.resolve();
    });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Save to backlog" }));
      await Promise.resolve();
    });

    expect(createSpy).toHaveBeenCalledTimes(1);
    expect(createSpy.mock.calls[0][0]).toMatchObject({
      title: "Fresh item",
      repositoryId: "repo-1",
      tags: ["build", "deploy"],
    });
    expect(createSpy.mock.calls[0][0]).not.toHaveProperty("priority");
    expect(onSave).toHaveBeenCalledWith(created);
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  test("Escape after typing in the create form prompts to discard rather than closing", async () => {
    mockServices();
    const onClose = vi.fn();
    await renderCreateDialog({ onClose });

    // An untouched form closes immediately; once a field is dirty the close is guarded.
    await act(async () => {
      fireEvent.change(screen.getByLabelText("Title"), { target: { value: "Half-typed" } });
      await Promise.resolve();
    });
    await pressEscapeUntil(() => {
      expect(screen.getByText(/Discard unsaved changes/)).toBeTruthy();
    });
    expect(onClose).not.toHaveBeenCalled();
  });
});

describe("WorkItemModalV2 files tab", () => {
  test("the Files tab starts clean when the item moves to another worktree", async () => {
    mockServices();
    vi.spyOn(requestService, "list").mockResolvedValue([]);
    const getFiles = vi.spyOn(authServices.workItemService, "getFiles").mockResolvedValue({
      worktreePath: "/tmp/wt/a",
      files: [{ path: "a.ts", changeStatus: "modified" }],
    });
    vi.spyOn(authServices.workItemService, "getFileCommits").mockResolvedValue({
      baseSha: "ba5e".repeat(10),
      commits: [{ sha: "c1".repeat(20), parentSha: "ba5e".repeat(10), subject: "First change" }],
    });
    vi.spyOn(authServices.workItemService, "getFileContent").mockResolvedValue({
      path: "a.ts",
      changeStatus: "modified",
      content: "on the first worktree",
      diff: null,
      isBinary: false,
      imageMimeType: null,
      imageBase64: null,
    });
    const { rerender } = await renderDialog(makeWorkItem({ worktreePath: "/tmp/wt/a" }));

    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: "Files" }));
    });
    await settle();
    await act(async () => {
      fireEvent.click(screen.getByText("a.ts"));
    });
    await settle();
    await act(async () => {
      fireEvent.click(screen.getByRole("checkbox", { name: /pending/i }));
    });
    await settle();
    expect(screen.getByText("on the first worktree")).toBeTruthy();
    expect(screen.getByLabelText(/diff range/i).querySelector("summary")!.textContent).toBe(
      "Pending changes",
    );

    // Same item, another worktree: a different set of files.
    await rerenderDialog(rerender, makeWorkItem({ worktreePath: "/tmp/wt/b" }));
    await settle();

    expect(screen.queryByText("on the first worktree")).toBeNull();
    expect(screen.getByText("No file selected")).toBeTruthy();
    expect(screen.getByLabelText(/diff range/i).querySelector("summary")!.textContent).toBe(
      "All changes",
    );
    expect(getFiles.mock.lastCall).toEqual(["wi-1"]);
  });
});

// The Runs tab's run actions reach the server through the dialog's hook, which
// refreshes the run list and the work item afterwards.
describe("WorkItemModalV2 Runs tab run actions", () => {
  async function openRunsTab(runs: LoopRun[], workItem: WorkItem) {
    mockServices(runs);
    const onSave = vi.fn();
    await renderDialog(workItem, { onSave });
    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Runs/ }));
      await Promise.resolve();
    });
    return { onSave };
  }

  test.each([
    ["pause", false, /pause run/i, "pause"],
    ["resume", true, /resume run/i, "resume"],
    ["cancel", false, /cancel run/i, "cancel"],
  ] as const)(
    "%s calls the run's endpoint and refreshes runs and work item",
    async (_l, isPaused, name, method) => {
      const running = makeRun({ status: LoopRunStatus.Running, isPaused, completedAt: null });
      const { onSave } = await openRunsTab(
        [running],
        makeWorkItem({ status: WorkItemStatus.Running, currentLoopRunId: "run-1" }),
      );
      const spy = vi.spyOn(authServices.loopRunService, method).mockResolvedValue(undefined);
      const getRunsSpy = vi.mocked(authServices.workItemService.getRuns);
      const workItemSpy = vi.mocked(authServices.workItemService.getById);

      const button = await findRunAction(name);
      const runsBefore = getRunsSpy.mock.calls.length;
      const itemBefore = workItemSpy.mock.calls.length;
      await act(async () => {
        fireEvent.click(button);
        await Promise.resolve();
      });

      await waitFor(() => expect(spy).toHaveBeenCalledWith("run-1"));
      await waitFor(() => expect(getRunsSpy.mock.calls.length).toBeGreaterThan(runsBefore));
      await waitFor(() => expect(workItemSpy.mock.calls.length).toBeGreaterThan(itemBefore));
      await waitFor(() => expect(onSave).toHaveBeenCalled());
    },
  );

  test("delete removes the run after confirming and refreshes runs and work item", async () => {
    const { onSave } = await openRunsTab([makeRun()], makeWorkItem({ currentLoopRunId: "run-1" }));
    const deleteSpy = vi.spyOn(authServices.loopRunService, "delete").mockResolvedValue(undefined);
    const getRunsSpy = vi.mocked(authServices.workItemService.getRuns);

    fireEvent.click(await findRunAction(/delete run/i));
    expect(deleteSpy).not.toHaveBeenCalled();
    getRunsSpy.mockResolvedValue([]);
    const runsBefore = getRunsSpy.mock.calls.length;
    const group = screen.getByRole("group", { name: /delete/i });
    const confirm = within(group)
      .getAllByRole("button")
      .find((b) => !/^\s*cancel\s*$/i.test(b.textContent ?? ""))!;
    await act(async () => {
      fireEvent.click(confirm);
      await Promise.resolve();
    });

    await waitFor(() => expect(deleteSpy).toHaveBeenCalledWith("run-1"));
    await waitFor(() => expect(getRunsSpy.mock.calls.length).toBeGreaterThan(runsBefore));
    await screen.findByText("No runs yet for this work item.");
    await waitFor(() => expect(onSave).toHaveBeenCalled());
  });

  test("a refused delete shows the server's message in the Runs tab", async () => {
    await openRunsTab([makeRun()], makeWorkItem({ currentLoopRunId: "run-1" }));
    // The shape services/api.ts throws for a non-2xx answer.
    vi.spyOn(authServices.loopRunService, "delete").mockRejectedValue({
      status: 409,
      message: "Could not reclaim the run's worktree/branch; the run was not deleted.",
    });

    fireEvent.click(await findRunAction(/delete run/i));
    const group = screen.getByRole("group", { name: /delete/i });
    const confirm = within(group)
      .getAllByRole("button")
      .find((b) => !/^\s*cancel\s*$/i.test(b.textContent ?? ""))!;
    await act(async () => {
      fireEvent.click(confirm);
      await Promise.resolve();
    });

    await waitFor(() => expect(screen.getByText(/the run was not deleted/)).not.toBeNull());
    expect(screen.getByText("Implement")).toBeTruthy();
  });
});

describe("WorkItemModalV2 Runs tab run action refresh", () => {
  test.each([
    ["pause", /pause run/i, "pause"],
    ["delete", /delete run/i, "delete"],
  ] as const)("a %s fetches the run list once", async (label, name, method) => {
    const running = label === "pause";
    mockServices([makeRun(running ? { status: LoopRunStatus.Running, completedAt: null } : {})]);
    const onSave = vi.fn();
    await renderDialog(
      makeWorkItem({
        status: running ? WorkItemStatus.Running : WorkItemStatus.Done,
        currentLoopRunId: "run-1",
      }),
      { onSave },
    );
    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Runs/ }));
      await Promise.resolve();
    });
    vi.spyOn(authServices.loopRunService, method).mockResolvedValue(undefined);
    const getRuns = vi.mocked(authServices.workItemService.getRuns);

    fireEvent.click(await findRunAction(name));
    const before = getRuns.mock.calls.length;
    await act(async () => {
      if (label === "delete")
        fireEvent.click(screen.getByRole("button", { name: /confirm delete/i }));
      await Promise.resolve();
    });
    await waitFor(() => expect(onSave).toHaveBeenCalled());

    expect(getRuns.mock.calls.length - before).toBe(1);
  });
});

// Every control in the dialog that acts on a run waits for any other action on
// that run, whichever tab or footer started it.
describe("WorkItemModalV2 one action at a time per run", () => {
  async function openRunsTab(run: LoopRun, item: Partial<WorkItem>) {
    mockServices([run]);
    await renderDialog(
      makeWorkItem({
        status: WorkItemStatus.HumanFeedback,
        humanFeedbackReason: "Run Cancelled",
        currentLoopRunId: "run-1",
        ...item,
      }),
    );
    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Runs/ }));
      await Promise.resolve();
    });
  }

  const footerCleanup = () => {
    const footer = screen
      .getByRole("button", { name: "Clean up → Backlog" })
      .closest(".wiv2-footer");
    return within(footer as HTMLElement).getByRole("button", { name: "Clean up → Done" });
  };
  const deleteRun = () => runAction(/delete run/i);

  test("a footer cleanup and a Runs-tab delete of the same run never overlap", async () => {
    await openRunsTab(makeRun(), {});
    const cleanupDone = deferred();
    vi.spyOn(authServices.workItemService, "cleanupToDone").mockReturnValue(cleanupDone.promise);
    await findRunAction(/delete run/i);

    // Opened outside act: an update inside an async act only lands when it ends.
    const cleanupItem = footerCleanup();
    await act(async () => {
      fireEvent.click(cleanupItem);
      await Promise.resolve();
    });
    expect((deleteRun() as HTMLButtonElement).disabled).toBe(true);
    await act(async () => {
      cleanupDone.resolve();
      await cleanupDone.promise;
    });
    await waitFor(() => expect((deleteRun() as HTMLButtonElement).disabled).toBe(false));

    const deletion = deferred();
    const remove = vi
      .spyOn(authServices.loopRunService, "delete")
      .mockReturnValue(deletion.promise);
    fireEvent.click(deleteRun());
    const group = screen.getByRole("group", { name: /delete/i });
    await act(async () => {
      fireEvent.click(within(group).getByRole("button", { name: /confirm delete/i }));
      await Promise.resolve();
    });
    expect(remove).toHaveBeenCalledWith("run-1");
    expect((footerCleanup() as HTMLButtonElement).disabled).toBe(true);
    await act(async () => {
      deletion.resolve();
      await deletion.promise;
    });
  });

  test("a Runs-tab delete blocks the Action tab's steer controls for the same run", async () => {
    const halted = makeRun({
      status: LoopRunStatus.WaitingHuman,
      completedAt: null,
      isHalted: true,
    });
    await openRunsTab(halted, { humanFeedbackReason: "Human Input Needed" });
    const deletion = deferred();
    vi.spyOn(authServices.loopRunService, "delete").mockReturnValue(deletion.promise);

    fireEvent.click(await findRunAction(/delete run/i));
    const group = screen.getByRole("group", { name: /delete/i });
    await act(async () => {
      fireEvent.click(within(group).getByRole("button", { name: /confirm delete/i }));
      await Promise.resolve();
    });

    const action = document.getElementById("wiv2-panel-action")!;
    const resume = within(action).getAllByRole("button", { hidden: true, name: /^resume$/i })[0];
    expect((resume as HTMLButtonElement).disabled).toBe(true);
    await act(async () => {
      deletion.resolve();
      await deletion.promise;
    });
  });
});
