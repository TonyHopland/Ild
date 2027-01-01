import { afterEach, describe, expect, onTestFinished, test, vi } from "vite-plus/test";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, useLocation } from "react-router";
import NeedsYou from "./index";
import { setSubmitDefaultOnEnter } from "../../hooks/useSubmitDefaultOnEnter";
import MenuButton from "../../components/MenuButton";
import * as signalRHook from "../../hooks/useSignalR";
import { NeedsYouProviders } from "../../test-support.needsYou";
import { fakeHub, reply, routeEveryHub, stubFetch } from "../../test-support";
import { makeRequest } from "../../test-support.requests";
import { parkedRun, stageParkedNode } from "../../test-support.parkedNode";
import { heldBy } from "../../test-fixtures/claims";
import { NodeType, WorkItemStatus, type AiRequest, type WorkItem } from "../../types";

function LocationProbe() {
  const { search } = useLocation();
  return <output data-testid="search">{decodeURIComponent(search)}</output>;
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  vi.useRealTimers();
});

/** Only the date is faked, so `waitFor` still works. */
const fakeClock = () => vi.useFakeTimers({ toFake: ["Date"] });
const passTheHold = () => vi.setSystemTime(Date.now() + 1000);

const parkedItem = (id: string, repositoryId: string): WorkItem =>
  ({
    id,
    title: `Item ${id}`,
    status: WorkItemStatus.HumanFeedback,
    humanFeedbackReason: "Node Failed",
    repositoryId,
    createdAt: "2026-10-01T08:00:00Z",
  }) as WorkItem;

const mergeRequest = (id: string, createdAt: string) =>
  makeRequest({
    id,
    kind: "merge",
    workItemId: `wi-${id}`,
    repositoryId: "repo-1",
    createdAt,
    payload: { prUrl: "https://forge.test/o/r/pull/3", headSha: "abcdef0123456789" },
  });

const ids = () =>
  screen.queryAllByTestId("inbox-row").map((el) => el.getAttribute("data-entry-id"));

/** What the work items behind the listed requests carry, for search and tags. */
const unlisted: Record<string, Partial<WorkItem>> = {
  "wi-1": { id: "wi-1", title: "Rename the exporter", tags: ["ui"] },
};

function renderPage(address = "/needs-you", request?: () => Response) {
  routeEveryHub(signalRHook, fakeHub());
  stubFetch((call) => {
    if (request && call.path === "/api/v1/requests/old") return request();
    if (call.path === "/api/v1/requests")
      return reply(200, [
        makeRequest({
          id: "edit",
          workItemId: "wi-1",
          repositoryId: "repo-1",
          createdAt: "2026-10-01T12:00:00Z",
        }),
        makeRequest({
          id: "gv",
          kind: "globalVariable",
          workItemId: null,
          repositoryId: null,
          payload: { name: "STYLE", value: "x" },
          createdAt: "2026-10-01T11:00:00Z",
        }),
        makeRequest({
          id: "pr",
          kind: "openPr",
          workItemId: "wi-2",
          repositoryId: "repo-2",
          createdAt: "2026-10-01T10:00:00Z",
          payload: { branch: "b", target: "main", title: "T", body: "" },
        }),
      ]);
    if (call.path === "/api/v1/workitems/page")
      return reply(200, {
        items: [parkedItem("wi-2", "repo-2"), parkedItem("wi-3", "repo-1")],
        total: 2,
      });
    if (call.path === "/api/v1/workitems/tags") return reply(200, ["ui"]);
    const item = unlisted[call.path.replace("/api/v1/workitems/", "")];
    if (item) return reply(200, item);
    if (call.path === "/api/v1/repositories")
      return reply(200, [
        { id: "repo-1", name: "Alpha" },
        { id: "repo-2", name: "Beta" },
        { id: "repo-3", name: "Gamma" },
      ]);
    return reply(404, { error: "not stubbed" });
  });
  render(
    <MemoryRouter initialEntries={[address]}>
      <NeedsYou />
      <LocationProbe />
    </MemoryRouter>,
    { wrapper: NeedsYouProviders },
  );
}

describe("the Needs you page", () => {
  test("lists every pending request and every parked run once, with agent requests in their own section", async () => {
    renderPage();

    await screen.findAllByTestId("inbox-row");
    const order = screen.getAllByTestId("inbox-row").map((el) => el.getAttribute("data-entry-id"));
    // The open PR request parks wi-2, so wi-2 is listed once, as the request.
    expect(order).toEqual(["request:pr", "parked:wi-3", "request:edit", "request:gv"]);
    expect(screen.getByRole("heading", { name: /Waiting for you/ })).toBeTruthy();
    expect(screen.getByRole("heading", { name: /Agent requests/ })).toBeTruthy();
    // The first row is selected, and its request is answered in the detail.
    expect(await screen.findAllByTestId("request-card")).toHaveLength(1);
    expect(screen.getByTestId("request-card").getAttribute("data-request-kind")).toBe("openPr");
  });

  test("J and K move the selection, and it is kept in the address", async () => {
    renderPage();
    await screen.findAllByTestId("inbox-row");
    const selected = () =>
      document
        .querySelector('[data-testid="inbox-row"][aria-current="true"]')
        ?.getAttribute("data-entry-id");
    await waitFor(() => expect(selected()).toBe("request:pr"));

    fireEvent.keyDown(window, { key: "j" });
    expect(selected()).toBe("parked:wi-3");
    expect(screen.getByTestId("search").textContent).toBe("?item=parked:wi-3");
    fireEvent.keyDown(window, { key: "J" });
    expect(selected()).toBe("request:edit");
    expect(screen.getByTestId("request-card").getAttribute("data-request-kind")).toBe(
      "workItemEdit",
    );
    fireEvent.keyDown(window, { key: "k" });
    expect(selected()).toBe("parked:wi-3");
  });

  test("J pressed as soon as the first row is shown selected moves on from it", async () => {
    const pressed = new MutationObserver(() => {
      if (!document.querySelector('[data-testid="inbox-row"][aria-current="true"]')) return;
      pressed.disconnect();
      fireEvent.keyDown(window, { key: "j" });
    });
    pressed.observe(document.body, { subtree: true, childList: true, attributes: true });
    onTestFinished(() => pressed.disconnect());

    renderPage();

    await waitFor(() => expect(screen.getByTestId("search").textContent).toBe("?item=parked:wi-3"));
  });

  test("a row can be picked, and the key is ignored while typing", async () => {
    renderPage();
    const rows = await screen.findAllByTestId("inbox-row");

    fireEvent.click(rows[3]);
    expect(rows[3].getAttribute("aria-current")).toBe("true");

    const field = document.createElement("input");
    document.body.append(field);
    fireEvent.keyDown(field, { key: "k" });
    field.remove();
    expect(rows[3].getAttribute("aria-current")).toBe("true");
  });

  test("a repository narrows the list to what concerns it, and a request with no work item is hidden", async () => {
    renderPage();
    await screen.findAllByTestId("inbox-row");
    await screen.findByRole("option", { name: "Alpha" });

    fireEvent.change(screen.getByLabelText("Filter by repository"), {
      target: { value: "repo-1" },
    });

    expect(ids()).toEqual(["parked:wi-3", "request:edit"]);
  });

  test("search matches the work item a request is about, and Clear filters shows all again", async () => {
    renderPage();
    await screen.findAllByTestId("inbox-row");

    fireEvent.change(screen.getByLabelText("Search work items"), {
      target: { value: "exporter" },
    });

    await waitFor(() => expect(ids()).toEqual(["request:edit"]));
    fireEvent.click(screen.getByRole("button", { name: "Clear filters" }));
    expect(ids()).toHaveLength(4);
  });

  test("a tag keeps what is about a work item that carries it", async () => {
    renderPage();
    await screen.findAllByTestId("inbox-row");

    fireEvent.click(await screen.findByRole("button", { name: "ui" }));

    await waitFor(() => expect(ids()).toEqual(["request:edit"]));
  });
});

