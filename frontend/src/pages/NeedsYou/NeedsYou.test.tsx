import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import NeedsYou from "./index";
import * as signalRHook from "../../hooks/useSignalR";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";
import { fakeHub, reply, routeEveryHub, stubFetch } from "../../test-support";
import { makeRequest } from "../../test-support.requests";
import { WorkItemStatus, type WorkItem } from "../../types";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

const parkedItem = (id: string, repositoryId: string): WorkItem =>
  ({
    id,
    title: `Item ${id}`,
    status: WorkItemStatus.HumanFeedback,
    humanFeedbackReason: "Node Failed",
    repositoryId,
    createdAt: "2026-10-01T08:00:00Z",
  }) as WorkItem;

function renderPage() {
  routeEveryHub(signalRHook, fakeHub());
  stubFetch((call) => {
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
    if (call.path === "/api/v1/repositories")
      return reply(200, [
        { id: "repo-1", name: "Alpha" },
        { id: "repo-2", name: "Beta" },
      ]);
    return reply(404, { error: "not stubbed" });
  });
  render(
    <MemoryRouter>
      <NeedsYou />
    </MemoryRouter>,
    { wrapper: WorkItemHubProvider },
  );
}

describe("the Needs you page", () => {
  test("lists every pending request and every parked run once, newest first", async () => {
    renderPage();

    await screen.findAllByTestId("request-card");
    const order = Array.from(
      document.querySelectorAll('[data-testid="request-card"], [data-testid="parked-entry"]'),
    ).map((el) => el.getAttribute("data-request-kind") ?? "parked");
    // The open PR request parks wi-2, so only wi-3 is listed as parked.
    expect(order).toEqual(["workItemEdit", "globalVariable", "openPr", "parked"]);
    expect(screen.getAllByTestId("parked-entry")).toHaveLength(1);
    expect(within(screen.getByTestId("parked-entry")).getByRole("link").textContent).toContain(
      "#wi-3",
    );
  });

  test("a repository narrows the list to what concerns it, and a request with none shows under All only", async () => {
    renderPage();
    await screen.findAllByTestId("request-card");
    await screen.findByRole("option", { name: "Alpha" });

    fireEvent.change(screen.getByLabelText(/Repository/), { target: { value: "repo-1" } });

    await waitFor(() => expect(screen.queryAllByTestId("request-card")).toHaveLength(1));
    expect(screen.getByTestId("request-card").getAttribute("data-request-kind")).toBe(
      "workItemEdit",
    );
    expect(screen.getByTestId("parked-entry")).toBeTruthy();
  });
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
      { wrapper: WorkItemHubProvider },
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
      { wrapper: WorkItemHubProvider },
    );

    await screen.findByTestId("request-card");
    expect(screen.queryAllByTestId("parked-entry")).toHaveLength(0);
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
      { wrapper: WorkItemHubProvider },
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
      { wrapper: WorkItemHubProvider },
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
      { wrapper: WorkItemHubProvider },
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
    expect(await screen.findByText("Nothing is waiting for you.")).toBeTruthy();
  });
});
