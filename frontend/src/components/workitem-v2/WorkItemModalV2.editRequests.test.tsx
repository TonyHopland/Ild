import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { render, fireEvent, cleanup, act, waitFor, within, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import WorkItemModalV2 from "./WorkItemModalV2";
import {
  AiRequest,
  LoopRun,
  RunConversationMessage,
  LoopRunStatus,
  WorkItem,
  WorkItemStatus,
} from "../../types";
import * as signalRHook from "../../hooks/useSignalR";
import {
  documentOrder,
  requestCardAround,
  makeEditProposal,
  stubRunChecks,
} from "../../test-support";
import * as authServices from "../../services/auth";
import { requestService, type RequestFilter } from "../../services/requests";
import { makeRequest, requestOfEdit, type WorkItemEditProposal } from "../../test-support.requests";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";

beforeEach(stubRunChecks);

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  localStorage.clear();
});

const MB = 1024 * 1024;

function makeWorkItem(overrides: Partial<WorkItem> = {}): WorkItem {
  return {
    id: "wi-1",
    title: "Old title",
    description: "The original description.",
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
    dependencyIds: [],
    attachments: [],
    pendingRequestCount: 1,
    ...overrides,
  };
}

function makeRun(overrides: Partial<LoopRun> = {}): LoopRun {
  return {
    id: "run-1",
    workItemId: "wi-1",
    loopTemplateId: "tmpl-1",
    templateVersion: 1,
    status: LoopRunStatus.Running,
    currentNodeId: null,
    isPaused: false,
    nodeExecutionCount: 0,
    startedAt: "2026-09-26T09:00:00Z",
    completedAt: null,
    nodes: [],
    ...overrides,
  };
}

/** A loop-made card proposing `title`, anchored to the step `runNodeId`. */
function makeProposal(
  title: string,
  runNodeId: string | null,
  overrides: Partial<WorkItemEditProposal> = {},
): WorkItemEditProposal {
  return makeEditProposal({
    id: `p-${title}`,
    proposed: { title },
    snapshot: {
      title: "Old title",
      description: "The original description.",
      tags: [],
      branchNameOverride: null,
      baseBranchOverride: null,
    },
    createdByLoopRunId: "run-1",
    createdByRunNodeId: runNodeId,
    chatReplySequence: null,
    ...overrides,
  });
}

function turn(
  id: number,
  role: "ai" | "human",
  text: string,
  runNodeId: string | null = null,
): RunConversationMessage {
  return {
    id,
    runId: "run-1",
    runNodeId,
    role,
    name: role === "ai" ? "Coder" : "Human",
    text,
    timestamp: "2026-09-26T10:00:00Z",
  };
}

const aiTurn = (id: number, text: string, runNodeId: string) => turn(id, "ai", text, runNodeId);

/** Answers every request list with the edit proposals `answer` picks for its filter. */
function serve(
  answer: (filter: RequestFilter) => WorkItemEditProposal[] | Promise<WorkItemEditProposal[]>,
) {
  return vi
    .spyOn(requestService, "list")
    .mockImplementation(async (filter) => (await answer(filter)).map(requestOfEdit));
}

/** A request of another kind than an edit, asked by run-1 at step `runNodeId`. */
function otherRequest(
  id: string,
  runNodeId: string | null,
  createdAt: string,
  overrides: Partial<AiRequest>,
): AiRequest {
  const request = makeRequest({ id, createdAt, ...overrides });
  return { ...request, requester: { ...request.requester, runNodeId } };
}

const variableRequest = (rationale: string, runNodeId: string | null, createdAt: string) =>
  otherRequest(rationale, runNodeId, createdAt, {
    kind: "globalVariable",
    payload: { name: "STYLE", value: "Plain.", rationale },
    snapshot: { exists: false, value: null },
  });

const templateRequest = (rationale: string, runNodeId: string, createdAt: string) =>
  otherRequest(rationale, runNodeId, createdAt, {
    kind: "loopTemplate",
    payload: { loopTemplateId: "t-1", baseVersion: 3, rationale },
    details: { templateName: "Default", templateExists: true, changes: null },
  });