test("the repository filter keeps a request on an item whose repository nobody confirmed", async () => {
  routeEveryHub(signalRHook, fakeHub());
  stubFetch((call) =>
    call.path === "/api/v1/requests"
      ? reply(200, [
          makeRequest({ id: "u", repositoryId: null, unconfirmedRepositoryId: "repo-1" }),
          makeRequest({ id: "other", repositoryId: "repo-2" }),
        ])
      : call.path === "/api/v1/workitems/page"
        ? reply(200, { items: [], total: 0 })
        : reply(200, call.path === "/api/v1/repositories" ? [{ id: "repo-1", name: "Alpha" }] : []),
  );
  render(
    <MemoryRouter>
      <NeedsYou />
    </MemoryRouter>,
    { wrapper: NeedsYouProviders },
  );
  await screen.findByRole("option", { name: "Alpha" });

  fireEvent.change(screen.getByLabelText("Filter by repository"), { target: { value: "repo-1" } });

  await waitFor(() =>
    expect(
      screen.getAllByTestId("inbox-row").map((el) => el.getAttribute("data-entry-id")),
    ).toEqual(["request:u"]),
  );
});

describe("a pending merge on the Needs you page", () => {
  test("is listed with Approve and Reject", async () => {
    routeEveryHub(signalRHook, fakeHub());
    stubFetch((call) =>
      call.path === "/api/v1/requests"
        ? reply(200, [
            makeRequest({
              id: "m",
              kind: "merge",
              workItemId: "wi-1",
              repositoryId: "repo-1",
              payload: { prUrl: "https://forge.test/o/r/pull/3", headSha: "abcdef0123456789" },
            }),
          ])
        : call.path === "/api/v1/workitems/page"
          ? reply(200, { items: [], total: 0 })
          : reply(200, []),
    );
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );

    const card = await screen.findByTestId("request-card");
    expect(card.getAttribute("data-request-kind")).toBe("merge");
    expect(within(card).getByRole("button", { name: "Approve" })).toBeTruthy();
    expect(within(card).getByRole("button", { name: "Reject" })).toBeTruthy();
  });
});

describe("a merge request on the Needs you page", () => {
  const merge = makeRequest({
    id: "m",
    kind: "merge",
    workItemId: "wi-1",
    repositoryId: "repo-1",
    payload: { prUrl: "https://forge.test/o/r/pull/3", headSha: "abcdef0123456789" },
  });

  test("and the item it parks are listed and counted once", async () => {
    routeEveryHub(signalRHook, fakeHub());
    stubFetch((call) =>
      call.path === "/api/v1/requests"
        ? reply(200, [merge])
        : call.path === "/api/v1/workitems/page"
          ? reply(200, {
              items: [
                { ...parkedItem("wi-1", "repo-1"), humanFeedbackReason: "PR Awaiting Merge" },
              ],
              total: 1,
            })
          : reply(200, []),
    );
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );

    await screen.findByTestId("request-card");
    expect(screen.getAllByTestId("inbox-row")).toHaveLength(1);
  });

  test("that is refused after it left the list says why, once, even when asked about twice", async () => {
    const hub = fakeHub();
    routeEveryHub(signalRHook, hub);
    let pending = [merge];
    let answer: () => void = () => {};
    stubFetch((call) => {
      if (call.path === "/api/v1/requests/m/approve") {
        pending = [];
        // The list is read again before the answer arrives, so the card is gone when it does.
        return new Promise<Response>((resolve) => {
          answer = () =>
            resolve(reply(409, { error: "The branch moved on, so the merge was not done." }));
        });
      }
      return call.path === "/api/v1/requests"
        ? reply(200, pending)
        : call.path === "/api/v1/workitems/page"
          ? reply(200, { items: [], total: 0 })
          : reply(200, []);
    });
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );

    fireEvent.click(await screen.findByRole("button", { name: "Approve" }));
    await waitFor(() => expect(pending).toEqual([]));
    await hub.emit("RequestDecided", {});
    await waitFor(() => expect(screen.queryAllByTestId("request-card")).toHaveLength(0));
    answer();

    const notice = await screen.findByRole("alert");
    expect(notice.textContent).toContain(
      "Merge the pull request: The branch moved on, so the merge was not done.",
    );
    expect(screen.getAllByRole("alert")).toHaveLength(1);
    fireEvent.click(within(notice).getByRole("button", { name: "Dismiss" }));
    expect(screen.queryByRole("alert")).toBeNull();
  });

  test("a refusal that left the request pending is not shown again once a later approval goes through", async () => {
    const hub = fakeHub();
    routeEveryHub(signalRHook, hub);
    let pending = [merge];
    let approvals = 0;
    stubFetch((call) => {
      if (call.path === "/api/v1/requests/m/approve") {
        approvals += 1;
        if (approvals === 1)
          return reply(409, {
            error: "Not done yet: CI is still running.",
            request: { ...merge, state: "pending" },
          });
        pending = [];
        return reply(200, { ...merge, state: "approved" });
      }
      return call.path === "/api/v1/requests"
        ? reply(200, pending)
        : call.path === "/api/v1/workitems/page"
          ? reply(200, { items: [], total: 0 })
          : reply(200, []);
    });
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );

    fireEvent.click(await screen.findByRole("button", { name: "Approve" }));
    expect((await screen.findByRole("alert")).textContent).toContain("CI is still running");
    fireEvent.click(screen.getByRole("button", { name: "Approve" }));
    await waitFor(() => expect(pending).toEqual([]));
    await hub.emit("RequestDecided", {});
    await waitFor(() => expect(screen.queryAllByTestId("request-card")).toHaveLength(0));

    expect(screen.queryByRole("alert")).toBeNull();
  });
});

