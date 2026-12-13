import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { render, cleanup, waitFor, within, fireEvent, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import WorkItemModalV2 from "./WorkItemModalV2";
import { LoopRun, LoopRunStatus, WorkItem, WorkItemStatus } from "../../types";
import type { AiRequest } from "../../types";
import * as signalRHook from "../../hooks/useSignalR";
import * as authServices from "../../services/auth";
import { fakeHub, reply, stubFetch, routeEveryHub, stubRunChecks } from "../../test-support";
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

function makeWorkItem(): WorkItem {
  return {
    id: "wi-1",
    title: "Linked",
    description: "",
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
    completedAt: "2025-01-02T00:00:00Z",
    currentLoopRunId: null,
    dependencyIds: [],
    dependentIds: [],
    attachments: [],
    latestLoopRunId: "run-1",
    issueUrl: "https://github.example.test/o/r/issues/7",
  };
}

function finishedRun(): LoopRun {
  return {
    id: "run-1",
    workItemId: "wi-1",
    loopTemplateId: "tmpl-1",
    templateVersion: 1,
    status: LoopRunStatus.Completed,
    currentNodeId: null,
    waitingRunNodeId: null,
    isPaused: false,
    nodeExecutionCount: 1,
    startedAt: "2026-09-26T09:00:00Z",
    completedAt: "2026-09-26T10:00:00Z",
    nodes: [],
  } as unknown as LoopRun;
}

function requester(kind: "run" | "chat", id: string): AiRequest["requester"] {
  return {
    kind,
    id,
    detail: null,
    workItemId: null,
    runNodeId: null,
    chatReplySequence: null,
    ownerName: null,
    grantName: null,
    linkable: false,
  };
}

function comment(body: string, overrides: Partial<AiRequest> = {}): AiRequest {
  return {
    id: `ic-${body}`,
    kind: "issueComment",
    workItemId: "wi-1",
    requester: requester("chat", "chat-1"),
    payload: { issueUrl: "https://github.example.test/o/r/issues/7", body },
    snapshot: null,
    details: null,
    state: "pending",
    superseded: false,
    decidedBy: null,
    decidedAt: null,
    reason: null,
    outcome: null,
    failureMessage: null,
    createdAt: "2026-10-01T10:00:00Z",
    ...overrides,
  };
}

function mockServices() {
  const hub = fakeHub();
  routeEveryHub(signalRHook, hub);
  vi.spyOn(authServices.repositoryService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.loopTemplateService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.aiProviderService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getRuns").mockResolvedValue([finishedRun()]);
  vi.spyOn(authServices.workItemService, "getDependencies").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getTurnVariables").mockResolvedValue([]);
  vi.spyOn(authServices.loopRunService, "getById").mockResolvedValue(finishedRun());
  vi.spyOn(authServices.loopRunService, "getConversation").mockResolvedValue({
    runId: "run-1",
    messages: [],
    lastEventId: null,
  });
  vi.spyOn(authServices.loopRunService, "getEvents").mockResolvedValue({
    entries: [],
    nextCursor: 0,
  } as unknown as Awaited<ReturnType<typeof authServices.loopRunService.getEvents>>);
  vi.spyOn(authServices.workItemService, "listEditProposals").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "listRequestedEditProposals").mockResolvedValue([]);
  vi.spyOn(authServices.settingsService, "getAttachmentLimits").mockResolvedValue({
    maxBytesPerFile: 25 * MB,
    maxFilesPerRequest: 10,
    maxTotalBytesPerWorkItem: 250 * MB,
  });
}

describe("issue comment suggestions in the Action tab of a work item whose runs have all finished", () => {
  test("a chat's pending and an earlier run's decided suggestion both show, and the pending one can be approved", async () => {
    mockServices();
    const calls = stubFetch((call) => {
      if (call.method === "GET" && call.path === LIST)
        return reply(200, [
          comment("From a chat"),
          comment("From an earlier run", {
            state: "approved",
            decidedBy: { kind: "human", name: "ada" },
            outcome: "https://github.example.test/o/r/issues/7#issuecomment-1",
            requester: requester("run", "run-0"),
          }),
        ]);
      if (call.method === "POST" && call.path === `${LIST}/ic-From a chat/approve`)
        return reply(200, {});
      return reply(404, { error: "not stubbed" });
    });

    render(
      <MemoryRouter>
        <WorkItemModalV2 workItem={makeWorkItem()} onClose={vi.fn()} onSave={vi.fn()} />
      </MemoryRouter>,
      { wrapper: WorkItemHubProvider },
    );
    fireEvent.click(screen.getByRole("tab", { name: /^Action/ }));

    const action = () => document.getElementById("wiv2-panel-action") as HTMLElement;
    await waitFor(() => expect(action().textContent).toContain("From a chat"));
    expect(action().textContent).toContain("From an earlier run");
    expect(action().textContent).toContain("Posted by ada");
    expect(within(action()).queryByText("No action required.")).toBeNull();

    fireEvent.click(within(action()).getByRole("button", { name: "Approve" }));
    await waitFor(() =>
      expect(calls.some((c) => c.method === "POST" && c.path.endsWith("/approve"))).toBe(true),
    );
  });
});
