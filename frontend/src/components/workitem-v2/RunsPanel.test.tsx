import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import type { ReactElement } from "react";
import {
  render as renderBare,
  type RenderOptions,
  screen,
  fireEvent,
  cleanup,
  waitFor,
  within,
  act,
} from "@testing-library/react";
import { MemoryRouter, useLocation } from "react-router";
import RunsPanel from "./RunsPanel";
import { visitCounts } from "./RunLoopMap";
import { CHECKS_POLL_MS } from "./RunChecks";
import { loopRunService } from "../../services/auth";
import {
  WorkItem,
  WorkItemStatus,
  LoopRun,
  LoopRunAvailableSession,
  LoopRunSessionPreview,
  LoopRunStatus,
  LoopRunNodeStatus,
  NodeType,
  EdgeType,
  type RunChecksView,
} from "../../types";
import { deferred, stubRunChecks } from "../../test-support";

// React Flow's canvas cannot mount under jsdom (the Runs tab stories cover the real map): a stand-in
// offers each visited node as a button, with the count the map shows, and reports its clicks.
vi.mock("./RunLoopMap", async (importOriginal) => ({
  ...(await importOriginal<typeof import("./RunLoopMap")>()),
  default: ({
    runNodes,
    onSelectNode,
  }: {
    runNodes: { nodeId: string }[];
    onSelectNode: (nodeId: string) => void;
  }) => (
    <div aria-label="Loop map of this run">
      {[...visitCounts(runNodes as never)].map(([nodeId, visits]) => (
        <button key={nodeId} type="button" onClick={() => onSelectNode(nodeId)}>
          {`map ${nodeId}${visits > 1 ? ` ×${visits}` : ""}`}
        </button>
      ))}
    </div>
  ),
}));

const render = (ui: ReactElement, options?: RenderOptions) =>
  renderBare(ui, { wrapper: MemoryRouter, ...options });

beforeEach(stubRunChecks);

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

function workItem(overrides: Partial<WorkItem> = {}): WorkItem {
  return {
    id: "wi-1",
    title: "Test",
    description: "",
    status: WorkItemStatus.Backlog,
    priority: 0,
    tags: [],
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
    worktreePath: null,
    dependencyIds: [],
    ...overrides,
  };
}

function run(overrides: Partial<LoopRun> = {}): LoopRun {
  return {
    id: "run-1",
    workItemId: "wi-1",
    loopTemplateId: "tmpl-1",
    templateVersion: 1,
    status: LoopRunStatus.Completed,
    currentNodeId: null,
    isPaused: false,
    nodeExecutionCount: 2,
    hasLocalGitState: true,
    startedAt: "2025-01-01T00:00:00Z",
    completedAt: "2025-01-01T01:00:00Z",
    nodes: [],
    ...overrides,
  };
}

function renderPanel(detail: LoopRun, onReclaimRun = vi.fn().mockResolvedValue(undefined)) {
  const getById = vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
  const onRunsChanged = vi.fn();
  render(
    <RunsPanel
      workItem={workItem()}
      runs={[detail]}
      progressText=""
      onRunsChanged={onRunsChanged}
      onReclaimRun={onReclaimRun}
    />,
  );
  return { getById, onReclaimRun, onRunsChanged };
}

/** Clean up worktree, an item behind the run header's ⋯ (opened here when it is shut). */
const cleanUpButton = () => {
  const menu = screen.queryByRole("button", { name: "Run actions" });
  if (!menu) return null;
  if (menu.getAttribute("aria-expanded") !== "true") fireEvent.click(menu);
  return screen.queryByRole("menuitem", { name: /clean up worktree/i });
};

describe("RunsPanel cleanup action", () => {
  test("confirms, then frees the run's worktree and branch and refetches", async () => {
    const { onReclaimRun, onRunsChanged, getById } = renderPanel(run());

    await waitFor(() => expect(cleanUpButton()).not.toBeNull());
    fireEvent.click(cleanUpButton()!);

    // The action is destructive on disk, so nothing happens before confirming.
    expect(onReclaimRun).not.toHaveBeenCalled();
    getById.mockResolvedValue(run({ hasLocalGitState: false }));
    fireEvent.click(screen.getByRole("button", { name: /confirm clean up/i }));

    await waitFor(() => expect(onReclaimRun).toHaveBeenCalledWith("run-1"));
    await waitFor(() => expect(onRunsChanged).toHaveBeenCalled());
    // Once reclaimed there is nothing left to reclaim.
    await waitFor(() => expect(cleanUpButton()).toBeNull());
  });

  test("shows why a refused cleanup did not happen", async () => {
    const onReclaimRun = vi.fn().mockRejectedValue(new Error("Could not reclaim the worktree"));
    renderPanel(run(), onReclaimRun);

    await waitFor(() => expect(cleanUpButton()).not.toBeNull());
    fireEvent.click(cleanUpButton()!);
    fireEvent.click(screen.getByRole("button", { name: /confirm clean up/i }));

    await waitFor(() =>
      expect(screen.getByRole("alert").textContent).toContain("Could not reclaim the worktree"),
    );
  });

  test("is not offered for a run that is still live", async () => {
    renderPanel(run({ status: LoopRunStatus.WaitingHuman, completedAt: null }));
    await waitFor(() => expect(screen.getAllByText(/waiting for you/i).length).toBeGreaterThan(0));
    expect(cleanUpButton()).toBeNull();
  });

  test("is not offered once the run holds no local git state", async () => {
    renderPanel(run({ hasLocalGitState: false }));
    await waitFor(() => expect(screen.getByRole("button", { name: /retain/i })).not.toBeNull());
    expect(cleanUpButton()).toBeNull();
  });
});

/** A run's "history is kept" note, found by its anchor text, with all of its text. */
async function endedRunNote() {
  const note = await screen.findByText(/history is kept/i);
  return note.closest("p, div, section")?.textContent ?? note.textContent ?? "";
}

/** The ways a date might be written; the note must use the API's date, however formatted. */
function writtenAsDate(iso: string) {
  const d = new Date(iso);
  return [
    d.toLocaleDateString(),
    d.toLocaleDateString(undefined, { dateStyle: "medium" }),
    d.toLocaleDateString(undefined, { dateStyle: "long" }),
  ];
}

describe("RunsPanel ended run note", () => {
  // Far from completedAt + any whole default, so a date worked out in the browser shows up wrong.
  const keptUntil = "2025-03-20T12:00:00Z";

  function renderEnded(detail: LoopRun, status: WorkItemStatus) {
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    render(
      <RunsPanel
        workItem={workItem({ status, currentLoopRunId: detail.id })}
        runs={[detail]}
        progressText=""
      />,
    );
  }

  test.each([LoopRunStatus.Completed, LoopRunStatus.Cancelled])(
    "a %s run of a Done item says its worktree went when it ended and until when its history is kept",
    async (status) => {
      renderEnded(
        run({ status, hasLocalGitState: false, retain: false, historyKeptUntil: keptUntil }),
        WorkItemStatus.Done,
      );

      const text = await endedRunNote();
      expect(text).toMatch(/worktree removed when the run ended/i);
      expect(writtenAsDate(keptUntil).some((date) => text.includes(date))).toBe(true);
      expect(text).not.toMatch(/at least/i);
    },
  );

  test("while the item is not Done the history is kept until at least the date", async () => {
    renderEnded(
      run({ hasLocalGitState: false, retain: false, historyKeptUntil: keptUntil }),
      WorkItemStatus.Backlog,
    );

    const text = await endedRunNote();
    expect(text).toMatch(/at least/i);
    expect(writtenAsDate(keptUntil).some((date) => text.includes(date))).toBe(true);
    expect(text).toMatch(/not Done/i);
  });

  test("a pinned run's history is kept while it is pinned, with no date", async () => {
    renderEnded(
      run({ hasLocalGitState: false, retain: true, historyKeptUntil: null }),
      WorkItemStatus.Done,
    );

    const text = await endedRunNote();
    expect(text).toMatch(/pinned/i);
    expect(text).not.toMatch(/\b20\d\d\b/);
  });

  test.each([
    [
      "a run in progress",
      run({
        status: LoopRunStatus.Running,
        completedAt: null,
        hasLocalGitState: false,
        historyKeptUntil: null,
      }),
    ],
    [
      "a run parked on a person",
      run({
        status: LoopRunStatus.WaitingHuman,
        completedAt: null,
        hasLocalGitState: false,
        historyKeptUntil: null,
      }),
    ],
    [
      "an ended run whose worktree is still there",
      run({ hasLocalGitState: true, historyKeptUntil: keptUntil }),
    ],
  ])("%s gets no note", async (_, detail) => {
    renderEnded(detail, WorkItemStatus.Done);

    await waitFor(() => expect(screen.getByRole("button", { name: /retain/i })).not.toBeNull());
    expect(screen.queryByText(/history is kept/i)).toBeNull();
    expect(screen.queryByText(/worktree removed/i)).toBeNull();
  });
});

const RUN_A = "aaaaaaaa-1111-4111-8111-111111111111";
const RUN_B = "bbbbbbbb-2222-4222-8222-222222222222";
const RUN_C = "cccccccc-3333-4333-8333-333333333333";

function runWithNode(id: string, overrides: Partial<LoopRun> = {}): LoopRun {
  return run({
    id,
    nodes: [
      {
        id: `rn-${id}`,
        nodeId: "n-1",
        nodeLabel: `Node of ${id.slice(0, 8)}`,
        status: LoopRunNodeStatus.Succeeded,
        effectiveInput: null,
        output: null,
        error: null,
        startedAt: "2025-01-01T00:00:00Z",
        completedAt: "2025-01-01T00:10:00Z",
        executionCount: 1,
      },
    ],
    ...overrides,
  });
}

