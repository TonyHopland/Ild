import { act, renderHook } from "@testing-library/react";
import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { authService } from "./auth";
import {
  changeChatSettings,
  useChatSettingsWrites,
  type ChatSettingsIo,
} from "./chatSettingsWrites";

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
