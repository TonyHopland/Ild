import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, fireEvent, cleanup, act, waitFor } from "@testing-library/react";
import EditPanel from "./EditPanel";
import { WorkItem, WorkItemStatus, Repository } from "../../types";
import * as authServices from "../../services/auth";
import type { WorkItemDetail } from "./useWorkItemDetail";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

function repo(id: string, name: string): Repository {
  return {
    id,
    name,
    remoteProviderId: "rp-1",
    cloneUrl: `https://example.com/o/${name}.git`,
    defaultBranch: "main",
    worktreesPath: null,
    defaultIntakeStatus: WorkItemStatus.Backlog,
    createdAt: "2025-01-01T00:00:00Z",
  };
}

function makeWorkItem(overrides: Partial<WorkItem> = {}): WorkItem {
  return {
    id: "wi-1",
    title: "Test",
    description: "",
    status: WorkItemStatus.Backlog,
    priority: 0,
    tags: [],
    loopTemplateId: "tmpl-1",
    loopTemplateVersion: "v1",
    repositoryId: "repo-a",
    prUrl: null,
    pullRequestBranch: null,
    humanFeedbackReason: null,
    humanFeedbackActions: null,
    createdAt: "2025-01-01T00:00:00Z",
    startedAt: null,
    completedAt: null,
    currentLoopRunId: null,
    dependencyIds: [],
    dependentIds: [],
    worktreePath: null,
    branchName: null,
    ...overrides,
  };
}

function makeDetail(): WorkItemDetail {
  return {
    repositories: [repo("repo-a", "alpha"), repo("repo-b", "beta")],
    templates: [],
    aiProviders: [],
    whileBusy: async (fn: () => Promise<void>) => fn(),
    editAttachments: {
      staged: [],
      limits: null,
      stagingError: null,
      uploading: false,
      add: () => {},
      remove: () => {},
      clear: () => {},
      hasPending: () => false,
      forgetUploaded: () => {},
      handlePaste: () => {},
      uploadAll: async () => ({ ok: true, abandoned: false, errors: [] }),
    },
  } as unknown as WorkItemDetail;
}

describe("EditPanel repository", () => {
  test("an existing item's repository can be changed for its next run and is saved", async () => {
    const workItem = makeWorkItem();
    const saved = makeWorkItem({ repositoryId: "repo-b" });
    vi.spyOn(authServices.workItemService, "checkBranchName").mockResolvedValue({
      error: null,
      warning: null,
    });
    const update = vi.spyOn(authServices.workItemService, "update").mockResolvedValue(saved);
    const onSave = vi.fn();
    const onDone = vi.fn();

    render(<EditPanel workItem={workItem} detail={makeDetail()} onSave={onSave} onDone={onDone} />);

    const select = screen.getByLabelText("Repository") as HTMLSelectElement;
    expect(select.disabled).toBe(false);
    const hintId = select.getAttribute("aria-describedby");
    expect(hintId).toBeTruthy();
    expect(document.getElementById(hintId!)?.textContent).toMatch(/next run/i);

    fireEvent.change(select, { target: { value: "repo-b" } });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
    });

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(update).toHaveBeenCalledWith(
      "wi-1",
      expect.objectContaining({ repositoryId: "repo-b" }),
    );
    expect(onSave).toHaveBeenCalledWith(expect.objectContaining({ repositoryId: "repo-b" }));
  });
});

describe("EditPanel priority", () => {
  test("the form has no priority field and a save does not send one", async () => {
    const workItem = makeWorkItem({ priority: 3 });
    vi.spyOn(authServices.workItemService, "checkBranchName").mockResolvedValue({
      error: null,
      warning: null,
    });
    const update = vi
      .spyOn(authServices.workItemService, "update")
      .mockResolvedValue(makeWorkItem({ title: "Renamed", priority: 3 }));
    const onDone = vi.fn();

    render(
      <EditPanel workItem={workItem} detail={makeDetail()} onSave={vi.fn()} onDone={onDone} />,
    );

    expect(screen.queryByLabelText(/priority/i)).toBeNull();
    expect(screen.queryByText(/priority/i)).toBeNull();

    fireEvent.change(screen.getByLabelText("Title"), { target: { value: "Renamed" } });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
    });

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(update).toHaveBeenCalledTimes(1);
    expect(update.mock.calls[0][1]).toMatchObject({ title: "Renamed" });
    expect(update.mock.calls[0][1]).not.toHaveProperty("priority");
  });
});

