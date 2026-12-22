import { useState } from "react";
import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, fireEvent, cleanup, act, within, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import WorkItemModalV2 from "./WorkItemModalV2";
import { feedbackFor } from "./panels";
import {
  WorkItem,
  WorkItemStatus,
  LoopRun,
  LoopRunStatus,
  LoopRunNodeStatus,
  LoopRunNode,
  NodeType,
  TurnVariableChange,
  RemotePrSnapshot,
  type Repository,
} from "../../types";
import * as signalRHook from "../../hooks/useSignalR";
import * as authServices from "../../services/auth";
import { requestService } from "../../services/requests";
import { makeRequest, requestOfEdit } from "../../test-support.requests";
import { stageParkedNode, parkedRun } from "../../test-support.parkedNode";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";
import {
  deferred,
  fakeHub,
  flushPromises,
  makeEditProposal,
  routeEveryHub,
  stubRunChecks,
} from "../../test-support";

beforeEach(stubRunChecks);

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  localStorage.clear();
});

function makeWorkItem(overrides: Partial<WorkItem> = {}): WorkItem {
  return {
    id: "wi-1",
    title: "Test Work Item",
    description: "",
    status: WorkItemStatus.Running,
    priority: 0,
    tags: [],
    loopTemplateId: "tmpl-1",
    loopTemplateVersion: "v1",
    repositoryId: "repo-1",
    prUrl: null,
    pullRequestBranch: null,
    humanFeedbackReason: null,
    humanFeedbackActions: null,
    createdAt: "2026-09-24T09:00:00Z",
    startedAt: null,
    completedAt: null,
    currentLoopRunId: "run-1",
    latestLoopRunId: "run-1",
    dependencyIds: [],
    dependentIds: [],
    ...overrides,
  };
}

function execution(id: string, label: string, startedAt: string, completedAt: string): LoopRunNode {
  return {
    id,
    nodeId: `tpl-${label}`,
    nodeLabel: label,
    status: LoopRunNodeStatus.Succeeded,
    effectiveInput: null,
    output: null,
    error: null,
    startedAt,
    completedAt,
    executionCount: 1,
  };
}

function makeRun(overrides: Partial<LoopRun> = {}): LoopRun {
  return {
    id: "run-1",
    workItemId: "wi-1",
    loopTemplateId: "tmpl-1",
    templateVersion: 1,
    status: LoopRunStatus.WaitingHuman,
    currentNodeId: null,
    isPaused: false,
    nodeExecutionCount: 0,
    startedAt: "2026-09-24T09:00:00Z",
    completedAt: null,
    nodes: [],
    ...overrides,
  };
}

function snapshot(overrides: Partial<RemotePrSnapshot> = {}): RemotePrSnapshot {
  return {
    title: "Debounce the search box",
    body: null,
    state: "open",
    merged: false,
    mergeable: true,
    mergeableState: "clean",
    ci: "Passed",
    approved: false,
    changesRequested: true,
    conversation: [
      {
        kind: "review_comment",
        author: "tony",
        body: "250 ms feels sluggish.",
        createdAt: "2026-09-24T10:00:00Z",
        state: null,
      },
    ],
    fetchedAt: "2026-09-24T10:01:00Z",
    ...overrides,
  };
}

type Conversation = Awaited<ReturnType<typeof authServices.loopRunService.getConversation>>;
type Message = Conversation["messages"][number];

function msg(
  id: number,
  runId: string,
  role: "ai" | "human" | "system",
  text: string,
  overrides: Partial<Message> = {},
): Message {
  return {
    id,
    runId,
    runNodeId: null,
    role,
    name: role === "ai" ? "Coder" : role === "human" ? "Human" : "Run started",
    text,
    timestamp: `2026-09-24T09:${String(id).padStart(2, "0")}:00Z`,
    ...overrides,
  } as Message;
}

function conversation(
  runId: string,
  messages: Message[],
  lastEventId?: number | null,
): Conversation {
  return {
    runId,
    messages,
    lastEventId:
      lastEventId === undefined ? (messages[messages.length - 1]?.id ?? null) : lastEventId,
  } as Conversation;
}

/** The one hub every connection is, and the runs it has been asked to join. */
function mockHub() {
  const hub = fakeHub();
  routeEveryHub(signalRHook, hub);
  const subscribedTo = () =>
    hub.invoke.mock.calls.filter(([method]) => method === "SubscribeToRun").map(([, id]) => id);
  return { ...hub, subscribedTo };
}

function eventLogged(runId: string, id: number, eventType = "NodeStarted") {
  return { runId, id, eventType, nodeId: null, runNodeId: null, timestamp: "2026-09-24T10:00:00Z" };
}

/** Every run read answers from `runs` by id; the conversation of each run is empty unless staged. */
function stageRuns(runs: LoopRun[]) {
  vi.spyOn(authServices.workItemService, "getRuns").mockResolvedValue(runs);
  const getById = vi
    .spyOn(authServices.loopRunService, "getById")
    .mockImplementation((id: string) => {
      const run = runs.find((r) => r.id === id);
      return run ? Promise.resolve(run) : Promise.reject({ status: 404, message: "not found" });
    });
  const getConversation = vi
    .spyOn(authServices.loopRunService, "getConversation")
    .mockImplementation((runId: string) => Promise.resolve(conversation(runId, [], null)));
  return { getById, getConversation };
}

const conversationReadsOf = (spy: { mock: { calls: unknown[][] } }, runId: string): unknown[][] =>
  spy.mock.calls.filter(([id]) => id === runId);

function mockServices(
  run: LoopRun,
  turnVariables: TurnVariableChange[] = [],
  messages: Message[] = [],
) {
  // A hub the test staged with mockHub stays the one the dialog connects to.
  if (!vi.isMockFunction(signalRHook.useSignalR))
    vi.spyOn(signalRHook, "useSignalR").mockReturnValue({
      on: vi.fn(),
      off: vi.fn(),
      invoke: vi.fn(),
      connectionState: "connected",
    } as unknown as ReturnType<typeof signalRHook.useSignalR>);
  vi.spyOn(authServices.repositoryService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.loopTemplateService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.aiProviderService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getRuns").mockResolvedValue([run]);
  vi.spyOn(authServices.workItemService, "getDependencies").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.loopRunService, "getById").mockResolvedValue(run);
  vi.spyOn(authServices.workItemService, "getTurnVariables").mockResolvedValue(turnVariables);
  vi.spyOn(authServices.loopRunService, "getEvents").mockResolvedValue({
    entries: [],
    nextCursor: 0,
  } as unknown as Awaited<ReturnType<typeof authServices.loopRunService.getEvents>>);
  vi.spyOn(authServices.loopRunService, "getConversation").mockImplementation((runId: string) =>
    Promise.resolve(conversation(runId, runId === run.id ? messages : [], null)),
  );
}

function dialog(workItem: WorkItem) {
  return (
    <MemoryRouter>
      <WorkItemModalV2 workItem={workItem} onClose={vi.fn()} onSave={vi.fn()} />
    </MemoryRouter>
  );
}

let rerenderDialog: (workItem: WorkItem) => Promise<void> = async () => {};

async function openActionTab(workItem: WorkItem) {
  await act(async () => {
    const view = render(dialog(workItem), { wrapper: WorkItemHubProvider });
    rerenderDialog = async (next: WorkItem) => {
      await act(async () => {
        view.rerender(dialog(next));
      });
    };
    await Promise.resolve();
  });
  await act(async () => {
    fireEvent.click(screen.getByRole("tab", { name: /Action/ }));
    await Promise.resolve();
  });
  await flushPromises();
  return document.getElementById("wiv2-panel-action") as HTMLElement;
}

/** The thread's entry holding `text`: the outermost element around it that holds no other entry's text. */
function entryOf(panel: HTMLElement, text: string, others: string[]): HTMLElement {
  let el = within(panel).getByText(text) as HTMLElement;
  while (
    el.parentElement &&
    el.parentElement !== panel &&
    !others.some((o) => el.parentElement!.textContent?.includes(o))
  )
    el = el.parentElement;
  return el;
}

const enabledButtons = (panel: HTMLElement, name: RegExp) =>
  within(panel)
    .queryAllByRole("button", { name })
    .filter((b) => !(b as HTMLButtonElement).disabled);

const row = (el: HTMLElement) => el.closest(".wiv2-bubble-row") as HTMLElement;

