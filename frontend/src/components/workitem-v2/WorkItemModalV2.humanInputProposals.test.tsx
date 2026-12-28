import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { render, cleanup, waitFor, within, fireEvent, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import WorkItemModalV2 from "./WorkItemModalV2";
import { LoopRun, LoopRunStatus, WorkItem, WorkItemStatus } from "../../types";
import * as signalRHook from "../../hooks/useSignalR";
import * as authServices from "../../services/auth";
import { fakeHub, reply, stubFetch, routeEveryHub, stubRunChecks } from "../../test-support";
import { requestOfHumanInput, type HumanInputProposal } from "../../test-support.requests";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";

beforeEach(stubRunChecks);

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  localStorage.clear();
});

const MB = 1024 * 1024;
const LIST = "/api/v1/requests";

function makeWorkItem(overrides: Partial<WorkItem> = {}): WorkItem {
  return {
    id: "wi-1",
    title: "Old title",
    description: "The original description.",
    status: WorkItemStatus.Done,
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
    latestLoopRunId: "run-1",
    ...overrides,
  };
}

/** run-1, waiting at the Human node on its question "exec-1". */
function makeRun(): LoopRun {
  return {
    id: "run-1",
    workItemId: "wi-1",
    loopTemplateId: "tmpl-1",
    templateVersion: 1,
    status: LoopRunStatus.WaitingHuman,
    currentNodeId: "node-1",
    waitingRunNodeId: "exec-1",
    isPaused: false,
    nodeExecutionCount: 1,
    startedAt: "2026-09-26T09:00:00Z",
    completedAt: null,
    nodes: [],
  };
}

/** A suggestion for run-1's question, told apart by its rationale. */
function suggestion(
  rationale: string,
  overrides: Partial<HumanInputProposal> = {},
): HumanInputProposal {
  return {
    id: `hp-${rationale}`,
    workItemId: "wi-1",
    runId: "run-1",
    runNodeId: "exec-1",
    output: "OnSuccess",
    text: "Ship it.",
    rationale,
    status: "Pending",
    rejectionReason: null,
    decidedBy: null,
    createdAt: "2026-10-01T10:00:00Z",
    decidedAt: null,
    createdByLoopRunId: "run-9",
    createdByChatSessionId: null,
    ...overrides,
  };
}

/** Answers the item's suggestion listing with `served`; everything else the dialog fetches past the mocked services fails. */
function stubSuggestions(served: HumanInputProposal[]) {
  stubFetch((call) => {
    if (call.method !== "GET" || call.path !== LIST) return reply(404, { error: "not stubbed" });
    return reply(
      200,
      call.query.get("workItemId") === "wi-1" ? served.map(requestOfHumanInput) : [],
    );
  });
}

function mockServices() {
  routeEveryHub(signalRHook, fakeHub());
  vi.spyOn(authServices.repositoryService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.loopTemplateService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.aiAgentService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getRuns").mockResolvedValue([makeRun()]);
  vi.spyOn(authServices.workItemService, "getDependencies").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getTurnVariables").mockResolvedValue([]);
  vi.spyOn(authServices.loopRunService, "getById").mockResolvedValue(makeRun());
  vi.spyOn(authServices.loopRunService, "getConversation").mockResolvedValue({
    runId: "run-1",
    messages: [],
    lastEventId: null,
  });
  vi.spyOn(authServices.loopRunService, "getEvents").mockResolvedValue({
    entries: [],
    nextCursor: 0,
  } as unknown as Awaited<ReturnType<typeof authServices.loopRunService.getEvents>>);
  vi.spyOn(authServices.settingsService, "getAttachmentLimits").mockResolvedValue({
    maxBytesPerFile: 25 * MB,
    maxFilesPerRequest: 10,
    maxTotalBytesPerWorkItem: 250 * MB,
  });
}

const action = () => document.getElementById("wiv2-panel-action") as HTMLElement;

async function openAction() {
  render(
    <MemoryRouter>
      <WorkItemModalV2 workItem={makeWorkItem()} onClose={vi.fn()} onSave={vi.fn()} />
    </MemoryRouter>,
    { wrapper: WorkItemHubProvider },
  );
  fireEvent.click(screen.getByRole("tab", { name: /^Action/ }));
}

const cardOf = (rationale: string) =>
  within(action()).getByText(rationale).closest(".proposal-card") as HTMLElement;

describe("human input suggestions in the Action tab", () => {
  test("answers from a run and a chat to the open question can be decided, and ones for a question this run has left or another run asked are shown but cannot", async () => {
    mockServices();
    stubSuggestions([
      suggestion("From a loop run"),
      suggestion("From a chat", {
        output: "Rework",
        text: "",
        createdByLoopRunId: null,
        createdByChatSessionId: "chat-1",
      }),
      suggestion("For a question already answered", { runNodeId: "exec-0" }),
      suggestion("About an earlier run", { runId: "run-0", runNodeId: "exec-0" }),
    ]);

    await openAction();

    await waitFor(() => expect(action().textContent).toContain("From a loop run"));
    const approveOn = (rationale: string) =>
      within(cardOf(rationale)).queryByRole("button", { name: "Approve" });
    expect(approveOn("From a loop run")).toBeTruthy();
    expect(approveOn("From a chat")).toBeTruthy();
    expect(cardOf("From a chat").textContent).toContain("No comment");
    expect(cardOf("From a chat").textContent).toContain("Rework");
    expect(cardOf("For a question already answered")).toBeTruthy();
    expect(approveOn("For a question already answered")).toBeNull();
    expect(cardOf("About an earlier run")).toBeTruthy();
    expect(approveOn("About an earlier run")).toBeNull();
  });
});