describe("the prompt of a parked run", () => {
  test("is read once for its row and its detail", async () => {
    routeEveryHub(signalRHook, fakeHub());
    const reads: string[] = [];
    stubFetch((call) => {
      if (call.path.startsWith("/api/v1/loopruns/run-9/events")) {
        reads.push(call.path);
        return reply(200, {
          entries: [{ id: 1, eventType: "NodeStarted", payload: "Is the scope right?" }],
          nextCursor: 1,
          hasMore: false,
        });
      }
      if (call.path === "/api/v1/loopruns/run-9")
        return reply(200, {
          id: "run-9",
          status: "WaitingHuman",
          waitingRunNodeId: "v",
          nodes: [],
        });
      return call.path === "/api/v1/requests"
        ? reply(200, [])
        : call.path === "/api/v1/workitems/page"
          ? reply(200, {
              items: [
                {
                  ...parkedItem("wi-9", "repo-1"),
                  humanFeedbackReason: "Human Input Needed",
                  humanFeedbackActions: "OnSuccess,OnFailure",
                  currentLoopRunId: "run-9",
                },
              ],
              total: 1,
            })
          : call.path === "/api/v1/repositories"
            ? reply(200, [])
            : reply(404, { error: "not stubbed" });
    });
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );

    const row = await screen.findByTestId("inbox-row");
    await waitFor(() => expect(within(row).getByText("Is the scope right?")).toBeTruthy());
    await waitFor(() =>
      expect(screen.getAllByText("Is the scope right?").length).toBeGreaterThan(1),
    );
    expect(reads).toHaveLength(1);
  });
});