function actions() {
  return {
    onPauseRun: vi.fn().mockResolvedValue(undefined),
    onResumeRun: vi.fn().mockResolvedValue(undefined),
    onCancelRun: vi.fn().mockResolvedValue(undefined),
    onDeleteRun: vi.fn().mockResolvedValue(undefined),
  };
}

// The server's view of each run; tests mutate it to model what an action did.
function renderActionPanel(
  runs: LoopRun[],
  opts: {
    workItem?: WorkItem;
    handlers?: Partial<ReturnType<typeof actions>>;
  } = {},
) {
  const server = new Map(runs.map((r) => [r.id, r]));
  const getById = vi
    .spyOn(loopRunService, "getById")
    .mockImplementation(async (id: string) => server.get(id)!);
  const handlers = { ...actions(), ...opts.handlers };
  const onRunsChanged = vi.fn();
  render(
    <RunsPanel
      workItem={opts.workItem ?? workItem()}
      runs={runs}
      progressText=""
      onRunsChanged={onRunsChanged}
      {...handlers}
    />,
  );
  return { server, getById, handlers, onRunsChanged };
}

/**
 * A run action: a button in the run header, or an item behind its ⋯ menu
 * (opened here when it is shut). Null when the run does not offer it.
 */
const actionButton = (name: RegExp) => {
  const direct = screen.queryByRole("button", { name });
  if (direct) return direct;
  const menu = screen.queryByRole("button", { name: "Run actions" });
  if (!menu) return null;
  if (menu.getAttribute("aria-expanded") !== "true") fireEvent.click(menu);
  return screen.queryByRole("menuitem", { name });
};
const PAUSE = /pause run/i;
const RESUME = /resume run/i;
const CANCEL_RUN = /cancel run/i;
const DELETE_RUN = /delete run/i;
const runEntry = (id: string) =>
  screen.queryByRole("button", { name: new RegExp(`Run ${id.slice(0, 8)}`) });
const isDisabled = (el: HTMLElement | null) => (el as HTMLButtonElement | null)?.disabled;

async function confirmDelete() {
  fireEvent.click(actionButton(DELETE_RUN)!);
  const group = await screen.findByRole("group", { name: /delete/i });
  const confirm = within(group)
    .getAllByRole("button")
    .find((b) => !/^\s*cancel\s*$/i.test(b.textContent ?? ""))!;
  fireEvent.click(confirm);
}

describe("RunsPanel run list", () => {
  test("each run entry shows the run's short id", async () => {
    renderActionPanel([runWithNode(RUN_A), runWithNode(RUN_B)]);
    await screen.findByText("Node of aaaaaaaa");

    expect(runEntry(RUN_A)).not.toBeNull();
    expect(runEntry(RUN_B)).not.toBeNull();
    expect(screen.queryByText(new RegExp(RUN_A.slice(8)))).toBeNull();
  });

  test("the shown run's and its work item's network log are in the run's menu, not on the page", async () => {
    const detail = runWithNode(RUN_A);
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    const Where = () => {
      const { pathname, search } = useLocation();
      return <output data-testid="where">{pathname + search}</output>;
    };
    renderBare(
      <MemoryRouter>
        <RunsPanel workItem={workItem()} runs={[detail]} progressText="" />
        <Where />
      </MemoryRouter>,
    );
    await screen.findByText("Node of aaaaaaaa");

    expect(screen.queryByRole("link", { name: /network log/i })).toBeNull();
    fireEvent.click(actionButton(/network log of this run/i)!);
    expect(screen.getByTestId("where").textContent).toBe(`/settings/network?runId=${RUN_A}`);
    fireEvent.click(actionButton(/network log of this work item/i)!);
    expect(screen.getByTestId("where").textContent).toBe(
      `/settings/network?workItemId=${workItem().id}`,
    );
  });
});

describe("RunsPanel run actions", () => {
  test.each([
    [
      "Running",
      LoopRunStatus.Running,
      false,
      { pause: true, resume: false, cancel: true, del: false },
    ],
    [
      "Running + paused",
      LoopRunStatus.Running,
      true,
      { pause: false, resume: true, cancel: true, del: false },
    ],
    [
      "Completed",
      LoopRunStatus.Completed,
      false,
      { pause: false, resume: false, cancel: false, del: true },
    ],
    [
      "Failed",
      LoopRunStatus.Failed,
      false,
      { pause: false, resume: false, cancel: false, del: true },
    ],
    [
      "Cancelled",
      LoopRunStatus.Cancelled,
      false,
      { pause: false, resume: false, cancel: false, del: true },
    ],
    [
      "WaitingHuman",
      LoopRunStatus.WaitingHuman,
      false,
      { pause: false, resume: false, cancel: false, del: true },
    ],
  ])("%s run offers exactly its allowed actions", async (_label, status, isPaused, expected) => {
    renderActionPanel([
      runWithNode(RUN_A, {
        status,
        isPaused,
        completedAt: status === LoopRunStatus.Running ? null : "2025-01-01T01:00:00Z",
      }),
    ]);
    await screen.findByText("Node of aaaaaaaa");

    expect(actionButton(PAUSE) !== null).toBe(expected.pause);
    expect(actionButton(RESUME) !== null).toBe(expected.resume);
    expect(actionButton(CANCEL_RUN) !== null).toBe(expected.cancel);
    expect(actionButton(DELETE_RUN) !== null).toBe(expected.del);
  });

  test.each([
    ["pause", false, PAUSE, "onPauseRun", { isPaused: true }],
    ["resume", true, RESUME, "onResumeRun", { isPaused: false }],
    ["cancel", false, CANCEL_RUN, "onCancelRun", { status: LoopRunStatus.Cancelled }],
  ] as const)(
    "%s calls its handler for the shown run, refreshes and shows the new state",
    async (_label, isPaused, name, handler, after) => {
      const { server, handlers, onRunsChanged } = renderActionPanel(
        [
          runWithNode(RUN_B, { status: LoopRunStatus.Completed }),
          runWithNode(RUN_A, { status: LoopRunStatus.Running, isPaused, completedAt: null }),
        ],
        { workItem: workItem({ currentLoopRunId: RUN_A }) },
      );
      await screen.findByText("Node of aaaaaaaa");

      handlers[handler].mockImplementation(async () => {
        server.set(RUN_A, { ...server.get(RUN_A)!, ...after });
      });
      fireEvent.click(actionButton(name)!);

      await waitFor(() => expect(handlers[handler]).toHaveBeenCalledWith(RUN_A));
      await waitFor(() => expect(onRunsChanged).toHaveBeenCalled());
      if (handler === "onPauseRun") {
        await waitFor(() => expect(screen.getByText(/· paused/i)).not.toBeNull());
        expect(actionButton(RESUME)).not.toBeNull();
      } else if (handler === "onResumeRun") {
        await waitFor(() => expect(screen.queryByText(/· paused/i)).toBeNull());
        expect(actionButton(PAUSE)).not.toBeNull();
      } else {
        await waitFor(() => expect(actionButton(CANCEL_RUN)).toBeNull());
        expect(actionButton(DELETE_RUN)).not.toBeNull();
      }
      for (const other of ["onPauseRun", "onResumeRun", "onCancelRun", "onDeleteRun"] as const) {
        if (other !== handler) expect(handlers[other]).not.toHaveBeenCalled();
      }
    },
  );

  test("delete asks first and dismissing the confirmation sends nothing", async () => {
    const { handlers } = renderActionPanel([runWithNode(RUN_A)]);
    await screen.findByText("Node of aaaaaaaa");

    fireEvent.click(actionButton(DELETE_RUN)!);
    expect(handlers.onDeleteRun).not.toHaveBeenCalled();
    const group = await screen.findByRole("group", { name: /delete/i });
    fireEvent.click(within(group).getByRole("button", { name: /^cancel$/i }));

    expect(screen.queryByRole("group", { name: /delete/i })).toBeNull();
    expect(handlers.onDeleteRun).not.toHaveBeenCalled();
    expect(runEntry(RUN_A)).not.toBeNull();
  });

  test("a deleted run leaves the list at once and the selection moves to the current run", async () => {
    // The parent's `runs` is never refetched here, so the run must go from the
    // list without waiting for it.
    const { handlers, onRunsChanged } = renderActionPanel(
      [
        runWithNode(RUN_A),
        runWithNode(RUN_B, { status: LoopRunStatus.Failed }),
        runWithNode(RUN_C, { status: LoopRunStatus.Cancelled }),
      ],
      { workItem: workItem({ currentLoopRunId: RUN_C }) },
    );
    await screen.findByText("Node of cccccccc");
    fireEvent.click(runEntry(RUN_A)!);
    await screen.findByText("Node of aaaaaaaa");

    await confirmDelete();

    await waitFor(() => expect(handlers.onDeleteRun).toHaveBeenCalledWith(RUN_A));
    await waitFor(() => expect(runEntry(RUN_A)).toBeNull());
    await screen.findByText("Node of cccccccc");
    expect(screen.queryByText("Node of aaaaaaaa")).toBeNull();
    expect(runEntry(RUN_B)).not.toBeNull();
    expect(onRunsChanged).toHaveBeenCalled();
  });

  test("deleting the current run moves the selection to the first remaining run", async () => {
    const { handlers } = renderActionPanel(
      [
        runWithNode(RUN_A),
        runWithNode(RUN_B, { status: LoopRunStatus.Failed }),
        runWithNode(RUN_C),
      ],
      { workItem: workItem({ currentLoopRunId: RUN_A }) },
    );
    await screen.findByText("Node of aaaaaaaa");

    await confirmDelete();

    await waitFor(() => expect(handlers.onDeleteRun).toHaveBeenCalledWith(RUN_A));
    await screen.findByText("Node of bbbbbbbb");
    expect(screen.queryByText("Node of aaaaaaaa")).toBeNull();
    expect(runEntry(RUN_A)).toBeNull();
  });

  test("deleting the only run shows the empty state", async () => {
    renderActionPanel([runWithNode(RUN_A)], { workItem: workItem({ currentLoopRunId: RUN_A }) });
    await screen.findByText("Node of aaaaaaaa");

    await confirmDelete();

    await screen.findByText("No runs yet for this work item.");
    expect(screen.queryByText("Node of aaaaaaaa")).toBeNull();
  });

  // The API client rejects with a plain { status, message } object (services/api.ts),
  // not an Error, so that is the shape the handlers are given here.
  test.each([
    [
      "pause",
      { status: LoopRunStatus.Running, isPaused: false, completedAt: null },
      PAUSE,
      "onPauseRun",
    ],
    [
      "resume",
      { status: LoopRunStatus.Running, isPaused: true, completedAt: null },
      RESUME,
      "onResumeRun",
    ],
    [
      "cancel",
      { status: LoopRunStatus.Running, isPaused: false, completedAt: null },
      CANCEL_RUN,
      "onCancelRun",
    ],
    ["delete (409)", { status: LoopRunStatus.Completed }, DELETE_RUN, "onDeleteRun"],
    ["delete (503)", { status: LoopRunStatus.Failed }, DELETE_RUN, "onDeleteRun"],
    ["delete (400)", { status: LoopRunStatus.Cancelled }, DELETE_RUN, "onDeleteRun"],
  ] as const)(
    "a refused %s shows the server's message and keeps the run",
    async (label, state, name, handler) => {
      const status = Number(/\d{3}/.exec(label)?.[0] ?? 409);
      const message = `Server refused the ${label} of this run`;
      const { handlers } = renderActionPanel([runWithNode(RUN_A, state)], {
        handlers: { [handler]: vi.fn().mockRejectedValue({ status, message }) },
      });
      await screen.findByText("Node of aaaaaaaa");

      if (handler === "onDeleteRun") await confirmDelete();
      else fireEvent.click(actionButton(name)!);

      await waitFor(() => expect(screen.getByRole("alert").textContent).toContain(message));
      expect(handlers[handler]).toHaveBeenCalledWith(RUN_A);
      expect(runEntry(RUN_A)).not.toBeNull();
      expect(screen.getByText("Node of aaaaaaaa")).not.toBeNull();
      const usable = actionButton(handler === "onDeleteRun" ? DELETE_RUN : name);
      expect(usable).not.toBeNull();
      expect(isDisabled(usable)).toBe(false);

      fireEvent.click(within(screen.getByRole("alert")).getByRole("button"));
      expect(screen.queryByRole("alert")).toBeNull();
    },
  );

  test("an in-flight action blocks only its own run and never overwrites a newly shown run", async () => {
    const pending = deferred();
    const { server, handlers } = renderActionPanel(
      [
        runWithNode(RUN_A, { status: LoopRunStatus.Running, completedAt: null }),
        runWithNode(RUN_B, { status: LoopRunStatus.Running, completedAt: null }),
      ],
      {
        workItem: workItem({ currentLoopRunId: RUN_A }),
        handlers: { onPauseRun: vi.fn(() => pending.promise) },
      },
    );
    await screen.findByText("Node of aaaaaaaa");

    fireEvent.click(actionButton(PAUSE)!);
    await waitFor(() => expect(isDisabled(actionButton(PAUSE))).toBe(true));
    expect(isDisabled(actionButton(CANCEL_RUN))).toBe(true);
    fireEvent.click(actionButton(PAUSE)!);
    expect(handlers.onPauseRun).toHaveBeenCalledTimes(1);

    fireEvent.click(runEntry(RUN_B)!);
    await screen.findByText("Node of bbbbbbbb");
    expect(isDisabled(actionButton(PAUSE))).toBe(false);
    expect(isDisabled(actionButton(CANCEL_RUN))).toBe(false);

    server.set(RUN_A, { ...server.get(RUN_A)!, isPaused: true });
    await act(async () => {
      pending.resolve();
      await pending.promise;
    });

    await waitFor(() => expect(handlers.onPauseRun).toHaveBeenCalledWith(RUN_A));
    expect(screen.getByText("Node of bbbbbbbb")).not.toBeNull();
    expect(screen.queryByText("Node of aaaaaaaa")).toBeNull();
    expect(screen.queryByText(/· paused/i)).toBeNull();
    expect(actionButton(PAUSE)).not.toBeNull();
  });
});

