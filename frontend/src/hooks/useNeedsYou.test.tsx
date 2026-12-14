import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import * as signalRHook from "./useSignalR";
import { needsYouEntries, useNeedsYouCount } from "./useNeedsYou";
import { WorkItemHubProvider } from "./useWorkItemHub";
import Header from "../components/Header";
import MobileTabBar from "../components/MobileNav";
import { AuthContext } from "./useAuth";
import { fakeHub, reply, routeEveryHub, stubFetch } from "../test-support";
import { makeRequest } from "../test-support.requests";
import { WorkItemStatus, type WorkItem } from "../types";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

function parked(id: string, at = "2026-10-01T10:00:00Z", repositoryId = "repo-1"): WorkItem {
  return {
    id,
    title: id,
    status: WorkItemStatus.HumanFeedback,
    humanFeedbackReason: "Node Failed",
    repositoryId,
    createdAt: at,
  } as WorkItem;
}

describe("what waits for a person", () => {
  test("lists requests and parked items together, newest first", () => {
    const entries = needsYouEntries(
      [
        makeRequest({ id: "old", createdAt: "2026-10-01T09:00:00Z" }),
        makeRequest({ id: "new", createdAt: "2026-10-01T12:00:00Z" }),
      ],
      [parked("mid", "2026-10-01T10:30:00Z")],
    );

    expect(entries.map((e) => e.id)).toEqual(["request:new", "parked:mid", "request:old"]);
  });

  test("an item parked by a pending request that parks it is that request's entry only", () => {
    const entries = needsYouEntries(
      [
        makeRequest({ id: "pr", kind: "openPr", workItemId: "wi-1" }),
        makeRequest({ id: "answer", kind: "answerRun", workItemId: "wi-2" }),
        makeRequest({ id: "edit", kind: "workItemEdit", workItemId: "wi-3" }),
      ],
      [parked("wi-1"), parked("wi-2"), parked("wi-3")],
    );

    expect(entries.map((e) => e.id).sort()).toEqual([
      "parked:wi-3",
      "request:answer",
      "request:edit",
      "request:pr",
    ]);
  });

  test("a pending merge request explains the item only while it waits to be merged", () => {
    const merge = makeRequest({ id: "merge", kind: "merge", workItemId: "wi-1" });
    const awaitingMerge = {
      ...parked("wi-1"),
      humanFeedbackReason: "PR Awaiting Merge",
    } as WorkItem;
    const askingAPerson = {
      ...parked("wi-1"),
      humanFeedbackReason: "Human Input Needed",
    } as WorkItem;

    expect(needsYouEntries([merge], [awaitingMerge]).map((e) => e.id)).toEqual([
      "request:merge",
    ]);
    expect(
      needsYouEntries([merge], [askingAPerson])
        .map((e) => e.id)
        .sort(),
    ).toEqual(["parked:wi-1", "request:merge"]);
  });

  test("a request carries the repository it concerns, none when it concerns no item", () => {
    const entries = needsYouEntries(
      [
        makeRequest({ id: "edit", workItemId: "wi-1", repositoryId: "repo-1" }),
        makeRequest({ id: "chat", workItemId: null, repositoryId: null }),
      ],
      [parked("wi-9", "2026-10-01T10:00:00Z", "repo-2")],
    );

    expect(Object.fromEntries(entries.map((e) => [e.id, e.repositoryId]))).toEqual({
      "request:edit": "repo-1",
      "request:chat": null,
      "parked:wi-9": "repo-2",
    });
  });
});

function Count() {
  return <span data-testid="count">{String(useNeedsYouCount())}</span>;
}

describe("the count", () => {
  test("is the number of entries, the same on the desktop header and the mobile tab bar", async () => {
    routeEveryHub(signalRHook, fakeHub());
    stubFetch((call) => {
      if (call.path === "/api/v1/requests")
        return reply(200, [
          makeRequest({ id: "a", kind: "openPr", workItemId: "wi-1" }),
          makeRequest({ id: "b", kind: "globalVariable", workItemId: null }),
        ]);
      if (call.path === "/api/v1/workitems/page")
        return reply(200, { items: [parked("wi-1"), parked("wi-2")], total: 2 });
      return reply(404, { error: "not stubbed" });
    });

    render(
      <MemoryRouter>
        <AuthContext.Provider
          value={{
            user: { id: "1", username: "tester", createdAt: "" },
            token: "t",
            isAuthenticated: true,
            isLoading: false,
            login: vi.fn(),
            logout: vi.fn(),
          }}
        >
          <Count />
          <Header />
          <MobileTabBar />
        </AuthContext.Provider>
      </MemoryRouter>,
      { wrapper: WorkItemHubProvider },
    );

    // Two requests and one parked item that no request explains: wi-1 is the open PR request.
    await waitFor(() => expect(screen.getByTestId("count").textContent).toBe("3"));
    const header = screen.getByRole("link", { name: "Needs you", description: "3" });
    expect(header.getAttribute("href")).toBe("/needs-you");
    const tab = screen
      .getByRole("navigation", { name: "Main" })
      .querySelector('a[href="/needs-you"]');
    expect(tab?.textContent).toBe("Needs you3 waiting for you");
  });
});