describe("EditPanel existing branch", () => {
  test("ticking 'Continue an existing branch' saves the flag with the branch name", async () => {
    vi.spyOn(authServices.workItemService, "checkBranchName").mockResolvedValue({
      error: null,
      warning: null,
    });
    const update = vi
      .spyOn(authServices.workItemService, "update")
      .mockResolvedValue(makeWorkItem());
    const onDone = vi.fn();

    render(
      <EditPanel
        workItem={makeWorkItem({ branchNameOverride: "Planning" })}
        detail={makeDetail()}
        onSave={vi.fn()}
        onDone={onDone}
      />,
    );

    const box = screen.getByLabelText(/Continue an existing branch/) as HTMLInputElement;
    expect(box.checked).toBe(false);
    fireEvent.click(box);
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
    });

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(update.mock.calls[0][1]).toMatchObject({
      branchNameOverride: "Planning",
      useExistingBranch: true,
    });
  });

  test("the flag is not sent without a branch name", async () => {
    vi.spyOn(authServices.workItemService, "checkBranchName").mockResolvedValue({
      error: null,
      warning: null,
    });
    const update = vi
      .spyOn(authServices.workItemService, "update")
      .mockResolvedValue(makeWorkItem());
    const onDone = vi.fn();

    render(
      <EditPanel
        workItem={makeWorkItem({ branchNameOverride: "Planning", useExistingBranch: true })}
        detail={makeDetail()}
        onSave={vi.fn()}
        onDone={onDone}
      />,
    );

    expect((screen.getByLabelText(/Continue an existing branch/) as HTMLInputElement).checked).toBe(
      true,
    );
    fireEvent.change(screen.getByLabelText("Branch name (optional)"), { target: { value: "" } });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
    });

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(update.mock.calls[0][1]).toMatchObject({
      branchNameOverride: "",
      useExistingBranch: false,
    });
  });
});

describe("EditPanel linked issue", () => {
  const checkBranch = () =>
    vi
      .spyOn(authServices.workItemService, "checkBranchName")
      .mockResolvedValue({ error: null, warning: null });

  test("a pasted address is checked as typed and its refusal is shown beside the field", async () => {
    checkBranch();
    vi.spyOn(authServices.workItemService, "checkIssueUrl").mockResolvedValue({
      error: "This issue is not on GitHub, the provider of alpha.",
    });

    render(
      <EditPanel
        workItem={makeWorkItem()}
        detail={makeDetail()}
        onSave={vi.fn()}
        onDone={vi.fn()}
      />,
    );
    const field = screen.getByLabelText("Linked issue (optional)");
    fireEvent.change(field, { target: { value: "https://other.test/o/r/issues/1" } });

    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toContain("not on GitHub");
    expect(field.getAttribute("aria-invalid")).toBe("true");
  });

  test("a valid address is saved with the item, and an untouched field sends nothing", async () => {
    checkBranch();
    vi.spyOn(authServices.workItemService, "checkIssueUrl").mockResolvedValue({ error: null });
    const update = vi
      .spyOn(authServices.workItemService, "update")
      .mockResolvedValue(makeWorkItem());
    const onDone = vi.fn();

    const { unmount } = render(
      <EditPanel
        workItem={makeWorkItem({ title: "Before" })}
        detail={makeDetail()}
        onSave={vi.fn()}
        onDone={onDone}
      />,
    );
    fireEvent.change(screen.getByLabelText("Title"), { target: { value: "After" } });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
    });
    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(update.mock.calls[0][1]).not.toHaveProperty("issueUrl");
    unmount();

    render(
      <EditPanel
        workItem={makeWorkItem()}
        detail={makeDetail()}
        onSave={vi.fn()}
        onDone={onDone}
      />,
    );
    fireEvent.change(screen.getByLabelText("Linked issue (optional)"), {
      target: { value: "  https://github.example.test/o/r/issues/7 " },
    });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
    });
    await waitFor(() => expect(update).toHaveBeenCalledTimes(2));
    expect(update.mock.calls[1][1]).toMatchObject({
      issueUrl: "https://github.example.test/o/r/issues/7",
    });
  });

  test("clearing the field of a linked item sends an empty address to unlink it", async () => {
    checkBranch();
    const check = vi.spyOn(authServices.workItemService, "checkIssueUrl");
    const update = vi
      .spyOn(authServices.workItemService, "update")
      .mockResolvedValue(makeWorkItem());
    const onDone = vi.fn();

    render(
      <EditPanel
        workItem={makeWorkItem({ issueUrl: "https://github.example.test/o/r/issues/7" })}
        detail={makeDetail()}
        onSave={vi.fn()}
        onDone={onDone}
      />,
    );
    const field = screen.getByLabelText("Linked issue (optional)") as HTMLInputElement;
    expect(field.value).toBe("https://github.example.test/o/r/issues/7");
    fireEvent.change(field, { target: { value: "" } });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
    });

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(update.mock.calls[0][1]).toMatchObject({ issueUrl: "" });
    expect(check).not.toHaveBeenCalled();
  });
});