describe("the keys on the Needs you page", () => {
  test("are left to a dialog they come from and to an open menu", async () => {
    routeEveryHub(signalRHook, fakeHub());
    stageParkedNode();
    const parked = (id: string) => ({
      ...parkedItem(id, "repo-1"),
      humanFeedbackReason: "Human Input Needed",
      humanFeedbackActions: "OnSuccess,OnFailure",
      currentLoopRunId: id.replace("wi", "run"),
    });
    let posts = 0;
    stubFetch((call) => {
      if (call.method === "POST") posts++;
      if (call.path === "/api/v1/workitems/page")
        return reply(200, { items: [parked("wi-1"), parked("wi-2")], total: 2 });
      if (call.path === "/api/v1/requests" || call.path === "/api/v1/repositories")
        return reply(200, []);
      return reply(404, { error: "not stubbed" });
    });
    render(
      <MemoryRouter initialEntries={["/needs-you?item=parked:wi-1"]}>
        <NeedsYou />
        <MenuButton label="Account" items={[{ id: "a", label: "Settings", onSelect() {} }]} />
        <div role="dialog" aria-label="Elsewhere" />
        <LocationProbe />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
    await screen.findByRole("button", { name: "Approve" });
    const press = (from: Element | Window) => {
      for (const key of ["j", "1"]) fireEvent.keyDown(from, { key });
      expect(screen.getByTestId("search").textContent).toBe("?item=parked:wi-1");
      expect(posts).toBe(0);
    };

    press(screen.getByRole("dialog", { name: "Elsewhere" }));
    fireEvent.click(screen.getByRole("button", { name: "Account" }));
    expect(screen.getByRole("menu")).toBeTruthy();
    press(window);

    // With the menu closed the same keys work, so it was the menu that held them back.
    fireEvent.click(screen.getByRole("button", { name: "Account" }));
    fireEvent.keyDown(window, { key: "1" });
    await waitFor(() => expect(posts).toBe(1));
    fireEvent.keyDown(window, { key: "j" });
    expect(screen.getByTestId("search").textContent).toBe("?item=parked:wi-2");
  });
});

describe("answering in the inbox", () => {
  test("moves on to the entry now in the answered one's place", async () => {
    const hub = fakeHub();
    routeEveryHub(signalRHook, hub);
    let pending = [
      mergeRequest("a", "2026-10-01T12:00:00Z"),
      mergeRequest("b", "2026-10-01T11:00:00Z"),
      mergeRequest("c", "2026-10-01T10:00:00Z"),
    ];
    stubFetch((call) => {
      if (call.path === "/api/v1/requests/b/approve") {
        pending = pending.filter((r) => r.id !== "b");
        return reply(200, { ...mergeRequest("b", "2026-10-01T11:00:00Z"), state: "approved" });
      }
      return call.path === "/api/v1/requests"
        ? reply(200, pending)
        : call.path === "/api/v1/workitems/page"
          ? reply(200, { items: [], total: 0 })
          : reply(200, []);
    });
    render(
      <MemoryRouter initialEntries={["/needs-you?item=request:b"]}>
        <NeedsYou />
        <LocationProbe />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );

    fireEvent.click(await screen.findByRole("button", { name: "Approve" }));
    await waitFor(() => expect(pending).toHaveLength(2));
    await hub.emit("RequestDecided", {});

    await waitFor(() => expect(screen.getAllByTestId("inbox-row")).toHaveLength(2));
    const current = document.querySelector('[data-testid="inbox-row"][aria-current="true"]');
    expect(current?.getAttribute("data-entry-id")).toBe("request:c");
    await waitFor(() => expect(screen.getByTestId("search").textContent).toBe("?item=request:c"));
  });
});

describe("the item the page moves on to by itself", () => {
  const first = mergeRequest("a", "2026-10-01T12:00:00Z");
  const variable = makeRequest({
    id: "gv",
    kind: "globalVariable",
    workItemId: null,
    repositoryId: null,
    payload: { name: "STYLE", value: "x" },
    createdAt: "2026-10-01T11:00:00Z",
  });
  const run = {
    ...parkedItem("wi-1", "repo-1"),
    humanFeedbackReason: "Human Input Needed",
    humanFeedbackActions: "OnSuccess",
    currentLoopRunId: "run-1",
  };

  /** Approves the first request, and returns once the page has moved on to what is left. */
  async function answeredTheFirst(requests: AiRequest[], items: WorkItem[] = []) {
    fakeClock();
    const hub = fakeHub();
    routeEveryHub(signalRHook, hub);
    stageParkedNode().getRun.mockResolvedValue(parkedRun("n-parked", { id: "run-1" }));
    let pending = [first, ...requests];
    const posted: string[] = [];
    stubFetch((call) => {
      if (call.method === "POST") {
        posted.push(call.path);
        pending = pending.filter((r) => r.id !== "a");
        return reply(200, { ...first, state: "approved" });
      }
      if (call.path === "/api/v1/requests") return reply(200, pending);
      if (call.path === "/api/v1/workitems/page") return reply(200, { items, total: items.length });
      return call.path === "/api/v1/repositories"
        ? reply(200, [])
        : reply(404, { error: "not stubbed" });
    });
    render(
      <MemoryRouter initialEntries={["/needs-you?item=request:a"]}>
        <NeedsYou />
        <LocationProbe />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
    fireEvent.click(await screen.findByRole("button", { name: "Approve" }));
    await waitFor(() => expect(posted).toHaveLength(1));
    await hub.emit("RequestDecided", {});
    await waitFor(() =>
      expect(screen.getByTestId("search").textContent).not.toContain("request:a"),
    );
    return posted;
  }

  const approve = () => screen.findByRole<HTMLButtonElement>("button", { name: /Approve/ });

  test.each([
    ["request", [variable], [], "/api/v1/requests/gv/approve"],
    ["waiting run", [], [run], "/api/v1/workitems/wi-1/human-feedback/input"],
  ])("holds the answers of a %s for a moment", async (_, requests, items, path) => {
    const posted = await answeredTheFirst(requests, items);
    const button = await approve();

    fireEvent.keyDown(window, { key: "1" });
    fireEvent.click(button);
    await act(async () => {});
    expect(posted).toHaveLength(1);
    expect(button.disabled).toBe(false);

    passTheHold();
    fireEvent.keyDown(window, { key: "1" });
    await waitFor(() => expect(posted[1]).toBe(path));
  });

  test("does not hold an item the person then selects", async () => {
    const other = { ...variable, id: "other", createdAt: "2026-10-01T10:00:00Z" };
    const posted = await answeredTheFirst([variable, other]);

    fireEvent.keyDown(window, { key: "j" });
    await approve();
    fireEvent.keyDown(window, { key: "1" });

    await waitFor(() => expect(posted[1]).toBe("/api/v1/requests/other/approve"));
  });
});

describe("an answer the run had moved on from", () => {
  const waiting = {
    ...parkedItem("wi-1", "repo-1"),
    humanFeedbackReason: "Human Input Needed",
    humanFeedbackActions: "OnSuccess",
    currentLoopRunId: "run-1",
    latestLoopRunId: "run-1",
  };
  const list = () => reply(200, { items: [waiting], total: 1 });

  /** Approves, is refused with 409, and leaves the list read that follows for the test to answer. */
  async function refusedWithTheListStillBeingRead(text = "") {
    const hub = fakeHub();
    routeEveryHub(signalRHook, hub);
    stageParkedNode();
    let refused = false;
    let answerList: ((response: Response) => void) | undefined;
    stubFetch((call) => {
      if (call.path === "/api/v1/workitems/wi-1/human-feedback/input") {
        refused = true;
        return reply(409, { error: "The question this answer is for is no longer open." });
      }
      if (call.path === "/api/v1/workitems/wi-1") return reply(200, waiting);
      if (call.path === "/api/v1/requests" || call.path === "/api/v1/repositories")
        return reply(200, []);
      if (call.path !== "/api/v1/workitems/page") return reply(404, { error: "not stubbed" });
      if (!refused || answerList) return list();
      return new Promise<Response>((resolve) => {
        answerList = resolve;
      });
    });
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
    const button = await screen.findByRole("button", { name: /Approve/ });
    if (text) fireEvent.change(screen.getByRole("textbox"), { target: { value: text } });
    fireEvent.click(button);
    await waitFor(() => expect(answerList).toBeDefined());
    return { hub, answerList: (response: Response) => act(async () => answerList!(response)) };
  }

  const approve = () => screen.getByRole<HTMLButtonElement>("button", { name: /Approve/ });

  test("is shown as not delivered, with the buttons held until the list is read again", async () => {
    const { answerList } = await refusedWithTheListStillBeingRead("Split the second step");
    expect(approve().disabled).toBe(true);
    const notice = screen
      .getByText(/#wi-1: the run moved on/)
      .closest<HTMLElement>("[role=alert]")!;
    expect(notice.textContent).toContain("Split the second step");
    expect(screen.getByRole<HTMLTextAreaElement>("textbox").value).toBe("");

    await answerList(list());

    await waitFor(() => expect(approve().disabled).toBe(false));
    fireEvent.click(within(notice).getByRole("button", { name: "Dismiss" }));
    expect(screen.queryByText(/the run moved on/)).toBeNull();
  });

  test("keeps them held, and says so, when the list cannot be read", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    const { hub, answerList } = await refusedWithTheListStillBeingRead();

    await answerList(reply(500, { error: "down" }));
    await hub.emit("WorkItemStateChanged", {});

    expect(await screen.findByText(/this view could not be refreshed/)).toBeTruthy();
    expect(approve().disabled).toBe(true);
  });
});

describe("the item that opens by itself", () => {
  test("stays open and is the one answered when another arrives that sorts first", async () => {
    const hub = fakeHub();
    routeEveryHub(signalRHook, hub);
    let pending = [mergeRequest("a", "2026-10-01T11:00:00Z")];
    const approved: string[] = [];
    stubFetch((call) => {
      if (call.path.endsWith("/approve")) {
        approved.push(call.path);
        return reply(200, { ...mergeRequest("a", "2026-10-01T11:00:00Z"), state: "approved" });
      }
      return call.path === "/api/v1/requests"
        ? reply(200, pending)
        : call.path === "/api/v1/workitems/page"
          ? reply(200, { items: [], total: 0 })
          : reply(200, []);
    });
    render(
      <MemoryRouter initialEntries={["/needs-you"]}>
        <NeedsYou />
        <LocationProbe />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
    await waitFor(() => expect(screen.getByTestId("search").textContent).toBe("?item=request:a"));

    pending = [mergeRequest("new", "2026-10-01T12:00:00Z"), ...pending];
    await hub.emit("RequestCreated", {});

    await waitFor(() => expect(screen.getAllByTestId("inbox-row")).toHaveLength(2));
    const rows = screen.getAllByTestId("inbox-row");
    expect(rows[0].getAttribute("data-entry-id")).toBe("request:new");
    expect(rows[1].getAttribute("aria-current")).toBe("true");
    expect(screen.getByTestId("search").textContent).toBe("?item=request:a");
    fireEvent.click(screen.getByRole("button", { name: "Approve" }));
    await waitFor(() => expect(approved).toEqual(["/api/v1/requests/a/approve"]));
  });
});

describe("a draft of a request", () => {
  const first = mergeRequest("a", "2026-10-01T12:00:00Z");
  const second = mergeRequest("b", "2026-10-01T11:00:00Z");

  /** Types a reason for rejecting the first request, and returns how to change what the server lists. */
  async function typedReason() {
    const hub = fakeHub();
    routeEveryHub(signalRHook, hub);
    let pending = () => reply(200, [first, second]);
    stubFetch((call) =>
      call.path === "/api/v1/requests"
        ? pending()
        : call.path === "/api/v1/workitems/page"
          ? reply(200, { items: [], total: 0 })
          : call.path === "/api/v1/repositories"
            ? reply(200, [{ id: "repo-3", name: "Gamma" }])
            : reply(404, { error: "not stubbed" }),
    );
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
    fireEvent.click(await screen.findByRole("button", { name: "Reject" }));
    fireEvent.change(await screen.findByRole("textbox"), { target: { value: "Not yet" } });
    return async (next: () => Response) => {
      pending = next;
      await hub.emit("RequestDecided", {});
    };
  }
  const reason = () => screen.queryByRole<HTMLTextAreaElement>("textbox")?.value;
  const rows = () => screen.queryAllByTestId("inbox-row");

  test("goes once its request leaves the list", async () => {
    const list = await typedReason();

    await list(() => reply(200, [second]));
    await waitFor(() => expect(rows()).toHaveLength(1));
    await list(() => reply(200, [first, second]));
    await waitFor(() => expect(rows()).toHaveLength(2));
    fireEvent.click(rows()[0]);

    expect(reason()).toBeUndefined();
    fireEvent.click(screen.getByRole("button", { name: "Reject" }));
    expect(reason()).toBe("");
  });

  test("stays when the list cannot be read", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    const list = await typedReason();

    await list(() => reply(500, { error: "down" }));
    expect(await screen.findByText(/What is waiting for you could not be read/)).toBeTruthy();
    await list(() => reply(200, [first, second]));
    await waitFor(() => expect(rows()).toHaveLength(2));
    fireEvent.click(rows()[0]);

    expect(reason()).toBe("Not yet");
  });

  test("stays while the repository filter hides its request", async () => {
    await typedReason();
    await screen.findByRole("option", { name: "Gamma" });
    const filter = screen.getByLabelText("Filter by repository");

    fireEvent.change(filter, { target: { value: "repo-3" } });
    expect(rows()).toHaveLength(0);
    fireEvent.change(filter, { target: { value: "" } });
    fireEvent.click(rows()[0]);

    expect(reason()).toBe("Not yet");
  });
});

describe("what is typed, when another row is opened and left again", () => {
  const rows = () => screen.getAllByTestId("inbox-row");
  const box = () => screen.findByRole<HTMLTextAreaElement>("textbox");

  test("is still in a parked run's answer box, and is gone once answered", async () => {
    routeEveryHub(signalRHook, fakeHub());
    stageParkedNode().getRun.mockImplementation(async (id) => parkedRun("n-parked", { id }));
    const waiting = (id: string) => ({
      ...parkedItem(id, "repo-1"),
      humanFeedbackReason: "Human Input Needed",
      humanFeedbackActions: "OnSuccess",
      currentLoopRunId: id.replace("wi", "run"),
    });
    const sent: unknown[] = [];
    stubFetch((call) => {
      if (call.method === "POST") {
        sent.push(call.body);
        return reply(200, {});
      }
      if (call.path === "/api/v1/workitems/page")
        return reply(200, { items: [waiting("wi-1"), waiting("wi-2")], total: 2 });
      return call.path === "/api/v1/requests" || call.path === "/api/v1/repositories"
        ? reply(200, [])
        : reply(404, { error: "not stubbed" });
    });
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
    await screen.findByRole("button", { name: /Approve/ });
    fireEvent.change(await box(), { target: { value: "Split the second step" } });

    fireEvent.click(rows()[1]);
    await waitFor(async () => expect((await box()).value).toBe(""));
    fireEvent.click(rows()[0]);
    await waitFor(async () => expect((await box()).value).toBe("Split the second step"));

    fireEvent.click(screen.getByRole("button", { name: /Approve/ }));
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]).toMatchObject({ input: "Split the second step" });
    fireEvent.click(rows()[1]);
    fireEvent.click(rows()[0]);
    await waitFor(async () => expect((await box()).value).toBe(""));
  });

  test("is still in a request being edited, and approving sends it", async () => {
    routeEveryHub(signalRHook, fakeHub());
    const pr = makeRequest({
      id: "pr",
      kind: "openPr",
      createdAt: "2026-10-01T12:00:00Z",
      payload: { branch: "b", target: "main", title: "Title", body: "Body" },
    });
    const sent: unknown[] = [];
    stubFetch((call) => {
      if (call.method === "POST") {
        sent.push(call.body);
        return reply(200, { ...pr, state: "approved" });
      }
      if (call.path === "/api/v1/requests")
        return reply(200, [pr, mergeRequest("b", "2026-10-01T11:00:00Z")]);
      if (call.path === "/api/v1/workitems/page") return reply(200, { items: [], total: 0 });
      return reply(200, []);
    });
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
    fireEvent.click(await screen.findByRole("button", { name: "Edit" }));
    fireEvent.change(await screen.findByLabelText("Title"), {
      target: { value: "A better title" },
    });

    fireEvent.click(rows()[1]);
    await waitFor(() => expect(screen.queryByLabelText("Title")).toBeNull());
    fireEvent.click(rows()[0]);
    expect((await screen.findByLabelText<HTMLInputElement>("Title")).value).toBe("A better title");

    fireEvent.click(screen.getByRole("button", { name: "Approve" }));
    await waitFor(() => expect(sent).toEqual([{ title: "A better title", description: "Body" }]));
  });
});

