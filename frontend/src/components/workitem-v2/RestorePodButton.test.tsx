import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, fireEvent, cleanup, act } from "@testing-library/react";
import FilesPanel from "./FilesPanel";
import ContainerStats from "./ContainerStats";
import RestorePodButton, { RestorePod, useRestoreNote } from "./RestorePodButton";
import { PreviewPanel } from "./panels";
import { WorkItem, WorkItemStatus } from "../../types";
import type { WorkItemDetail } from "./useWorkItemDetail";
import * as authServices from "../../services/auth";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const LOST = { status: 409, message: "The run pod no longer exists.", code: "run-pod-lost" };

function item(overrides: Partial<WorkItem> = {}): WorkItem {
  return {
    id: "wi-1",
    title: "Test",
    description: "",
    status: WorkItemStatus.HumanFeedback,
    priority: 0,
    tags: [],
    loopTemplateId: "t",
    loopTemplateVersion: "v1",
    repositoryId: "repo-1",
    prUrl: null,
    pullRequestBranch: null,
    humanFeedbackReason: null,
    humanFeedbackActions: null,
    createdAt: "2025-01-01T00:00:00Z",
    startedAt: null,
    completedAt: null,
    currentLoopRunId: "run-1",
    dependencyIds: [],
    dependentIds: [],
    worktreePath: "/tmp/wt",
    branchName: "ild/wi-1",
    ...overrides,
  };
}

async function flush() {
  await act(async () => {
    await Promise.resolve();
    await Promise.resolve();
  });
}

