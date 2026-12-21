import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { render, fireEvent, cleanup, act, waitFor, within, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import WorkItemModalV2 from "./WorkItemModalV2";
import { NodeType, WorkItem, WorkItemStatus } from "../../types";
import type { LoopRun } from "../../types";
import * as signalRHook from "../../hooks/useSignalR";
import * as authServices from "../../services/auth";
import { requestService } from "../../services/requests";
import { makeRequest } from "../../test-support.requests";
import { setSubmitDefaultOnEnter } from "../../hooks/useSubmitDefaultOnEnter";
import {
  FIXED_NODE_OUTPUTS,
  PINNED_VERSION,
  RESERVED_PR_OUTPUTS,
  graphNode,
  parkedRun,
  stageParkedNode,
  type ParkedNode,
} from "../../test-support.parkedNode";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";
import { deferred, fakeHub, settle, routeEveryHub, stubRunChecks } from "../../test-support";

// The feedback pane offers an output as a button only when the node the run is
// parked on shows that output to the user. It learns that from the run's pinned
// template version, and offers nothing while it does not know.

beforeEach(stubRunChecks);

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  localStorage.clear();
});

const MB = 1024 * 1024;
const PR_REASON = "PR Awaiting Merge";
const PR_ACTIONS = "OnSuccess,OnFailure,on_merged,on_ci_failed";

function makeParkedWorkItem(overrides: Partial<WorkItem> = {}): WorkItem {
  return {
    id: "wi-1",
    title: "Test Work Item",
    description: "",
    status: WorkItemStatus.HumanFeedback,
    priority: 0,
    tags: [],
    loopTemplateId: "tmpl-1",
    loopTemplateVersion: "v1",
    repositoryId: "repo-1",
    prUrl: null,
    pullRequestBranch: null,
    humanFeedbackReason: "Human Input Needed",
    humanFeedbackActions: null,
    createdAt: "2025-01-01T00:00:00Z",
    startedAt: null,
    completedAt: null,
    currentLoopRunId: "run-1",
    latestLoopRunId: "run-1",
    dependencyIds: [],
    dependentIds: [],
    ...overrides,
  };
}

/** Everything the dialog reads besides the parked node, plus a way to raise hub events. */
function mockDialogServices() {
  const hub = fakeHub();
  routeEveryHub(signalRHook, hub);
  vi.spyOn(authServices.repositoryService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.loopTemplateService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.aiProviderService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getRuns").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getDependencies").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getById").mockResolvedValue(makeParkedWorkItem());
  vi.spyOn(requestService, "list").mockResolvedValue([]);
  vi.spyOn(authServices.loopRunService, "getConversation").mockImplementation(async (runId) => ({
    runId,
    messages: [],
    lastEventId: null,
  }));
  vi.spyOn(authServices.loopRunService, "getEvents").mockResolvedValue({
    entries: [],
    nextCursor: 0,
    hasMore: false,
  });
  vi.spyOn(authServices.settingsService, "getAttachmentLimits").mockResolvedValue({
    maxBytesPerFile: 25 * MB,
    maxFilesPerRequest: 10,
    maxTotalBytesPerWorkItem: 250 * MB,
  });
  return { emit: hub.dispatch };
}

function dialogFor(workItem: WorkItem) {
  return (
    <MemoryRouter>
      <WorkItemModalV2 workItem={workItem} onClose={vi.fn()} onSave={vi.fn()} />
    </MemoryRouter>
  );
}

/** Renders the dialog and lets its first reads, and whatever they set off, land. */
async function renderDialog(workItem: WorkItem) {
  const result = render(dialogFor(workItem), { wrapper: WorkItemHubProvider });
  await settle();
  return result;
}

const pane = () => document.querySelector(".wiv2-feedback") as HTMLElement;
const buttons = () =>
  within(pane())
    .queryAllByRole("button")
    // The confirm marker (…) and the Enter marker are decoration, not the answer's name.
    .map((button) =>
      (button.getAttribute("aria-label") ?? button.textContent ?? "").replace(/[…⏎]/g, "").trim(),
    );