describe("the Action tab thread", () => {
  test("is the latest run's conversation in event order: AI turns on the AI side, replies on the human side, run events as compact rows, each with its time", async () => {
    const run = makeRun({ id: "run-B", status: LoopRunStatus.Completed });
    mockServices(
      run,
      [],
      [
        msg(3, "run-B", "system", "Run started from loop t", { name: "Run started" }),
        msg(5, "run-B", "ai", "first turn"),
        msg(8, "run-B", "human", "my reply"),
        msg(12, "run-B", "ai", "second turn"),
      ],
    );
    const getConversation = vi.mocked(authServices.loopRunService.getConversation);
    const panel = await openActionTab(
      makeWorkItem({
        status: WorkItemStatus.Done,
        currentLoopRunId: null,
        latestLoopRunId: "run-B",
      }),
    );

    expect(getConversation).toHaveBeenCalled();
    expect(getConversation.mock.calls.every(([id]) => id === "run-B")).toBe(true);
    const texts = ["Run started from loop t", "first turn", "my reply", "second turn"];
    const entries = texts.map((t) =>
      entryOf(
        panel,
        t,
        texts.filter((o) => o !== t),
      ),
    );
    for (let i = 1; i < entries.length; i++)
      expect(
        entries[i - 1].compareDocumentPosition(entries[i]) & Node.DOCUMENT_POSITION_FOLLOWING,
      ).toBeTruthy();

    const [system, first, reply, second] = entries;
    expect(
      row(within(first).getByText("first turn")).classList.contains("wiv2-bubble-row-ai"),
    ).toBe(true);
    expect(
      row(within(reply).getByText("my reply")).classList.contains("wiv2-bubble-row-human"),
    ).toBe(true);
    expect(
      row(within(second).getByText("second turn")).classList.contains("wiv2-bubble-row-ai"),
    ).toBe(true);
    // An AI turn is labelled with its author; a human reply carries only its time.
    expect(within(first).getByText("Coder")).toBeTruthy();
    expect(within(reply).queryByText("You")).toBeNull();

    // A run event is neither an AI nor a human bubble, and names what happened.
    expect(
      within(system)
        .getByText("Run started from loop t")
        .closest(
          ".wiv2-bubble-row-ai, .wiv2-bubble-row-human, .wiv2-bubble-ai, .wiv2-bubble-human",
        ),
    ).toBeNull();
    expect(within(system).getByText("Run started")).toBeTruthy();

    const stamp = (id: number) =>
      new Date(`2026-09-24T09:${String(id).padStart(2, "0")}:00Z`).toLocaleString();
    const timeOf = (entry: HTMLElement) => entry.querySelector("time");
    expect(timeOf(system)?.title).toBe(stamp(3));
    expect(timeOf(first)?.title).toBe(stamp(5));
    expect(timeOf(reply)?.title).toBe(stamp(8));
    expect(timeOf(second)?.title).toBe(stamp(12));
    for (const entry of [system, first, reply, second])
      expect(timeOf(entry)?.textContent).not.toBe(timeOf(entry)?.title);
  });

  test("the live run is shown in an AI bubble", async () => {
    mockServices(makeRun({ status: LoopRunStatus.Running }));
    const panel = await openActionTab(makeWorkItem());

    const live = within(panel).getByText("Live Output");
    expect(row(live).classList.contains("wiv2-bubble-row-ai")).toBe(true);
  });

  test("the feedback card closes the thread on the human side", async () => {
    stageParkedNode();
    mockServices(parkedRun("n-parked"), [], [msg(4, "run-1", "ai", "done")]);
    const panel = await openActionTab(
      makeWorkItem({
        status: WorkItemStatus.HumanFeedback,
        humanFeedbackReason: "Human Input Needed",
      }),
    );

    const card = row(await within(panel).findByText("Waiting for you"));
    expect(card.classList.contains("wiv2-bubble-row-human")).toBe(true);
    const rows = [...panel.querySelectorAll(".wiv2-bubble-row")];
    expect(rows[rows.length - 1]).toBe(card);
  });
});

describe("a request card in the thread", () => {
  test.each([
    ["wi-2", true],
    ["wi-1", false],
  ])("for item %s: names the item is %s", async (workItemId, named) => {
    mockServices(makeRun(), [], []);
    const edit = makeRequest({ workItemId, workItemTitle: "Fix the sidebar" });
    vi.spyOn(requestService, "list").mockImplementation(async (filter) =>
      filter.requestedByWorkItemId ? [edit] : [],
    );
    const panel = await openActionTab(makeWorkItem());
    await waitFor(() => expect(within(panel).getByText("A sharper title")).toBeTruthy());

    expect(within(panel).queryByText(`#${workItemId} Fix the sidebar`) !== null).toBe(named);
  });
});