describe("Restore pod", () => {
  test("the Files tab offers it on run-pod-lost, and restoring reads the files again", async () => {
    vi.spyOn(authServices.workItemService, "getFileCommits").mockResolvedValue({
      baseSha: "ba5e".repeat(10),
      commits: [],
    });
    const getFiles = vi
      .spyOn(authServices.workItemService, "getFiles")
      .mockRejectedValueOnce(LOST)
      .mockResolvedValue({
        worktreePath: "/tmp/wt",
        files: [{ path: "a.ts", changeStatus: "none" }],
      });
    const restore = vi
      .spyOn(authServices.workItemService, "restorePod")
      .mockResolvedValue({ restored: true, message: "Its volume survived." });
    render(<FilesPanel workItem={item()} />);
    await flush();

    fireEvent.click(screen.getByRole("button", { name: "Restore pod" }));
    await flush();

    expect(restore).toHaveBeenCalledWith("wi-1");
    expect(screen.getByText("Its volume survived.")).toBeTruthy();
    expect(getFiles).toHaveBeenCalledTimes(2);
    expect(await screen.findByText("a.ts")).toBeTruthy();
  });

  test("the Files tab shows no button for another failure", async () => {
    vi.spyOn(authServices.workItemService, "getFileCommits").mockResolvedValue({
      baseSha: "ba5e".repeat(10),
      commits: [],
    });
    vi.spyOn(authServices.workItemService, "getFiles").mockRejectedValue({
      status: 500,
      message: "boom",
    });
    render(<FilesPanel workItem={item()} />);
    await flush();

    expect(screen.getByText("boom")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Restore pod" })).toBeNull();
  });

  test("the Preview tab offers it when the preview answers run-pod-lost, and restoring reads the preview again", async () => {
    const refreshPreview = vi.fn();
    vi.spyOn(authServices.workItemService, "restorePod").mockResolvedValue({
      restored: false,
      message: "The pod is already present; nothing was restored.",
    });
    const detail = {
      preview: null,
      previewLoading: false,
      previewError: LOST.message,
      previewPodLost: true,
      previewRestore: {
        note: null,
        noted: vi.fn(),
        clear: vi.fn(),
        read: <T,>(f: () => Promise<T>) => f(),
      },
      repositories: [],
      reloadRepositories: async () => {},
      refreshPreview,
    } as unknown as WorkItemDetail;
    render(<PreviewPanel workItem={item()} detail={detail} />);

    fireEvent.click(screen.getByRole("button", { name: "Restore pod" }));
    await flush();

    expect(refreshPreview).toHaveBeenCalled();
  });

  test("the Preview tab shows no button for an ordinary error", () => {
    const detail = {
      preview: null,
      previewLoading: false,
      previewError: "nope",
      previewPodLost: false,
      previewRestore: {
        note: null,
        noted: vi.fn(),
        clear: vi.fn(),
        read: <T,>(f: () => Promise<T>) => f(),
      },
      repositories: [],
      reloadRepositories: async () => {},
    } as unknown as WorkItemDetail;
    render(<PreviewPanel workItem={item()} detail={detail} />);

    expect(screen.queryByRole("button", { name: "Restore pod" })).toBeNull();
  });

  test("the Container tab offers it on run-pod-lost, and restoring reads the stats again", async () => {
    const stats = vi
      .spyOn(authServices.loopRunService, "getContainerStats")
      .mockRejectedValueOnce(LOST)
      .mockResolvedValue({ state: "stopped" });
    vi.spyOn(authServices.workItemService, "restorePod").mockResolvedValue({
      restored: true,
      message: "Back from the checkpoint.",
    });
    render(<ContainerStats loopRunId="run-1" workItemId="wi-1" active />);
    await flush();

    fireEvent.click(screen.getByRole("button", { name: "Restore pod" }));
    await flush();

    expect(stats.mock.calls.length).toBeGreaterThanOrEqual(2);
    expect(screen.getByText("Container not running")).toBeTruthy();
    expect(screen.getByText("Back from the checkpoint.")).toBeTruthy();
  });

  test("the Container tab's note ends with the read after the one the restore starts", async () => {
    const stats = vi
      .spyOn(authServices.loopRunService, "getContainerStats")
      .mockRejectedValueOnce(LOST)
      .mockResolvedValue({ state: "stopped" });
    vi.spyOn(authServices.workItemService, "restorePod").mockResolvedValue({
      restored: true,
      message: "Back from the checkpoint.",
    });
    render(<ContainerStats loopRunId="run-1" workItemId="wi-1" active />);
    await flush();
    fireEvent.click(screen.getByRole("button", { name: "Restore pod" }));
    await flush();
    expect(screen.getByText("Back from the checkpoint.")).toBeTruthy();

    fireEvent.click(screen.getByRole("button", { name: "Try again" }));
    await flush();

    expect(stats).toHaveBeenCalledTimes(3);
    expect(screen.queryByText("Back from the checkpoint.")).toBeNull();
  });

  test("progress is shown while restoring and a failure is told", async () => {
    let fail: (e: unknown) => void = () => {};
    vi.spyOn(authServices.workItemService, "restorePod").mockReturnValue(
      new Promise((_, reject) => {
        fail = reject;
      }),
    );
    render(<RestorePodButton workItemId="wi-1" onRestored={() => {}} />);

    fireEvent.click(screen.getByRole("button", { name: "Restore pod" }));
    await flush();
    expect(
      (screen.getByRole("button", { name: "Restoring pod…" }) as HTMLButtonElement).disabled,
    ).toBe(true);

    await act(async () => fail({ status: 409, message: "Nothing to make it from." }));
    expect(screen.getByRole("alert").textContent).toBe("Nothing to make it from.");
    expect(screen.getByRole("button", { name: "Restore pod" })).toBeTruthy();
  });
});

describe("Restore pod note", () => {
  function Harness({ lost }: { lost: boolean }) {
    const restore = useRestoreNote();
    return (
      <>
        <button onClick={() => void restore.read(async () => {})}>read</button>
        <RestorePod
          workItemId="wi-1"
          lost={lost}
          restore={restore}
          reload={() => void restore.read(async () => {})}
        />
      </>
    );
  }

  test("what came back stays through the read the restore starts, ends with the next read, and never returns", async () => {
    vi.spyOn(authServices.workItemService, "restorePod").mockResolvedValue({
      restored: true,
      message: "Back from the checkpoint.",
    });
    const view = render(<Harness lost />);

    fireEvent.click(screen.getByRole("button", { name: "Restore pod" }));
    await flush();
    view.rerender(<Harness lost={false} />);
    expect(screen.getByText("Back from the checkpoint.")).toBeTruthy();

    fireEvent.click(screen.getByRole("button", { name: "read" }));
    expect(screen.queryByText("Back from the checkpoint.")).toBeNull();

    view.rerender(<Harness lost />);
    view.rerender(<Harness lost={false} />);
    expect(screen.queryByText("Back from the checkpoint.")).toBeNull();
  });

  test("a note is dropped when the pod is lost again", async () => {
    vi.spyOn(authServices.workItemService, "restorePod").mockResolvedValue({
      restored: true,
      message: "First time.",
    });
    const view = render(<Harness lost />);
    fireEvent.click(screen.getByRole("button", { name: "Restore pod" }));
    await flush();
    view.rerender(<Harness lost={false} />);
    expect(screen.getByText("First time.")).toBeTruthy();

    view.rerender(<Harness lost />);
    view.rerender(<Harness lost={false} />);

    expect(screen.queryByText("First time.")).toBeNull();
  });
});