describe("RunsPanel overlapping run actions", () => {
  test("one run's action finishing leaves another run's in-flight action blocked", async () => {
    const first = deferred();
    const second = deferred();
    const { handlers } = renderActionPanel(
      [
        runWithNode(RUN_A, { status: LoopRunStatus.Running, completedAt: null }),
        runWithNode(RUN_B, { status: LoopRunStatus.Running, completedAt: null }),
      ],
      {
        workItem: workItem({ currentLoopRunId: RUN_A }),
        handlers: {
          onPauseRun: vi.fn((id: string) => (id === RUN_A ? first.promise : second.promise)),
        },
      },
    );
    await screen.findByText("Node of aaaaaaaa");
    fireEvent.click(actionButton(PAUSE)!);
    fireEvent.click(runEntry(RUN_B)!);
    await screen.findByText("Node of bbbbbbbb");
    fireEvent.click(actionButton(PAUSE)!);
    await waitFor(() => expect(handlers.onPauseRun).toHaveBeenCalledWith(RUN_B));

    await act(async () => {
      first.resolve();
      await first.promise;
    });

    expect(isDisabled(actionButton(PAUSE))).toBe(true);
    expect(isDisabled(actionButton(CANCEL_RUN))).toBe(true);
    await act(async () => {
      second.resolve();
      await second.promise;
    });
    await waitFor(() => expect(isDisabled(actionButton(CANCEL_RUN))).toBe(false));
  });

  test("a delete finishing after another run was selected keeps that run shown", async () => {
    const pending = deferred();
    const { handlers } = renderActionPanel(
      [runWithNode(RUN_A), runWithNode(RUN_B, { status: LoopRunStatus.Failed })],
      {
        workItem: workItem({ currentLoopRunId: RUN_A }),
        handlers: { onDeleteRun: vi.fn(() => pending.promise) },
      },
    );
    await screen.findByText("Node of aaaaaaaa");
    await confirmDelete();
    fireEvent.click(runEntry(RUN_B)!);
    await screen.findByText("Node of bbbbbbbb");

    await act(async () => {
      pending.resolve();
      await pending.promise;
    });

    expect(handlers.onDeleteRun).toHaveBeenCalledWith(RUN_A);
    await waitFor(() => expect(runEntry(RUN_A)).toBeNull());
    expect(screen.getByText("Node of bbbbbbbb")).not.toBeNull();
    expect(isDisabled(actionButton(DELETE_RUN))).toBe(false);
  });
});

describe("RunsPanel re-read after an action", () => {
  test.each([
    ["pause", { status: LoopRunStatus.Running, completedAt: null }, PAUSE],
    ["clean up", {}, /confirm clean up/i],
    [
      "retry",
      { status: LoopRunStatus.WaitingHuman, completedAt: null, currentNodeId: "n-1" },
      /retry from this node/i,
    ],
  ] as const)(
    "a %s that went through is not reported as refused when re-reading the run fails",
    async (label, state, name) => {
      vi.spyOn(loopRunService, "retryFromNode").mockResolvedValue(undefined);
      const onReclaimRun = vi.fn().mockResolvedValue(undefined);
      const getById = vi.spyOn(loopRunService, "getById");
      getById.mockResolvedValueOnce(runWithNode(RUN_A, state));
      getById.mockRejectedValue({ status: 500, message: "Read failed" });
      const onRunsChanged = vi.fn();
      render(
        <RunsPanel
          workItem={workItem()}
          runs={[runWithNode(RUN_A, state)]}
          progressText=""
          onRunsChanged={onRunsChanged}
          onReclaimRun={onReclaimRun}
          {...actions()}
        />,
      );
      await screen.findByText("Node of aaaaaaaa");

      if (label === "clean up") fireEvent.click(cleanUpButton()!);
      fireEvent.click(screen.getByRole("button", { name }));

      await waitFor(() => expect(onRunsChanged).toHaveBeenCalled());
      await waitFor(() => expect(getById).toHaveBeenCalledTimes(2));
      expect(await screen.findByText(/could not be refreshed/)).not.toBeNull();
      expect(screen.getByText("Node of aaaaaaaa")).not.toBeNull();
      expect(screen.queryByRole("alert")).toBeNull();
      expect(screen.getByRole<HTMLButtonElement>("button", { name: /retain/i }).disabled).toBe(
        true,
      );
      expect(runEntry(RUN_A)).not.toBeNull();
    },
  );
});