describe("filters that hide everything", () => {
  test("says so in place of the rows", async () => {
    renderPage();
    await screen.findByRole("option", { name: "Gamma" });
    await screen.findAllByTestId("inbox-row");

    fireEvent.change(screen.getByLabelText("Filter by repository"), {
      target: { value: "repo-3" },
    });

    expect(screen.getByText("Nothing matches the filters")).toBeTruthy();
    expect(screen.queryByTestId("inbox-row")).toBeNull();
  });
});

describe("a work item behind a request that could not be read", () => {
  test("is said while a search needs it, until a later read succeeds", async () => {
    let down = true;
    routeEveryHub(signalRHook, fakeHub());
    stubFetch((call) => {
      if (call.path === "/api/v1/requests")
        return reply(200, [makeRequest({ id: "edit", workItemId: "wi-1" })]);
      if (call.path === "/api/v1/workitems/page") return reply(200, { items: [], total: 0 });
      if (call.path === "/api/v1/workitems/wi-1")
        return down ? reply(500, { error: "down" }) : reply(200, unlisted["wi-1"]);
      return reply(200, []);
    });
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
    await screen.findByTestId("inbox-row");
    const search = screen.getByLabelText("Search work items");
    const notice = () => screen.queryByText(/Some work items could not be read/);

    fireEvent.change(search, { target: { value: "exporter" } });
    await waitFor(() => expect(notice()).toBeTruthy());

    fireEvent.change(search, { target: { value: "" } });
    expect(notice()).toBeNull();
    down = false;
    fireEvent.change(search, { target: { value: "exporter" } });
    await waitFor(() => expect(ids()).toEqual(["request:edit"]));
    expect(notice()).toBeNull();
  });
});