const commentRequest = (body: string, overrides: Partial<AiRequest> = {}) =>
  otherRequest(body, null, "2026-09-26T10:00:00Z", {
    kind: "issueComment",
    payload: { issueUrl: "https://github.example.test/o/r/issues/7", body },
    snapshot: null,
    ...overrides,
  });

/** The proposals a work item's runs asked for, as the request list answers the Action tab's read of them. */
const askedByItem = (cards: WorkItemEditProposal[]) => (filter: RequestFilter) =>
  filter.requestedByWorkItemId ? cards : [];

type HubHandler = (msg: { payload: unknown }) => void;

/** Serves `run` and run-1's conversation, `messages`, which a test may grow. */
function mockServices(run: LoopRun | null = null, messages: RunConversationMessage[] = []) {
  const hub: Record<string, HubHandler[]> = {};
  vi.spyOn(signalRHook, "useSignalR").mockReturnValue({
    on: (event: string, handler: HubHandler) => {
      (hub[event] ??= []).push(handler);
    },
    off: (event: string, handler: HubHandler) => {
      hub[event] = (hub[event] ?? []).filter((h) => h !== handler);
    },
    invoke: vi.fn(() => Promise.resolve()),
    connectionState: "connected",
  } as unknown as ReturnType<typeof signalRHook.useSignalR>);
  vi.spyOn(authServices.repositoryService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.loopTemplateService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.aiAgentService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getRuns").mockResolvedValue(run ? [run] : []);
  vi.spyOn(authServices.workItemService, "getDependencies").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getTurnVariables").mockResolvedValue([]);
  if (run) vi.spyOn(authServices.loopRunService, "getById").mockResolvedValue(run);
  vi.spyOn(authServices.loopRunService, "getConversation").mockImplementation(
    async (runId: string, after?: number) => {
      const read = runId === "run-1" ? messages.filter((m) => m.id > (after ?? 0)) : [];
      return { runId, messages: read, lastEventId: read[read.length - 1]?.id ?? after ?? null };
    },
  );
  vi.spyOn(authServices.loopRunService, "getEvents").mockResolvedValue({
    entries: [],
    nextCursor: 0,
  } as unknown as Awaited<ReturnType<typeof authServices.loopRunService.getEvents>>);
  serve(() => []);
  vi.spyOn(authServices.settingsService, "getAttachmentLimits").mockResolvedValue({
    maxBytesPerFile: 25 * MB,
    maxFilesPerRequest: 10,
    maxTotalBytesPerWorkItem: 250 * MB,
  });
  const hint = (workItemId: string | null) =>
    act(() => {
      for (const h of hub["RequestCreated"] ?? [])
        h({ payload: { requestId: "r-1", kind: "workItemEdit", workItemId } });
    });
  const logged = (id: number) =>
    act(async () => {
      for (const h of hub["EventLogged"] ?? []) h({ payload: { runId: "run-1", id } });
    });
  return { hint, logged };
}

function dialog(workItem: WorkItem, onSave = vi.fn()) {
  return (
    <MemoryRouter>
      <WorkItemModalV2 workItem={workItem} onClose={vi.fn()} onSave={onSave} />
    </MemoryRouter>
  );
}

async function renderDialog(workItem: WorkItem) {
  const onSave = vi.fn();
  const view = render(dialog(workItem, onSave), { wrapper: WorkItemHubProvider });
  await act(async () => {
    await Promise.resolve();
  });
  return { onSave, rerender: view.rerender };
}

const overview = () => document.getElementById("wiv2-panel-overview") as HTMLElement;
const action = () => document.getElementById("wiv2-panel-action") as HTMLElement;
const cardOf = (title: string) => requestCardAround(within(action()).getByText(title));

describe("edit proposals in the detail view", () => {
  test("the Overview shows no card, and the Action tab shows the loop's cards and a chat's, the chat's last", async () => {
    mockServices();
    serve((filter) =>
      filter.requestedByWorkItemId
        ? [makeProposal("Loop title", null)]
        : [
            makeProposal("Chat title", null, {
              id: "p-chat",
              createdByLoopRunId: null,
              createdByChatSessionId: "chat-1",
              chatReplySequence: 1,
            }),
          ],
    );

    await renderDialog(makeWorkItem({ status: WorkItemStatus.Done }));

    await waitFor(() => expect(action().textContent).toContain("Loop title"));
    await waitFor(() => expect(action().textContent).toContain("Chat title"));
    expect(documentOrder(["Loop title", "Chat title"], action())).toEqual([
      "Loop title",
      "Chat title",
    ]);
    expect(within(action()).queryByText("No action required.")).toBeNull();
    expect(overview().textContent).not.toContain("Loop title");
    expect(overview().textContent).not.toContain("Chat title");
    expect(within(overview()).queryByRole("button", { name: "Approve" })).toBeNull();
  });

  test("a card follows its step's last turn, sits under the live bubble while its step has none, and a card without a step goes by its time", async () => {
    mockServices(makeRun(), [
      aiTurn(1, "Planning.", "exec-1"),
      aiTurn(2, "Plan written.", "exec-1"),
      turn(3, "human", "Go ahead."),
      aiTurn(4, "Coded it.", "exec-2"),
    ]);
    serve(
      askedByItem([
        makeProposal("End second", null, { createdAt: "2026-09-26T09:30:00Z" }),
        makeProposal("Live card", "exec-3", { createdAt: "2026-09-26T10:40:00Z" }),
        makeProposal("Step two card", "exec-2", { createdAt: "2026-09-26T10:30:00Z" }),
        makeProposal("Step one third", "exec-1", { id: "p-b", createdAt: "2026-09-26T10:05:00Z" }),
        makeProposal("Step one second", "exec-1", { id: "p-a", createdAt: "2026-09-26T10:05:00Z" }),
        makeProposal("Step one first", "exec-1", { createdAt: "2026-09-26T09:59:00Z" }),
        makeProposal("End first", null, { createdAt: "2026-09-26T09:00:00Z" }),
      ]),
    );

    await renderDialog(
      makeWorkItem({
        status: WorkItemStatus.Running,
        currentLoopRunId: "run-1",
        latestLoopRunId: "run-1",
        prUrl: "https://git.example/pr/1",
      }),
    );
    await waitFor(() => expect(action().textContent).toContain("Live card"));
    await waitFor(() => expect(action().textContent).toContain("Coded it."));

    const expected = [
      "End first",
      "End second",
      "Planning.",
      "Plan written.",
      "Step one first",
      "Step one second",
      "Step one third",
      "Go ahead.",
      "Coded it.",
      "Step two card",
      "Live Output",
      "Live card",
      "PR details",
    ];
    expect(documentOrder(expected, action())).toEqual(expected);
  });

  test("cards of several kinds, from both lists, sit after the turn of the step that asked in time order, and one without a step by its time", async () => {
    mockServices(makeRun({ status: LoopRunStatus.Completed }), [
      aiTurn(1, "Planned it.", "exec-1"),
      aiTurn(2, "Coded it.", "exec-2"),
    ]);
    const comment = commentRequest("Comment at step one", {
      createdAt: "2026-09-26T10:05:00Z",
    });
    vi.spyOn(requestService, "list").mockImplementation(async (filter) =>
      filter.requestedByWorkItemId
        ? [
            requestOfEdit(
              makeProposal("Edit at step one", "exec-1", { createdAt: "2026-09-26T10:00:00Z" }),
            ),
          ]
        : [
            templateRequest("Template at step two", "exec-2", "2026-09-26T10:30:00Z"),
            { ...comment, requester: { ...comment.requester, runNodeId: "exec-1" } },
            variableRequest("Loose variable", null, "2026-09-26T08:00:00Z"),
            variableRequest("Variable at step one", "exec-1", "2026-09-26T09:55:00Z"),
          ],
    );

    await renderDialog(makeWorkItem({ status: WorkItemStatus.Done, latestLoopRunId: "run-1" }));

    const expected = [
      "Loose variable",
      "Planned it.",
      "Variable at step one",
      "Edit at step one",
      "Comment at step one",
      "Coded it.",
      "Template at step two",
    ];
    await waitFor(() => expect(documentOrder(expected, action())).toEqual(expected));
  });

  test("on an item whose runs have all finished, a chat's pending card and an earlier run's decided one show, and the pending one can be approved", async () => {
    mockServices(makeRun({ status: LoopRunStatus.Completed }));
    const chat = commentRequest("From a chat");
    const earlier = commentRequest("From an earlier run", {
      state: "approved",
      decidedBy: { kind: "human", name: "ada" },
    });
    vi.spyOn(requestService, "list").mockImplementation(async (filter) =>
      filter.requestedByWorkItemId
        ? []
        : [
            { ...chat, requester: { ...chat.requester, kind: "chat", id: "chat-1" } },
            { ...earlier, requester: { ...earlier.requester, id: "run-0" } },
          ],
    );
    const approve = vi.spyOn(requestService, "approve").mockResolvedValue({} as AiRequest);
    await renderDialog(makeWorkItem({ status: WorkItemStatus.Done, latestLoopRunId: "run-1" }));
    fireEvent.click(screen.getByRole("tab", { name: /^Action/ }));

    await waitFor(() => expect(action().textContent).toContain("From a chat"));
    expect(action().textContent).toContain("From an earlier run");
    expect(action().textContent).toContain("Approved by ada");
    expect(within(action()).queryByText("No action required.")).toBeNull();

    fireEvent.click(within(action()).getByRole("button", { name: "Approve" }));
    await waitFor(() => expect(approve).toHaveBeenCalledWith("From a chat"));
  });

  test("a hint without a work item id brings in a new card, and one for another item re-reads nothing of this item's own list", async () => {
    const { hint } = mockServices();
    let served: AiRequest[] = [];
    const list = vi
      .spyOn(requestService, "list")
      .mockImplementation(async (filter) => (filter.workItemId === "wi-1" ? served : []));
    const reads = () => list.mock.calls.filter(([filter]) => filter.workItemId === "wi-1").length;
    const settle = () => act(() => new Promise<void>((resolve) => setTimeout(resolve, 0)));
    await renderDialog(makeWorkItem({ status: WorkItemStatus.Done }));
    await settle();
    const before = reads();

    hint("wi-other");
    await settle();
    expect(reads()).toBe(before);

    served = [variableRequest("Made just now", null, "2026-09-26T10:00:00Z")];
    hint(null);

    await waitFor(() => expect(action().textContent).toContain("Made just now"));
  });

  test("while the item waits on a human, a card whose step wrote no turn and one without a step, newer than every turn, sit above the feedback card", async () => {
    mockServices(makeRun({ status: LoopRunStatus.WaitingHuman }), [aiTurn(1, "Done.", "exec-1")]);
    serve(
      askedByItem([
        makeProposal("Loose card", null),
        makeProposal("Halted one", "exec-9"),
        makeProposal("Step card", "exec-1"),
      ]),
    );

    await renderDialog(
      makeWorkItem({
        status: WorkItemStatus.HumanFeedback,
        humanFeedbackReason: "Human Input Needed",
        currentLoopRunId: "run-1",
        latestLoopRunId: "run-1",
      }),
    );
    await waitFor(() => expect(action().textContent).toContain("Loose card"));
    await waitFor(() => expect(action().textContent).toContain("Waiting for you"));

    const expected = ["Done.", "Step card", "Halted one", "Loose card", "Waiting for you"];
    expect(documentOrder(expected, action())).toEqual(expected);
  });

  test("approving re-reads the cards and the approved card stays where it was", async () => {
    mockServices(makeRun({ status: LoopRunStatus.Completed }), [
      aiTurn(1, "First turn.", "exec-1"),
      aiTurn(2, "Second turn.", "exec-2"),
    ]);
    const first = makeProposal("Agent's sharper title", "exec-1");
    const second = makeProposal("Agent's later title", "exec-2");
    let approved = false;
    const list = serve((filter) =>
      filter.requestedByWorkItemId
        ? approved
          ? [second, { ...first, status: "Approved" as const, decidedAt: "2026-09-26T11:00:00Z" }]
          : [second, first]
        : [],
    );
    const approve = vi.spyOn(requestService, "approve").mockImplementation(async () => {
      approved = true;
      return {} as AiRequest;
    });
    await renderDialog(makeWorkItem({ status: WorkItemStatus.Done, latestLoopRunId: "run-1" }));
    const expected = [
      "First turn.",
      "Agent's sharper title",
      "Second turn.",
      "Agent's later title",
    ];
    await waitFor(() => expect(action().textContent).toContain("Agent's sharper title"));
    await waitFor(() => expect(action().textContent).toContain("Second turn."));
    fireEvent.click(screen.getByRole("tab", { name: /Action/ }));

    fireEvent.click(
      within(cardOf("Agent's sharper title")).getByRole("button", { name: "Approve" }),
    );

    await waitFor(() =>
      expect(
        within(cardOf("Agent's sharper title")).queryByRole("button", { name: "Approve" }),
      ).toBeNull(),
    );
    expect(approve).toHaveBeenCalledWith(first.id);
    expect(list).toHaveBeenCalledWith({ requestedByWorkItemId: "wi-1" });
    expect(list.mock.calls.length).toBeGreaterThanOrEqual(4);
    expect(cardOf("Agent's sharper title").textContent).toContain("Approved");
    expect(documentOrder(expected, action())).toEqual(expected);
  });

  test("an approve refused because the item changed shows the card stale, in place, and leaves the item as it is", async () => {
    mockServices(makeRun({ status: LoopRunStatus.Completed }), [
      aiTurn(1, "First turn.", "exec-1"),
      aiTurn(2, "Second turn.", "exec-2"),
    ]);
    const card = makeProposal("Agent's sharper title", "exec-1");
    let refused = false;
    serve((filter) =>
      filter.requestedByWorkItemId
        ? [
            refused
              ? { ...card, status: "Stale" as const, decidedAt: "2026-09-26T11:00:00Z" }
              : card,
          ]
        : [],
    );
    vi.spyOn(requestService, "approve").mockImplementation(async () => {
      refused = true;
      throw {
        status: 409,
        message: "The work item changed after this proposal was made.",
      };
    });
    const { onSave } = await renderDialog(
      makeWorkItem({ status: WorkItemStatus.Done, latestLoopRunId: "run-1" }),
    );
    await waitFor(() => expect(action().textContent).toContain("Agent's sharper title"));
    await waitFor(() => expect(action().textContent).toContain("Second turn."));
    fireEvent.click(screen.getByRole("tab", { name: /Action/ }));

    fireEvent.click(
      within(cardOf("Agent's sharper title")).getByRole("button", { name: "Approve" }),
    );

    await waitFor(() => expect(cardOf("Agent's sharper title").textContent).toContain("Stale"));
    expect(within(action()).queryByRole("button", { name: "Approve" })).toBeNull();
    expect(action().textContent).not.toContain("The work item changed after this proposal");
    expect(onSave).not.toHaveBeenCalled();
    const expected = ["First turn.", "Agent's sharper title", "Second turn."];
    expect(documentOrder(expected, action())).toEqual(expected);
  });

  test("a hint for the item brings in its new card, and after switching items the old item's cards are gone", async () => {
    const { hint } = mockServices();
    const served: Record<string, WorkItemEditProposal[]> = { "wi-1": [] };
    let answerSecondItem: (cards: WorkItemEditProposal[]) => void = () => {};
    const list = serve((filter) =>
      filter.requestedByWorkItemId === "wi-2"
        ? new Promise((resolve) => {
            answerSecondItem = resolve;
          })
        : filter.requestedByWorkItemId
          ? (served[filter.requestedByWorkItemId] ?? [])
          : [],
    );
    const { rerender } = await renderDialog(makeWorkItem({ status: WorkItemStatus.Done }));
    await waitFor(() => expect(list).toHaveBeenCalledWith({ requestedByWorkItemId: "wi-1" }));

    served["wi-1"] = [makeProposal("First item's card", null)];
    hint("wi-1");

    await waitFor(() => expect(action().textContent).toContain("First item's card"));

    rerender(dialog(makeWorkItem({ id: "wi-2", status: WorkItemStatus.Done })));
    await waitFor(() => expect(list).toHaveBeenCalledWith({ requestedByWorkItemId: "wi-2" }));

    expect(action().textContent).not.toContain("First item's card");
    await act(async () => {
      answerSecondItem([
        makeProposal("Second item's card", null, { id: "p-2", workItemId: "wi-2" }),
      ]);
    });
    await waitFor(() => expect(action().textContent).toContain("Second item's card"));
    expect(action().textContent).not.toContain("First item's card");
  });

  test("a card keeps a reason being typed when its step's turn arrives and it moves under it", async () => {
    const conversation = [aiTurn(1, "Planned.", "exec-1")];
    const { logged } = mockServices(makeRun(), conversation);
    serve(askedByItem([makeProposal("Live card", "exec-2")]));
    await renderDialog(
      makeWorkItem({
        status: WorkItemStatus.Running,
        currentLoopRunId: "run-1",
        latestLoopRunId: "run-1",
      }),
    );
    await waitFor(() => expect(action().textContent).toContain("Live card"));
    await waitFor(() => expect(action().textContent).toContain("Planned."));
    fireEvent.click(within(cardOf("Live card")).getByRole("button", { name: "Reject" }));
    fireEvent.change(within(action()).getByLabelText("Rejection reason (optional)"), {
      target: { value: "Too long" },
    });

    conversation.push(aiTurn(2, "Coded it.", "exec-2"));
    await logged(2);
    await waitFor(() => expect(action().textContent).toContain("Coded it."));

    const expected = ["Planned.", "Coded it.", "Live card", "Live Output"];
    expect(documentOrder(expected, action())).toEqual(expected);
    expect(
      (within(action()).getByLabelText("Rejection reason (optional)") as HTMLTextAreaElement).value,
    ).toBe("Too long");
  });

  test("a card another item's run proposed for this item is in this item's Action tab and in the requester's, and approving it in either decides it", async () => {
    mockServices();
    const forB = makeProposal("A's title for B", "exec-a", {
      id: "p-ab",
      workItemId: "wi-2",
      createdByLoopRunId: "run-a",
      requestedByWorkItemId: "wi-1",
    });
    let decided = false;
    const current = () =>
      decided ? { ...forB, status: "Approved" as const, decidedAt: "2026-09-26T11:00:00Z" } : forB;
    const list = serve((filter) =>
      filter.workItemId === "wi-2" || filter.requestedByWorkItemId === "wi-1" ? [current()] : [],
    );
    const approve = vi.spyOn(requestService, "approve").mockImplementation(async () => {
      decided = true;
      return {} as AiRequest;
    });

    const { rerender } = await renderDialog(
      makeWorkItem({ id: "wi-2", title: "Item B", status: WorkItemStatus.Done }),
    );
    await waitFor(() => expect(list).toHaveBeenCalledWith({ workItemId: "wi-2" }));
    fireEvent.click(screen.getByRole("tab", { name: /Action/ }));
    await waitFor(() => expect(action().textContent).toContain("A's title for B"));

    rerender(dialog(makeWorkItem({ id: "wi-1", title: "Item A", status: WorkItemStatus.Done })));
    await waitFor(() => expect(action().textContent).toContain("A's title for B"));
    fireEvent.click(screen.getByRole("tab", { name: /Action/ }));
    const readsBefore = list.mock.calls.length;

    fireEvent.click(within(cardOf("A's title for B")).getByRole("button", { name: "Approve" }));

    await waitFor(() => expect(cardOf("A's title for B").textContent).toContain("Approved"));
    expect(approve).toHaveBeenCalledWith("p-ab");
    expect(list.mock.calls.length).toBeGreaterThan(readsBefore);
    expect(within(action()).queryByRole("button", { name: "Approve" })).toBeNull();
  });
});

describe("the Action tab's dot", () => {
  test("is on while a request of any kind waits on the item, and off once none does", async () => {
    mockServices();
    const { rerender } = await renderDialog(
      makeWorkItem({ status: WorkItemStatus.Done, pendingRequestCount: 2 }),
    );
    expect(screen.getByRole("tab", { name: "Action, needs you" })).toBeTruthy();

    rerender(dialog(makeWorkItem({ status: WorkItemStatus.Done, pendingRequestCount: 0 })));
    expect(screen.queryByRole("tab", { name: "Action, needs you" })).toBeNull();
  });
});