describe("RunsPanel run details", () => {
  function twoNodeRun(overrides: Partial<LoopRun> = {}): LoopRun {
    const node = (id: string, nodeId: string, label: string, incomingEdgeId: string | null) => ({
      id,
      nodeId,
      nodeLabel: label,
      status: LoopRunNodeStatus.Succeeded,
      effectiveInput: null,
      output: null,
      error: null,
      startedAt: "2025-01-01T00:00:00Z",
      completedAt: "2025-01-01T00:10:00Z",
      executionCount: 1,
      incomingEdgeId,
    });
    return run({
      id: RUN_A,
      nodes: [node("rn-1", "n-build", "Build", null), node("rn-2", "n-review", "Review", "e-1")],
      ...overrides,
    });
  }

  const graph = {
    nodes: [
      { id: "n-build", type: NodeType.Cmd, label: "Build", config: {} },
      { id: "n-review", type: NodeType.AI, label: "Review", config: {} },
    ],
    edges: [
      {
        id: "e-1",
        sourceNodeId: "n-build",
        targetNodeId: "n-review",
        edgeType: EdgeType.Custom,
        name: "Respond",
      },
    ],
  };

  function renderDetails(detail: LoopRun, readVersionGraph = vi.fn().mockResolvedValue(graph)) {
    const getById = vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    const onRunsChanged = vi.fn();
    render(
      <RunsPanel
        workItem={workItem()}
        runs={[detail]}
        progressText=""
        onRunsChanged={onRunsChanged}
        readVersionGraph={readVersionGraph}
      />,
    );
    return { getById, onRunsChanged, readVersionGraph };
  }

  test("the loop map gets the run's visit counts, and a click on a node scrolls to its latest entry", async () => {
    const entry = (id: string, nodeId: string, label: string) => ({
      ...twoNodeRun().nodes[0],
      id,
      nodeId,
      nodeLabel: label,
    });
    const scrollIntoView = vi.fn();
    Element.prototype.scrollIntoView = scrollIntoView;
    const cycle = twoNodeRun({
      nodes: [
        entry("rn-1", "n-build", "Build"),
        entry("rn-2", "n-review", "Review"),
        entry("rn-3", "n-build", "Build"),
        entry("rn-4", "n-review", "Review"),
        entry("rn-5", "n-build", "Build"),
      ],
    });
    renderDetails(cycle);

    const map = await screen.findByLabelText("Loop map of this run");
    expect(within(map).getByRole("button", { name: "map n-build ×3" })).not.toBeNull();
    expect(within(map).getByRole("button", { name: "map n-review ×2" })).not.toBeNull();

    fireEvent.click(within(map).getByRole("button", { name: "map n-build ×3" }));
    expect(scrollIntoView).toHaveBeenCalledTimes(1);
    expect(scrollIntoView.mock.contexts[0]).toBe(document.getElementById("run-node-rn-5"));
  });

  const toggle = (name: RegExp) => screen.getByRole("button", { name });

  test("shows each node's type and the edge the run recorded into it", async () => {
    const { readVersionGraph } = renderDetails(twoNodeRun());

    await screen.findByText("Respond");
    expect(readVersionGraph).toHaveBeenCalledWith("tmpl-1", 1);
    expect(screen.getByRole("button", { name: /Cmd.*Build/ })).not.toBeNull();
    expect(screen.getByRole("button", { name: /AI.*Review/ })).not.toBeNull();
  });

  test("shows no edge where the run recorded none or one into another node", async () => {
    const detail = twoNodeRun();
    detail.nodes[1] = { ...detail.nodes[1], incomingEdgeId: null };
    renderDetails(detail, vi.fn().mockResolvedValue({ ...graph, edges: [] }));
    await screen.findByRole("button", { name: /AI.*Review/ });
    expect(screen.queryByText("Respond")).toBeNull();
    cleanup();

    const elsewhere = twoNodeRun();
    elsewhere.nodes[1] = { ...elsewhere.nodes[1], nodeId: "n-build" };
    renderDetails(elsewhere);
    await waitFor(() => expect(screen.getAllByRole("button", { name: /Cmd/ }).length).toBe(2));
    expect(screen.queryByText("Respond")).toBeNull();
  });

  test("without the loop graph no node type or edge is shown", async () => {
    renderDetails(twoNodeRun(), vi.fn().mockRejectedValue({ status: 500, message: "boom" }));
    await screen.findByText("Review");
    expect(screen.queryByText("Respond")).toBeNull();
    expect(screen.queryByRole("button", { name: /Cmd|AI/ })).toBeNull();
    expect(screen.queryByRole("alert")).toBeNull();
  });

  test("retain pins and unpins the run", async () => {
    const setRetain = vi
      .spyOn(loopRunService, "setRetain")
      .mockResolvedValue({ id: RUN_A, retain: true });
    const { getById, onRunsChanged } = renderDetails(twoNodeRun({ retain: false }));
    const retain = await screen.findByRole("button", { name: /^retain$/i });
    expect(retain.getAttribute("aria-pressed")).toBe("false");

    getById.mockResolvedValue(twoNodeRun({ retain: true }));
    fireEvent.click(retain);

    await waitFor(() => expect(setRetain).toHaveBeenCalledWith(RUN_A, true));
    const pinned = await screen.findByRole("button", { name: /retained/i });
    expect(pinned.getAttribute("aria-pressed")).toBe("true");
    expect(onRunsChanged).toHaveBeenCalled();
  });

  test("a refused retain shows the server's message", async () => {
    vi.spyOn(loopRunService, "setRetain").mockRejectedValue({ status: 404, message: "Gone" });
    renderDetails(twoNodeRun());
    fireEvent.click(await screen.findByRole("button", { name: /^retain$/i }));
    await waitFor(() => expect(screen.getByRole("alert").textContent).toContain("Gone"));
  });

  test("variables stay collapsed until expanded", async () => {
    renderDetails(
      twoNodeRun({
        availableVariables: [
          {
            name: "summary",
            value: "All done",
            createdAt: "2025-01-01T00:00:00Z",
            updatedAt: null,
          },
        ],
      }),
    );
    const section = await screen.findByRole("button", { name: /variables \(1\)/i });
    expect(section.getAttribute("aria-expanded")).toBe("false");
    expect(screen.queryByText("summary")).toBeNull();

    fireEvent.click(section);

    expect(section.getAttribute("aria-expanded")).toBe("true");
    expect(screen.getByText("summary")).not.toBeNull();
    expect(screen.getByText("All done")).not.toBeNull();
  });

  function sessionEntry(
    sessionId: string,
    overrides: Partial<LoopRunAvailableSession> = {},
  ): LoopRunAvailableSession {
    return {
      adapterName: "claude",
      sessionId,
      createdAt: "2025-01-01T00:00:00Z",
      updatedAt: null,
      isCurrent: false,
      name: null,
      format: "claude-jsonl",
      byteLength: 2048,
      eventCount: 42,
      ...overrides,
    };
  }

  function previewPage(overrides: Partial<LoopRunSessionPreview> = {}): LoopRunSessionPreview {
    return {
      adapterName: "claude",
      sessionId: "sess-1",
      createdAt: "2025-01-01T00:00:00Z",
      updatedAt: null,
      format: "claude-jsonl",
      byteLength: 64,
      eventCount: 3,
      events: [],
      fromOffset: 0,
      previousOffset: null,
      truncated: false,
      converting: false,
      ...overrides,
    };
  }

  test("sessions stay collapsed until expanded, and a session previews inline", async () => {
    const preview = vi
      .spyOn(loopRunService, "getSessionPreview")
      .mockResolvedValue(previewPage({ events: ['{"type":"user","n":1}', "not json at all"] }));
    renderDetails(twoNodeRun({ availableSessions: [sessionEntry("sess-1", { isCurrent: true })] }));
    const section = await screen.findByRole("button", { name: /ai sessions \(1\)/i });
    expect(screen.queryByText("sess-1")).toBeNull();

    fireEvent.click(section);
    fireEvent.click(screen.getByRole("button", { name: /preview session sess-1/i }));

    const region = await screen.findByRole("region", { name: /session preview/i });
    expect(preview.mock.calls[0].slice(0, 3)).toEqual([RUN_A, "claude", "sess-1"]);
    const summary = region.textContent ?? "";
    expect(summary).toContain("Adapter: claude");
    expect(summary).toContain("Session: sess-1");
    expect(summary).toMatch(/Updated: /);
    expect(summary).toContain("Format: claude-jsonl");
    expect(summary).toMatch(/Size: \S/);
    expect(summary).toContain("Events: 3");
    expect(summary).toContain(JSON.stringify({ type: "user", n: 1 }, null, 2));
    expect(summary).toContain("not json at all");
    expect(within(region).queryByRole("button", { name: /load earlier/i })).toBeNull();
    fireEvent.click(within(region).getByRole("button", { name: /close/i }));
    expect(screen.queryByRole("region", { name: /session preview/i })).toBeNull();
  });

  test("the sessions list shows a session's size and events, and nothing for them when unknown", async () => {
    renderDetails(
      twoNodeRun({
        availableSessions: [
          sessionEntry("sess-known", { byteLength: 2048, eventCount: 42 }),
          sessionEntry("sess-legacy", { format: null, byteLength: null, eventCount: null }),
        ],
      }),
    );
    const section = await screen.findByRole("button", { name: /ai sessions \(2\)/i });
    fireEvent.click(section);

    const list = section.parentElement!.textContent ?? "";
    expect(list.match(/size/gi)).toHaveLength(1);
    expect(list.match(/events/gi)).toHaveLength(1);
    expect(list).toMatch(/\b42\b/);
    expect(list).not.toMatch(/null|undefined|NaN/);
  });

  test("load earlier puts the page before the latest one above it, back to the start", async () => {
    const preview = vi
      .spyOn(loopRunService, "getSessionPreview")
      .mockImplementation(async (_run, _adapter, _session, beforeOffset) =>
        beforeOffset
          ? previewPage({ events: ['{"page":1}'], fromOffset: 0 })
          : previewPage({ events: ['{"page":2}'], fromOffset: 11, previousOffset: 11 }),
      );
    renderDetails(twoNodeRun({ availableSessions: [sessionEntry("sess-1")] }));
    fireEvent.click(await screen.findByRole("button", { name: /ai sessions \(1\)/i }));
    fireEvent.click(screen.getByRole("button", { name: /preview session sess-1/i }));
    const region = await screen.findByRole("region", { name: /session preview/i });
    expect(preview.mock.calls[0][3]).toBeUndefined();

    fireEvent.click(within(region).getByRole("button", { name: /load earlier/i }));

    await waitFor(() => expect(region.textContent).toContain(JSON.stringify({ page: 1 }, null, 2)));
    expect(preview).toHaveBeenLastCalledWith(RUN_A, "claude", "sess-1", 11);
    expect(region.textContent).toContain(JSON.stringify({ page: 2 }, null, 2));
    expect(region.textContent!.indexOf('"page": 1')).toBeLessThan(
      region.textContent!.indexOf('"page": 2'),
    );
    expect(within(region).queryByRole("button", { name: /load earlier/i })).toBeNull();
  });

  test("an event cut off at the page size is shown as truncated", async () => {
    vi.spyOn(loopRunService, "getSessionPreview").mockResolvedValue(
      previewPage({ events: ['{"messages":"xxxx'], truncated: true }),
    );
    renderDetails(twoNodeRun({ availableSessions: [sessionEntry("sess-1")] }));
    fireEvent.click(await screen.findByRole("button", { name: /ai sessions \(1\)/i }));
    fireEvent.click(screen.getByRole("button", { name: /preview session sess-1/i }));

    const region = await screen.findByRole("region", { name: /session preview/i });
    expect(region.textContent).toContain('{"messages":"xxxx');
    expect(region.textContent).toContain("(truncated)");
  });

  test("a session that is one document is shown as one formatted block", async () => {
    const document = '{"id":"ses_1","messages":[{"role":"user"},{"role":"assistant"}]}';
    vi.spyOn(loopRunService, "getSessionPreview").mockResolvedValue(
      previewPage({ adapterName: "OpenCode", format: "opencode-json", events: [document] }),
    );
    renderDetails(twoNodeRun({ availableSessions: [sessionEntry("sess-1")] }));
    fireEvent.click(await screen.findByRole("button", { name: /ai sessions \(1\)/i }));
    fireEvent.click(screen.getByRole("button", { name: /preview session sess-1/i }));

    const region = await screen.findByRole("region", { name: /session preview/i });
    const blocks = region.querySelectorAll("pre");
    expect(blocks).toHaveLength(1);
    expect(blocks[0].textContent).toBe(JSON.stringify(JSON.parse(document), null, 2));
    expect(within(region).queryByRole("button", { name: /load earlier/i })).toBeNull();
  });

  test("a session still being converted says so and shows no events", async () => {
    vi.spyOn(loopRunService, "getSessionPreview").mockResolvedValue(
      previewPage({ converting: true, format: null, byteLength: null, eventCount: null }),
    );
    renderDetails(twoNodeRun({ availableSessions: [sessionEntry("sess-1")] }));
    fireEvent.click(await screen.findByRole("button", { name: /ai sessions \(1\)/i }));
    fireEvent.click(screen.getByRole("button", { name: /preview session sess-1/i }));

    const region = await screen.findByRole("region", { name: /session preview/i });
    expect(within(region).getByRole("status").textContent).toBe(
      "This session is still being converted, try again shortly.",
    );
    expect(region.querySelectorAll("pre")).toHaveLength(0);
    expect(region.textContent).not.toMatch(/Format:|Size:|Events:|null|undefined/);
  });

  test("a node's events are read only once expanded, and only its own", async () => {
    const getEvents = vi.spyOn(loopRunService, "getEvents").mockImplementation(async (_r, cursor) =>
      cursor === 0
        ? {
            entries: [
              {
                id: 1,
                runId: RUN_A,
                eventType: "NodeStarted",
                nodeId: "n-build",
                runNodeId: "rn-1",
                payload: "build started",
                timestamp: "2025-01-01T00:00:00Z",
              },
              {
                id: 2,
                runId: RUN_A,
                eventType: "NodeStarted",
                nodeId: "n-review",
                runNodeId: "rn-2",
                payload: "review started",
                timestamp: "2025-01-01T00:00:00Z",
              },
            ],
            nextCursor: 2,
            hasMore: true,
          }
        : {
            entries: [
              {
                id: 3,
                runId: RUN_A,
                eventType: "NodeCompleted",
                nodeId: "n-build",
                runNodeId: "rn-1",
                payload: "build done",
                timestamp: "2025-01-01T00:01:00Z",
              },
            ],
            nextCursor: 3,
            hasMore: false,
          },
    );
    renderDetails(twoNodeRun());
    fireEvent.click(await screen.findByRole("button", { name: /Build/ }));
    const events = toggle(/^▸\s*events$/i);
    expect(events.getAttribute("aria-expanded")).toBe("false");
    expect(getEvents).not.toHaveBeenCalled();

    fireEvent.click(events);

    await screen.findByText("build done");
    expect(screen.getByText("build started")).not.toBeNull();
    expect(screen.queryByText("review started")).toBeNull();
    expect(getEvents.mock.calls.map((c) => c[1])).toEqual([0, 2]);
  });
});

