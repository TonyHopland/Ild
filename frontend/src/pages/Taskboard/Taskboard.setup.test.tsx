import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, render, screen, waitFor, fireEvent, within } from "@testing-library/react";
import { MemoryRouter, Routes, Route } from "react-router";
import Taskboard from "./index";
import { foldedColumnKey } from "../../hooks/useFoldedColumns";
import { seedPreferences } from "../../utils/userPreferences";
import { holdPolls, mockTaskboardServer, signalRHub } from "../../test-support";
import { WorkItemStatus, type Repository, type WorkItem } from "../../types";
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

  test("creating the first work item shows the board without waiting for a poll", async () => {
    const waiting: SetupStatus = {
      hasCodeHost: true,
      hasRepository: true,
      hasAiProvider: true,
      hasLoopTemplate: true,
      hasWorkItem: false,
      canRun: true,
      showChecklist: true,
    };
    renderBoard(waiting);
    vi.spyOn(authServices.repositoryService, "getEvery").mockResolvedValue([
      { id: "repo-1", name: "Repo One" } as Repository,
    ]);
    vi.spyOn(authServices.loopTemplateService, "getEvery").mockResolvedValue([]);
    vi.spyOn(authServices.aiAgentService, "getAll").mockResolvedValue([]);
    vi.spyOn(authServices.settingsService, "getAttachmentLimits").mockResolvedValue({
      maxBytesPerFile: 1024,
      maxFilesPerRequest: 1,
      maxTotalBytesPerWorkItem: 1024,
    });
    vi.spyOn(authServices.workItemService, "create").mockResolvedValue({
      id: "wi-1",
      title: "First",
      status: WorkItemStatus.Backlog,
    } as WorkItem);
    await screen.findByRole("heading", { name: "Set up ILD" });
    fireEvent.click(screen.getAllByRole("button", { name: "New work item" })[0]);
    await within(await screen.findByRole("dialog")).findByRole("option", { name: "Repo One" });
    fireEvent.change(screen.getByLabelText("Title"), { target: { value: "First" } });
    fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-1" } });
    vi.mocked(authServices.setupService.get).mockResolvedValue({
      ...waiting,
      hasWorkItem: true,
      showChecklist: false,
    });

    fireEvent.click(screen.getByRole("button", { name: "Save to backlog" }));

    await waitFor(() => expect(document.querySelector(".taskboard")).not.toBeNull());
  });
});