function expectButtons(expected: string[]) {
  expect(buttons()).toHaveLength(expected.length);
  expect(new Set(buttons())).toEqual(new Set(expected));
}

const LOAD_ERROR = /outputs (could not|couldn't) be loaded/i;

const human = (outputs: unknown[]): ParkedNode => ({
  type: NodeType.Human,
  config: { outputs },
});
const pr = (outputs?: unknown[]): ParkedNode => ({
  type: NodeType.PR,
  config: outputs ? { outputs } : {},
});

/** A PR node's outputs as the server stores them when nothing sets `visible`. */
const STORED_PR_OUTPUTS = [
  { name: "OnSuccess" },
  { name: "OnFailure" },
  ...RESERVED_PR_OUTPUTS.map((name) => ({ name, reserved: true })),
];

describe("the feedback pane offers only the outputs the parked node shows", () => {
  const CASES: Array<{
    name: string;
    node: ParkedNode;
    item: Partial<WorkItem>;
    buttons: string[];
  }> = [
    {
      name: "a hidden success output and a hidden named output have no button",
      node: human([
        { name: "OnSuccess", visible: false },
        { name: "OnFailure" },
        { name: "Needs work" },
        { name: "Escalate", visible: false },
      ]),
      item: { humanFeedbackActions: "OnSuccess,Needs work,Escalate,OnFailure" },
      buttons: ["Needs work", "Reject"],
    },
    {
      name: "a PR node whose config has no outputs hides its wired reserved outputs",
      node: pr(),
      item: { humanFeedbackReason: PR_REASON, humanFeedbackActions: PR_ACTIONS },
      buttons: ["Approve", "Merge", "Reject"],
    },
    {
      name: "with every listed output hidden there is no button, and no fallback to Approve and Reject",
      node: human([
        { name: "OnSuccess", visible: false },
        { name: "OnFailure", visible: false },
        { name: "later", visible: false },
      ]),
      item: { humanFeedbackActions: "OnSuccess,OnFailure,later" },
      buttons: [],
    },
  ];

  test.each(CASES)("$name", async ({ node, item, buttons: expected }) => {
    mockDialogServices();
    const staged = stageParkedNode(node);

    await renderDialog(makeParkedWorkItem(item));

    expect(staged.getVersionGraph).toHaveBeenCalledWith(
      PINNED_VERSION.loopTemplateId,
      PINNED_VERSION.templateVersion,
    );
    expectButtons(expected);
    expect(pane().textContent).not.toMatch(LOAD_ERROR);
  });

  test("a visible named output beside hidden ones submits as before", async () => {
    mockDialogServices();
    stageParkedNode(
      human([{ name: "OnSuccess", visible: false }, { name: "OnFailure" }, { name: "Needs work" }]),
    );
    const answer = vi
      .spyOn(authServices.workItemService, "humanFeedbackEdge")
      .mockResolvedValue(undefined);
    await renderDialog(
      makeParkedWorkItem({ humanFeedbackActions: "OnSuccess,Needs work,OnFailure" }),
    );
    expectButtons(["Needs work", "Reject"]);

    await act(async () => {
      fireEvent.change(pane().querySelector("textarea") as HTMLTextAreaElement, {
        target: { value: "Have a look" },
      });
    });
    await act(async () => {
      fireEvent.click(within(pane()).getByRole("button", { name: "Needs work" }));
    });

    await waitFor(() => expect(answer).toHaveBeenCalledTimes(1));
    expect(answer).toHaveBeenCalledWith("wi-1", "run-1", "Needs work", "Have a look");
  });

  test("an output the parked node marks to confirm asks before it is sent", async () => {
    mockDialogServices();
    stageParkedNode(
      human([{ name: "OnSuccess" }, { name: "OnFailure" }, { name: "Clean up", confirm: true }]),
    );
    const answer = vi
      .spyOn(authServices.workItemService, "humanFeedbackEdge")
      .mockResolvedValue(undefined);
    await renderDialog(
      makeParkedWorkItem({ humanFeedbackActions: "OnSuccess,Clean up,OnFailure" }),
    );

    fireEvent.click(within(pane()).getByRole("button", { name: "Clean up" }));
    const confirm = within(pane()).getByRole("dialog", { name: "Confirm Clean up" });
    expect(answer).not.toHaveBeenCalled();
    await act(async () => {
      fireEvent.click(within(confirm).getByRole("button", { name: "Clean up" }));
    });

    await waitFor(() => expect(answer).toHaveBeenCalledTimes(1));
    expect(answer).toHaveBeenCalledWith("wi-1", "run-1", "Clean up", "");
  });

  test("a colour stored on the parked node's output colours its button", async () => {
    mockDialogServices();
    stageParkedNode(
      human([
        { name: "OnSuccess" },
        { name: "OnFailure" },
        { name: "Needs work", color: "#fde047" },
      ]),
    );
    await renderDialog(
      makeParkedWorkItem({ humanFeedbackActions: "OnSuccess,Needs work,OnFailure" }),
    );

    const button = (name: string) => within(pane()).getByRole("button", { name });
    expect(button("Needs work").style.getPropertyValue("--output-color")).toBe("#fde047");
    expect(button("Approve").getAttribute("style")).toBeNull();
  });

  test("a confirmation open when the work item changes is dropped, and nothing is sent", async () => {
    mockDialogServices();
    stageParkedNode(
      human([{ name: "OnSuccess" }, { name: "OnFailure" }, { name: "Clean up", confirm: true }]),
    );
    const answer = vi
      .spyOn(authServices.workItemService, "humanFeedbackEdge")
      .mockResolvedValue(undefined);
    const item = makeParkedWorkItem({ humanFeedbackActions: "OnSuccess,Clean up,OnFailure" });
    const { rerender } = await renderDialog(item);

    fireEvent.click(within(pane()).getByRole("button", { name: "Clean up" }));
    expect(within(pane()).getByRole("dialog", { name: "Confirm Clean up" })).toBeTruthy();

    rerender(dialogFor({ ...item }));
    await settle();

    expect(within(pane()).queryByRole("dialog")).toBeNull();
    expectButtons(["Approve", "Clean up", "Reject"]);
    expect(answer).not.toHaveBeenCalled();
  });

  test("Merge asks for confirmation and merges, whatever the outputs show", async () => {
    mockDialogServices();
    stageParkedNode(pr(STORED_PR_OUTPUTS.map((output) => ({ ...output, visible: false }))));
    const merge = vi.spyOn(authServices.workItemService, "mergePr").mockResolvedValue({
      branchDeleted: true,
      warning: null,
    });
    await renderDialog(
      makeParkedWorkItem({ humanFeedbackReason: PR_REASON, humanFeedbackActions: PR_ACTIONS }),
    );

    fireEvent.click(within(pane()).getByRole("button", { name: "Merge" }));
    const confirm = within(pane()).getByRole("dialog", { name: "Confirm merge" });
    await act(async () => {
      fireEvent.click(within(confirm).getByRole("button", { name: "Confirm Merge" }));
    });

    await waitFor(() => expect(merge).toHaveBeenCalledWith("wi-1", true));
  });

  test("a refused Merge shows the error and offers the suggested edge instead of firing it", async () => {
    mockDialogServices();
    stageParkedNode(pr(STORED_PR_OUTPUTS));
    vi.spyOn(authServices.workItemService, "mergePr").mockRejectedValue({
      status: 400,
      message: "A reviewer requested changes, so the pull request cannot be merged yet.",
      details: { suggestedEdge: "on_rejected" },
    });
    const edge = vi.spyOn(authServices.workItemService, "humanFeedbackEdge").mockResolvedValue();
    await renderDialog(
      makeParkedWorkItem({ humanFeedbackReason: PR_REASON, humanFeedbackActions: PR_ACTIONS }),
    );

    fireEvent.click(within(pane()).getByRole("button", { name: "Merge" }));
    const confirm = within(pane()).getByRole("dialog", { name: "Confirm merge" });
    await act(async () => {
      fireEvent.click(within(confirm).getByRole("button", { name: "Confirm Merge" }));
    });

    await waitFor(() => expect(pane().textContent).toMatch(/reviewer requested changes/));
    expect(edge).not.toHaveBeenCalled();
    await act(async () => {
      fireEvent.click(within(pane()).getByRole("button", { name: "Continue along on_rejected" }));
    });
    await waitFor(() => expect(edge).toHaveBeenCalled());
    expect(edge.mock.calls[0][2]).toBe("on_rejected");
  });
});

describe("the feedback pane never guesses the parked node's outputs", () => {
  test("no output button is offered until the node's outputs are known", async () => {
    mockDialogServices();
    const staged = stageParkedNode(human([{ name: "OnSuccess" }, { name: "OnFailure" }]));
    const read = deferred<LoopRun>();
    staged.getRun.mockReturnValue(read.promise);

    await renderDialog(makeParkedWorkItem());

    expectButtons([]);
    expect(pane().textContent).not.toMatch(LOAD_ERROR);

    read.resolve(parkedRun("n-parked"));
    await settle();

    expectButtons(["Approve", "Reject"]);
  });

  test("Merge is there while a PR node's outputs are still being read", async () => {
    mockDialogServices();
    const staged = stageParkedNode(pr());
    staged.getRun.mockReturnValue(new Promise<LoopRun>(() => {}));

    await renderDialog(
      makeParkedWorkItem({ humanFeedbackReason: PR_REASON, humanFeedbackActions: PR_ACTIONS }),
    );

    expectButtons(["Merge"]);
  });

  const UNKNOWN_CASES: Array<{
    name: string;
    item?: Partial<WorkItem>;
    break: (staged: ReturnType<typeof stageParkedNode>) => void;
  }> = [
    {
      name: "the run cannot be read",
      break: (staged) => staged.getRun.mockRejectedValue({ status: 404, message: "no run" }),
    },
    {
      name: "the pinned version graph cannot be read",
      break: (staged) =>
        staged.getVersionGraph.mockRejectedValue({ status: 404, message: "Version 1 not found" }),
    },
    {
      name: "the fixed outputs cannot be read",
      break: (staged) =>
        staged.getNodeOutputs.mockRejectedValue({ status: 500, message: "unavailable" }),
    },
    {
      name: "the run's current node is not in the graph",
      break: (staged) => staged.getRun.mockResolvedValue(parkedRun("n-gone")),
    },
    {
      name: "the run names no current node",
      break: (staged) => staged.getRun.mockResolvedValue(parkedRun(null)),
    },
  ];

  test.each(UNKNOWN_CASES)(
    "when $name, no output button is offered and the pane says so",
    async ({ item, break: breakRead }) => {
      mockDialogServices();
      breakRead(stageParkedNode(human([{ name: "OnSuccess" }, { name: "OnFailure" }])));

      await renderDialog(
        makeParkedWorkItem({ humanFeedbackActions: "OnSuccess,Needs work,OnFailure", ...item }),
      );

      expectButtons([]);
      expect(pane().textContent).toMatch(LOAD_ERROR);
    },
  );

  test("Merge is still there when a PR node's outputs cannot be read", async () => {
    mockDialogServices();
    stageParkedNode(pr()).getVersionGraph.mockRejectedValue({ status: 500, message: "down" });

    await renderDialog(
      makeParkedWorkItem({ humanFeedbackReason: PR_REASON, humanFeedbackActions: PR_ACTIONS }),
    );

    expectButtons(["Merge"]);
    expect(pane().textContent).toMatch(LOAD_ERROR);
  });
});

describe("a work item's actions are filtered only with the node read for that same state", () => {
  const NODE_A = graphNode({
    id: "n-a",
    type: NodeType.Human,
    config: { outputs: [{ name: "OnSuccess" }, { name: "OnFailure" }] },
  });
  const NODE_B = graphNode({ id: "n-b", type: NodeType.PR, config: {} });
  const RESERVED_BUTTONS = ["on_merged", "on_ci_failed"];

  const onHumanNode = () => makeParkedWorkItem({ humanFeedbackActions: "OnSuccess,OnFailure" });
  const onPrNode = () =>
    makeParkedWorkItem({ humanFeedbackReason: PR_REASON, humanFeedbackActions: PR_ACTIONS });

  /** Both nodes are in the pinned graph; each run read is answered by hand. */
  function stageTwoNodes() {
    const reads: Array<ReturnType<typeof deferred<LoopRun>>> = [];
    const getRun = vi.spyOn(authServices.loopRunService, "getById").mockImplementation(() => {
      const read = deferred<LoopRun>();
      reads.push(read);
      return read.promise;
    });
    const getVersionGraph = vi
      .spyOn(authServices.loopTemplateService, "getVersionGraph")
      .mockResolvedValue({ nodes: [NODE_A, NODE_B], edges: [] });
    const getNodeOutputs = vi
      .spyOn(authServices.loopTemplateService, "getNodeOutputs")
      .mockResolvedValue(FIXED_NODE_OUTPUTS);
    /** Answers every run read asked for so far and not answered yet. */
    const answer = async (from: number, nodeId: string) => {
      for (const read of reads.slice(from)) read.resolve(parkedRun(nodeId));
      await settle();
    };
    return { reads, answer, getRun, getVersionGraph, getNodeOutputs };
  }

  /** Every button the pane has ever shown, by name, including ones since removed. */
  function watchButtons() {
    const seen = new Set<string>();
    const record = () => buttons().forEach((name) => seen.add(name));
    const collect = (records: MutationRecord[]) => {
      for (const mutation of records) {
        for (const added of mutation.addedNodes) {
          if (!(added instanceof HTMLElement)) continue;
          const found = added.matches("button") ? [added] : [...added.querySelectorAll("button")];
          for (const button of found) seen.add(button.textContent ?? "");
        }
      }
    };
    const observer = new MutationObserver(collect);
    observer.observe(document.body, { childList: true, subtree: true });
    return () => {
      collect(observer.takeRecords());
      observer.disconnect();
      record();
      return seen;
    };
  }

  test("an item re-parked on another node offers nothing until that node has been read", async () => {
    mockDialogServices();
    const staged = stageTwoNodes();
    const { rerender } = await renderDialog(onHumanNode());
    await staged.answer(0, "n-a");
    expectButtons(["Approve", "Reject"]);

    const everShown = watchButtons();
    const asked = staged.reads.length;
    rerender(dialogFor(onPrNode()));
    await settle();

    expect(staged.reads.length).toBeGreaterThan(asked);
    expectButtons(["Merge"]);

    await staged.answer(asked, "n-b");

    expectButtons(["Approve", "Merge", "Reject"]);
    const shown = everShown();
    for (const name of RESERVED_BUTTONS) expect(shown.has(name), name).toBe(false);
  });

  test("the same item fetched again keeps offering what was read, and reads its run again once", async () => {
    mockDialogServices();
    const staged = stageTwoNodes();
    const { rerender } = await renderDialog(onHumanNode());
    await staged.answer(0, "n-a");
    expectButtons(["Approve", "Reject"]);

    const asked = staged.reads.length;
    rerender(dialogFor(onHumanNode()));
    await settle();

    expect(staged.reads.length).toBeGreaterThan(asked);
    expectButtons(["Approve", "Reject"]);

    await staged.answer(asked, "n-a");

    expectButtons(["Approve", "Reject"]);
    expect(staged.getVersionGraph).toHaveBeenCalledTimes(1);
    expect(staged.getNodeOutputs).toHaveBeenCalledTimes(1);
  });

  test("a run read answered late for an earlier state of the item changes nothing", async () => {
    const { emit } = mockDialogServices();
    const staged = stageTwoNodes();
    const { rerender } = await renderDialog(onHumanNode());
    const forHumanNode = staged.reads.length;
    expect(forHumanNode).toBeGreaterThan(0);

    // The run moving on to the PR node is announced as well as read.
    rerender(dialogFor(onPrNode()));
    await act(async () => {
      emit("NodeStateChanged", { runId: "run-1" });
    });
    await settle();
    for (const read of staged.reads.slice(forHumanNode)) read.resolve(parkedRun("n-b"));
    await settle();
    expectButtons(["Approve", "Merge", "Reject"]);

    const everShown = watchButtons();
    for (const read of staged.reads.slice(0, forHumanNode)) read.resolve(parkedRun("n-a"));
    await settle();

    expectButtons(["Approve", "Merge", "Reject"]);
    const shown = everShown();
    for (const name of RESERVED_BUTTONS) expect(shown.has(name), name).toBe(false);
  });

  test("the queued-writes refresh of the run, naming another node, changes nothing", async () => {
    const { emit } = mockDialogServices();
    const staged = stageTwoNodes();
    await renderDialog(onPrNode());
    await staged.answer(0, "n-b");
    expectButtons(["Approve", "Merge", "Reject"]);

    const everShown = watchButtons();
    const asked = staged.reads.length;
    await act(async () => {
      emit("PrQueueChanged", { runId: "run-1" });
    });
    expect(staged.reads.length).toBeGreaterThan(asked);
    await staged.answer(asked, "n-a");

    expectButtons(["Approve", "Merge", "Reject"]);
    const shown = everShown();
    for (const name of RESERVED_BUTTONS) expect(shown.has(name), name).toBe(false);
  });

  test("a failed refresh of the run leaves the buttons and raises nothing", async () => {
    const { emit } = mockDialogServices();
    const staged = stageTwoNodes();
    await renderDialog(onPrNode());
    await staged.answer(0, "n-b");

    const asked = staged.reads.length;
    await act(async () => {
      emit("PrQueueChanged", { runId: "run-1" });
    });
    for (const read of staged.reads.slice(asked)) read.reject({ status: 503, message: "down" });
    await settle();

    expectButtons(["Approve", "Merge", "Reject"]);
    expect(pane().textContent).not.toMatch(LOAD_ERROR);
  });
});

describe("Enter in the feedback box takes the parked node's default output", () => {
  const box = () => pane().querySelector("textarea") as HTMLTextAreaElement;
  const enter = (el: HTMLElement, init: Record<string, unknown> = {}) =>
    fireEvent.keyDown(el, { key: "Enter", code: "Enter", ...init });

  async function type(text: string) {
    await act(async () => {
      fireEvent.change(box(), { target: { value: text } });
    });
  }

  function spyAnswers() {
    return {
      approve: vi
        .spyOn(authServices.workItemService, "humanFeedbackInput")
        .mockResolvedValue(undefined),
      reject: vi
        .spyOn(authServices.workItemService, "humanFeedbackReject")
        .mockResolvedValue(undefined),
      edge: vi
        .spyOn(authServices.workItemService, "humanFeedbackEdge")
        .mockResolvedValue(undefined),
    };
  }

  test("switching the preference in the same tab turns the ⏎ marker and Enter on and off", async () => {
    mockDialogServices();
    stageParkedNode(human([{ name: "OnSuccess", default: true }, { name: "OnFailure" }]));
    const answers = spyAnswers();
    await renderDialog(makeParkedWorkItem({ humanFeedbackActions: "OnSuccess,OnFailure" }));
    await type("Looks good");

    expect(pane().textContent).not.toContain("⏎");
    expect(enter(box())).toBe(true);
    await settle();
    expect(answers.approve).not.toHaveBeenCalled();

    act(() => setSubmitDefaultOnEnter(true));
    expect(pane().textContent).toContain("⏎");

    await act(async () => {
      expect(enter(box())).toBe(false);
    });
    await waitFor(() => expect(answers.approve).toHaveBeenCalledTimes(1));
    expect(answers.approve).toHaveBeenCalledWith("wi-1", "run-1", "Looks good");
    expect(answers.reject).not.toHaveBeenCalled();
    expect(answers.edge).not.toHaveBeenCalled();

    act(() => setSubmitDefaultOnEnter(false));
    expect(pane().textContent).not.toContain("⏎");
  });

  test.each<[string, (staged: ReturnType<typeof stageParkedNode>) => void]>([
    ["still being read", (staged) => staged.getRun.mockReturnValue(new Promise<LoopRun>(() => {}))],
    [
      "could not be read",
      (staged) => staged.getVersionGraph.mockRejectedValue({ status: 500, message: "down" }),
    ],
  ])("while the node's outputs are %s, Enter types a new line", async (_, breakRead) => {
    setSubmitDefaultOnEnter(true);
    mockDialogServices();
    breakRead(
      stageParkedNode(human([{ name: "OnSuccess", default: true }, { name: "OnFailure" }])),
    );
    const answers = spyAnswers();
    await renderDialog(makeParkedWorkItem({ humanFeedbackActions: "OnSuccess,OnFailure" }));
    await type("Looks good");

    expect(enter(box())).toBe(true);
    await settle();

    expect(pane().textContent).not.toContain("⏎");
    for (const answer of Object.values(answers)) expect(answer).not.toHaveBeenCalled();
  });

  test.each([
    ["an empty box", ""],
    ["a box with text", "Some notes"],
  ])(
    "with %s, Escape on the confirm dialog cancels only that dialog, and Enter twice then sends the answer once",
    async (_, text) => {
      setSubmitDefaultOnEnter(true);
      mockDialogServices();
      stageParkedNode(
        human([
          { name: "OnSuccess" },
          { name: "OnFailure" },
          { name: "Clean up", confirm: true, default: true },
        ]),
      );
      const answers = spyAnswers();
      const onClose = vi.fn();
      render(
        <MemoryRouter>
          <WorkItemModalV2
            workItem={makeParkedWorkItem({ humanFeedbackActions: "OnSuccess,Clean up,OnFailure" })}
            onClose={onClose}
            onSave={vi.fn()}
          />
        </MemoryRouter>,
        { wrapper: WorkItemHubProvider },
      );
      await settle();
      if (text) await type(text);

      expect(enter(box())).toBe(false);
      const dialog = within(pane()).getByRole("dialog", { name: "Confirm Clean up" });
      const confirm = within(dialog).getByRole("button", { name: "Clean up" });
      expect(document.activeElement).toBe(confirm);

      fireEvent.keyDown(confirm, { key: "Escape", code: "Escape" });
      await settle();

      expect(within(pane()).queryByRole("dialog")).toBeNull();
      expect(document.body.textContent).not.toContain("Discard unsaved changes?");
      expect(onClose).not.toHaveBeenCalled();
      expect(document.activeElement).toBe(box());
      for (const answer of Object.values(answers)) expect(answer).not.toHaveBeenCalled();

      expect(enter(box())).toBe(false);
      const again = within(
        within(pane()).getByRole("dialog", { name: "Confirm Clean up" }),
      ).getByRole("button", { name: "Clean up" });
      expect(document.activeElement).toBe(again);
      await act(async () => {
        enter(again);
      });

      await waitFor(() => expect(answers.edge).toHaveBeenCalledTimes(1));
      expect(answers.edge).toHaveBeenCalledWith("wi-1", "run-1", "Clean up", text);
      expect(answers.approve).not.toHaveBeenCalled();
      expect(answers.reject).not.toHaveBeenCalled();
      expect(onClose).not.toHaveBeenCalled();
      expect(document.activeElement).toBe(box());
    },
  );
});

describe("the feedback pane shows the check warnings before an approval", () => {
  const WARNINGS = {
    executions: [],
    requests: [],
    currentError: null,
    warnings: [
      { check: "unit", text: "flaky tests: Calc.Rounds (failed 1/5)" },
      { check: "e2e", text: "definition changed in this branch" },
    ],
    definitionWarnings: [],
  };

  test.each([
    ["a Human node", human([{ name: "OnSuccess" }, { name: "OnFailure" }]), {}],
    ["a PR node", pr(), { humanFeedbackReason: PR_REASON, humanFeedbackActions: PR_ACTIONS }],
  ])("at %s", async (_name, node, item) => {
    mockDialogServices();
    stageParkedNode(node);
    const getChecks = vi
      .spyOn(authServices.loopRunService, "getChecks")
      .mockResolvedValue(WARNINGS);

    await renderDialog(makeParkedWorkItem(item));

    expect(getChecks).toHaveBeenCalledWith("run-1");
    const warnings = within(pane()).getByRole("alert", { name: "Check warnings" });
    expect(warnings.textContent).toContain("unit: flaky tests: Calc.Rounds (failed 1/5)");
    expect(warnings.textContent).toContain("e2e: definition changed in this branch");
  });

  test("the unreadable checks are reported, not hidden", async () => {
    mockDialogServices();
    stageParkedNode(human([{ name: "OnSuccess" }, { name: "OnFailure" }]));
    vi.spyOn(authServices.loopRunService, "getChecks").mockRejectedValue({
      status: 500,
      message: "boom",
    });

    await renderDialog(makeParkedWorkItem());

    expect(within(pane()).getByRole("alert", { name: "Check warnings" }).textContent).toContain(
      "boom",
    );
    expectButtons(["Approve", "Reject"]);
  });
});

describe("the ask to open a pull request", () => {
  const ASK_REASON = "PR Awaiting Approval";

  test("is decided on its request card in the thread, not on the feedback banner", async () => {
    mockDialogServices();
    stageParkedNode(pr(STORED_PR_OUTPUTS.map((output) => ({ ...output, visible: false }))));
    vi.spyOn(requestService, "list").mockResolvedValue([
      makeRequest({
        id: "open-pr",
        kind: "openPr",
        payload: {
          runId: "run-1",
          branch: "feature",
          target: "main",
          title: "Add the thing",
          body: "",
        },
      }),
    ]);
    await renderDialog(
      makeParkedWorkItem({
        humanFeedbackReason: ASK_REASON,
        humanFeedbackActions: "OnSuccess,OnFailure",
      }),
    );

    const card = await screen.findByTestId("request-card");
    expect(within(card).getByText("Open the pull request")).toBeTruthy();
    expect(within(card).getByText("Add the thing")).toBeTruthy();
    expect(within(card).getByRole("button", { name: "Approve" })).toBeTruthy();
    expect(within(card).getByRole("button", { name: "Reject" })).toBeTruthy();
    expect(pane()).toBeNull();
  });
});

describe("the ask to merge a pull request", () => {
  test("is decided with Approve and Reject on its request card in the thread", async () => {
    mockDialogServices();
    stageParkedNode(pr(STORED_PR_OUTPUTS.map((output) => ({ ...output, visible: false }))));
    vi.spyOn(requestService, "list").mockResolvedValue([
      makeRequest({
        id: "merge-1",
        kind: "merge",
        payload: { prUrl: "https://forge.test/o/r/pull/3", headSha: "abcdef0123456789" },
      }),
    ]);
    await renderDialog(makeParkedWorkItem({ humanFeedbackReason: "Merge Awaiting Approval" }));

    const card = await screen.findByTestId("request-card");
    expect(card.getAttribute("data-request-kind")).toBe("merge");
    expect(within(card).getByRole("button", { name: "Approve" })).toBeTruthy();
    expect(within(card).getByRole("button", { name: "Reject" })).toBeTruthy();
  });
});
