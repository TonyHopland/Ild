import { afterEach, beforeEach, expect, test, vi } from "vite-plus/test";
import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import WorkItemModalV2 from "./WorkItemModalV2";
import { WorkItemStatus, type WorkItem } from "../../types";
import * as authServices from "../../services/auth";
import * as signalRHook from "../../hooks/useSignalR";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";
import { fakeHub, flushPromises, routeEveryHub, stubRunChecks } from "../../test-support";

/** Every run an agent terminal was rendered for, as one connects to its run at once. */
const connected: string[] = [];

vi.mock("../AgentTerminal", () => ({
  default: ({ loopRunId }: { loopRunId: string }) => {
    connected.push(loopRunId);
    return <div>agent on {loopRunId}</div>;
  },
}));

vi.mock("../LoopRunTerminal", () => ({
  default: ({ loopRunId }: { loopRunId: string }) => <div>shell on {loopRunId}</div>,
}));

vi.mock("./OpenAgentPicker", () => ({
  default: ({ onOpen }: { onOpen: (choice: unknown) => void }) => (
    <button onClick={() => onOpen({ agent: { id: "a", name: "Coder" }, sessionId: null })}>
      Pick
    </button>
  ),
}));

beforeEach(stubRunChecks);

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

test("an agent goes with its run's worktree and is not opened on the item's next run", async () => {
  routeEveryHub(signalRHook, fakeHub());
  vi.spyOn(authServices.repositoryService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.loopTemplateService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.aiAgentService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getRuns").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getDependencies").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getAll").mockResolvedValue([]);
  const item = {
    id: "wi-1",
    title: "Item",
    description: "",
    status: WorkItemStatus.HumanFeedback,
    tags: [],
    dependencyIds: [],
    dependentIds: [],
    worktreePath: "/w",
    currentLoopRunId: "run-1",
  } as unknown as WorkItem;
  const dialog = (workItem: WorkItem) => (
    <MemoryRouter>
      <WorkItemModalV2 workItem={workItem} onClose={vi.fn()} onSave={vi.fn()} />
    </MemoryRouter>
  );
  const view = render(dialog(item), { wrapper: WorkItemHubProvider });
  await flushPromises();
  for (const name of [/Container/, "Open agent", "Pick"]) {
    await act(async () => {
      fireEvent.click(screen.getByRole(name instanceof RegExp ? "tab" : "button", { name }));
    });
  }
  screen.getByText("agent on run-1");
  // Editing would unmount the agent, and leaving the edit would start another.
  await act(async () => {
    fireEvent.click(screen.getByRole("tab", { name: /Overview/ }));
  });
  const edit = () => screen.getByRole<HTMLButtonElement>("button", { name: "Edit" });
  expect(edit().disabled).toBe(true);

  // Cleaning up the run takes its worktree, and with it the tab that holds the agent's Close button.
  await act(async () => {
    view.rerender(dialog({ ...item, worktreePath: undefined }));
  });
  expect(edit().disabled).toBe(false);
  await act(async () => {
    view.rerender(dialog(item));
  });
  for (const name of [/Container/, "Open agent", "Pick"]) {
    await act(async () => {
      fireEvent.click(screen.getByRole(name instanceof RegExp ? "tab" : "button", { name }));
    });
  }

  await act(async () => {
    view.rerender(dialog({ ...item, currentLoopRunId: "run-2" }));
  });

  expect(connected).not.toContain("run-2");
  screen.getByRole("button", { name: "Open agent" });

  // A shell stays open over to the item's next run.
  await act(async () => {
    fireEvent.click(screen.getByRole("button", { name: "Open Terminal" }));
  });
  await act(async () => {
    view.rerender(dialog({ ...item, currentLoopRunId: "run-3" }));
  });
  screen.getByText("shell on run-3");
});