describe("the run the thread shows", () => {
  test("a new run replaces the old run's messages at once, and nothing the old run sends late reaches it", async () => {
    const hub = mockHub();
    const runA = makeRun({ id: "run-A", status: LoopRunStatus.Running });
    const runB = makeRun({ id: "run-B", status: LoopRunStatus.Running });
    mockServices(runA);
    const { getById, getConversation } = stageRuns([runA, runB]);
    const runARead = deferred<LoopRun>();
    const laterOfA = deferred<Conversation>();
    const firstOfB = deferred<Conversation>();
    getById.mockImplementation((id: string) =>
      id === "run-A" ? runARead.promise : Promise.resolve(runB),
    );
    getConversation.mockImplementation((runId: string, after?: number) => {
      if (runId === "run-A")
        return after
          ? laterOfA.promise
          : Promise.resolve(conversation("run-A", [msg(2, "run-A", "ai", "A's turn")]));
      return firstOfB.promise;
    });
    const running = (runId: string) =>
      makeWorkItem({ currentLoopRunId: runId, latestLoopRunId: runId });

    const panel = await openActionTab(running("run-A"));
    await waitFor(() => expect(within(panel).getByText("A's turn")).toBeTruthy());

    // A's next event is being read when B starts.
    await hub.emit("EventLogged", eventLogged("run-A", 3));
    await flushPromises();
    expect(getConversation).toHaveBeenCalledWith("run-A", 2);

    await rerenderDialog(running("run-B"));
    expect(within(panel).queryByText("A's turn")).toBeNull();

    // What A answers after the switch changes nothing: neither its messages nor
    // its run detail (halted, which would offer a Resume) are B's.
    await act(async () => {
      laterOfA.resolve(conversation("run-A", [msg(3, "run-A", "human", "A's late reply")]));
      runARead.resolve(
        makeRun({ id: "run-A", status: LoopRunStatus.WaitingHuman, isHalted: true }),
      );
    });
    await flushPromises();
    expect(within(panel).queryByText("A's late reply")).toBeNull();
    expect(within(panel).queryByText("A's turn")).toBeNull();
    expect(enabledButtons(panel, /Resume/)).toEqual([]);

    const readsOfA = conversationReadsOf(getConversation, "run-A").length;
    await hub.emit("EventLogged", eventLogged("run-A", 9));
    await flushPromises();
    expect(conversationReadsOf(getConversation, "run-A")).toHaveLength(readsOfA);

    await act(async () => {
      firstOfB.resolve(conversation("run-B", [msg(4, "run-B", "ai", "B's turn")]));
    });
    await waitFor(() => expect(within(panel).getByText("B's turn")).toBeTruthy());
    expect(within(panel).queryByText("A's turn")).toBeNull();
    expect(within(panel).queryByText("A's late reply")).toBeNull();
  });

  test("a finished run's messages are still there when the dialog is opened again", async () => {
    mockHub();
    const run = makeRun({
      id: "run-B",
      status: LoopRunStatus.Completed,
      completedAt: "2026-09-24T11:00:00Z",
    });
    mockServices(run);
    stageRuns([makeRun({ id: "run-A", status: LoopRunStatus.Failed }), run]);
    vi.mocked(authServices.loopRunService.getConversation).mockImplementation((runId: string) =>
      Promise.resolve(
        conversation(runId, runId === "run-B" ? [msg(6, "run-B", "ai", "All done.")] : []),
      ),
    );
    const done = makeWorkItem({
      status: WorkItemStatus.Done,
      currentLoopRunId: null,
      latestLoopRunId: "run-B",
    });

    let panel = await openActionTab(done);
    await waitFor(() => expect(within(panel).getByText("All done.")).toBeTruthy());

    cleanup();
    panel = await openActionTab({ ...done });
    await waitFor(() => expect(within(panel).getByText("All done.")).toBeTruthy());
  });

  test("an event after the last one read fetches only what follows it, and repeats never duplicate a message", async () => {
    const hub = mockHub();
    const run = makeRun({ id: "run-B", status: LoopRunStatus.Completed });
    mockServices(run);
    const { getConversation } = stageRuns([run]);
    // The newest event the run has logged so far; a read covers up to it.
    let logged = 6;
    getConversation.mockImplementation((runId: string, after?: number) => {
      if (!after)
        return Promise.resolve(
          conversation(runId, [msg(1, runId, "ai", "one"), msg(3, runId, "human", "three")], 4),
        );
      if (after === 4)
        return Promise.resolve(
          conversation(runId, [msg(3, runId, "human", "three"), msg(6, runId, "ai", "six")], 6),
        );
      return Promise.resolve(conversation(runId, [], Math.max(after, logged)));
    });
    const panel = await openActionTab(
      makeWorkItem({
        status: WorkItemStatus.Done,
        currentLoopRunId: null,
        latestLoopRunId: "run-B",
      }),
    );
    await waitFor(() => expect(within(panel).getByText("three")).toBeTruthy());

    await hub.emit("EventLogged", eventLogged("run-B", 5));
    await waitFor(() => expect(within(panel).getByText("six")).toBeTruthy());
    expect(getConversation).toHaveBeenCalledWith("run-B", 4);

    // The same event again, and one already covered by the read.
    await hub.emit("EventLogged", eventLogged("run-B", 5));
    await hub.emit("EventLogged", eventLogged("run-B", 6));
    await flushPromises();

    const texts = ["one", "three", "six"];
    for (const t of texts) expect(within(panel).getAllByText(t)).toHaveLength(1);
    const entries = texts.map((t) => within(panel).getByText(t));
    expect(
      entries[0].compareDocumentPosition(entries[1]) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();
    expect(
      entries[1].compareDocumentPosition(entries[2]) & Node.DOCUMENT_POSITION_FOLLOWING,
    ).toBeTruthy();

    // An event that adds no message is read once, not over and over.
    const before = getConversation.mock.calls.length;
    logged = 7;
    await hub.emit("EventLogged", eventLogged("run-B", 7));
    await flushPromises();
    await flushPromises();
    const after = getConversation.mock.calls.length;
    expect(after - before).toBeGreaterThanOrEqual(1);
    expect(after - before).toBeLessThanOrEqual(2);
    await flushPromises();
    expect(getConversation.mock.calls.length).toBe(after);
  });

  test.each([
    ["a finished item's completed run", WorkItemStatus.Done, LoopRunStatus.Completed],
    [
      "an item waiting on a person after its run failed",
      WorkItemStatus.HumanFeedback,
      LoopRunStatus.Failed,
    ],
  ])(
    "follows %s live, and reads it again when the connection comes back",
    async (_label, itemStatus, runStatus) => {
      const hub = mockHub();
      const run = makeRun({ id: "run-B", status: runStatus });
      mockServices(run);
      const { getConversation } = stageRuns([run]);
      await openActionTab(
        makeWorkItem({ status: itemStatus, currentLoopRunId: null, latestLoopRunId: "run-B" }),
      );

      expect(hub.subscribedTo()).toContain("run-B");
      const subscriptions = hub.subscribedTo().filter((id) => id === "run-B").length;
      const reads = conversationReadsOf(getConversation, "run-B").length;
      expect(reads).toBeGreaterThan(0);

      await hub.changeState("reconnecting");
      await hub.changeState("connected");
      await flushPromises();

      expect(hub.subscribedTo().filter((id) => id === "run-B").length).toBeGreaterThan(
        subscriptions,
      );
      expect(conversationReadsOf(getConversation, "run-B").length).toBeGreaterThan(reads);
    },
  );

  test("cards a different run asked for sit where they were asked, by time, not after the shown run's own", async () => {
    const run = makeRun({ id: "run-B", status: LoopRunStatus.Failed });
    mockServices(
      run,
      [],
      [
        msg(4, "run-B", "ai", "B's turn", { runNodeId: "exec-B1" }),
        msg(5, "run-B", "ai", "B's later turn", { runNodeId: "exec-B2" }),
      ],
    );
    const card = (title: string, runId: string, runNodeId: string, createdAt: string) =>
      makeEditProposal({
        id: `p-${title}`,
        proposed: { title },
        createdByLoopRunId: runId,
        createdByRunNodeId: runNodeId,
        createdAt,
      });
    vi.spyOn(requestService, "list").mockImplementation(async (filter) =>
      filter.requestedByWorkItemId
        ? [
            card("From run A", "run-A", "exec-A1", "2026-09-24T09:04:30Z"),
            card("From run B", "run-B", "exec-B1", "2026-09-24T10:00:00Z"),
          ].map(requestOfEdit)
        : [],
    );
    const panel = await openActionTab(
      makeWorkItem({
        status: WorkItemStatus.HumanFeedback,
        currentLoopRunId: "run-B",
        latestLoopRunId: "run-B",
        prUrl: "https://git.example/pr/1",
      }),
    );
    await waitFor(() => expect(within(panel).getByText("From run A")).toBeTruthy());
    await waitFor(() => expect(within(panel).getByText("B's turn")).toBeTruthy());

    const order = [
      within(panel).getByText("B's turn"),
      within(panel).getByText("From run A"),
      within(panel).getByText("From run B"),
      within(panel).getByText("B's later turn"),
      within(panel).getByRole("button", { name: /PR details/ }),
    ];
    for (let i = 1; i < order.length; i++)
      expect(
        order[i - 1].compareDocumentPosition(order[i]) & Node.DOCUMENT_POSITION_FOLLOWING,
      ).toBeTruthy();
  });

  test("a Control a run request from a chat sits above the turns that came after it, not at the bottom", async () => {
    const run = makeRun({ id: "run-B", status: LoopRunStatus.Failed });
    mockServices(
      run,
      [],
      [msg(4, "run-B", "ai", "Early turn"), msg(6, "run-B", "ai", "Latest turn")],
    );
    const control = makeRequest({
      id: "control-1",
      kind: "controlRun",
      payload: { action: "pause" },
      createdAt: "2026-09-24T09:05:00Z",
      requester: { ...makeRequest().requester, kind: "chat", id: "s1", runNodeId: null },
    });
    vi.spyOn(requestService, "list").mockImplementation(async (filter) =>
      filter.requestedByWorkItemId ? [control] : [],
    );
    const panel = await openActionTab(
      makeWorkItem({
        status: WorkItemStatus.HumanFeedback,
        currentLoopRunId: "run-B",
        latestLoopRunId: "run-B",
      }),
    );
    await waitFor(() => expect(within(panel).getByText("Pause the run")).toBeTruthy());

    const card = within(panel).getByText("Pause the run");
    const follows = (a: Element, b: Element) =>
      a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING;
    expect(follows(within(panel).getByText("Early turn"), card)).toBeTruthy();
    expect(follows(card, within(panel).getByText("Latest turn"))).toBeTruthy();
  });
});

describe("the shown run's controls", () => {
  const parkedItem = (runId: string) =>
    makeWorkItem({
      status: WorkItemStatus.HumanFeedback,
      humanFeedbackReason: "Human Input Needed",
      currentLoopRunId: runId,
      latestLoopRunId: runId,
    });
  const feedbackIn = (panel: HTMLElement) => panel.querySelector(".wiv2-feedback") as HTMLElement;

  test("a reply goes to the run it was made for, and its draft, wait and error stay with that run", async () => {
    mockHub();
    stageParkedNode();
    mockServices(parkedRun("n-parked"));
    stageRuns([parkedRun("n-parked", { id: "run-A" }), parkedRun("n-parked", { id: "run-B" })]);
    const answerForA = deferred<void>();
    const answer = vi
      .spyOn(authServices.workItemService, "humanFeedbackInput")
      .mockImplementation((_id: string, runId: string) =>
        runId === "run-A"
          ? answerForA.promise
          : Promise.reject({
              status: 500,
              message: "Run run-B could not take the answer.",
            }),
      );

    const panel = await openActionTab(parkedItem("run-A"));
    await within(panel).findByRole("button", { name: "Approve" });
    await act(async () => {
      fireEvent.change(feedbackIn(panel).querySelector("textarea") as HTMLTextAreaElement, {
        target: { value: "for A" },
      });
    });
    await act(async () => {
      fireEvent.click(within(panel).getByRole("button", { name: "Approve" }));
    });
    expect(answer).toHaveBeenCalledWith("wi-1", "run-A", "for A");

    await rerenderDialog(parkedItem("run-B"));
    await waitFor(() => expect(enabledButtons(panel, /^Approve$/)).toHaveLength(1));
    expect((feedbackIn(panel).querySelector("textarea") as HTMLTextAreaElement).value).toBe("");

    await act(async () => {
      answerForA.reject({ status: 409, message: "A was answered elsewhere." });
    });
    await flushPromises();
    expect(panel.textContent).not.toContain("A was answered elsewhere.");
    expect(enabledButtons(panel, /^Approve$/)).toHaveLength(1);

    await act(async () => {
      fireEvent.click(within(panel).getByRole("button", { name: "Approve" }));
    });
    expect(answer).toHaveBeenLastCalledWith("wi-1", "run-B", "");
    await waitFor(() =>
      expect(feedbackIn(panel).textContent).toContain("Run run-B could not take the answer."),
    );

    await rerenderDialog(parkedItem("run-A"));
    await flushPromises();
    expect(panel.textContent).not.toContain("Run run-B could not take the answer.");
  });

  test.each([LoopRunStatus.Completed, LoopRunStatus.Failed, LoopRunStatus.Cancelled])(
    "a %s run offers no reply, halt or resume, whatever the item still says",
    async (status) => {
      mockHub();
      stageParkedNode();
      const run = parkedRun("n-parked", { id: "run-B", status, isHalted: true });
      mockServices(run);
      const { getById } = stageRuns([run]);
      const panel = await openActionTab(parkedItem("run-B"));
      await waitFor(() => expect(getById).toHaveBeenCalledWith("run-B"));
      await flushPromises();

      expect(enabledButtons(panel, /Approve|Reject|Halt|Resume/)).toEqual([]);
    },
  );

  test("halt is offered while the shown run's AI node runs, and halts that run", async () => {
    mockHub();
    const run = makeRun({
      id: "run-B",
      status: LoopRunStatus.Running,
      nodes: [
        {
          ...execution("exec-1", "Coder", "2026-09-24T09:00:00Z", "2026-09-24T09:10:00Z"),
          status: LoopRunNodeStatus.Running,
          completedAt: null,
          nodeType: "AI",
        },
      ],
    });
    mockServices(run);
    stageRuns([makeRun({ id: "run-A", status: LoopRunStatus.Completed }), run]);
    const halt = vi.spyOn(authServices.loopRunService, "halt").mockResolvedValue();
    vi.spyOn(authServices.workItemService, "getById").mockResolvedValue(
      makeWorkItem({ currentLoopRunId: "run-B", latestLoopRunId: "run-B" }),
    );
    const panel = await openActionTab(
      makeWorkItem({ currentLoopRunId: "run-B", latestLoopRunId: "run-B" }),
    );

    const button = await within(panel).findByRole("button", { name: /Halt AI node/ });
    await act(async () => {
      fireEvent.click(button);
    });

    expect(halt).toHaveBeenCalledWith("run-B");
  });
});

describe("why an item waits on a person when no run says so", () => {
  const reason = "Failed to start run: Matched template t has a broken graph";
  const waiting = (overrides: Partial<WorkItem>) =>
    makeWorkItem({
      status: WorkItemStatus.HumanFeedback,
      humanFeedbackReason: null,
      statusReason: reason,
      statusReasonAt: "2026-09-24T10:00:00Z",
      ...overrides,
    });

  test.each([
    ["the item has no run", true, null, null],
    ["the reason is newer than the latest run", true, "run-B", "2026-09-24T09:00:00Z"],
    ["the latest run is newer than the reason", false, "run-B", "2026-09-24T11:00:00Z"],
  ])("when %s, the reason is shown: %s", async (_label, shown, runId, startedAt) => {
    mockHub();
    const run = makeRun({ id: "run-B", status: LoopRunStatus.Failed, startedAt: startedAt ?? "" });
    mockServices(run);
    stageRuns(runId ? [run] : []);
    const panel = await openActionTab(waiting({ currentLoopRunId: null, latestLoopRunId: runId }));
    await flushPromises();

    if (shown) expect(await within(panel).findByText(reason)).toBeTruthy();
    else expect(within(panel).queryByText(reason)).toBeNull();
    expect(enabledButtons(panel, /Approve|Reject/)).toEqual([]);
  });

  test("is not shown until the latest run has been read", async () => {
    mockHub();
    const run = makeRun({
      id: "run-B",
      status: LoopRunStatus.Failed,
      startedAt: "2026-09-24T09:00:00Z",
    });
    mockServices(run);
    const { getById } = stageRuns([run]);
    const read = deferred<LoopRun>();
    getById.mockImplementation(() => read.promise);
    const panel = await openActionTab(
      waiting({ currentLoopRunId: null, latestLoopRunId: "run-B" }),
    );

    expect(within(panel).queryByText(reason)).toBeNull();

    await act(async () => {
      read.resolve(run);
    });
    expect(await within(panel).findByText(reason)).toBeTruthy();
  });

  test.each([
    ["a reason a tick newer than the run's start", "2026-09-24T09:00:00.1234568Z", true],
    ["a reason stamped at the run's start", "2026-09-24T09:00:00.1234567Z", false],
    ["a reason a tick older than the run's start", "2026-09-24T09:00:00.1234566Z", false],
    ["a reason with no time", null, false],
  ])("is compared with the run's start to the tick: %s", (_label, statusReasonAt, shown) => {
    const run = makeRun({ id: "run-B", startedAt: "2026-09-24T09:00:00.1234567Z" });
    const item = waiting({ currentLoopRunId: null, latestLoopRunId: "run-B", statusReasonAt });

    expect(feedbackFor(item, "run-B", run)).toEqual(shown ? { kind: "reason", reason } : null);
  });
});

describe("variables a turn set", () => {
  const run = makeRun({
    nodes: [
      execution("exec-1", "Coder", "2026-09-24T09:00:00Z", "2026-09-24T09:10:00Z"),
      execution("exec-2", "Coder", "2026-09-24T09:20:00Z", "2026-09-24T09:30:00Z"),
    ],
  });
  const writes: TurnVariableChange[] = [
    {
      runId: "run-1",
      runNodeId: "exec-1",
      name: "summary",
      value: "draft",
      change: "created",
      changedLater: true,
    },
    {
      runId: "run-1",
      runNodeId: "exec-1",
      name: "handoff",
      value: "for review",
      change: "created",
      changedLater: false,
    },
    {
      runId: "run-1",
      runNodeId: "exec-2",
      name: "summary",
      value: "final",
      change: "changed",
      changedLater: false,
    },
  ];
  const turns = [
    msg(11, "run-1", "ai", "first turn", { runNodeId: "exec-1" }),
    msg(31, "run-1", "ai", "second turn", { runNodeId: "exec-2" }),
  ];

  test("the thread reads the history in one request for the item, not one per run", async () => {
    mockServices(run, writes, turns);
    vi.spyOn(authServices.workItemService, "getRuns").mockResolvedValue([
      run,
      makeRun({ id: "run-0" }),
      makeRun({ id: "run-older" }),
    ]);
    const getById = vi.spyOn(authServices.loopRunService, "getById").mockResolvedValue(run);
    const history = vi.spyOn(authServices.workItemService, "getTurnVariables");

    const panel = await openActionTab(makeWorkItem());
    await waitFor(() => expect(within(panel).getByText("second turn")).toBeTruthy());

    expect(history).toHaveBeenCalled();
    expect(history.mock.calls.every(([id]) => id === "wi-1")).toBe(true);
    expect(new Set(getById.mock.calls.map(([id]) => id))).toEqual(new Set(["run-1"]));
  });

  test("each variable a turn touched gets its own pill, labelled new or changed", async () => {
    mockServices(run, writes, turns);
    const panel = await openActionTab(makeWorkItem());

    const first = row(await within(panel).findByText("first turn"));
    const second = row(within(panel).getByText("second turn"));
    const pills = (r: HTMLElement) =>
      [...r.querySelectorAll(".wiv2-turn-vars-toggle")].map((p) => p.textContent);
    await waitFor(() => expect(pills(first)).toEqual(["{x}handoffnew▸", "{x}summarynew▸"]));
    expect(pills(second)).toEqual(["{x}summarychanged▸"]);
  });

  test("a pill opens its own variable, showing the value that turn left", async () => {
    mockServices(run, writes, turns);
    const panel = await openActionTab(makeWorkItem());
    const first = row(await within(panel).findByText("first turn"));
    await waitFor(() =>
      expect(within(first).getByRole("button", { name: /summary/ })).toBeTruthy(),
    );

    await act(async () => {
      fireEvent.click(within(first).getByRole("button", { name: /summary/ }));
    });

    expect(within(first).getByText("draft")).toBeTruthy();
    expect(within(first).getByText("changed again later")).toBeTruthy();
    expect(within(first).queryByText("for review")).toBeNull();
  });

  test("an append is labelled added and says the value is only what that turn added", async () => {
    const appended: TurnVariableChange[] = [
      { ...writes[1], name: "problems", value: "slow test", change: "changed", appended: true },
    ];
    mockServices(run, appended, turns);
    const panel = await openActionTab(makeWorkItem());
    const first = row(await within(panel).findByText("first turn"));
    await waitFor(() =>
      expect(within(first).getByRole("button", { name: /problems/ })).toBeTruthy(),
    );
    expect(within(first).getByRole("button", { name: /problems/ }).textContent).toContain("added");

    await act(async () => {
      fireEvent.click(within(first).getByRole("button", { name: /problems/ }));
    });

    expect(within(first).getByText("only the text this step added")).toBeTruthy();
  });

  test("a value of several hundred kilobytes shows its start with a way to see all of it", async () => {
    const big = "x".repeat(300_000);
    mockServices(run, [{ ...writes[1], name: "log", value: big }], turns);
    const panel = await openActionTab(makeWorkItem());
    const first = row(await within(panel).findByText("first turn"));
    await waitFor(() => expect(within(first).getByRole("button", { name: /log/ })).toBeTruthy());
    await act(async () => {
      fireEvent.click(within(first).getByRole("button", { name: /log/ }));
    });

    expect(first.querySelector(".wiv2-turn-var pre")!.textContent!.length).toBeLessThanOrEqual(
      4000,
    );
    await act(async () => {
      fireEvent.click(within(first).getByRole("button", { name: "Show all (300,000 characters)" }));
    });
    expect(first.querySelector(".wiv2-turn-var pre")!.textContent).toBe(big);
  });
});

describe("PR details", () => {
  const queued = [
    {
      id: "w1",
      kind: "reply" as const,
      targetId: "rc-1",
      body: "Dropped it to 150 ms.",
      path: "SearchBox.tsx",
      line: 42,
      queuedAt: "2026-09-24T10:05:00Z",
    },
    {
      id: "w2",
      kind: "resolve" as const,
      targetId: "rc-1",
      body: null,
      path: "SearchBox.tsx",
      line: 42,
      queuedAt: "2026-09-24T10:05:00Z",
    },
  ];

  test("counts as content, so the tab does not also say nothing is there", async () => {
    // Nothing else is in the thread: no conversation, no live run, no feedback.
    mockServices(makeRun({ prSnapshot: snapshot() }));
    const panel = await openActionTab(
      makeWorkItem({ status: WorkItemStatus.Done, prUrl: "https://git.example/pr/1" }),
    );

    expect(within(panel).getByRole("button", { name: /PR details/ })).toBeTruthy();
    expect(within(panel).queryByText("No action required.")).toBeNull();
  });

  test("is not shown when the item's current run is not the run the thread is for", async () => {
    mockServices(makeRun({ id: "run-0", prSnapshot: snapshot(), prQueuedWrites: queued }));
    const panel = await openActionTab(
      makeWorkItem({
        currentLoopRunId: "run-0",
        latestLoopRunId: "run-1",
        prUrl: "https://git.example/pr/1",
      }),
    );

    expect(within(panel).queryByText("PR details")).toBeNull();
    expect(within(panel).queryByText("Open PR")).toBeNull();
  });

  test("is not shown for an item with no pull request", async () => {
    mockServices(makeRun());
    const panel = await openActionTab(makeWorkItem());

    expect(within(panel).queryByText("PR details")).toBeNull();
  });

  test("starts open while replies are queued, counting what is waiting to be posted", async () => {
    mockServices(makeRun({ prSnapshot: snapshot(), prQueuedWrites: queued }));
    const panel = await openActionTab(makeWorkItem({ prUrl: "https://git.example/pr/1" }));

    const toggle = within(panel).getByRole("button", { name: /PR details/ });
    expect(toggle.getAttribute("aria-expanded")).toBe("true");
    expect(within(toggle).getByText("2 pending")).toBeTruthy();
    // The pull request's thread and the replies waiting to go out are on screen.
    expect(within(panel).getByText("250 ms feels sluggish.")).toBeTruthy();
    expect(within(panel).getByText("Dropped it to 150 ms.")).toBeTruthy();
  });

  test("shutting it hides the thread and the replies, and it stays shut", async () => {
    mockServices(makeRun({ prSnapshot: snapshot(), prQueuedWrites: queued }));
    const panel = await openActionTab(makeWorkItem({ prUrl: "https://git.example/pr/1" }));

    await act(async () => {
      fireEvent.click(within(panel).getByRole("button", { name: /PR details/ }));
    });

    expect(
      within(panel)
        .getByRole("button", { name: /PR details/ })
        .getAttribute("aria-expanded"),
    ).toBe("false");
    expect(within(panel).queryByText("250 ms feels sluggish.")).toBeNull();
    expect(within(panel).queryByText("Dropped it to 150 ms.")).toBeNull();
  });

  test("starts shut when nothing is queued", async () => {
    mockServices(makeRun({ prSnapshot: snapshot(), prQueuedWrites: [] }));
    const panel = await openActionTab(makeWorkItem({ prUrl: "https://git.example/pr/1" }));

    expect(
      within(panel)
        .getByRole("button", { name: /PR details/ })
        .getAttribute("aria-expanded"),
    ).toBe("false");
  });

  test("a reply can be dropped from inside it", async () => {
    mockServices(makeRun({ prSnapshot: snapshot(), prQueuedWrites: queued }));
    const drop = vi.spyOn(authServices.loopRunService, "dropQueuedPrWrite").mockResolvedValue();
    const panel = await openActionTab(makeWorkItem({ prUrl: "https://git.example/pr/1" }));

    await act(async () => {
      fireEvent.click(within(panel).getAllByRole("button", { name: "Drop" })[0]);
    });

    expect(drop).toHaveBeenCalledWith("run-1", "w1");
  });

  test("stays after everything has been posted, so a refused drop can still say so", async () => {
    mockServices(makeRun({ prQueuedWrites: [] }));
    const panel = await openActionTab(makeWorkItem({ prUrl: "https://git.example/pr/1" }));

    expect(within(panel).getByRole("button", { name: /PR details/ })).toBeTruthy();
  });

  test("says ILD could not merge the pull request, with a Merge button beside it, while the panel is shut", async () => {
    mockServices(
      makeRun({
        prSnapshot: snapshot(),
        prQueuedWrites: [],
        prAutoMerge: "IldFailed",
        prAutoMergeError: "At least 1 approving review is required",
      }),
    );
    const panel = await openActionTab(
      makeWorkItem({
        prUrl: "https://git.example/pr/1",
        permissions: {
          openPr: "allow",
          merge: "allow",
          prComments: "allow",
          issueComments: "ask",
          createWorkItems: "ask",
        },
      }),
    );

    expect(
      within(panel)
        .getByRole("button", { name: /PR details/ })
        .getAttribute("aria-expanded"),
    ).toBe("false");
    const failure = within(panel).getByRole("alert");
    expect(failure.textContent).toContain(
      "Merge was Allow, but ILD could not merge: At least 1 approving review is required",
    );
    expect(within(failure).getByRole("button", { name: "Merge" })).toBeTruthy();
    expect(
      within(failure)
        .getAllByRole("button")
        .map((b) => b.textContent),
    ).toEqual(["Merge"]);
  });

  test.each([
    [null, "ILD is cancelling it."],
    [
      "ILD could not cancel the provider's auto-merge, which an earlier version turned on.",
      "ILD could not cancel it: please cancel it at the provider.",
    ],
  ])(
    "on Ask, warns that an earlier version's auto-merge may still merge (error %s)",
    async (error, says) => {
      mockServices(
        makeRun({
          prSnapshot: snapshot(),
          prQueuedWrites: [],
          prAutoMerge: "Native",
          prAutoMergeError: error,
        }),
      );
      const panel = await openActionTab(
        makeWorkItem({
          prUrl: "https://git.example/pr/1",
          permissions: {
            openPr: "allow",
            merge: "ask",
            prComments: "allow",
            issueComments: "ask",
            createWorkItems: "ask",
          },
        }),
      );

      const alert = within(panel).getByRole("alert").textContent;
      expect(alert).toContain("so the provider may merge it whatever Merge is set to.");
      expect(alert).toContain(says);
    },
  );

  test("on Allow, says why ILD has not merged a pull request it may not merge yet", async () => {
    mockServices(
      makeRun({
        prSnapshot: snapshot(),
        prQueuedWrites: [],
        prMergeRefusal: "The pull request has no CI checks, so there is no green CI to merge on.",
      }),
    );
    const panel = await openActionTab(
      makeWorkItem({
        prUrl: "https://git.example/pr/1",
        permissions: {
          openPr: "allow",
          merge: "allow",
          prComments: "allow",
          issueComments: "ask",
          createWorkItems: "ask",
        },
      }),
    );

    expect(panel.querySelector(".wiv2-pr-details-permissions")?.textContent).toContain(
      "ILD has not merged it: The pull request has no CI checks, so there is no green CI to merge on.",
    );
    expect(within(panel).queryByRole("alert")).toBeNull();
  });

  test("after a failed merge, a new head is waited on rather than handed to a person", async () => {
    mockServices(
      makeRun({
        prSnapshot: snapshot(),
        prQueuedWrites: [],
        prAutoMerge: "IldFailed",
        prAutoMergeError: "At least 1 approving review is required",
        prMergeOnNewHead: true,
        prMergeRefusal: "CI has not passed yet.",
      }),
    );
    const panel = await openActionTab(
      makeWorkItem({
        prUrl: "https://git.example/pr/1",
        permissions: {
          openPr: "allow",
          merge: "allow",
          prComments: "allow",
          issueComments: "ask",
          createWorkItems: "ask",
        },
      }),
    );

    expect(panel.querySelector(".wiv2-pr-details-permissions")?.textContent).toContain(
      "ILD has not merged it: CI has not passed yet.",
    );
    expect(within(panel).queryByRole("alert")).toBeNull();
  });

  test("always shows the item's Open PR and Merge states beside the pull request details", async () => {
    mockServices(makeRun({ prSnapshot: snapshot(), prQueuedWrites: [] }));
    const panel = await openActionTab(
      makeWorkItem({
        prUrl: "https://git.example/pr/1",
        permissions: {
          openPr: "ask",
          merge: "allow",
          prComments: "allow",
          issueComments: "ask",
          createWorkItems: "ask",
        },
      }),
    );

    expect(panel.querySelector(".wiv2-pr-details-permissions")?.textContent).toBe(
      "Open PR: Ask · Merge: Allow",
    );
    expect(within(panel).queryByRole("alert")).toBeNull();
  });

  test("asks for no manual merge when the pull request has since been merged", async () => {
    mockServices(
      makeRun({
        prSnapshot: snapshot({ state: "closed", merged: true }),
        prQueuedWrites: [],
        prAutoMerge: "IldFailed",
        prAutoMergeError: "At least 1 approving review is required",
      }),
    );
    const panel = await openActionTab(makeWorkItem({ prUrl: "https://git.example/pr/1" }));

    expect(within(panel).getByRole("button", { name: /PR details/ })).toBeTruthy();
    expect(panel.textContent).not.toContain("Please merge it manually");
  });

  test("links to the pull request once, from the panel rather than the feedback card", async () => {
    mockServices(makeRun({ prSnapshot: snapshot() }));
    const panel = await openActionTab(
      makeWorkItem({
        status: WorkItemStatus.HumanFeedback,
        humanFeedbackReason: "PR Awaiting Merge",
        prUrl: "https://git.example/pr/1",
      }),
    );

    const links = within(panel).getAllByRole("link", { name: "Open PR" });
    expect(links).toHaveLength(1);
    expect(links[0].closest(".wiv2-pr-details")).not.toBeNull();
  });
});

describe("reading the shown run's detail", () => {
  /** The dialog as the board hosts it: what it saves is the item it is shown next. */
  function Hosted({ initial }: { initial: WorkItem }) {
    const [item, setItem] = useState(initial);
    return (
      <MemoryRouter>
        <WorkItemModalV2 workItem={item} onClose={vi.fn()} onSave={setItem} />
      </MemoryRouter>
    );
  }

  async function openHostedActionTab(workItem: WorkItem) {
    await act(async () => {
      render(<Hosted initial={workItem} />, { wrapper: WorkItemHubProvider });
      await Promise.resolve();
    });
    await act(async () => {
      fireEvent.click(screen.getByRole("tab", { name: /Action/ }));
      await Promise.resolve();
    });
    await flushPromises();
    return document.getElementById("wiv2-panel-action") as HTMLElement;
  }

  const nodeChanged = (runId: string) => ({ runId, nodeId: "n", status: "Running" });

  test("a state event on the item's current run costs no read beyond the item's own refresh", async () => {
    const hub = mockHub();
    const run = makeRun({ status: LoopRunStatus.Running });
    mockServices(run);
    const { getById } = stageRuns([run]);
    vi.spyOn(authServices.workItemService, "getById").mockImplementation(() =>
      Promise.resolve(makeWorkItem()),
    );
    await openActionTab(makeWorkItem());
    const readsDuring = async (change: () => Promise<void>) => {
      const before = getById.mock.calls.length;
      await change();
      await flushPromises();
      return getById.mock.calls.slice(before);
    };

    const refresh = await readsDuring(() => rerenderDialog(makeWorkItem()));
    const event = await readsDuring(async () => {
      await hub.emit("NodeStateChanged", nodeChanged("run-1"));
      await rerenderDialog(makeWorkItem());
    });

    expect(refresh.length).toBeGreaterThan(0);
    expect(event).toEqual(refresh);
  });

  test("the current run parking shows its feedback card without a reload", async () => {
    const hub = mockHub();
    stageParkedNode();
    const running = makeRun({ status: LoopRunStatus.Running });
    mockServices(running);
    const { getById } = stageRuns([running]);
    const parkedItem = makeWorkItem({
      status: WorkItemStatus.HumanFeedback,
      humanFeedbackReason: "Human Input Needed",
    });
    const getItem = vi
      .spyOn(authServices.workItemService, "getById")
      .mockImplementation(() => Promise.resolve(makeWorkItem()));
    const panel = await openHostedActionTab(makeWorkItem());
    expect(panel.querySelector(".wiv2-feedback")).toBeNull();

    getById.mockResolvedValue(parkedRun("n-parked"));
    getItem.mockImplementation(() => Promise.resolve({ ...parkedItem }));
    await hub.emit("LoopRunStateChanged", {
      runId: "run-1",
      oldStatus: "Running",
      newStatus: "WaitingHuman",
    });
    await flushPromises();

    await within(panel).findByRole("button", { name: "Approve" });
  });
});

describe("a run stopped on a failed node", () => {
  const failedRun = (overrides: Partial<LoopRun> = {}) =>
    makeRun({
      humanFeedbackReason: "Node Failed",
      nodes: [
        execution("exec-1", "Developer", "2026-09-24T09:00:00Z", "2026-09-24T09:10:00Z"),
        {
          ...execution("exec-2", "Run tests", "2026-09-24T09:10:00Z", "2026-09-24T09:11:00Z"),
          status: LoopRunNodeStatus.Failed,
          error: "AssertionError: expected 3 to be 2",
          nodeType: "Cmd",
        },
      ],
      ...overrides,
    });
  const failedItem = () =>
    makeWorkItem({ status: WorkItemStatus.HumanFeedback, humanFeedbackReason: "Node Failed" });

  test("names the failed node and shows the error it recorded", async () => {
    mockServices(failedRun());
    const panel = await openActionTab(failedItem());

    expect(within(panel).getByText("“Run tests” failed")).toBeTruthy();
    expect(within(panel).getByText(/Cmd node/)).toBeTruthy();
    expect(within(panel).getByText("AssertionError: expected 3 to be 2")).toBeTruthy();
  });

  const click = async (panel: HTMLElement, name: string) => {
    await act(async () => {
      fireEvent.click(within(panel).getByRole("button", { name }));
    });
  };

  test("a parked run offers one set of Retry and Resume, and sends the note with the retry", async () => {
    mockServices(failedRun());
    const retry = vi.spyOn(authServices.loopRunService, "retryFailedNode").mockResolvedValue();
    const panel = await openActionTab(failedItem());

    expect(within(panel).getAllByRole("button", { name: /retry/i })).toHaveLength(1);
    expect(within(panel).getAllByRole("button", { name: /resume/i })).toHaveLength(1);
    fireEvent.change(within(panel).getByPlaceholderText(/Optional note for the agent/), {
      target: { value: "check the port" },
    });
    await click(panel, "Retry node");
    await click(panel, "Confirm retry");

    expect(retry).toHaveBeenCalledWith("run-1", "check the port");
  });

  test("a refused retry says why", async () => {
    mockServices(failedRun());
    vi.spyOn(authServices.loopRunService, "retryFailedNode").mockRejectedValue({
      status: 409,
      message: "The run is no longer parked.",
    });
    const panel = await openActionTab(failedItem());

    await click(panel, "Retry node");
    await click(panel, "Confirm retry");

    expect(within(panel).getByText("The run is no longer parked.")).toBeTruthy();
  });

  const failedAiRun = () => {
    const run = failedRun();
    return {
      ...run,
      nodes: [run.nodes[0], { ...run.nodes[1], nodeType: NodeType.AI, canResume: true }],
    };
  };

  test("a parked run resumes the node with the note", async () => {
    mockServices(failedAiRun());
    const resume = vi.spyOn(authServices.loopRunService, "resumeFailedNode").mockResolvedValue();
    const panel = await openActionTab(failedItem());

    fireEvent.change(within(panel).getByPlaceholderText(/Optional note for the agent/), {
      target: { value: "the port is free now" },
    });
    await click(panel, "Resume node");
    await click(panel, "Confirm resume");

    expect(resume).toHaveBeenCalledWith("run-1", "the port is free now");
  });

  test("a refused resume says why", async () => {
    mockServices(failedAiRun());
    vi.spyOn(authServices.loopRunService, "resumeFailedNode").mockRejectedValue({
      status: 409,
      message: "The saved session is gone.",
    });
    const panel = await openActionTab(failedItem());

    await click(panel, "Resume node");
    await click(panel, "Confirm resume");

    expect(within(panel).getByText("The saved session is gone.")).toBeTruthy();
  });

  test("a run parked out of memory is retried from the same card, with a warning", async () => {
    mockServices(failedRun({ humanFeedbackReason: "Out of Memory" }));
    const panel = await openActionTab(
      makeWorkItem({
        status: WorkItemStatus.HumanFeedback,
        humanFeedbackReason: "Out of Memory",
      }),
    );

    expect(within(panel).getByText("“Run tests” ran out of memory")).toBeTruthy();
    expect(within(panel).getAllByRole("button", { name: "Retry node" })).toHaveLength(1);
    await click(panel, "Retry node");
    expect(within(panel).getByText(/likely to run out of memory again/)).toBeTruthy();
  });

  test("a run that ended on the failed node still retries it, beside the ways on from it", async () => {
    mockServices(failedRun({ status: LoopRunStatus.Failed, completedAt: "2026-09-24T09:11:00Z" }));
    const retry = vi.spyOn(authServices.loopRunService, "retryFromNode").mockResolvedValue();
    const panel = await openActionTab(failedItem());

    expect(within(panel).getByRole("button", { name: "Clean up → Backlog" })).toBeTruthy();
    expect(within(panel).getByRole("button", { name: "See it in the run timeline" })).toBeTruthy();
    await act(async () => {
      fireEvent.click(within(panel).getByRole("button", { name: "Retry this node" }));
    });

    expect(retry).toHaveBeenCalledWith("run-1", "exec-2");
  });

  test("a completed run offers no retry, only the ways on from it", async () => {
    mockServices(
      failedRun({ status: LoopRunStatus.Completed, completedAt: "2026-09-24T09:11:00Z" }),
    );
    const panel = await openActionTab(failedItem());

    expect(within(panel).queryByRole("button", { name: "Retry this node" })).toBeNull();
    expect(within(panel).getByRole("button", { name: "Clean up → Backlog" })).toBeTruthy();
    expect(within(panel).getByRole("button", { name: "See it in the run timeline" })).toBeTruthy();
  });

  test("a failure earlier in the run is not offered as the node that stopped it", async () => {
    const run = failedRun({ status: LoopRunStatus.WaitingHuman });
    mockServices({
      ...run,
      nodes: [
        ...run.nodes,
        execution("exec-3", "Review", "2026-09-24T09:12:00Z", "2026-09-24T09:13:00Z"),
      ],
    });
    const panel = await openActionTab(failedItem());

    expect(within(panel).queryByText("“Run tests” failed")).toBeNull();
    expect(within(panel).queryByRole("button", { name: /retry/i })).toBeNull();
  });

  const failedStart = (overrides: Partial<LoopRun> = {}) =>
    makeRun({
      nodes: [
        {
          ...execution("exec-start", "Start", "2026-09-24T09:00:00Z", "2026-09-24T09:00:02Z"),
          status: LoopRunNodeStatus.Failed,
          error:
            "ild.config install failed: A preview is already running for work item 398 (Other). Stop it before starting this one.",
          nodeType: NodeType.Start,
        },
      ],
      ...overrides,
    });

  test("a Start node whose install failed is retried, beside the ways on from it", async () => {
    mockServices(failedStart({ status: LoopRunStatus.WaitingHuman }));
    const retry = vi.spyOn(authServices.loopRunService, "retryFailedNode").mockResolvedValue();
    const panel = await openActionTab(failedItem());

    expect(within(panel).getByText("“Start” failed")).toBeTruthy();
    expect(within(panel).getByRole("button", { name: "Clean up → Backlog" })).toBeTruthy();
    expect(within(panel).getByRole("button", { name: "See it in the run timeline" })).toBeTruthy();
    await click(panel, "Retry node");
    await click(panel, "Confirm retry");

    expect(retry).toHaveBeenCalledWith("run-1", "");
  });

  test("a failed AI node offers Retry node", async () => {
    const run = failedRun();
    mockServices({
      ...run,
      nodes: [run.nodes[0], { ...run.nodes[1], nodeLabel: "Failing step", nodeType: NodeType.AI }],
    });
    const panel = await openActionTab(failedItem());

    expect(within(panel).getByRole("button", { name: "Retry node" })).toBeTruthy();
    expect(within(panel).getByRole("button", { name: "Clean up → Backlog" })).toBeTruthy();
    expect(within(panel).getByRole("button", { name: "See it in the run timeline" })).toBeTruthy();
  });

  test("See it in the run timeline opens the Runs tab", async () => {
    mockServices(failedRun());
    const panel = await openActionTab(failedItem());

    await act(async () => {
      fireEvent.click(within(panel).getByRole("button", { name: "See it in the run timeline" }));
    });

    expect(screen.getByRole("tab", { name: /Runs/ }).getAttribute("aria-selected")).toBe("true");
  });
});

describe("the answers on a parked item", () => {
  const parkedItem = () =>
    makeWorkItem({
      status: WorkItemStatus.HumanFeedback,
      humanFeedbackReason: "Human Input Needed",
      humanFeedbackActions: "OnSuccess,OnFailure",
    });

  test("keep their room while the parked node's outputs load, then the buttons take it", async () => {
    const staged = stageParkedNode();
    const read = deferred<LoopRun>();
    // mockServices stubs the run read too, so the held read is staged after it.
    mockServices(parkedRun("n-parked"), [], []);
    staged.getRun.mockReturnValue(read.promise);
    const panel = await openActionTab(parkedItem());

    expect(panel.querySelector(".feedback-actions-pending")).not.toBeNull();
    expect(within(panel).getByRole("status", { name: "Loading answers" })).toBeTruthy();
    expect(within(panel).queryByRole("button", { name: "Approve" })).toBeNull();

    await act(async () => read.resolve(parkedRun("n-parked")));
    await flushPromises();

    expect(panel.querySelector(".feedback-actions-pending")).toBeNull();
    expect(within(panel).getByRole("button", { name: "Approve" })).toBeTruthy();
  });

  test("stay in place while the same item is read again, and the placeholder is for the first load only", async () => {
    const staged = stageParkedNode();
    mockServices(parkedRun("n-parked"), [], []);
    const panel = await openActionTab(parkedItem());
    expect(within(panel).getByRole("button", { name: "Approve" })).toBeTruthy();

    staged.getRun.mockReturnValue(deferred<LoopRun>().promise);
    await rerenderDialog({ ...parkedItem() });

    expect(within(panel).getByRole("button", { name: "Approve" })).toBeTruthy();
    expect(panel.querySelector(".feedback-actions-pending")).toBeNull();
  });
});

describe("test runs in the thread", () => {
  type ChecksView = Awaited<ReturnType<typeof authServices.loopRunService.getChecks>>;
  type CheckExecution = ChecksView["executions"][number];

  function checkExecution(id: string, check: string, state: string): CheckExecution {
    return {
      id,
      check,
      treeHash: "0123456789abcdef0123456789abcdef01234567",
      attempt: 1,
      state,
      error: null,
      supersededById: null,
      startedAt: "2026-09-24T09:06:00Z",
      endedAt: "2026-09-24T09:07:00Z",
      durationSeconds: 60,
      exitCode: state === "failed" ? 1 : 0,
      reportError: null,
      testCounts: { passed: 4, failed: state === "failed" ? 1 : 0, skipped: 0 },
      failedTests: [],
      attempts: null,
      attemptCount: 0,
      flakyTests: [],
      warnings: [],
      lineCount: null,
      lastLine: null,
    };
  }

  function checksView(): ChecksView {
    return {
      executions: [checkExecution("e1", "unit", "failed"), checkExecution("e2", "unit", "passed")],
      requests: [
        {
          eventId: 6,
          timestamp: "2026-09-24T09:06:00Z",
          source: "agent",
          error: null,
          checks: [
            { check: "unit", treeHash: "t", cached: false, joined: false, executionIds: ["e1"] },
          ],
        },
        {
          eventId: 10,
          timestamp: "2026-09-24T09:10:00Z",
          source: "node",
          error: null,
          checks: [
            { check: "unit", treeHash: "t", cached: false, joined: false, executionIds: ["e2"] },
          ],
        },
      ],
      currentError: null,
      warnings: [],
      definitionWarnings: [],
    };
  }

  test("each sits among the turns where it happened, and a finished run keeps them", async () => {
    const run = makeRun({ id: "run-B", status: LoopRunStatus.Completed });
    mockServices(
      run,
      [],
      [msg(5, "run-B", "ai", "first turn"), msg(8, "run-B", "ai", "second turn")],
    );
    const getChecks = vi
      .spyOn(authServices.loopRunService, "getChecks")
      .mockResolvedValue(checksView());

    const panel = await openActionTab(
      makeWorkItem({
        status: WorkItemStatus.Done,
        currentLoopRunId: null,
        latestLoopRunId: "run-B",
      }),
    );

    await waitFor(() => expect(within(panel).getAllByLabelText("Test run")).toHaveLength(2));
    expect(getChecks).toHaveBeenCalledWith("run-B");
    const [failed, passed] = within(panel).getAllByLabelText("Test run");
    expect(failed.textContent).toContain("Tests failed");
    expect(passed.textContent).toContain("Tests passed");
    const first = within(panel).getByText("first turn");
    const second = within(panel).getByText("second turn");
    const follows = (a: Node, b: Node) =>
      !!(a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING);
    expect(follows(first, failed) && follows(failed, second) && follows(second, passed)).toBe(true);
    expect(row(failed).classList.contains("wiv2-bubble-row-ai")).toBe(true);
    expect(within(panel).queryByText("No action required.")).toBeNull();
  });

  test("a request the hub announces is read and shown without a new turn", async () => {
    const hub = mockHub();
    mockServices(makeRun({ status: LoopRunStatus.Running }), [], [msg(5, "run-1", "ai", "turn")]);
    const view = checksView();
    const getChecks = vi
      .spyOn(authServices.loopRunService, "getChecks")
      .mockResolvedValue({ ...view, requests: [] });
    const panel = await openActionTab(makeWorkItem());
    await waitFor(() => expect(getChecks).toHaveBeenCalledWith("run-1"));
    expect(within(panel).queryByLabelText("Test run")).toBeNull();

    getChecks.mockResolvedValue({ ...view, requests: [view.requests[1]] });
    await hub.emit("EventLogged", eventLogged("run-1", 10, "ChecksRequested"));

    await waitFor(() => expect(within(panel).getByLabelText("Test run")).toBeTruthy());
  });

  test("shows the repository's defaults beside the pull request while the item has no permissions of its own", async () => {
    mockServices(makeRun({ prSnapshot: snapshot(), prQueuedWrites: [] }));
    vi.spyOn(authServices.repositoryService, "getAll").mockResolvedValue([
      {
        id: "repo-1",
        name: "alpha",
        defaultWorkItemPermissions: {
          openPr: "ask",
          merge: "allow",
          prComments: "allow",
          issueComments: "ask",
          createWorkItems: "ask",
        },
      } as unknown as Repository,
    ]);
    const panel = await openActionTab(
      makeWorkItem({ prUrl: "https://git.example/pr/1", permissions: undefined }),
    );

    expect(panel.querySelector(".wiv2-pr-details-permissions")?.textContent).toBe(
      "Open PR: Ask · Merge: Allow",
    );
  });
});

describe("which waits take an answer", () => {
  const item = (humanFeedbackReason: string) =>
    makeWorkItem({
      status: WorkItemStatus.HumanFeedback,
      humanFeedbackReason,
      humanFeedbackActions: "OnSuccess,Needs Work,OnFailure",
    });
  afterEach(() => vi.unstubAllGlobals());
  const report = "The same checks (unit) failed again.\n\n- unit: failed\n    at Calc.Adds";

  test("a reason the UI has never heard of gets the answers when its run waits for one", async () => {
    stageParkedNode();
    mockServices(parkedRun("n-parked"));
    const panel = await openActionTab(item("Something Added Later"));

    expect(within(panel).getByRole("button", { name: "Needs Work" })).toBeTruthy();
    expect(within(panel).getByRole("button", { name: "Reject" })).toBeTruthy();
  });

  test("a stopped Check node shows its report as written, with its answers", async () => {
    // The Runs tab's loop map measures its nodes, which jsdom cannot.
    vi.stubGlobal(
      "DOMMatrixReadOnly",
      class {
        m22 = 1;
      },
    );
    stageParkedNode({ type: NodeType.Check });
    mockServices(
      parkedRun("n-parked", {
        nodes: [
          {
            ...execution(
              "exec-parked",
              "Run checks",
              "2026-09-24T09:00:00Z",
              "2026-09-24T09:01:00Z",
            ),
            status: LoopRunNodeStatus.WaitingHuman,
            nodeType: NodeType.Check,
            output: report,
          },
        ],
      }),
    );
    const panel = await openActionTab(item("Checks Failing Unchanged"));

    expect(panel.querySelector("pre.wiv2-check-report")?.textContent).toBe(report);
    expect(within(panel).getByRole("button", { name: "Approve" })).toBeTruthy();
  });

  test("an item moved to Needs you before its run is parked offers no cleanup", async () => {
    stageParkedNode();
    mockServices(makeRun({ status: LoopRunStatus.Running, waitingRunNodeId: null }));
    const panel = await openActionTab(item("Human Input Needed"));

    expect(screen.queryByRole("button", { name: /Clean up →/ })).toBeNull();
    expect(panel.querySelector(".wiv2-feedback")).toBeNull();
  });

  test.each([
    ["Dead End", {}],
    ["Run Crashed", {}],
    ["Run Halted", { isHalted: true }],
    // The item still lists the answers of the question the run was cancelled at.
    ["Run Cancelled", { status: LoopRunStatus.Cancelled }],
  ])("a run stopped as %s offers no answers", async (reason, overrides) => {
    stageParkedNode();
    mockServices(makeRun({ waitingRunNodeId: null, ...overrides }));
    const panel = await openActionTab(
      reason === "Run Cancelled"
        ? item(reason)
        : makeWorkItem({ status: WorkItemStatus.HumanFeedback, humanFeedbackReason: reason }),
    );

    expect(panel.querySelector(".wiv2-feedback")).not.toBeNull();
    expect(within(panel).queryByRole("button", { name: /Approve|Reject/ })).toBeNull();
  });
});
