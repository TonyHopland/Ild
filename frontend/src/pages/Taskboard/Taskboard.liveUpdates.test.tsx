import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, within, cleanup, waitFor, act, fireEvent } from "@testing-library/react";
import { MemoryRouter, Routes, Route } from "react-router";
import Taskboard from "./index";
import {
  fakeHub,
  mockTaskboardServer,
  routeHubs,
  signalRHub,
  deferred,
  flushPromises,
} from "../../test-support";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";
import { WorkItemStatus, WorkItem, Repository } from "../../types";
import * as authServices from "../../services/auth";
import { api } from "../../services/api";
import * as signalRHook from "../../hooks/useSignalR";

vi.mock("../../hooks/useSignalR", async () =>
  (await import("../../test-support")).fakeSignalRModule(),
);

beforeEach(() => {
  signalRHub.reset();
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

function makeItem(id: string, tags: string[]): WorkItem {
  return {
    id,
    title: id,
    description: "",
    status: WorkItemStatus.Backlog,
    priority: 0,
    tags,
    loopTemplateId: "tmpl-1",
    loopTemplateVersion: "v1",
    repositoryId: "repo-1",
    prUrl: null,
    pullRequestBranch: null,
    humanFeedbackReason: null,
    humanFeedbackActions: null,
    createdAt: "2026-01-01T00:00:00Z",
    startedAt: null,
    completedAt: null,
    currentLoopRunId: null,
    dependencyIds: [],
    dependentIds: [],
  };
}

function makeRepo(n: number): Repository {
  return {
    id: `repo-${n}`,
    name: `Repo ${String(n).padStart(4, "0")}`,
    remoteProviderId: "rp-1",
    cloneUrl: "https://example.com/repo.git",
    defaultBranch: "main",
    worktreesPath: null,
    defaultIntakeStatus: WorkItemStatus.Backlog,
    createdAt: "2025-01-01T00:00:00Z",
  };
}

function mockBoard(items: WorkItem[], repositories: Repository[] = [makeRepo(1)]) {
  const server = mockTaskboardServer(items);
  vi.spyOn(authServices.workItemService, "getById").mockImplementation(async (id: string) => ({
    ...server.items.find((wi) => wi.id === id)!,
  }));
  const getRepositories = vi
    .spyOn(authServices.repositoryService, "getAll")
    .mockImplementation(async (opts) =>
      repositories.slice(opts?.skip ?? 0, (opts?.skip ?? 0) + (opts?.take ?? 100)),
    );
  vi.spyOn(authServices.loopTemplateService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.settingsService, "get").mockResolvedValue({
    key: "scheduler.isPaused",
    value: "false",
  });
  return { server, emit: signalRHub.emit, getRepositories };
}

function renderTaskboard() {
  return render(
    <MemoryRouter initialEntries={["/taskboard"]}>
      <Routes>
        <Route path="/taskboard" element={<Taskboard />} />
        <Route path="/taskboard/:workItemId" element={<Taskboard />} />
      </Routes>
    </MemoryRouter>,
    { wrapper: WorkItemHubProvider },
  );
}

function chips(): string[] {
  const group = screen.queryByRole("group", { name: "Filter by tag" });
  return group
    ? within(group)
        .getAllByRole("button")
        .map((chip) => chip.textContent ?? "")
    : [];
}

function backlogTitles(): string[] {
  const column = screen.getByText("Backlog").closest(".taskboard-column") as HTMLElement;
  return Array.from(column.querySelectorAll(".work-item-card")).map(
    (card) => card.getAttribute("aria-label")!.split(", status ")[0],
  );
}

describe("Taskboard filter options", () => {
  test("the repository options list every repository, past the server's per-request cap", async () => {
    const repositories = Array.from({ length: 501 }, (_, n) => makeRepo(n));
    const { getRepositories } = mockBoard([], repositories);

    renderTaskboard();

    const select = await screen.findByRole<HTMLSelectElement>("combobox", {
      name: "Filter by repository",
    });
    // Role queries over this many options are slow enough in jsdom to time the test out.
    await waitFor(() => expect(select.options).toHaveLength(502));
    expect(select.options[501].textContent).toBe("Repo 0500");
    expect(getRepositories.mock.calls.map(([opts]) => opts)).toEqual([
      { skip: 0, take: 500 },
      { skip: 500, take: 500 },
    ]);
  });

  test("a tag whose last use is edited away leaves the chips, unless it is selected", async () => {
    const { server, emit } = mockBoard([makeItem("a", ["keep", "gone"]), makeItem("b", ["held"])]);

    renderTaskboard();
    await waitFor(() => expect(chips()).toEqual(["gone", "held", "keep"]));
    fireEvent.click(screen.getByRole("button", { name: "held" }));

    // Another client drops the only use of "gone" and of the selected "held".
    server.items[0] = { ...server.items[0], tags: ["keep"] };
    server.items[1] = { ...server.items[1], tags: [] };
    await emit("WorkItemStateChanged", edited("a"));

    await waitFor(() => expect(chips()).toEqual(["held", "keep"]));
    expect(screen.getByRole("button", { name: "held" }).getAttribute("aria-pressed")).toBe("true");
  });

  test("a selected tag stays one active chip when the server lists it in another case", async () => {
    const { server, emit } = mockBoard([makeItem("a", ["frontend"])]);

    renderTaskboard();
    await waitFor(() => expect(chips()).toEqual(["frontend"]));
    fireEvent.click(screen.getByRole("button", { name: "frontend" }));

    server.items.push(makeItem("b", ["Frontend"]));
    await emit("WorkItemStateChanged", edited("b"));

    await waitFor(() => expect(chips()).toEqual(["Frontend"]));
    const chip = screen.getByRole("button", { name: "Frontend" });
    expect(chip.getAttribute("aria-pressed")).toBe("true");
    fireEvent.click(chip);
    expect(chip.getAttribute("aria-pressed")).toBe("false");
  });

  test("tags are re-read with one request in flight and one follow-up", async () => {
    const { server, emit } = mockBoard([makeItem("a", ["one"]), makeItem("b", ["two"])]);
    const held: ReturnType<typeof deferred<void>>[] = [];
    let armed = false;
    server.getTags.mockImplementation(async () => {
      if (armed) {
        const hold = deferred<void>();
        held.push(hold);
        await hold.promise;
      }
      return server.tags();
    });

    renderTaskboard();
    await waitFor(() => expect(chips()).toEqual(["one", "two"]));
    armed = true;
    const before = server.getTags.mock.calls.length;

    await emit("WorkItemStateChanged", edited("a"));
    await waitFor(() => expect(server.getTags.mock.calls.length).toBe(before + 1));
    // Changes land while that read is out; its answer predates them.
    server.items[0] = { ...server.items[0], tags: [] };
    await emit("WorkItemStateChanged", edited("a"));
    await emit("WorkItemStateChanged", edited("b"));
    await flushPromises();
    expect(server.getTags.mock.calls.length).toBe(before + 1);

    await act(async () => held[0].resolve());
    await waitFor(() => expect(server.getTags.mock.calls.length).toBe(before + 2));
    await flushPromises();
    expect(server.getTags.mock.calls.length).toBe(before + 2);

    armed = false;
    await act(async () => held[1].resolve());
    await waitFor(() => expect(chips()).toEqual(["two"]));
  });
});

describe("Taskboard live updates", () => {
  test("run, preview and edit-proposal events refresh the card without reconciling totals or tags", async () => {
    const { server, emit } = mockBoard([makeItem("a", ["one"])]);

    renderTaskboard();
    await waitFor(() => expect(chips()).toEqual(["one"]));
    const before = server.getTags.mock.calls.length;
    const countsBefore = server.getCounts.mock.calls.length;

    server.items[0] = { ...server.items[0], title: "a, next step" };
    await emit("WorkItemRunProgressed", { workItemId: "a" });
    await emit("PreviewStateChanged", { workItemId: "a" });
    await emit("RequestCreated", { requestId: "r-1", kind: "workItemEdit", workItemId: "a" });

    await waitFor(() =>
      expect(screen.getByRole("button", { name: /^a, next step,/ })).toBeTruthy(),
    );
    await flushPromises();
    expect(server.getTags.mock.calls.length).toBe(before);
    expect(server.getCounts.mock.calls.length).toBe(countsBefore);

    // A run event for an item the board never placed adds no card it cannot count.
    server.items.push({ ...makeItem("unheard", []), createdAt: "2026-02-01T00:00:00Z" });
    await emit("WorkItemRunProgressed", { workItemId: "unheard" });
    await flushPromises();
    expect(screen.queryByRole("button", { name: /^unheard,/ })).toBeNull();
    expect(server.getCounts.mock.calls.length).toBe(countsBefore);
  });

  test("a PR status event re-syncs a parked card and updates its CI badge", async () => {
    const parked = {
      ...makeItem("a", []),
      status: WorkItemStatus.HumanFeedback,
      humanFeedbackReason: "PR Awaiting Merge",
      prStatus: {
        state: "open",
        merged: false,
        mergeable: true,
        mergeableState: null,
        ci: "Failed" as const,
        approved: false,
        changesRequested: false,
      },
    };
    const { server, emit } = mockBoard([parked]);

    renderTaskboard();
    await waitFor(() => expect(screen.getByText("CI failed")).toBeTruthy());

    server.items[0] = { ...parked, prStatus: { ...parked.prStatus, ci: "Pending" } };
    await emit("WorkItemPrStatusChanged", { workItemId: "a" });

    await waitFor(() => expect(screen.getByText("CI running")).toBeTruthy());
    expect(screen.queryByText("CI failed")).toBeNull();
  });

  test("an edit still reconciles totals and tags when a run event's fetch supersedes its own", async () => {
    const { server, emit } = mockBoard([makeItem("a", ["one", "gone"])]);

    renderTaskboard();
    await waitFor(() => expect(chips()).toEqual(["gone", "one"]));
    // No delayed re-sync may stand in for the fetch that carries the edit.
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    try {
      server.items[0] = { ...server.items[0], tags: ["one"] };
      const countsBefore = server.getCounts.mock.calls.length;
      const editFetch = deferred<WorkItem>();
      vi.mocked(authServices.workItemService.getById)
        .mockImplementationOnce(() => editFetch.promise)
        .mockImplementation(async (id: string) => ({
          ...server.items.find((wi) => wi.id === id)!,
        }));

      await emit("WorkItemStateChanged", edited("a"));
      await emit("WorkItemRunProgressed", { workItemId: "a" });
      await flushPromises();

      expect(chips()).toEqual(["one"]);
      expect(server.getCounts.mock.calls.length).toBe(countsBefore + 1);
      await act(async () => editFetch.resolve({ ...server.items[0] }));
    } finally {
      vi.useRealTimers();
    }
  });

  test("a stream of run-progress events during Load more neither discards nor retries the page", async () => {
    const { server, emit } = mockBoard(
      Array.from({ length: 25 }, (_, n) => makeItem(`b${String(n).padStart(2, "0")}`, [])),
    );
    renderTaskboard();
    await waitFor(() => expect(backlogTitles()).toHaveLength(20));
    const nextPage = deferred<void>();
    server.getPage.mockImplementationOnce(async (q) => {
      const page = server.page(q);
      await nextPage.promise;
      return page;
    });
    const pagesBefore = server.getPage.mock.calls.length;

    fireEvent.click(screen.getByRole("button", { name: "Load more" }));
    for (let step = 1; step <= 3; step++) {
      server.items[10] = { ...server.items[10], title: `b10, step ${step}` };
      await emit("WorkItemRunProgressed", { workItemId: "b10" });
    }
    await waitFor(() => expect(backlogTitles()).toContain("b10, step 3"));
    await act(async () => nextPage.resolve());

    await waitFor(() => expect(backlogTitles()).toHaveLength(25));
    await flushPromises();
    expect(server.getPage.mock.calls.slice(pagesBefore).map(([q]) => [q.skip, q.take])).toEqual([
      [20, 20],
    ]);
    expect(backlogTitles()).toContain("b10, step 3");
  });

  test("inside the app's work-item hub provider the board listens on the shared connection and opens none of its own", async () => {
    const { server } = mockBoard([makeItem("a", [])]);
    const shared = fakeHub();
    const asked = routeHubs(signalRHook, { "/hubs/work-item": shared });

    render(
      <MemoryRouter initialEntries={["/taskboard"]}>
        <WorkItemHubProvider>
          <Routes>
            <Route path="/taskboard" element={<Taskboard />} />
          </Routes>
        </WorkItemHubProvider>
      </MemoryRouter>,
    );
    await waitFor(() => expect(backlogTitles()).toEqual(["a"]));

    server.items[0] = { ...server.items[0], title: "a, next step" };
    await shared.emit("WorkItemRunProgressed", { workItemId: "a" });

    await waitFor(() => expect(backlogTitles()).toEqual(["a, next step"]));
    expect(asked.filter((url) => url !== null)).toEqual(["/hubs/work-item"]);
  });

  test("run events in quick succession leave the card on the last step, not on a read sent before them", async () => {
    const running = {
      ...makeItem("a", []),
      status: WorkItemStatus.Running,
      currentNodeLabel: "Start",
    };
    const { emit } = mockBoard([running]);
    vi.mocked(authServices.workItemService.getById).mockRestore();

    renderTaskboard();
    await waitFor(() => expect(screen.getByText("Start")).toBeTruthy());

    // The server answers with the step the run is on when the request arrives.
    let step = "Save Plan";
    const first = deferred<void>();
    let sent = 0;
    vi.spyOn(api, "get").mockImplementation((async (endpoint: string) => {
      if (endpoint !== "/workitems/a") throw new Error(`unexpected ${endpoint}`);
      const read = { ...running, currentNodeLabel: step };
      if (sent++ === 0) await first.promise;
      return read;
    }) as typeof api.get);

    await emit("WorkItemRunProgressed", { workItemId: "a" });
    step = "Develop Brief";
    await emit("WorkItemRunProgressed", { workItemId: "a" });
    step = "Develop";
    await emit("WorkItemRunProgressed", { workItemId: "a" });
    await act(async () => first.resolve());

    await waitFor(() => expect(screen.getByText("Develop")).toBeTruthy());
    expect(screen.queryByText("Save Plan")).toBeNull();
  });
});

/** The event an edit, or a create, of a Backlog item broadcasts. */
function edited(workItemId: string) {
  return { workItemId, oldStatus: "Backlog", newStatus: "Backlog" };
}
