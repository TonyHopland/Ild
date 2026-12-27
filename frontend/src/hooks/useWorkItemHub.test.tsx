import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, render, renderHook } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import * as signalRHook from "./useSignalR";
import { useSharedWorkItemHub } from "./useWorkItemHub";
import { NeedsYouProviders } from "../test-support.needsYou";
import { fakeHub, reply, stubFetch } from "../test-support";
import { AuthContext } from "./useAuth";
import SchedulerChip from "../components/SchedulerChip";
import MobileTabBar from "../components/MobileNav";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe("the shared work-item hub", () => {
  test("the scheduler chip and the tab bar's count listen on the one connection the provider opens", () => {
    const shared = fakeHub();
    const unused = fakeHub();
    // The provider asks for the hub by URL; a hook handed a connection asks for none.
    const useSignalR = vi
      .spyOn(signalRHook, "useSignalR")
      .mockImplementation((url) => (url === null ? unused.connection : shared.connection));
    stubFetch(() => reply(404, { error: "not stubbed" }));

    render(
      <MemoryRouter>
        <AuthContext.Provider
          value={{
            user: { id: "1", username: "user-one", createdAt: "" },
            token: "t",
            isAuthenticated: true,
            isLoading: false,
            login: vi.fn(),
            logout: vi.fn(),
          }}
        >
          <NeedsYouProviders>
            <SchedulerChip />
            <MobileTabBar />
          </NeedsYouProviders>
        </AuthContext.Provider>
      </MemoryRouter>,
    );

    // The scheduler's change and the Needs-you count's hint, both on the shared hub.
    expect(Object.keys(shared.handlers).sort()).toEqual([
      "RequestCreated",
      "RequestDecided",
      "SchedulerStateChanged",
      "WorkItemPrStatusChanged",
      "WorkItemStateChanged",
    ]);
    expect(Object.keys(unused.handlers)).toEqual([]);
    // Only the provider asked for the hub by URL, once: no hook opened its own.
    expect(useSignalR.mock.calls.filter(([url]) => url !== null)).toEqual([["/hubs/work-item"]]);
  });

  test("asking for it outside the provider is an error that names the provider", () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    expect(() => renderHook(() => useSharedWorkItemHub())).toThrow(/WorkItemHubProvider/);
  });
});