describe("This ILD only", () => {
  const elsewhere = { ...parkedItem("wi-9", "repo-1"), claim: heldBy("Other ILD") };

  function renderWith(hasOthers: boolean, parked: WorkItem[], requests: AiRequest[] = []) {
    routeEveryHub(signalRHook, fakeHub());
    stubFetch((call) => {
      if (call.path === "/api/v1/instance") return reply(200, { hasOthers });
      if (call.path === "/api/v1/requests") return reply(200, requests);
      if (call.path === "/api/v1/workitems/page")
        return reply(200, { items: parked, total: parked.length });
      return reply(200, []);
    });
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
  }

  test("starts off, and hides only what waits on other ILDs", async () => {
    renderWith(
      true,
      [elsewhere, parkedItem("wi-3", "repo-1")],
      [makeRequest({ id: "gv", kind: "globalVariable", workItemId: null })],
    );
    const only = await screen.findByRole("button", { name: "This ILD only" });
    await waitFor(() => expect(ids()).toHaveLength(3));
    expect(only.getAttribute("aria-pressed")).toBe("false");

    fireEvent.click(only);

    expect(ids()).toHaveLength(2);
    expect(ids()).toEqual(expect.arrayContaining(["parked:wi-3", "request:gv"]));
    fireEvent.click(screen.getByRole("button", { name: "Clear filters" }));
    expect(ids()).toHaveLength(3);
  });

  test("says that nothing matches when all waits on other ILDs", async () => {
    renderWith(true, [elsewhere]);
    const only = await screen.findByRole("button", { name: "This ILD only" });
    await screen.findByTestId("inbox-row");

    fireEvent.click(only);

    expect(ids()).toEqual([]);
    expect(screen.getByText("Nothing matches the filters")).toBeTruthy();
  });

  test("a filter that leaves only other ILDs' rows does not say nothing matches", async () => {
    renderWith(true, [{ ...elsewhere, title: "Far away" }, parkedItem("wi-3", "repo-1")]);
    await waitFor(() => expect(ids()).toHaveLength(2));

    fireEvent.change(screen.getByLabelText("Search work items"), { target: { value: "far" } });

    expect(ids()).toEqual(["parked:wi-9"]);
    expect(screen.getByText("Nothing that matches the filters needs you here")).toBeTruthy();
    expect(screen.queryByText("Nothing matches the filters")).toBeNull();
  });

  test("is not offered when there is one ILD", async () => {
    renderWith(false, [parkedItem("wi-3", "repo-1")]);
    await screen.findByTestId("inbox-row");

    expect(screen.queryByText("This ILD only")).toBeNull();
  });
});

