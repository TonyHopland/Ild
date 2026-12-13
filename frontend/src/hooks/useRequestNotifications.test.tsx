import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, renderHook } from "@testing-library/react";
import * as signalRHook from "./useSignalR";
import { WorkItemHubProvider } from "./useWorkItemHub";
import { useRequestNotifications } from "./useRequestNotifications";
import { fakeHub, reply, routeEveryHub, stubFetch } from "../test-support";
import { feedbackReasonLabel } from "../utils/labels";
import { PreferenceKeys, clearPreferences, setPreference } from "../utils/userPreferences";

const shown: [string, NotificationOptions | undefined][] = [];

beforeEach(() => {
  vi.useFakeTimers();
  shown.length = 0;
  class MockNotification {
    static permission = "granted";
    constructor(title: string, options?: NotificationOptions) {
      shown.push([title, options]);
    }
  }
  vi.stubGlobal("Notification", MockNotification);
  stubFetch(() => reply(404, { error: "not stubbed" }));
});

afterEach(() => {
  cleanup();
  clearPreferences();
  vi.useRealTimers();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

function mount() {
  const hub = fakeHub();
  routeEveryHub(signalRHook, hub);
  renderHook(() => useRequestNotifications(), { wrapper: WorkItemHubProvider });
  return hub;
}

describe("browser notifications for what waits for the user", () => {
  test("a new request says what it asks, in the UI's words, wherever the app is open", async () => {
    const hub = mount();

    await hub.emit("RequestCreated", { requestId: "r-1", kind: "merge", workItemId: "wi-7" });

    expect(shown).toEqual([["Needs you", { body: "Merge the pull request on #wi-7" }]]);
  });

  test("a run parked for a person says why, in the UI's words", async () => {
    const hub = mount();

    await hub.emit("HumanFeedbackRequired", { workItemId: "wi-1", reason: "Node Failed" });
    await vi.advanceTimersByTimeAsync(1500);

    expect(shown).toHaveLength(1);
    expect(shown[0][0]).toBe("Needs you");
    expect(shown[0][1]?.body).toBe(`#wi-1: ${feedbackReasonLabel("Node Failed")}`);
  });

  test("an item parked by a request that parks it is told once, as the request", async () => {
    const hub = mount();

    await hub.emit("RequestCreated", { requestId: "r-1", kind: "openPr", workItemId: "wi-1" });
    await hub.emit("HumanFeedbackRequired", {
      workItemId: "wi-1",
      reason: "PR Awaiting Approval",
    });
    await vi.advanceTimersByTimeAsync(1500);

    expect(shown).toHaveLength(1);
    expect(shown[0][1]?.body).toBe("Open the pull request on #wi-1");
  });

  test("a request heard after the item's feedback hint is still the only notice", async () => {
    const hub = mount();

    await hub.emit("HumanFeedbackRequired", { workItemId: "wi-1", reason: "PR Awaiting Approval" });
    await vi.advanceTimersByTimeAsync(300);
    await hub.emit("RequestCreated", { requestId: "r-1", kind: "openPr", workItemId: "wi-1" });
    await vi.advanceTimersByTimeAsync(1500);

    expect(shown.map(([, options]) => options?.body)).toEqual(["Open the pull request on #wi-1"]);
  });

  test("nothing is shown when notifications are off in settings", async () => {
    setPreference(PreferenceKeys.NotificationsEnabled, "false");
    const hub = mount();

    await hub.emit("RequestCreated", { requestId: "r-1", kind: "merge", workItemId: "wi-7" });
    await hub.emit("HumanFeedbackRequired", { workItemId: "wi-1", reason: "Node Failed" });
    await vi.advanceTimersByTimeAsync(1500);

    expect(shown).toEqual([]);
  });
});