describe("RunsPanel run events", () => {
  test("the run's event log is read once for all its nodes", async () => {
    const getEvents = vi.spyOn(loopRunService, "getEvents").mockResolvedValue({
      entries: [
        {
          id: 1,
          runId: RUN_A,
          eventType: "NodeStarted",
          nodeId: "n-1",
          runNodeId: "rn-a",
          payload: "a started",
          timestamp: "2025-01-01T00:00:00Z",
        },
        {
          id: 2,
          runId: RUN_A,
          eventType: "NodeStarted",
          nodeId: "n-2",
          runNodeId: "rn-b",
          payload: "b started",
          timestamp: "2025-01-01T00:00:00Z",
        },
      ],
      nextCursor: 2,
      hasMore: false,
    });
    const node = (id: string, label: string) => ({
      id,
      nodeId: `n-${id}`,
      nodeLabel: label,
      status: LoopRunNodeStatus.Succeeded,
      effectiveInput: null,
      output: null,
      error: null,
      startedAt: "2025-01-01T00:00:00Z",
      completedAt: "2025-01-01T00:10:00Z",
      executionCount: 1,
    });
    const detail = run({ id: RUN_A, nodes: [node("rn-a", "First"), node("rn-b", "Second")] });
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    render(<RunsPanel workItem={workItem()} runs={[detail]} progressText="" />);

    fireEvent.click(await screen.findByRole("button", { name: /First/ }));
    fireEvent.click(screen.getByRole("button", { name: /Second/ }));
    const [first, second] = screen.getAllByRole("button", { name: /^▸\s*events$/i });
    fireEvent.click(first);
    fireEvent.click(second);
    await screen.findByText("a started");
    await screen.findByText("b started");

    const [firstOpen] = screen.getAllByRole("button", { name: /events$/i });
    fireEvent.click(firstOpen);
    fireEvent.click(firstOpen);
    await screen.findByText("a started");

    expect(getEvents).toHaveBeenCalledTimes(1);
  });
});

describe("RunsPanel run events retry", () => {
  test("re-opening Events after a failed read reads the log again", async () => {
    const getEvents = vi
      .spyOn(loopRunService, "getEvents")
      .mockRejectedValueOnce({ status: 503, message: "Events unavailable" })
      .mockResolvedValue({
        entries: [
          {
            id: 1,
            runId: RUN_A,
            eventType: "NodeStarted",
            nodeId: "n-1",
            runNodeId: `rn-${RUN_A}`,
            payload: "node started",
            timestamp: "2025-01-01T00:00:00Z",
          },
        ],
        nextCursor: 1,
        hasMore: false,
      });
    const detail = runWithNode(RUN_A);
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    render(<RunsPanel workItem={workItem()} runs={[detail]} progressText="" />);
    fireEvent.click(await screen.findByRole("button", { name: /Node of aaaaaaaa/ }));
    const events = screen.getByRole("button", { name: /events$/i });

    fireEvent.click(events);
    await screen.findByText("Events unavailable");
    fireEvent.click(events);
    fireEvent.click(events);

    await screen.findByText("node started");
    expect(screen.queryByText("Events unavailable")).toBeNull();
    expect(getEvents).toHaveBeenCalledTimes(2);
  });
});

describe("RunsPanel node input", () => {
  test.each([
    ["plain text, as nodes record it now", "Summarise the change", "Summarise the change"],
    [
      "an older run's JSON with the text",
      JSON.stringify({ nodeType: "AI", prompt: "Old prompt" }),
      "Old prompt",
    ],
    ["an older run's JSON with only the node type", JSON.stringify({ nodeType: "Start" }), null],
    ["nothing", null, null],
    ["text that only looks like JSON", "[1, 2]", "[1, 2]"],
  ])("shows the input recorded as %s", async (_label, effectiveInput, shown) => {
    const detail = runWithNode(RUN_A);
    detail.nodes[0] = { ...detail.nodes[0], effectiveInput, output: null };
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    render(<RunsPanel workItem={workItem()} runs={[detail]} progressText="" />);

    fireEvent.click(await screen.findByRole("button", { name: /Node of aaaaaaaa/ }));

    expect(screen.getByText("Input")).not.toBeNull();
    if (shown) expect(screen.getByText(shown)).not.toBeNull();
    else expect(screen.getByText("No input recorded.")).not.toBeNull();
    expect(screen.getByText("Output")).not.toBeNull();
    expect(screen.getByText("No output recorded.")).not.toBeNull();
  });
});