describe("a link to something that no longer waits", () => {
  test("leads to the item it was about", async () => {
    renderPage("/needs-you?item=request:old", () =>
      reply(200, makeRequest({ id: "old", workItemId: "wi-7" })),
    );

    const link = await screen.findByRole("link", { name: "Open #wi-7" });
    expect(link.getAttribute("href")).toBe("/taskboard/wi-7");
  });

  test("names a deleted item without leading to it", async () => {
    renderPage("/needs-you?item=request:old", () =>
      reply(
        200,
        makeRequest({
          id: "old",
          kind: "workItemDelete",
          workItemId: "wi-7",
          state: "approved",
          snapshot: { title: "Old title", status: "Backlog" },
        }),
      ),
    );

    expect(await screen.findByText(/It was about #wi-7 Old title\./)).toBeTruthy();
    expect(screen.queryByRole("link", { name: /wi-7/ })).toBeNull();
  });

  test("of a parked item says so, and selects and answers nothing", async () => {
    renderPage("/needs-you?item=parked:41");

    const link = await screen.findByRole("link", { name: "Open #41" });
    expect(link.getAttribute("href")).toBe("/taskboard/41");
    expect(screen.getByText(/This item is no longer waiting for you/)).toBeTruthy();
    expect(document.querySelector('[data-testid="inbox-row"][aria-current="true"]')).toBeNull();
    expect(screen.queryByRole("button", { name: /Approve/ })).toBeNull();
    expect(screen.getByTestId("search").textContent).toBe("?item=parked:41");
  });

  test("says when the item could not be read", async () => {
    renderPage("/needs-you?item=request:old", () => reply(500, { error: "down" }));

    expect(await screen.findByText(/could not be read/)).toBeTruthy();
  });

  test("shows no placeholder for it while the list loads", () => {
    renderPage("/needs-you?item=request:old");

    expect(screen.queryByText("Select an item")).toBeNull();
    expect(screen.getAllByText("Loading...")).toHaveLength(2);
  });
});

describe("a link to a parked item a request now stands for", () => {
  test("selects the request", async () => {
    renderPage("/needs-you?item=parked:wi-2");

    await waitFor(() => expect(screen.getByTestId("search").textContent).toBe("?item=request:pr"));
    expect(screen.queryByText(/no longer waiting/)).toBeNull();
  });
});

describe("when something cannot be read", () => {
  function renderFailing(failing: string) {
    routeEveryHub(signalRHook, fakeHub());
    vi.spyOn(console, "error").mockImplementation(() => {});
    stubFetch((call) =>
      call.path === failing
        ? reply(500, { error: "down" })
        : call.path === "/api/v1/repositories"
          ? reply(200, [])
          : reply(200, call.path === "/api/v1/workitems/page" ? { items: [], total: 0 } : []),
    );
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
  }

  test("a failed read of what waits says so instead of loading for good", async () => {
    renderFailing("/api/v1/requests");

    expect((await screen.findByRole("alert")).textContent).toContain("could not be read");
    expect(screen.queryByText("Loading...")).toBeNull();
  });

  test("a failed read of the repositories says the list cannot be narrowed", async () => {
    renderFailing("/api/v1/repositories");

    expect((await screen.findByRole("alert")).textContent).toContain("repositories");
    expect(await screen.findByText("Nothing needs you right now")).toBeTruthy();
  });
});

describe("a key meant for the text box the page replaced", () => {
  const waiting = (id: string, updatedAt: string) => ({
    ...parkedItem(id, "repo-1"),
    humanFeedbackReason: "Human Input Needed",
    humanFeedbackActions: "OnSuccess,OnFailure",
    currentLoopRunId: id.replace("wi", "run"),
    updatedAt,
  });

  /** Types in the first item's box, and returns how to change what the server lists. */
  async function typing(config?: Record<string, unknown>) {
    const hub = fakeHub();
    routeEveryHub(signalRHook, hub);
    stageParkedNode({ type: NodeType.Human, config }).getRun.mockImplementation(async (id) =>
      parkedRun("n-parked", { id }),
    );
    let items = [waiting("wi-1", "2026-10-01T09:00:00Z"), waiting("wi-2", "2026-10-01T08:00:00Z")];
    const posted: string[] = [];
    stubFetch((call) => {
      if (call.method === "POST") {
        posted.push(call.path);
        return reply(200, {});
      }
      if (call.path === "/api/v1/workitems/page") return reply(200, { items, total: items.length });
      return call.path === "/api/v1/requests" || call.path === "/api/v1/repositories"
        ? reply(200, [])
        : reply(404, { error: "not stubbed" });
    });
    render(
      <MemoryRouter>
        <NeedsYou />
        <LocationProbe />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
    await screen.findByRole("button", { name: /Approve/ });
    screen.getByRole<HTMLTextAreaElement>("textbox").focus();
    return {
      posted,
      list: async (next: typeof items) => {
        items = next;
        await hub.emit("WorkItemStateChanged", {});
      },
    };
  }

  test.each([
    [
      "is read again",
      [{ ...waiting("wi-1", "2026-10-01T09:30:00Z"), title: "Renamed" }],
      "Renamed",
    ],
    ["leaves the list", [waiting("wi-2", "2026-10-01T08:00:00Z")], "Item wi-2"],
  ])("presses no answer when the item %s", async (_, next, title) => {
    fakeClock();
    const { posted, list } = await typing();

    await list(next);
    await screen.findByRole("heading", { level: 2, name: new RegExp(title) });
    await screen.findByRole("button", { name: /Approve/ });
    passTheHold();
    fireEvent.keyDown(document.activeElement!, { key: "1" });

    await act(async () => {});
    expect(posted).toEqual([]);
  });

  test("answers the next item once the text was sent from the box with Enter", async () => {
    fakeClock();
    setSubmitDefaultOnEnter(true);
    onTestFinished(() => setSubmitDefaultOnEnter(false));
    const { posted, list } = await typing({ outputs: [{ name: "OnSuccess", default: true }] });
    await screen.findByText("⏎");
    fireEvent.keyDown(document.activeElement!, { key: "Enter" });
    await waitFor(() => expect(posted).toHaveLength(1));

    await list([waiting("wi-2", "2026-10-01T08:00:00Z")]);
    await screen.findByRole("heading", { level: 2, name: /Item wi-2/ });
    await screen.findByRole("button", { name: /Approve/ });
    passTheHold();
    fireEvent.keyDown(document.activeElement!, { key: "1" });

    await waitFor(() => expect(posted[1]).toBe("/api/v1/workitems/wi-2/human-feedback/input"));
  });

  test.each([
    ["Escape", () => fireEvent.keyDown(document.body, { key: "Escape" })],
    ["a click elsewhere", () => fireEvent.pointerDown(document.body)],
    ["a focus change", () => screen.getByRole("button", { name: /Approve/ }).focus()],
  ])("answers again after %s", async (_, release) => {
    fakeClock();
    const { posted, list } = await typing();
    await list([waiting("wi-2", "2026-10-01T08:00:00Z")]);
    await screen.findByRole("heading", { level: 2, name: /Item wi-2/ });
    await screen.findByRole("button", { name: /Approve/ });
    passTheHold();
    fireEvent.keyDown(document.body, { key: "1" });
    await act(async () => {});
    expect(posted).toEqual([]);

    act(() => release());
    fireEvent.keyDown(document.activeElement!, { key: "1" });

    await waitFor(() => expect(posted).toEqual(["/api/v1/workitems/wi-2/human-feedback/input"]));
  });
});

/** Every run is parked on a node that failed, which waits for a retry rather than an answer. */
function stageFailedNode() {
  stageParkedNode().getRun.mockImplementation(async (id) =>
    parkedRun("n-parked", {
      id,
      waitingRunNodeId: null,
      nodes: [
        {
          id: "exec-failed",
          nodeId: "n-parked",
          nodeLabel: "Build",
          nodeType: "AI",
          status: "Failed",
        },
      ] as never,
    }),
  );
}

describe("text typed for a run", () => {
  test("is reported when approving the request that took its place moves the run on", async () => {
    const hub = fakeHub();
    routeEveryHub(signalRHook, hub);
    stageParkedNode().getRun.mockImplementation(async (id) => parkedRun("n-parked", { id }));
    const item = {
      ...parkedItem("wi-1", "repo-1"),
      humanFeedbackReason: "Human Input Needed",
      humanFeedbackActions: "OnSuccess",
      currentLoopRunId: "run-1",
    };
    const request = mergeRequest("a", "2026-10-01T12:00:00Z");
    const merge = { ...request, workItemId: "wi-1", kind: "openPr" as const };
    let items = [item];
    let pending: (typeof merge)[] = [];
    stubFetch((call) => {
      if (call.path === "/api/v1/workitems/page") return reply(200, { items, total: items.length });
      if (call.path === "/api/v1/requests") return reply(200, pending);
      return call.path === "/api/v1/repositories"
        ? reply(200, [])
        : reply(404, { error: "not stubbed" });
    });
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
    await screen.findByRole("button", { name: /Approve/ });
    fireEvent.change(screen.getByRole("textbox"), { target: { value: "Use the other branch" } });

    pending = [merge];
    await hub.emit("RequestCreated", {});
    await waitFor(() => expect(screen.getByTestId("request-card")).toBeTruthy());
    expect(screen.queryByText("Use the other branch")).toBeNull();
    items = [];
    pending = [];
    await hub.emit("RequestDecided", {});

    expect((await screen.findByRole("alert")).textContent).toContain("Use the other branch");
  });

  test("on a failed node is there when its row is come back to", async () => {
    routeEveryHub(signalRHook, fakeHub());
    stageFailedNode();
    const failed = (id: string) => ({
      ...parkedItem(id, "repo-1"),
      currentLoopRunId: id.replace("wi", "run"),
    });
    stubFetch((call) => {
      if (call.path === "/api/v1/workitems/page")
        return reply(200, { items: [failed("wi-1"), failed("wi-2")], total: 2 });
      return call.path === "/api/v1/requests" || call.path === "/api/v1/repositories"
        ? reply(200, [])
        : reply(404, { error: "not stubbed" });
    });
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
    const note = () => screen.findByRole<HTMLTextAreaElement>("textbox");
    await screen.findByRole("button", { name: "Retry node" });
    fireEvent.change(await note(), { target: { value: "Try a smaller batch" } });
    const rows = screen.getAllByTestId("inbox-row");

    fireEvent.click(rows[1]);
    await waitFor(async () => expect((await note()).value).toBe(""));
    fireEvent.click(rows[0]);

    await waitFor(async () => expect((await note()).value).toBe("Try a smaller batch"));
    expect(screen.queryByText(/was not\s+delivered/)).toBeNull();
  });
});

describe("a merge on its way", () => {
  test("holds Merge and the other answers until it is refused", async () => {
    routeEveryHub(signalRHook, fakeHub());
    stageParkedNode({ type: NodeType.PR });
    const item = {
      ...parkedItem("wi-1", "repo-1"),
      humanFeedbackReason: "PR Awaiting Merge",
      humanFeedbackActions: "OnSuccess,OnFailure",
      currentLoopRunId: "run-1",
    };
    let refuse: (() => void) | undefined;
    stubFetch((call) => {
      if (call.path === "/api/v1/workitems/wi-1/pr/merge")
        return new Promise<Response>((resolve) => {
          refuse = () => resolve(reply(400, { error: "Not mergeable yet." }));
        });
      if (call.path === "/api/v1/workitems/page") return reply(200, { items: [item], total: 1 });
      return call.path === "/api/v1/requests" || call.path === "/api/v1/repositories"
        ? reply(200, [])
        : reply(404, { error: "not stubbed" });
    });
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
    const held = () =>
      [/Merge/, /Approve/, /Reject/].map(
        (name) => screen.getByRole<HTMLButtonElement>("button", { name }).disabled,
      );
    fireEvent.click(await screen.findByRole("button", { name: /Merge/ }));
    fireEvent.click(screen.getByRole("button", { name: "Confirm Merge" }));

    await waitFor(() => expect(refuse).toBeDefined());
    expect(held()).toEqual([true, true, true]);

    await act(async () => refuse!());
    await screen.findByText("Not mergeable yet.");
    expect(held()).toEqual([false, false, false]);
  });
});

describe("the note sent with a failed node's retry", () => {
  /** Types a note and confirms the retry, which the server answers with `answer`. */
  async function retried(answer: Response) {
    const hub = fakeHub();
    routeEveryHub(signalRHook, hub);
    stageFailedNode();
    let items = [{ ...parkedItem("wi-1", "repo-1"), currentLoopRunId: "run-1" }];
    const sent: unknown[] = [];
    stubFetch((call) => {
      if (call.path === "/api/v1/loopruns/run-1/failed-node/retry") {
        sent.push(call.body);
        return answer;
      }
      if (call.path === "/api/v1/workitems/page") return reply(200, { items, total: items.length });
      if (call.path === "/api/v1/workitems/wi-1") return reply(200, items[0]);
      return call.path === "/api/v1/requests" || call.path === "/api/v1/repositories"
        ? reply(200, [])
        : reply(404, { error: "not stubbed" });
    });
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
    fireEvent.change(await screen.findByRole("textbox"), {
      target: { value: "Try a smaller batch" },
    });
    fireEvent.click(screen.getByRole("button", { name: "Retry node" }));
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Confirm retry" }));
    });
    return {
      sent,
      leaveTheList: async () => {
        items = [];
        await hub.emit("WorkItemStateChanged", {});
        await waitFor(() => expect(screen.queryByTestId("inbox-row")).toBeNull());
      },
    };
  }
  const undelivered = () => screen.queryByText(/was not\s+delivered/);

  test("is not reported once it went through", async () => {
    const { sent, leaveTheList } = await retried(reply(200, {}));
    expect(JSON.stringify(sent)).toContain("Try a smaller batch");

    await leaveTheList();

    expect(undelivered()).toBeNull();
  });

  test("is kept, and reported once the run moves on, when the retry is refused", async () => {
    const { leaveTheList } = await retried(reply(409, { error: "Not now." }));
    await screen.findByText("Not now.");
    expect(screen.getByRole<HTMLTextAreaElement>("textbox").value).toBe("Try a smaller batch");

    await leaveTheList();

    expect(await screen.findByText("Try a smaller batch")).toBeTruthy();
    expect(undelivered()).not.toBeNull();
  });
});

describe("the number keys on a request", () => {
  test("approve and open the confirmation of Reject, and never answer from its reason", async () => {
    routeEveryHub(signalRHook, fakeHub());
    const posts: string[] = [];
    let answerReject: (response: Response) => void = () => {};
    const first = {
      ...mergeRequest("a", "2026-10-01T12:00:00Z"),
      kind: "controlRun",
      payload: { action: "pause" },
    };
    stubFetch((call) => {
      if (call.method === "POST") {
        posts.push(call.path);
        return new Promise<Response>((resolve) => {
          if (call.path.endsWith("/reject")) answerReject = resolve;
          else resolve(reply(409, { error: "Not yet.", request: { ...first, state: "pending" } }));
        });
      }
      return call.path === "/api/v1/requests"
        ? reply(200, [first, mergeRequest("b", "2026-10-01T11:00:00Z")])
        : call.path === "/api/v1/workitems/page"
          ? reply(200, { items: [], total: 0 })
          : reply(200, []);
    });
    render(
      <MemoryRouter initialEntries={["/needs-you?item=request:a"]}>
        <NeedsYou />
        <LocationProbe />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
    const card = await screen.findByTestId("request-card");

    // The keys are listened for from an effect, which may not have run when the card is first drawn.
    await waitFor(() => {
      if (posts.length === 0) fireEvent.keyDown(window, { key: "1" });
      expect(posts).toHaveLength(1);
    });
    await screen.findByText("Not yet.");
    expect(posts).toEqual(["/api/v1/requests/a/approve"]);
    fireEvent.keyDown(window, { key: "2" });
    const reason = screen.getByLabelText<HTMLTextAreaElement>("Rejection reason (optional)");
    const typeInReason = () => {
      expect(document.activeElement).toBe(reason);
      for (const key of ["1", "2", "j", "k"]) fireEvent.keyDown(reason, { key });
      expect(screen.getByTestId("search").textContent).toBe("?item=request:a");
    };
    typeInReason();
    expect(posts).toHaveLength(1);

    const confirm = within(within(card).getByRole("dialog")).getByRole("button", {
      name: "Reject",
    });
    confirm.focus();
    fireEvent.click(confirm);
    expect(document.activeElement).toBe(reason);
    expect(reason.readOnly).toBe(true);

    await act(async () =>
      answerReject(reply(409, { error: "Not yet.", request: { ...first, state: "pending" } })),
    );
    expect(reason.readOnly).toBe(false);
    typeInReason();
    expect(posts).toEqual(["/api/v1/requests/a/approve", "/api/v1/requests/a/reject"]);
  });

  test("asks before approving a merge, and sends it only once confirmed", async () => {
    routeEveryHub(signalRHook, fakeHub());
    const posts: string[] = [];
    stubFetch((call) => {
      if (call.method === "POST") {
        posts.push(call.path);
        return new Promise<Response>(() => {});
      }
      return call.path === "/api/v1/requests"
        ? reply(200, [mergeRequest("a", "2026-10-01T12:00:00Z")])
        : call.path === "/api/v1/workitems/page"
          ? reply(200, { items: [], total: 0 })
          : reply(200, []);
    });
    render(
      <MemoryRouter>
        <NeedsYou />
      </MemoryRouter>,
      { wrapper: NeedsYouProviders },
    );
    const card = await screen.findByTestId("request-card");
    const confirmButton = () =>
      within(within(card).getByRole("dialog", { name: "Confirm Approve" })).getByRole("button", {
        name: "Approve",
      });
    const ask = () => {
      fireEvent.keyDown(window, { key: "1" });
      expect(document.activeElement).toBe(confirmButton());
    };

    // The keys are listened for from an effect, which may not have run when the card is first drawn.
    await waitFor(ask);
    for (const key of ["1", "2"]) fireEvent.keyDown(document.activeElement!, { key });
    expect(within(card).queryByRole("textbox")).toBeNull();
    fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    expect(within(card).queryByRole("dialog")).toBeNull();
    ask();
    fireEvent.click(within(card).getByRole("button", { name: "Cancel" }));
    ask();
    fireEvent.keyDown(confirmButton(), { key: "Enter", repeat: true });
    expect(posts).toEqual([]);

    fireEvent.keyDown(confirmButton(), { key: "Enter" });
    expect(within(card).queryByRole("dialog")).toBeNull();
    await waitFor(() => expect(posts).toEqual(["/api/v1/requests/a/approve"]));
  });
});
