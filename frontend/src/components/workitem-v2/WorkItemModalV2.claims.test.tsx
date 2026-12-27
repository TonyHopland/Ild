import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import WorkItemModalV2 from "./WorkItemModalV2";
import { LoopRunStatus, WorkItemStatus, type WorkItem } from "../../types";
import * as signalRHook from "../../hooks/useSignalR";
import * as authServices from "../../services/auth";
import { requestService } from "../../services/requests";
import { heldBy, lapsedFrom } from "../../test-fixtures/claims";
import { runOf, workItem } from "../../test-fixtures/runs";
import { fakeHub, routeEveryHub, stubRunChecks } from "../../test-support";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";

const { workItemService, loopRunService } = authServices;
const refusal = { status: 409, message: "Claimed by Gaming PC", claimedBy: "Gaming PC" };

beforeEach(() => {
  stubRunChecks();
  routeEveryHub(signalRHook, fakeHub());
  vi.spyOn(authServices.repositoryService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.loopTemplateService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.aiAgentService, "getAll").mockResolvedValue([]);
  vi.spyOn(workItemService, "getRuns").mockResolvedValue([]);
  vi.spyOn(workItemService, "getDependents").mockResolvedValue([]);
  vi.spyOn(workItemService, "getDependencies").mockResolvedValue([
    workItem({ id: "wi-0", title: "First" }),
  ]);
  vi.spyOn(workItemService, "getAll").mockResolvedValue([]);
  vi.spyOn(workItemService, "getTurnVariables").mockResolvedValue([]);
  vi.spyOn(requestService, "list").mockResolvedValue([]);
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const atRest: Partial<WorkItem> = {
  currentLoopRunId: null,
  latestLoopRunId: null,
  createdAt: "2026-01-01T00:00:00Z",
};

const dialogOf = (item: WorkItem, onSave = vi.fn()) => (
  <MemoryRouter>
    <WorkItemModalV2 workItem={item} onClose={vi.fn()} onSave={onSave} />
  </MemoryRouter>
);
const show = (item: WorkItem, onSave = vi.fn()) =>
  render(dialogOf(item, onSave), { wrapper: WorkItemHubProvider });

const openTab = (name: RegExp) => fireEvent.click(screen.getByRole("tab", { name }));

describe("an item another ILD holds", () => {
  const held = workItem({
    ...atRest,
    status: WorkItemStatus.HumanFeedback,
    statusReason: "Human Input Needed",
    issueUrl: "https://example.com/issues/1",
    attachments: [
      { id: "a-1", fileName: "notes.txt", contentType: "text/plain", sizeBytes: 3, createdAt: "" },
    ],
    claim: heldBy("Gaming PC", { url: "https://gaming.example" }),
  });

  test("says who holds it once and offers nothing that would change it", async () => {
    show(held);

    await screen.findByText(/First$/);
    expect(screen.getAllByText(/^You can read it here, but not change it/)).toHaveLength(1);
    expect(screen.getByRole("link", { name: "Gaming PC" }).getAttribute("href")).toBe(
      "https://gaming.example/taskboard/wi-1",
    );
    const usable = screen
      .getAllByRole("button")
      .filter((b) => !(b as HTMLButtonElement).disabled)
      .map((b) => b.getAttribute("aria-label") ?? b.textContent);
    expect(usable).toEqual(["Close", "Download notes.txt"]);
    for (const radio of screen.getAllByRole("radio"))
      expect((radio as HTMLInputElement).disabled).toBe(true);
  });

  test("its Action and Runs tabs say where the run is, and an earlier run here can only be read", async () => {
    const earlier = runOf({ id: "run-old", status: LoopRunStatus.Failed, isPaused: false });
    vi.spyOn(loopRunService, "getById").mockResolvedValue(earlier);
    const { rerender } = show(held);

    openTab(/^Action/);
    expect(screen.getAllByText("This run is on Gaming PC").length).toBe(2);

    vi.mocked(workItemService.getRuns).mockResolvedValue([earlier]);
    rerender(dialogOf({ ...held }));
    openTab(/^Runs/);
    expect(await screen.findByText(/These are earlier runs on this ILD/)).toBeTruthy();
    fireEvent.click(await screen.findByRole("button", { name: "Run actions" }));
    expect(screen.queryByRole("button", { name: /^Pin/ })).toBeNull();
    expect(screen.getAllByRole("menuitem").map((i) => i.textContent)).toEqual([
      "Network log of this run",
      "Network log of this work item",
    ]);
  });
});

describe("an item whose ILD stopped answering", () => {
  const lapsed = workItem({
    ...atRest,
    status: WorkItemStatus.HumanFeedback,
    statusReason:
      "Gaming PC stopped answering. This item has a pull request: https://example.com/pr/7",
    pullRequests: [{ url: "https://example.com/pr/7", merged: false } as never],
    claim: lapsedFrom("Gaming PC"),
  });

  test("links its pull request and can be requeued without a run here", async () => {
    const requeued = { ...lapsed, status: WorkItemStatus.WorkQueue, claim: null };
    const move = vi.spyOn(workItemService, "moveTo").mockResolvedValue(requeued);
    const onSave = vi.fn();
    show(lapsed, onSave);

    expect(screen.getByText("Gaming PC stopped answering")).toBeTruthy();
    expect(screen.queryByRole("button", { name: /^Clean up/ })).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Requeue" }));

    await waitFor(() => expect(onSave).toHaveBeenCalledWith(requeued));
    expect(move).toHaveBeenCalledWith("wi-1", WorkItemStatus.WorkQueue);
  });

  test("says that an item back in the queue was held by it", () => {
    show({ ...lapsed, status: WorkItemStatus.WorkQueue });

    expect(screen.getByRole("note").textContent).toContain("so the item is back in the queue");
  });

  test("a refused move says why beside the buttons", async () => {
    vi.spyOn(workItemService, "moveTo").mockRejectedValue({
      status: 503,
      message: "The WorkItem Server did not answer. Nothing was changed.",
    });
    show(lapsed);

    fireEvent.click(screen.getByRole("button", { name: "Move to Backlog" }));

    expect((await screen.findByRole("alert")).textContent).toBe(
      "The WorkItem Server did not answer. Nothing was changed.",
    );
  });
});

describe("a change refused because another ILD took the item meanwhile", () => {
  test("keeps saying so where the move was pressed once the item shows as taken", async () => {
    const waiting = workItem({ ...atRest, status: WorkItemStatus.Backlog });
    vi.spyOn(workItemService, "moveTo").mockRejectedValue(refusal);
    const { rerender } = show(waiting);

    fireEvent.click(screen.getByRole("button", { name: "Move to Work queue" }));
    await screen.findByRole("alert");
    rerender(dialogOf({ ...waiting, status: WorkItemStatus.Running, claim: heldBy("Gaming PC") }));

    expect(screen.getByRole("alert").textContent).toBe("Claimed by Gaming PC");
    expect(screen.queryByRole("button", { name: "Move to Work queue" })).toBeNull();
  });

  test("keeps the issue being linked, with the refusal beside it", async () => {
    const waiting = workItem({ ...atRest, status: WorkItemStatus.Backlog });
    vi.spyOn(workItemService, "linkIssue").mockRejectedValue(refusal);
    const { rerender } = show(waiting);

    fireEvent.click(screen.getByRole("button", { name: "Link issue" }));
    fireEvent.change(screen.getByLabelText("Issue URL"), {
      target: { value: "https://example.com/issues/9" },
    });
    fireEvent.click(screen.getByRole("button", { name: "Link" }));
    await screen.findByRole("alert");
    rerender(dialogOf({ ...waiting, claim: heldBy("Gaming PC") }));

    expect(screen.getByRole("alert").textContent).toBe("Claimed by Gaming PC");
    expect((screen.getByLabelText("Issue URL") as HTMLInputElement).value).toBe(
      "https://example.com/issues/9",
    );
  });
});

test("an item this ILD holds shows nothing about claims", () => {
  const claim = { ...heldBy("This one"), isMine: true };
  show(workItem({ ...atRest, status: WorkItemStatus.Backlog, claim }));

  expect(screen.queryByRole("note")).toBeNull();
  expect(screen.getByRole("button", { name: "Edit" })).toBeTruthy();
});

test("a Ready item whose branch is in use says so, and starting it by hand is not offered", () => {
  show(
    workItem({
      ...atRest,
      status: WorkItemStatus.Ready,
      branchNameOverride: "feature/x",
      branchHold: { reason: "The branch feature/x is in use by #12" },
      repositoryParallelismHold: { inProgress: 1, limit: 1 },
    }),
  );

  expect(screen.getByText("Waiting for branch feature/x")).toBeTruthy();
  expect(screen.getByText("The branch feature/x is in use by #12")).toBeTruthy();
  expect(screen.queryByRole("button", { name: /^Start/ })).toBeNull();
});
