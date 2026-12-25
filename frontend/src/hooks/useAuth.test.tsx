import { afterEach, expect, test, vi } from "vite-plus/test";
import { act, cleanup, renderHook } from "@testing-library/react";
import { authService } from "../services/auth";
import { useProvideAuth } from "./useAuth";

afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.restoreAllMocks();
  localStorage.clear();
});

test("a server that is not answering does not sign the person out", async () => {
  vi.useFakeTimers();
  const user = { id: "u1", username: "sam", createdAt: "2026-01-01T00:00:00Z" };
  authService.setAuth(user, "token");
  vi.spyOn(authService, "getMe")
    .mockRejectedValueOnce({ status: 503, message: "Service Unavailable" })
    .mockResolvedValue(user);

  const { result } = renderHook(() => useProvideAuth());
  await act(() => vi.advanceTimersByTimeAsync(0));

  expect(result.current).toMatchObject({ isLoading: true, notAnswering: true });
  expect(authService.getToken()).toBe("token");

  await act(() => vi.advanceTimersByTimeAsync(3000));

  expect(result.current).toMatchObject({ isLoading: false, isAuthenticated: true });
});