describe("RunsPanel run scoping", () => {
  test("while another run loads, the previous run's controls are gone", async () => {
    const b = deferred<LoopRun>();
    const getById = vi
      .spyOn(loopRunService, "getById")
      .mockImplementation(async (id: string) => (id === RUN_A ? runWithNode(RUN_A) : b.promise));
    const onDeleteRun = vi.fn().mockResolvedValue(undefined);
    render(
      <RunsPanel
        workItem={workItem({ currentLoopRunId: RUN_A })}
        runs={[runWithNode(RUN_A), runWithNode(RUN_B)]}
        progressText=""
        onDeleteRun={onDeleteRun}
      />,
    );
    await screen.findByText("Node of aaaaaaaa");

    fireEvent.click(runEntry(RUN_B)!);

    await waitFor(() => expect(getById).toHaveBeenCalledWith(RUN_B));
    expect(screen.getByText("Loading run...")).not.toBeNull();
    expect(screen.queryByText("Node of aaaaaaaa")).toBeNull();
    expect(actionButton(DELETE_RUN)).toBeNull();
    expect(screen.queryByRole("button", { name: /^retain$/i })).toBeNull();

    await act(async () => {
      b.resolve(runWithNode(RUN_B));
      await b.promise;
    });
    await screen.findByText("Node of bbbbbbbb");
    await confirmDelete();
    await waitFor(() => expect(onDeleteRun).toHaveBeenCalledWith(RUN_B));
    expect(onDeleteRun).not.toHaveBeenCalledWith(RUN_A);
  });

  test("a refusal for one run is never shown on another", async () => {
    const pending = deferred();
    renderActionPanel(
      [
        runWithNode(RUN_A, { status: LoopRunStatus.Running, completedAt: null }),
        runWithNode(RUN_B, { status: LoopRunStatus.Running, completedAt: null }),
      ],
      {
        workItem: workItem({ currentLoopRunId: RUN_A }),
        handlers: { onPauseRun: vi.fn(() => pending.promise) },
      },
    );
    await screen.findByText("Node of aaaaaaaa");
    fireEvent.click(actionButton(PAUSE)!);
    fireEvent.click(runEntry(RUN_B)!);
    await screen.findByText("Node of bbbbbbbb");

    await act(async () => {
      pending.reject({ status: 409, message: "Run A refused" });
      await pending.promise.catch(() => {});
    });

    expect(screen.queryByRole("alert")).toBeNull();
    expect(screen.queryByText("Run A refused")).toBeNull();
  });

  test("a read started before an action settled never overwrites the read after it", async () => {
    const stale = deferred<LoopRun>();
    const running = runWithNode(RUN_A, { status: LoopRunStatus.Running, completedAt: null });
    const getById = vi.spyOn(loopRunService, "getById").mockResolvedValue(running);
    const onPauseRun = vi.fn().mockResolvedValue(undefined);
    const { rerender } = render(
      <RunsPanel
        workItem={workItem({ currentLoopRunId: RUN_A })}
        runs={[running]}
        progressText=""
        onPauseRun={onPauseRun}
      />,
    );
    await screen.findByText("Node of aaaaaaaa");

    getById.mockImplementationOnce(() => stale.promise);
    rerender(
      <RunsPanel
        workItem={workItem({ currentLoopRunId: RUN_A, title: "Refetched" })}
        runs={[running]}
        progressText=""
        onPauseRun={onPauseRun}
      />,
    );
    getById.mockResolvedValue({ ...running, isPaused: true });
    fireEvent.click(actionButton(PAUSE)!);
    await screen.findByText(/· paused/i);

    await act(async () => {
      stale.resolve(running);
      await stale.promise;
    });

    expect(screen.getByText(/· paused/i)).not.toBeNull();
    expect(actionButton(PAUSE)).toBeNull();
  });
});

describe("RunsPanel live node", () => {
  test("the running node shows its input and events next to its live output", async () => {
    const detail = runWithNode(RUN_A, { status: LoopRunStatus.Running, completedAt: null });
    detail.nodes[0] = {
      ...detail.nodes[0],
      status: LoopRunNodeStatus.Running,
      completedAt: null,
      effectiveInput: "Write the summary",
    };
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    render(
      <RunsPanel
        workItem={workItem({ currentLoopRunId: RUN_A, status: WorkItemStatus.Running })}
        runs={[detail]}
        progressText=""
      />,
    );

    fireEvent.click(await screen.findByRole("button", { name: /Node of aaaaaaaa/ }));

    expect(screen.getByText("Write the summary")).not.toBeNull();
    expect(screen.getByRole("heading", { name: "Live Output" })).not.toBeNull();
    expect(screen.getByRole("button", { name: /events$/i })).not.toBeNull();
    expect(screen.queryByText("No output recorded.")).toBeNull();
  });
});

describe("RunsPanel one action per run", () => {
  function renderFinished(handlers: { onReclaimRun?: () => Promise<unknown> } = {}) {
    const detail = runWithNode(RUN_A, { status: LoopRunStatus.Failed, hasLocalGitState: true });
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    const onDeleteRun = vi.fn().mockResolvedValue(undefined);
    render(
      <RunsPanel
        workItem={workItem()}
        runs={[detail]}
        progressText=""
        onDeleteRun={onDeleteRun}
        onReclaimRun={handlers.onReclaimRun ?? vi.fn().mockResolvedValue(undefined)}
      />,
    );
    return { onDeleteRun };
  }

  test("a retry in flight blocks every other action on the run until it settles", async () => {
    const pending = deferred();
    vi.spyOn(loopRunService, "retryFromNode").mockImplementation(() => pending.promise);
    const detail = runWithNode(RUN_A, {
      status: LoopRunStatus.WaitingHuman,
      completedAt: null,
      currentNodeId: "n-1",
    });
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    render(<RunsPanel workItem={workItem()} runs={[detail]} progressText="" {...actions()} />);
    await screen.findByText("Node of aaaaaaaa");
    const others = () =>
      [
        screen.queryByRole("button", { name: /^retain$/i }),
        screen.queryByRole("button", { name: /retry from this node/i }),
      ].filter((b) => b !== null);
    expect(others().length).toBe(2);

    fireEvent.click(screen.getByRole("button", { name: /retry from this node/i }));

    await waitFor(() => expect(others().every((b) => isDisabled(b) === true)).toBe(true));
    await act(async () => {
      pending.resolve();
      await pending.promise;
    });
    await waitFor(() => expect(others().every((b) => isDisabled(b) === false)).toBe(true));
  });

  test("a clean-up in flight blocks delete and retain", async () => {
    const pending = deferred();
    renderFinished({ onReclaimRun: () => pending.promise });
    await screen.findByText("Node of aaaaaaaa");

    fireEvent.click(cleanUpButton()!);
    fireEvent.click(screen.getByRole("button", { name: /confirm clean up/i }));

    await screen.findByText("Cleaning up…");
    expect(isDisabled(actionButton(DELETE_RUN))).toBe(true);
    expect(isDisabled(screen.getByRole("button", { name: /^retain$/i }))).toBe(true);
    await act(async () => {
      pending.resolve();
      await pending.promise;
    });
  });
});

describe("RunsPanel AI node text", () => {
  function renderAiNode(readVersionGraph?: () => Promise<unknown>) {
    const detail = runWithNode(RUN_A);
    detail.nodes[0] = {
      ...detail.nodes[0],
      nodeId: "n-ai",
      effectiveInput: "# Plan\n\n- first step",
      output: "## Done\n\nAll **good**",
    };
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    render(
      <RunsPanel
        workItem={workItem()}
        runs={[detail]}
        progressText=""
        readVersionGraph={readVersionGraph as never}
      />,
    );
  }

  test("an AI node's input and output render as Markdown", async () => {
    renderAiNode(async () => ({
      nodes: [{ id: "n-ai", type: NodeType.AI, label: "AI", config: {} }],
      edges: [],
    }));
    fireEvent.click(await screen.findByRole("button", { name: /AI.*Node of aaaaaaaa/ }));

    expect(screen.getByRole("heading", { name: "Plan" })).not.toBeNull();
    expect(screen.getByRole("listitem").textContent).toBe("first step");
    expect(screen.getByRole("heading", { name: "Done" })).not.toBeNull();
    expect(screen.queryByText(/# Plan/)).toBeNull();
  });

  test("without the node's type from the graph the text is shown as recorded", async () => {
    renderAiNode();
    fireEvent.click(await screen.findByRole("button", { name: /Node of aaaaaaaa/ }));

    expect(screen.queryByRole("heading", { name: "Plan" })).toBeNull();
    expect(screen.getByText(/# Plan/)).not.toBeNull();
  });
});

describe("RunsPanel abandon shares the run's action slot", () => {
  test("an abandon in flight blocks delete, and a delete in flight blocks abandon", async () => {
    const abandon = deferred();
    const detail = runWithNode(RUN_A, { status: LoopRunStatus.WaitingHuman, completedAt: null });
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    const deletion = deferred();
    render(
      <RunsPanel
        workItem={workItem({ currentLoopRunId: RUN_A, status: WorkItemStatus.HumanFeedback })}
        runs={[detail]}
        progressText=""
        onCleanupBacklog={() => abandon.promise}
        onDeleteRun={() => deletion.promise}
      />,
    );
    await screen.findByText("Node of aaaaaaaa");

    fireEvent.click(actionButton(/^abandon run$/i)!);
    fireEvent.click(screen.getByRole("button", { name: /confirm abandon/i }));
    await waitFor(() => expect(isDisabled(actionButton(DELETE_RUN))).toBe(true));
    await act(async () => {
      abandon.resolve();
      await abandon.promise;
    });
    await waitFor(() => expect(isDisabled(actionButton(DELETE_RUN))).toBe(false));

    await confirmDelete();
    await waitFor(() => expect(isDisabled(actionButton(/^abandon run$/i))).toBe(true));
    await act(async () => {
      deletion.resolve();
      await deletion.promise;
    });
  });
});

describe("RunsPanel abandon", () => {
  test("is offered on the work item's current run only, and while it is running or parked", async () => {
    const current = runWithNode(RUN_A, { status: LoopRunStatus.Completed });
    const shown = runWithNode(RUN_B, { status: LoopRunStatus.WaitingHuman, completedAt: null });
    const server = new Map([
      [RUN_A, current],
      [RUN_B, shown],
    ]);
    vi.spyOn(loopRunService, "getById").mockImplementation(async (id: string) => server.get(id)!);
    render(
      <RunsPanel
        workItem={workItem({ currentLoopRunId: RUN_A, status: WorkItemStatus.HumanFeedback })}
        runs={[current, shown]}
        progressText=""
        onCleanupBacklog={vi.fn()}
        onDeleteRun={vi.fn().mockResolvedValue(undefined)}
      />,
    );
    await screen.findByText("Node of aaaaaaaa");
    expect(actionButton(/^abandon run$/i)).toBeNull();
    fireEvent.click(runEntry(RUN_B)!);
    await screen.findByText("Node of bbbbbbbb");
    expect(actionButton(/^abandon run$/i)).toBeNull();
  });

  test("is left out of the menu on a halted run, whose steer window offers Cleanup -> Backlog", async () => {
    const cleanupBacklog = vi.fn();
    const detail = runWithNode(RUN_A, {
      status: LoopRunStatus.WaitingHuman,
      completedAt: null,
      isHalted: true,
    });
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    render(
      <RunsPanel
        workItem={workItem({ currentLoopRunId: RUN_A, status: WorkItemStatus.HumanFeedback })}
        runs={[detail]}
        progressText=""
        onResumeSteer={vi.fn()}
        onCleanupBacklog={cleanupBacklog}
      />,
    );
    await screen.findByText("Node of aaaaaaaa");

    expect(actionButton(/^abandon run$/i)).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: /cleanup -> backlog/i }));
    expect(cleanupBacklog).toHaveBeenCalledTimes(1);
  });

  test("cancelling the confirmation leaves the run alone", async () => {
    const abandon = vi.fn().mockResolvedValue(undefined);
    const detail = runWithNode(RUN_A, { status: LoopRunStatus.WaitingHuman, completedAt: null });
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    render(
      <RunsPanel
        workItem={workItem({ currentLoopRunId: RUN_A, status: WorkItemStatus.HumanFeedback })}
        runs={[detail]}
        progressText=""
        onCleanupBacklog={abandon}
      />,
    );
    await screen.findByText("Node of aaaaaaaa");

    fireEvent.click(actionButton(/^abandon run$/i)!);
    const group = screen.getByRole("group", { name: /confirm abandon run/i });
    fireEvent.click(within(group).getByRole("button", { name: /^cancel$/i }));

    expect(abandon).not.toHaveBeenCalled();
    expect(screen.queryByRole("group", { name: /confirm abandon run/i })).toBeNull();
    expect(actionButton(/^abandon run$/i)).not.toBeNull();
  });

  test("asks to confirm, then abandons, and the page itself carries no Abandon button", async () => {
    const abandon = vi.fn().mockResolvedValue(undefined);
    const detail = runWithNode(RUN_A, { status: LoopRunStatus.WaitingHuman, completedAt: null });
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    render(
      <RunsPanel
        workItem={workItem({ currentLoopRunId: RUN_A, status: WorkItemStatus.HumanFeedback })}
        runs={[detail]}
        progressText=""
        onCleanupBacklog={abandon}
      />,
    );
    await screen.findByText("Node of aaaaaaaa");
    expect(screen.queryByRole("button", { name: /^abandon run$/i })).toBeNull();

    fireEvent.click(actionButton(/^abandon run$/i)!);
    expect(abandon).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: /confirm abandon/i }));
    await waitFor(() => expect(abandon).toHaveBeenCalledTimes(1));
  });
});

