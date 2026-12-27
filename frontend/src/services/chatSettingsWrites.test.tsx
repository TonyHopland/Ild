import { act, renderHook } from "@testing-library/react";
import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { authService } from "./auth";
import {
  changeChatSettings,
  onChatSettingsWritten,
  useChatSettingsWrites,
  writeChatSettings,
  type ChatSettingsIo,
} from "./chatSettingsWrites";
import limits from "../../test-limits.json";

afterEach(() => {
  vi.restoreAllMocks();
});

/** A write that stays in flight until the test settles it. */
function pendingIo() {
  let settle: (failure?: Error) => void = () => {};
  const update = vi.fn(
    (_id: string, _change: unknown) =>
      new Promise<void>((resolve, reject) => {
        settle = (failure) => (failure ? reject(failure) : resolve());
      }),
  );
  const io: ChatSettingsIo = { update, refreshHistory: () => Promise.resolve() };
  return { io, update, settle: (failure?: Error) => settle(failure) };
}

describe("chat settings writes on sign-out", () => {
  test.each([
    ["is read back", undefined],
    ["fails", new Error("Forbidden")],
  ])(
    "forgets what was waiting, held or failed, and sends nothing for the next person when the write still under way %s",
    async (_, failure) => {
      vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response("", { status: 200 }));
      const { io, update, settle } = pendingIo();
      const { result } = renderHook(() => useChatSettingsWrites());

      act(() => {
        void changeChatSettings("chat-1", { permissions: { createWorkItems: "allow" } }, io);
        void changeChatSettings("chat-1", { permissions: { manageRuns: "allow" } }, io);
      });
      expect(result.current.waiting["chat-1"]).toBeTruthy();
      expect(result.current.chosen["chat-1"]).toBeTruthy();

      await act(() => authService.logout());

      expect(result.current).toEqual({ errors: {}, chosen: {}, busy: new Set(), waiting: {} });

      await act(async () => {
        settle(failure);
        await Promise.resolve();
      });

      expect(update).toHaveBeenCalledTimes(1);
      expect(result.current).toEqual({ errors: {}, chosen: {}, busy: new Set(), waiting: {} });
    },
  );
});

describe("follows and settings changes made while a write is under way", () => {
  test("are sent one at a time, in the order they were made", async () => {
    const { io, update } = pendingIo();
    const sent: unknown[] = [];
    let settle: () => void = () => {};
    update.mockImplementationOnce(() => new Promise<void>((resolve) => (settle = resolve)));
    update.mockImplementation(async (_, change) => void sent.push(change));

    void changeChatSettings("chat-1", { repositories: true }, io);
    void changeChatSettings("chat-1", { addWorkItemIds: ["1"] }, io);
    void writeChatSettings("chat-1", async () => void sent.push("follow"), io);
    void changeChatSettings("chat-1", { addWorkItemIds: ["2"] }, io);
    settle();

    await vi.waitFor(
      () => expect(sent).toEqual([{ addWorkItemIds: ["1"] }, "follow", { addWorkItemIds: ["2"] }]),
      { timeout: limits.waitTimeoutMs },
    );
  });

  test("a waiting follow is not sent after sign-out", async () => {
    vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response("", { status: 200 }));
    const { io, settle } = pendingIo();
    const follow = vi.fn(() => Promise.resolve());
    void changeChatSettings("chat-1", { repositories: true }, io);
    void writeChatSettings("chat-1", follow, io);

    await authService.logout();
    settle();
    // A macrotask, so everything the settled write leads to has run.
    await new Promise((resolve) => setTimeout(resolve));

    expect(follow).not.toHaveBeenCalled();
  });

  test("both failures are told when the write that was waiting fails too", async () => {
    const { io, settle } = pendingIo();
    const { result } = renderHook(() => useChatSettingsWrites());

    act(() => {
      void changeChatSettings("chat-2", { repositories: true }, io);
      void writeChatSettings("chat-2", () => Promise.reject(new Error("No such item.")), io);
    });
    await act(async () => {
      settle(new Error("Forbidden."));
      await new Promise((resolve) => setTimeout(resolve));
    });

    expect(result.current.errors["chat-2"]).toEqual({ settings: ["Forbidden.", "No such item."] });
  });

  test("a choice made after the failure, joining a waiting one, clears the message when saved", async () => {
    const { io, update, settle } = pendingIo();
    const { result } = renderHook(() => useChatSettingsWrites());
    let readBack: () => void = () => {};
    const stop = onChatSettingsWritten(() => new Promise<void>((resolve) => (readBack = resolve)));
    const tick = () => act(() => new Promise<void>((resolve) => setTimeout(resolve)));

    act(() => {
      void changeChatSettings("chat-3", { addWorkItemIds: ["1"] }, io);
      void changeChatSettings("chat-3", { addWorkItemIds: ["2"] }, io);
    });
    settle(new Error("Forbidden."));
    await tick();
    act(() => void changeChatSettings("chat-3", { addWorkItemIds: ["3"] }, io));
    readBack();
    await tick();
    expect(update).toHaveBeenLastCalledWith("chat-3", { addWorkItemIds: ["2", "3"] });
    settle();
    await tick();
    readBack();
    await tick();

    expect(result.current.errors["chat-3"]).toEqual({});
    stop();
  });

  test("a failure waited behind keeps earlier messages only on the switches it touched", async () => {
    const { io, settle } = pendingIo();
    const { result } = renderHook(() => useChatSettingsWrites());
    const fail = (message: string) =>
      act(async () => {
        settle(new Error(message));
        await new Promise((resolve) => setTimeout(resolve));
      });

    act(() => void changeChatSettings("chat-4", { permissions: { createWorkItems: "off" } }, io));
    await fail("Old.");
    act(() => {
      void changeChatSettings("chat-4", { permissions: { manageRuns: "allow" } }, io);
      void changeChatSettings("chat-4", { permissions: { createWorkItems: "ask" } }, io);
    });
    await fail("Runs.");
    await fail("New.");

    expect(result.current.errors["chat-4"]).toEqual({
      createWorkItems: ["New."],
      manageRuns: ["Runs."],
    });
  });
});
