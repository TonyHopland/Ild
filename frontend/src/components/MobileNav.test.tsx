import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, cleanup, within, waitFor, fireEvent } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import { AuthContext } from "../hooks/useAuth";
import * as signalRHook from "../hooks/useSignalR";
import MobileTabBar from "./MobileNav";
import { fakeHub, reply, stubFetch, routeEveryHub } from "../test-support";
import { makeRequest } from "../test-support.requests";
import { NeedsYouProviders } from "../test-support.needsYou";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

function mockHub() {
  const hub = fakeHub();
  routeEveryHub(signalRHook, hub);
  return hub.emit;
}

/**
 * Serves what waits for a person: `requests` pending requests, and the work items parked in
 * Needs you (one per id in `parked`). Null fails every read.
 */
function stubNeedsYou(
  server: { requests: number; parked: string[]; parkingRequestFor?: string[] } | null,
) {
  stubFetch((call) => {
    if (server === null) return reply(404, { error: "not stubbed" });
    if (call.path === "/api/v1/requests")
      return reply(200, [
        ...Array.from({ length: server.requests }, (_, i) =>
          makeRequest({ id: `r-${i}`, workItemId: null }),
        ),
        ...(server.parkingRequestFor ?? []).map((id) =>
          makeRequest({ id: `pr-${id}`, kind: "openPr", workItemId: id }),
        ),
      ]);
    if (call.path === "/api/v1/workitems/page")
      return reply(200, {
        items: server.parked.map((id) => ({
          id,
          repositoryId: "repo-1",
          createdAt: "2026-01-01T00:00:00Z",
        })),
        total: server.parked.length,
      });
    return reply(404, { error: "not stubbed" });
  });
}

function renderTabBar(path = "/taskboard") {
  const logout = vi.fn().mockResolvedValue(undefined);
  render(
    <MemoryRouter initialEntries={[path]}>
      <AuthContext.Provider
        value={{
          user: { id: "1", username: "tester", createdAt: "" },
          token: "t",
          isAuthenticated: true,
          isLoading: false,
          login: vi.fn(),
          logout,
        }}
      >
        <MobileTabBar />
      </AuthContext.Provider>
    </MemoryRouter>,
    { wrapper: NeedsYouProviders },
  );
  return { logout };
}

const tabBar = () => within(screen.getByRole("navigation", { name: "Main" }));

describe("the phone tab bar", () => {
  test("offers the main pages and More, marking the one open", () => {
    mockHub();
    stubNeedsYou(null);
    renderTabBar("/analytics");

    expect(
      tabBar()
        .getAllByRole("link")
        .map((l) => l.textContent),
    ).toEqual(["Taskboard", "Needs you", "Chat", "Loops", "Analytics"]);
    expect(tabBar().getByRole("link", { name: "Analytics" }).className).toContain("is-active");
    expect(tabBar().getByRole("button", { name: "More" })).toBeTruthy();
  });

  test("Needs you carries every pending request and parked item once, follows changes, and shows nothing at zero", async () => {
    const emit = mockHub();
    // w1 is parked by its own open-pull-request request, so it counts once: 2 + that request + w2.
    const server = { requests: 2, parked: ["w1", "w2"], parkingRequestFor: ["w1"] };
    stubNeedsYou(server);
    renderTabBar();

    const needsYou = () => tabBar().getByRole("link", { name: /Needs you/ });
    await waitFor(() => expect(needsYou().textContent).toBe("Needs you4 waiting for you"));

    // An item leaving Needs you moves the count without any request changing.
    server.parked = ["w1"];
    await emit("WorkItemStateChanged", { workItemId: "w2" });
    await waitFor(() => expect(needsYou().textContent).toBe("Needs you3 waiting for you"));

    server.requests = 0;
    server.parkingRequestFor = [];
    server.parked = [];
    await emit("RequestDecided", {
      requestId: "r-0",
      kind: "workItemEdit",
      workItemId: null,
      state: "approved",
    });
    await waitFor(() => expect(needsYou().textContent).toBe("Needs you"));
  });

  test("shows no count when what waits cannot be read", async () => {
    mockHub();
    stubNeedsYou(null);
    // The failed read is logged as it settles: once it has been, the badge has had its answer.
    const logged = vi.spyOn(console, "error").mockImplementation(() => {});
    renderTabBar();

    await waitFor(() => expect(logged).toHaveBeenCalled());
    expect(tabBar().getByRole("link", { name: /Needs you/ }).textContent).toBe("Needs you");
  });

  test("More opens the menu with the other pages and Log out, and Escape closes it", async () => {
    mockHub();
    stubNeedsYou(null);
    const { logout } = renderTabBar("/settings/repositories");

    const more = tabBar().getByRole("button", { name: "More" });
    // On one of the menu's pages, More is the tab marked as open.
    expect(more.className).toContain("is-active");
    fireEvent.click(more);

    const menu = within(screen.getByRole("dialog", { name: "Menu" }));
    expect(menu.getAllByRole("link").map((l) => l.textContent)).toEqual(["Settings", "tester"]);
    expect(menu.getByRole("link", { name: "tester" }).getAttribute("href")).toBe("/settings/user");

    fireEvent.keyDown(window, { key: "Escape" });
    expect(screen.queryByRole("dialog", { name: "Menu" })).toBeNull();

    fireEvent.click(more);
    fireEvent.click(screen.getByRole("link", { name: "tester" }));
    expect(screen.queryByRole("dialog", { name: "Menu" })).toBeNull();

    fireEvent.click(more);
    fireEvent.click(screen.getByRole("button", { name: "Log out" }));
    expect(logout).toHaveBeenCalled();
    expect(screen.queryByRole("dialog", { name: "Menu" })).toBeNull();
  });
});
