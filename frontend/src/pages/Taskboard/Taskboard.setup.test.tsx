import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, render, screen, waitFor, fireEvent } from "@testing-library/react";
import { MemoryRouter, Routes, Route } from "react-router";
import Taskboard from "./index";
import { foldedColumnKey } from "../../hooks/useFoldedColumns";
import { seedPreferences } from "../../utils/userPreferences";
import { holdPolls, mockTaskboardServer, signalRHub } from "../../test-support";
import { WorkItemStatus } from "../../types";
import * as authServices from "../../services/auth";
import type { SetupStatus } from "../../services/auth";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";

vi.mock("../../hooks/useSignalR", async () =>
  (await import("../../test-support")).fakeSignalRModule(),
);

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  localStorage.clear();
});

beforeEach(() => {
  holdPolls();
  signalRHub.reset();
  localStorage.clear();
  seedPreferences({ [foldedColumnKey(WorkItemStatus.Done)]: "false" });
});

function renderBoard(status: SetupStatus) {
  mockTaskboardServer([]);
  vi.spyOn(authServices.setupService, "get").mockResolvedValue(status);
  vi.spyOn(authServices.settingsService, "get").mockResolvedValue({
    key: authServices.SchedulerSettingKeys.IsPaused,
    value: "false",
  });
  return render(
    <MemoryRouter initialEntries={["/taskboard"]}>
      <Routes>
        <Route path="/taskboard" element={<Taskboard />} />
      </Routes>
    </MemoryRouter>,
    { wrapper: WorkItemHubProvider },
  );
}

describe("Taskboard first-run checklist", () => {
  test("shows the checklist in place of the columns when the server says to", async () => {
    renderBoard({
      hasCodeHost: false,
      hasRepository: false,
      hasAiProvider: false,
      hasLoopTemplate: true,
      hasWorkItem: false,
      canRun: false,
      showChecklist: true,
    });

    expect(await screen.findByRole("heading", { name: "Set up ILD" })).toBeTruthy();
    expect(document.querySelector(".taskboard")).toBeNull();
  });

  test("shows the board and no checklist when the server does not ask for it", async () => {
    renderBoard({
      hasCodeHost: true,
      hasRepository: true,
      hasAiProvider: true,
      hasLoopTemplate: true,
      hasWorkItem: false,
      canRun: true,
      showChecklist: false,
    });

    await waitFor(() => expect(document.querySelector(".taskboard")).not.toBeNull());
    expect(authServices.setupService.get).toHaveBeenCalled();
    expect(screen.queryByRole("heading", { name: "Set up ILD" })).toBeNull();
  });

  test("dismissing swaps the checklist for the board", async () => {
    const get = vi.spyOn(authServices.setupService, "get");
    renderBoard({
      hasCodeHost: false,
      hasRepository: false,
      hasAiProvider: false,
      hasLoopTemplate: false,
      hasWorkItem: false,
      canRun: false,
      showChecklist: true,
    });
    vi.spyOn(authServices.setupService, "dismiss").mockResolvedValue();
    await screen.findByRole("heading", { name: "Set up ILD" });
    get.mockResolvedValue({
      hasCodeHost: false,
      hasRepository: false,
      hasAiProvider: false,
      hasLoopTemplate: false,
      hasWorkItem: false,
      canRun: false,
      showChecklist: false,
    });

    fireEvent.click(screen.getByRole("button", { name: "Dismiss — I know what I'm doing" }));

    await waitFor(() => expect(document.querySelector(".taskboard")).not.toBeNull());
    expect(screen.queryByRole("heading", { name: "Set up ILD" })).toBeNull();
  });
});
