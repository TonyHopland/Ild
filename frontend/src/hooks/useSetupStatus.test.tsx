import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { act, cleanup, render, screen, waitFor } from "@testing-library/react";
import { notifySetupChanged, useSetupStatus } from "./useSetupStatus";
import * as authServices from "../services/auth";
import type { SetupStatus } from "../services/auth";

afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.restoreAllMocks();
});

const status = (over: Partial<SetupStatus>): SetupStatus => ({
  hasCodeHost: true,
  hasRepository: true,
  hasAiProvider: true,
  hasLoopTemplate: true,
  hasWorkItem: false,
  canRun: true,
  showChecklist: false,
  ...over,
});

function Reader({ name }: { name: string }) {
  const { status: s } = useSetupStatus();
  return <span data-testid={name}>{s === null ? "unknown" : String(s.showChecklist)}</span>;
}

describe("useSetupStatus", () => {
  test("two readers share one request, and a change reads again once", async () => {
    const get = vi.spyOn(authServices.setupService, "get").mockResolvedValue(status({}));
    render(
      <>
        <Reader name="a" />
        <Reader name="b" />
      </>,
    );
    await waitFor(() => expect(screen.getByTestId("a").textContent).toBe("false"));
    expect(screen.getByTestId("b").textContent).toBe("false");
    expect(get).toHaveBeenCalledTimes(1);

    get.mockResolvedValue(status({ showChecklist: true }));
    act(() => notifySetupChanged());
    await waitFor(() => expect(screen.getByTestId("b").textContent).toBe("true"));
    expect(get).toHaveBeenCalledTimes(2);
  });

  test("polls only while the checklist shows", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const get = vi.spyOn(authServices.setupService, "get").mockResolvedValue(status({}));
    render(<Reader name="a" />);
    await waitFor(() => expect(screen.getByTestId("a").textContent).toBe("false"));

    await act(() => vi.advanceTimersByTimeAsync(60000));
    expect(get).toHaveBeenCalledTimes(1);

    get.mockResolvedValue(status({ showChecklist: true, canRun: false }));
    act(() => notifySetupChanged());
    await waitFor(() => expect(screen.getByTestId("a").textContent).toBe("true"));
    const before = get.mock.calls.length;
    await act(() => vi.advanceTimersByTimeAsync(15000));
    expect(get.mock.calls.length).toBeGreaterThan(before);
  });
});