describe("RunsPanel coming back to a run mid-action", () => {
  test("a retain that settles after leaving the run and coming back shows on the run", async () => {
    const pending = deferred<{ id: string; retain: boolean }>();
    vi.spyOn(loopRunService, "setRetain").mockImplementation(() => pending.promise);
    const server = new Map([
      [RUN_A, runWithNode(RUN_A, { retain: false })],
      [RUN_B, runWithNode(RUN_B)],
    ]);
    vi.spyOn(loopRunService, "getById").mockImplementation(async (id: string) => server.get(id)!);
    render(
      <RunsPanel
        workItem={workItem({ currentLoopRunId: RUN_A })}
        runs={[...server.values()]}
        progressText=""
      />,
    );
    fireEvent.click(await screen.findByRole("button", { name: /^retain$/i }));
    fireEvent.click(runEntry(RUN_B)!);
    await screen.findByText("Node of bbbbbbbb");
    fireEvent.click(runEntry(RUN_A)!);
    await screen.findByText("Node of aaaaaaaa");
    expect(isDisabled(screen.getByRole("button", { name: /^retain$/i }))).toBe(true);

    server.set(RUN_A, runWithNode(RUN_A, { retain: true }));
    await act(async () => {
      pending.resolve({ id: RUN_A, retain: true });
      await pending.promise;
    });

    const pinned = await screen.findByRole("button", { name: /retained/i });
    expect(pinned.getAttribute("aria-pressed")).toBe("true");
    expect(isDisabled(pinned)).toBe(false);
  });
});

describe("RunsPanel controls after an action", () => {
  test("stay disabled until the run has been read again", async () => {
    const running = runWithNode(RUN_A, { status: LoopRunStatus.Running, completedAt: null });
    const reread = deferred<LoopRun>();
    const getById = vi.spyOn(loopRunService, "getById").mockResolvedValue(running);
    render(
      <RunsPanel
        workItem={workItem({ currentLoopRunId: RUN_A })}
        runs={[running]}
        progressText=""
        onPauseRun={vi.fn().mockResolvedValue(undefined)}
        onCancelRun={vi.fn().mockResolvedValue(undefined)}
      />,
    );
    await screen.findByText("Node of aaaaaaaa");
    getById.mockImplementation(() => reread.promise);

    fireEvent.click(actionButton(PAUSE)!);

    await waitFor(() => expect(getById).toHaveBeenCalledTimes(2));
    expect(isDisabled(actionButton(PAUSE))).toBe(true);
    expect(isDisabled(actionButton(CANCEL_RUN))).toBe(true);
    await act(async () => {
      reread.resolve({ ...running, isPaused: true });
      await reread.promise;
    });
    expect(isDisabled(actionButton(CANCEL_RUN))).toBe(false);
  });
});

describe("RunsPanel session preview requests", () => {
  const session = (sessionId: string): LoopRunAvailableSession => ({
    adapterName: "claude",
    sessionId,
    createdAt: "2025-01-01T00:00:00Z",
    updatedAt: null,
    isCurrent: false,
    name: null,
    format: "claude-jsonl",
    byteLength: 100,
    eventCount: 4,
  });
  const page = (
    sessionId: string,
    events: string[],
    previousOffset: number | null,
    fromOffset = previousOffset ?? 0,
  ): LoopRunSessionPreview => ({
    adapterName: "claude",
    sessionId,
    createdAt: "2025-01-01T00:00:00Z",
    updatedAt: null,
    format: "claude-jsonl",
    byteLength: 100,
    eventCount: 4,
    events,
    fromOffset,
    previousOffset,
    truncated: false,
    converting: false,
  });

  async function openSessions() {
    const detail = runWithNode(RUN_A, {
      availableSessions: [session("sess-1"), session("sess-2")],
    });
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    render(<RunsPanel workItem={workItem()} runs={[detail]} progressText="" />);
    fireEvent.click(await screen.findByRole("button", { name: /ai sessions \(2\)/i }));
  }

  test("a preview answered after the user closed the preview stays closed", async () => {
    const second = deferred<LoopRunSessionPreview>();
    vi.spyOn(loopRunService, "getSessionPreview").mockImplementation(async (_run, _a, id) =>
      id === "sess-1" ? page("sess-1", ["{}"], null) : second.promise,
    );
    await openSessions();

    fireEvent.click(screen.getByRole("button", { name: /preview session sess-1/i }));
    const region = await screen.findByRole("region", { name: /session preview/i });
    fireEvent.click(screen.getByRole("button", { name: /preview session sess-2/i }));
    fireEvent.click(within(region).getByRole("button", { name: /close/i }));
    await act(async () => {
      second.resolve(page("sess-2", ["{}"], null));
      await second.promise;
    });

    expect(screen.queryByRole("region", { name: /session preview/i })).toBeNull();
    expect(isDisabled(screen.getByRole("button", { name: /preview session sess-2/i }))).toBe(false);
  });

  test("an earlier page answered after the preview was closed is dropped", async () => {
    const more = deferred<LoopRunSessionPreview>();
    vi.spyOn(loopRunService, "getSessionPreview").mockImplementation(
      async (_run, _a, _id, beforeOffset) =>
        beforeOffset ? more.promise : page("sess-1", ['{"page":1}'], 11),
    );
    await openSessions();
    fireEvent.click(screen.getByRole("button", { name: /preview session sess-1/i }));
    const region = await screen.findByRole("region", { name: /session preview/i });
    fireEvent.click(within(region).getByRole("button", { name: /load earlier/i }));

    fireEvent.click(within(region).getByRole("button", { name: /close/i }));
    await act(async () => {
      more.resolve(page("sess-1", ['{"page":0}'], null));
      await more.promise;
    });

    expect(screen.queryByRole("region", { name: /session preview/i })).toBeNull();
    expect(isDisabled(screen.getByRole("button", { name: /preview session sess-1/i }))).toBe(false);
    expect(isDisabled(screen.getByRole("button", { name: /preview session sess-2/i }))).toBe(false);
  });

  test("an earlier page answered after another session was opened never joins it", async () => {
    const more = deferred<LoopRunSessionPreview>();
    vi.spyOn(loopRunService, "getSessionPreview").mockImplementation(
      async (_run, _a, id, beforeOffset) =>
        beforeOffset
          ? more.promise
          : id === "sess-1"
            ? page("sess-1", ['{"from":"one"}'], 11)
            : page("sess-2", ['{"from":"two"}'], 11),
    );
    await openSessions();
    fireEvent.click(screen.getByRole("button", { name: /preview session sess-1/i }));
    const first = await screen.findByRole("region", { name: /session preview/i });
    fireEvent.click(within(first).getByRole("button", { name: /load earlier/i }));

    fireEvent.click(screen.getByRole("button", { name: /preview session sess-2/i }));
    await waitFor(() =>
      expect(screen.getByRole("region", { name: /session preview/i }).textContent).toContain(
        '"from": "two"',
      ),
    );
    await act(async () => {
      more.resolve(page("sess-1", ['{"stale":"page"}'], null));
      await more.promise;
    });

    const region = screen.getByRole("region", { name: /session preview/i });
    expect(region.textContent).not.toContain("stale");
    expect(region.textContent).not.toContain('"from": "one"');
    expect(isDisabled(within(region).getByRole("button", { name: /load earlier/i }))).toBe(false);
    expect(isDisabled(screen.getByRole("button", { name: /preview session sess-1/i }))).toBe(false);
  });
});

