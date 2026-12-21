import { afterEach, beforeEach, expect, test, vi } from "vite-plus/test";
import { act, renderHook } from "@testing-library/react";
import { useNow } from "./useNow";

beforeEach(() => {
  vi.useFakeTimers();
  vi.setSystemTime(new Date("2026-10-01T08:00:00Z"));
});
afterEach(() => vi.useRealTimers());

test("returns the time and refreshes it every interval, and stops when unmounted", () => {
  const { result, unmount } = renderHook(() => useNow(60_000));
  const first = result.current;
  expect(first).toBe(Date.now());

  act(() => {
    vi.advanceTimersByTime(59_000);
  });
  expect(result.current).toBe(first);
  act(() => {
    vi.advanceTimersByTime(2_000);
  });
  expect(result.current).toBe(first + 60_000);

  unmount();
  expect(vi.getTimerCount()).toBe(0);
});

test("does not tick with a null interval", () => {
  const { result } = renderHook(() => useNow(null));
  const first = result.current;
  act(() => {
    vi.advanceTimersByTime(10 * 60_000);
  });
  expect(result.current).toBe(first);
  expect(vi.getTimerCount()).toBe(0);
});