describe("RunsPanel recorded node type", () => {
  test("without the loop graph the node's recorded type still shows and formats it", async () => {
    const detail = runWithNode(RUN_A);
    detail.nodes[0] = {
      ...detail.nodes[0],
      nodeType: "AI",
      effectiveInput: "# Plan",
      output: null,
    };
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    render(
      <RunsPanel
        workItem={workItem()}
        runs={[detail]}
        progressText=""
        readVersionGraph={vi.fn().mockRejectedValue({ status: 500, message: "boom" })}
      />,
    );

    fireEvent.click(await screen.findByRole("button", { name: /AI.*Node of aaaaaaaa/ }));

    expect(screen.getByRole("heading", { name: "Plan" })).not.toBeNull();
  });
});

describe("RunsPanel retry", () => {
  test("an ended run offers no retry: it is not started again", async () => {
    const detail = runWithNode(RUN_A, { status: LoopRunStatus.Failed });
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    render(<RunsPanel workItem={workItem()} runs={[detail]} progressText="" />);

    await screen.findByText("Node of aaaaaaaa");

    expect(screen.queryByRole("button", { name: /retry from this node/i })).toBeNull();
  });

  test("a run waiting on a person can be retried from a node", async () => {
    const detail = runWithNode(RUN_A, {
      status: LoopRunStatus.WaitingHuman,
      completedAt: null,
      currentNodeId: "n-1",
    });
    vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
    render(<RunsPanel workItem={workItem()} runs={[detail]} progressText="" />);

    await screen.findByText("Node of aaaaaaaa");

    expect(screen.getByRole("button", { name: /retry from this node/i })).not.toBeNull();
  });

  describe("RunsPanel conversation history", () => {
    test("shows an earlier run's run-level events and human replies, including replies without a note", async () => {
      const older = runWithNode(RUN_A);
      const latest = runWithNode(RUN_B);
      const getConversation = vi.spyOn(loopRunService, "getConversation").mockResolvedValue({
        runId: RUN_A,
        lastEventId: 3,
        messages: [
          {
            id: 1,
            runId: RUN_A,
            runNodeId: null,
            role: "system",
            name: "LoopRunStarted",
            text: "Run started",
            timestamp: older.startedAt,
          },
          {
            id: 2,
            runId: RUN_A,
            runNodeId: null,
            role: "human",
            name: "Human",
            text: "Please revise",
            timestamp: older.startedAt,
          },
          {
            id: 3,
            runId: RUN_A,
            runNodeId: null,
            role: "human",
            name: "Human",
            text: "",
            timestamp: older.startedAt,
          },
        ],
      });
      renderActionPanel([latest, older], {
        workItem: workItem({ latestLoopRunId: RUN_B }),
      });

      fireEvent.click(screen.getByRole("button", { name: /Run aaaaaaaa/i }));
      const section = await screen.findByRole("button", { name: /conversation/i });
      expect(getConversation).not.toHaveBeenCalled();
      fireEvent.click(section);

      expect(await screen.findByText("Run started")).not.toBeNull();
      expect(screen.getByText("Please revise")).not.toBeNull();
      expect(screen.getByText("No comment")).not.toBeNull();
      expect(getConversation).toHaveBeenCalledWith(RUN_A);
    });

    test("reports a failed history read instead of showing an empty conversation", async () => {
      const older = runWithNode(RUN_A);
      const latest = runWithNode(RUN_B);
      vi.spyOn(loopRunService, "getConversation").mockRejectedValue(
        new Error("History unavailable"),
      );
      renderActionPanel([latest, older], {
        workItem: workItem({ latestLoopRunId: RUN_B }),
      });

      fireEvent.click(screen.getByRole("button", { name: /Run aaaaaaaa/i }));
      fireEvent.click(await screen.findByRole("button", { name: /conversation/i }));

      expect((await screen.findByRole("alert")).textContent).toContain("History unavailable");
    });
  });

  const node = (
    id: string,
    label: string,
    nodeType: string,
    status = LoopRunNodeStatus.Succeeded,
  ) => ({
    id,
    nodeId: `n-${id}`,
    nodeLabel: label,
    status,
    effectiveInput: null,
    output: null,
    error: null,
    startedAt: "2025-01-01T00:00:00Z",
    completedAt: "2025-01-01T00:10:00Z",
    executionCount: 1,
    nodeType,
  });

  test("is offered on the failed node only, not on completed ones, Start or Cleanup", async () => {
    renderActionPanel([
      run({
        id: RUN_A,
        status: LoopRunStatus.WaitingHuman,
        completedAt: null,
        nodes: [
          node("s", "Start", "Start"),
          node("d", "Developer", "AI"),
          node("t", "Run tests", "Cmd", LoopRunNodeStatus.Failed),
          node("c", "Cleanup", "Cleanup"),
        ],
      }),
    ]);
    await screen.findByText("Developer");

    // Only the failed node offers Retry: not the completed Developer, Start or Cleanup.
    const retries = screen.getAllByRole("button", { name: "Retry from this node" });
    expect(retries).toHaveLength(1);
    expect(retries[0].classList.contains("btn-primary")).toBe(true);
    expect(retries[0].closest(".wiv2-node")!.textContent).toContain("Run tests");
  });

  test.each(["Start", "Cleanup"])("stands out on a %s node that failed", async (nodeType) => {
    renderActionPanel([
      run({
        id: RUN_A,
        status: LoopRunStatus.WaitingHuman,
        completedAt: null,
        nodes: [node("x", nodeType, nodeType, LoopRunNodeStatus.Failed)],
      }),
    ]);
    await screen.findByText(nodeType);

    const retries = screen.getAllByRole("button", { name: "Retry from this node" });
    expect(retries).toHaveLength(1);
    expect(retries[0].classList.contains("btn-primary")).toBe(true);
  });

  test("Resume sits beside Retry on a failed AI attempt, and is disabled with the reason when it cannot work", async () => {
    renderActionPanel([
      run({
        id: RUN_A,
        status: LoopRunStatus.WaitingHuman,
        completedAt: null,
        nodes: [
          {
            ...node("d", "Developer", "AI", LoopRunNodeStatus.Failed),
            canResume: false,
            resumeUnavailableReason: "no session recorded",
          },
        ],
      }),
    ]);
    await screen.findByText("Developer");

    const resume = screen.getByRole("button", { name: "Resume this node's agent session" });
    expect((resume as HTMLButtonElement).disabled).toBe(true);
    expect(resume.getAttribute("title")).toBe("no session recorded");
  });

  test("Resume calls the resume endpoint when the attempt can be resumed", async () => {
    const resumeFromNode = vi.spyOn(loopRunService, "resumeFromNode").mockResolvedValue(undefined);
    renderActionPanel([
      run({
        id: RUN_A,
        status: LoopRunStatus.WaitingHuman,
        completedAt: null,
        nodes: [{ ...node("d", "Developer", "AI", LoopRunNodeStatus.Failed), canResume: true }],
      }),
    ]);
    await screen.findByText("Developer");

    fireEvent.click(screen.getByRole("button", { name: "Resume this node's agent session" }));

    await waitFor(() => expect(resumeFromNode).toHaveBeenCalledWith(RUN_A, "d"));
  });
});

describe("RunsPanel checks", () => {
  function runningCheck(): RunChecksView {
    return {
      executions: [
        {
          id: "exec-1",
          check: "unit",
          treeHash: "0123456789abcdef0123456789abcdef01234567",
          attempt: 1,
          state: "running",
          error: null,
          supersededById: null,
          startedAt: "2025-01-01T00:00:00Z",
          endedAt: null,
          durationSeconds: null,
          exitCode: null,
          reportError: null,
          testCounts: null,
          failedTests: [],
          attempts: null,
          attemptCount: 0,
          flakyTests: [],
          warnings: [],
          lineCount: 3,
          lastLine: "ok 1",
        },
      ],
      requests: [],
      currentError: null,
      warnings: [],
      definitionWarnings: [],
    };
  }

  async function checkReadsOver(currentLoopRunId: string | null): Promise<number> {
    vi.useFakeTimers();
    try {
      const getChecks = vi.spyOn(loopRunService, "getChecks").mockResolvedValue(runningCheck());
      const detail = run({ status: LoopRunStatus.Running, completedAt: null });
      vi.spyOn(loopRunService, "getById").mockResolvedValue(detail);
      render(
        <RunsPanel
          workItem={workItem({ status: WorkItemStatus.Running, currentLoopRunId })}
          runs={[detail]}
          progressText=""
        />,
      );
      await act(async () => {});
      const first = getChecks.mock.calls.length;
      expect(first).toBeGreaterThan(0);
      for (let i = 0; i < 2; i++)
        await act(async () => {
          await vi.advanceTimersByTimeAsync(CHECKS_POLL_MS);
        });
      return getChecks.mock.calls.length - first;
    } finally {
      vi.useRealTimers();
    }
  }

  test("of the current run are read again while one is running", async () => {
    expect(await checkReadsOver("run-1")).toBeGreaterThanOrEqual(2);
  });

  test("of an older run are not read again", async () => {
    expect(await checkReadsOver("run-2")).toBe(0);
  });
});
