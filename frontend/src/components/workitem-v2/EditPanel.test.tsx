import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, fireEvent, cleanup, act, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import EditPanel from "./EditPanel";
import {
  AiProviderOverrideMode,
  WorkItem,
  WorkItemStatus,
  Repository,
  type LoopTemplate,
} from "../../types";
import { makeAgent } from "../../test-fixtures/aiAgents";
import * as authServices from "../../services/auth";
import type { WorkItemDetail } from "./useWorkItemDetail";
import { DEFAULT_WORK_ITEM_PERMISSIONS } from "../../utils/permissions";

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
    worktreePath: null,
    branchName: null,
    ...overrides,
  };
}

function makeDetail(): WorkItemDetail {
  return {
    repositories: [repo("repo-a", "alpha"), repo("repo-b", "beta")],
    templates: [],
    templatesLoaded: true,
    aiAgents: [],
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
      state: "new",
      baseBranch: null,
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

describe("EditPanel leaving a matched repository alone", () => {
  const update = () => vi.spyOn(authServices.workItemService, "update");
  const panel = (workItem: WorkItem, detail = makeDetail()) => (
    <EditPanel workItem={workItem} detail={detail} onSave={vi.fn()} onDone={vi.fn()} />
  );
  const choose = (value: string) =>
    fireEvent.change(screen.getByLabelText("Repository"), { target: { value } });
  const save = () =>
    act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
    });

  test("a new title sends no repository, also when the item was moved while the form was open", async () => {
    const sent = update().mockResolvedValue(makeWorkItem());
    const { rerender } = render(panel(makeWorkItem()));
    rerender(panel(makeWorkItem({ repositoryId: "repo-b" })));
    fireEvent.change(screen.getByLabelText("Title"), { target: { value: "Renamed" } });
    await save();
    expect(sent.mock.calls[0][1]).toMatchObject({ title: "Renamed" });
    expect(sent.mock.calls[0][1]).not.toHaveProperty("repositoryId");
  });

  test("choosing another repository and then the first again sends none", async () => {
    const sent = update().mockResolvedValue(makeWorkItem());
    render(panel(makeWorkItem()));
    choose("repo-b");
    choose("repo-a");
    await save();
    expect(sent.mock.calls[0][1]).not.toHaveProperty("repositoryId");
  });

  test("going back to the first after a save that kept the form open sends it", async () => {
    const sent = update().mockResolvedValue(makeWorkItem({ repositoryId: "repo-b" }));
    vi.spyOn(authServices.workItemService, "getById").mockResolvedValue(makeWorkItem());
    const detail = makeDetail();
    detail.editAttachments.hasPending = () => true;
    detail.editAttachments.uploadAll = async () => ({
      ok: false,
      abandoned: false,
      errors: ["Too large."],
      storedNames: [],
    });
    render(panel(makeWorkItem(), detail));
    choose("repo-b");
    await save();
    choose("repo-a");
    await save();
    expect(sent.mock.calls.map(([, data]) => data.repositoryId)).toEqual(["repo-b", "repo-a"]);
  });
});

describe("EditPanel with a repository this ILD does not have", () => {
  const theirs = makeWorkItem({
    repositoryId: null,
    repositoryAddress: "git.example.com/a/theirs",
  });
  const saveAfter = async (act_: () => void) => {
    const update = vi.spyOn(authServices.workItemService, "update").mockResolvedValue(theirs);
    render(<EditPanel workItem={theirs} detail={makeDetail()} onSave={vi.fn()} onDone={vi.fn()} />);
    act_();
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
    });
    expect(update).toHaveBeenCalledTimes(1);
    return update.mock.calls[0][1];
  };

  test("an edit that leaves the repository alone sends none and shows its address", async () => {
    const sent = await saveAfter(() => {
      expect(screen.getByText("git.example.com/a/theirs")).toBeTruthy();
      fireEvent.change(screen.getByLabelText("Title"), { target: { value: "Renamed" } });
    });
    expect(sent).toMatchObject({ title: "Renamed" });
    expect(sent).not.toHaveProperty("repositoryId");
  });

  test("choosing one of this ILD's repositories sends it", async () => {
    const sent = await saveAfter(() =>
      fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-b" } }),
    );
    expect(sent).toMatchObject({ repositoryId: "repo-b" });
  });
});

describe("EditPanel sends only what was changed", () => {
  const full = makeWorkItem({
    title: "Before",
    description: "Text",
    tags: ["frontend"],
    aiProviderOverride: AiProviderOverrideMode.OverrideAll,
    aiProviderOverrideId: "agent-1",
    branchNameOverride: "feature/a",
    baseBranchOverride: "develop",
    issueUrl: "https://github.example.test/o/r/issues/7",
  });
  const sentAfter = async (item: WorkItem, edit: (rerender: (item: WorkItem) => void) => void) => {
    vi.spyOn(authServices.workItemService, "checkBranchName").mockReturnValue(
      new Promise(() => {}),
    );
    const update = vi.spyOn(authServices.workItemService, "update").mockResolvedValue(item);
    const detail = { ...makeDetail(), aiAgents: [makeAgent({ id: "agent-1", name: "Max" })] };
    const panel = (of: WorkItem) => (
      <EditPanel workItem={of} detail={detail} onSave={vi.fn()} onDone={vi.fn()} />
    );
    const { rerender } = render(panel(item));
    edit((changed) => rerender(panel(changed)));
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
    });
    return update.mock.calls[0][1];
  };
  const fill = (label: string, value: string) =>
    fireEvent.change(screen.getByLabelText(label), { target: { value } });

  test("a new title leaves every field alone that was changed elsewhere while the form was open", async () => {
    const sent = await sentAfter(full, (rerender) => {
      rerender(
        makeWorkItem({
          title: "Elsewhere",
          description: "Elsewhere",
          tags: ["elsewhere"],
          loopName: "Elsewhere",
          branchNameOverride: "elsewhere",
        }),
      );
      fill("Title", "Renamed");
    });
    expect(sent).toEqual({ title: "Renamed" });
  });

  test("a cleared field is sent empty", async () => {
    const sent = await sentAfter(full, () => {
      fill("Description", "");
      fill("Tags", "");
      fill("AI agent override", AiProviderOverrideMode.None);
      fill("Branch name (optional)", "");
      fill("Base branch (optional)", "");
      fill("Linked issue (optional)", "");
    });
    expect(sent).toEqual({
      description: "",
      tags: [],
      aiProviderOverride: AiProviderOverrideMode.None,
      aiProviderOverrideId: "",
      branchNameOverride: "",
      baseBranchOverride: "",
      issueUrl: "",
    });
  });

  describe("with an AI agent this ILD does not have", () => {
    const theirs = makeWorkItem({
      aiProviderOverride: AiProviderOverrideMode.OverrideAll,
      aiProviderOverrideId: null,
      agentName: "Fast",
    });
    const agent = () => screen.getByLabelText("Agent") as HTMLSelectElement;

    test("a change of what it overrides leaves the agent out", async () => {
      const sent = await sentAfter(theirs, () => {
        expect(agent().selectedOptions[0].textContent).toBe("Fast (not on this ILD)");
        fill("AI agent override", AiProviderOverrideMode.OverrideDefault);
      });
      expect(sent).toEqual({ aiProviderOverride: AiProviderOverrideMode.OverrideDefault });
    });

    test("no agent can be picked in place of one without a name", async () => {
      const unnamed = makeWorkItem({ ...theirs, agentName: null, agentIsMissing: true });
      const sent = await sentAfter(unnamed, () => {
        expect(agent().selectedOptions[0].textContent).toBe("An agent this ILD does not have");
        fill("Agent", "");
      });
      expect(sent).toEqual({
        aiProviderOverride: AiProviderOverrideMode.OverrideAll,
        aiProviderOverrideId: "",
      });
    });

    test("another one can be picked", async () => {
      const sent = await sentAfter(theirs, () => fill("Agent", "agent-1"));
      expect(sent).toEqual({
        aiProviderOverride: AiProviderOverrideMode.OverrideAll,
        aiProviderOverrideId: "agent-1",
      });
    });
  });
});

describe("EditPanel priority", () => {
  test("the form has no priority field and a save does not send one", async () => {
    const workItem = makeWorkItem({ priority: 3 });
    vi.spyOn(authServices.workItemService, "checkBranchName").mockResolvedValue({
      error: null,
      warning: null,
      state: "new",
      baseBranch: null,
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

describe("EditPanel branch name", () => {
  test.each([
    ["existing", /runs continue it and add commits/],
    ["new", /creates it from develop/],
    ["unknown", /remote could not be asked/],
  ] as const)("says what a run does when the branch is %s", async (state, hint) => {
    const check = vi
      .spyOn(authServices.workItemService, "checkBranchName")
      .mockResolvedValue({ error: null, warning: null, state, baseBranch: "develop" });

    render(
      <EditPanel
        workItem={makeWorkItem({
          repositoryId: "repo-1",
          branchNameOverride: "Planning",
          baseBranchOverride: "develop",
        })}
        detail={makeDetail()}
        onSave={vi.fn()}
        onDone={vi.fn()}
      />,
    );

    expect(await screen.findByText(hint)).toBeTruthy();
    expect(check).toHaveBeenLastCalledWith(
      "Planning",
      expect.objectContaining({ baseBranchOverride: "develop" }),
    );
    fireEvent.change(screen.getByLabelText("Branch name (optional)"), {
      target: { value: "Plans" },
    });
    expect(screen.queryByText(hint)).toBeNull();
  });
});

describe("EditPanel linked issue", () => {
  const checkBranch = () =>
    vi
      .spyOn(authServices.workItemService, "checkBranchName")
      .mockResolvedValue({ error: null, warning: null, state: "new", baseBranch: null });

  test("a pasted address is checked as typed and its refusal is shown beside the field", async () => {
    checkBranch();
    vi.spyOn(authServices.workItemService, "checkIssueUrl").mockResolvedValue({
      error: "This is not the address of an issue on GitHub.",
      covered: true,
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
    expect(alert.textContent).toContain("not the address of an issue");
    expect(field.getAttribute("aria-invalid")).toBe("true");
  });

  test("a valid address is saved with the item, and an untouched field sends nothing", async () => {
    checkBranch();
    vi.spyOn(authServices.workItemService, "checkIssueUrl").mockResolvedValue({
      error: null,
      covered: true,
    });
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

describe("EditPanel permissions on a new item", () => {
  const strict = {
    openPr: "ask",
    merge: "ask",
    prComments: "ask",
    issueComments: "ask",
    createWorkItems: "ask",
  } as const;
  const loose = {
    openPr: "allow",
    merge: "allow",
    prComments: "allow",
    issueComments: "allow",
    createWorkItems: "allow",
  } as const;

  function detailWithDefaults(): WorkItemDetail {
    const detail = makeDetail();
    detail.repositories = [
      { ...repo("repo-a", "alpha"), defaultWorkItemPermissions: strict },
      { ...repo("repo-b", "beta"), defaultWorkItemPermissions: loose },
    ];
    return detail;
  }

  const openPermissions = () => fireEvent.click(screen.getByText(/^Permissions:/));

  const checked = (group: string, state: string) =>
    (
      within(screen.getByRole("radiogroup", { name: group })).getByRole("radio", {
        name: state,
      }) as HTMLInputElement
    ).checked;

  test("an existing item's form does not show the panel", () => {
    render(
      <EditPanel
        workItem={makeWorkItem()}
        detail={detailWithDefaults()}
        onSave={vi.fn()}
        onDone={vi.fn()}
      />,
    );

    expect(screen.queryByRole("radiogroup", { name: "Open PR" })).toBeNull();
    expect(screen.queryByText(/^Permissions:/)).toBeNull();
  });

  test("shows one sentence labelled as the repository's defaults, with the toggles folded away", () => {
    render(
      <EditPanel workItem={null} detail={detailWithDefaults()} onSave={vi.fn()} onDone={vi.fn()} />,
    );

    const fold = screen.getByText("Permissions: repository defaults").closest("details")!;
    expect(fold.open).toBe(false);
    expect(
      screen.getByText(
        "Opens PRs · comments on the PR · creates follow-up items. Asks you before merging or commenting on the issue.",
      ),
    ).toBeTruthy();

    fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-a" } });
    expect(screen.getByText("Asks you before doing anything.", { exact: false })).toBeTruthy();
    fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-b" } });
    expect(
      screen.getByText(
        "Opens PRs · merges PRs · comments on the PR · comments on the issue · creates follow-up items.",
      ),
    ).toBeTruthy();

    openPermissions();
    expect(screen.getAllByRole("radiogroup")).toHaveLength(5);
    fireEvent.click(
      within(screen.getByRole("radiogroup", { name: "Merge PR" })).getByRole("radio", {
        name: "Ask",
      }),
    );
    expect(screen.getByText("Permissions: changed")).toBeTruthy();
    expect(screen.getByText(/Asks you before merging\./)).toBeTruthy();
  });

  test("is filled from the chosen repository and refilled when the repository changes", () => {
    render(
      <EditPanel workItem={null} detail={detailWithDefaults()} onSave={vi.fn()} onDone={vi.fn()} />,
    );
    openPermissions();

    fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-a" } });
    expect(checked("Open PR", "Ask")).toBe(true);

    fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-b" } });
    expect(checked("Open PR", "Allow")).toBe(true);
    expect(checked("Create follow-up work items", "Allow")).toBe(true);
  });

  test("keeps a value the person changed when the repository changes", () => {
    render(
      <EditPanel workItem={null} detail={detailWithDefaults()} onSave={vi.fn()} onDone={vi.fn()} />,
    );
    openPermissions();
    fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-a" } });
    fireEvent.click(
      within(screen.getByRole("radiogroup", { name: "Merge PR" })).getByRole("radio", {
        name: "Allow",
      }),
    );

    fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-b" } });

    expect(checked("Merge PR", "Allow")).toBe(true);
    // Only the Merge toggle was the person's; the rest follow the repository chosen last.
    expect(checked("Open PR", "Allow")).toBe(true);
    expect(checked("Create follow-up work items", "Allow")).toBe(true);
  });

  test("sends the newly chosen repository's defaults under what was changed after a switch", async () => {
    vi.spyOn(authServices.workItemService, "checkBranchName").mockResolvedValue({
      error: null,
      warning: null,
      state: "new",
      baseBranch: null,
    });
    const create = vi
      .spyOn(authServices.workItemService, "create")
      .mockResolvedValue(makeWorkItem());
    const onDone = vi.fn();
    render(
      <EditPanel workItem={null} detail={detailWithDefaults()} onSave={vi.fn()} onDone={onDone} />,
    );
    openPermissions();
    fireEvent.change(screen.getByLabelText("Title"), { target: { value: "New" } });
    fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-a" } });
    fireEvent.click(
      within(screen.getByRole("radiogroup", { name: "Merge PR" })).getByRole("radio", {
        name: "Allow",
      }),
    );
    fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-b" } });
    fireEvent.click(
      within(screen.getByRole("radiogroup", { name: "Create follow-up work items" })).getByRole(
        "radio",
        {
          name: "Ask",
        },
      ),
    );

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Save to backlog" }));
    });

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(create.mock.calls[0][0]).toMatchObject({
      permissions: { ...loose, createWorkItems: "ask" },
    });
  });

  test("a create asks for the backlog, whatever the repository's new items start in", async () => {
    vi.spyOn(authServices.workItemService, "checkBranchName").mockResolvedValue({
      error: null,
      warning: null,
      state: "new",
      baseBranch: null,
    });
    const create = vi
      .spyOn(authServices.workItemService, "create")
      .mockResolvedValue(makeWorkItem());
    render(
      <EditPanel workItem={null} detail={detailWithDefaults()} onSave={vi.fn()} onDone={vi.fn()} />,
    );
    fireEvent.change(screen.getByLabelText("Title"), { target: { value: "New" } });
    fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-a" } });

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Save to backlog" }));
    });

    expect(create.mock.calls[0][0]).toHaveProperty("startInBacklog", true);
  });

  test("its values go in the create request", async () => {
    vi.spyOn(authServices.workItemService, "checkBranchName").mockResolvedValue({
      error: null,
      warning: null,
      state: "new",
      baseBranch: null,
    });
    const create = vi
      .spyOn(authServices.workItemService, "create")
      .mockResolvedValue(makeWorkItem());
    const onDone = vi.fn();
    render(
      <EditPanel workItem={null} detail={detailWithDefaults()} onSave={vi.fn()} onDone={onDone} />,
    );
    openPermissions();
    fireEvent.change(screen.getByLabelText("Title"), { target: { value: "New" } });
    fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-a" } });
    fireEvent.click(
      within(screen.getByRole("radiogroup", { name: "Merge PR" })).getByRole("radio", {
        name: "Allow",
      }),
    );

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Save to backlog" }));
    });

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(create.mock.calls[0][0]).toMatchObject({ permissions: { ...strict, merge: "allow" } });
  });

  test("a form whose permissions were left alone sends none, so the server applies the repository's", async () => {
    vi.spyOn(authServices.workItemService, "checkBranchName").mockResolvedValue({
      error: null,
      warning: null,
      state: "new",
      baseBranch: null,
    });
    const create = vi
      .spyOn(authServices.workItemService, "create")
      .mockResolvedValue(makeWorkItem());
    const onDone = vi.fn();
    render(
      <EditPanel workItem={null} detail={detailWithDefaults()} onSave={vi.fn()} onDone={onDone} />,
    );
    fireEvent.change(screen.getByLabelText("Title"), { target: { value: "New" } });
    fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-a" } });

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Save to backlog" }));
    });

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(create.mock.calls[0][0]).not.toHaveProperty("permissions");
  });
});

describe("EditPanel current run's branch", () => {
  const eligible = {
    eligible: true,
    lockedReason: null,
    lockedMessage: null,
    pendingBranchName: null,
    lastRenameNote: null,
    lastRenameDropped: false,
  } as const;

  function setup(state: Awaited<ReturnType<typeof authServices.loopRunService.getBranchRename>>) {
    vi.spyOn(authServices.workItemService, "checkBranchName").mockResolvedValue({
      error: null,
      warning: null,
      state: "new",
      baseBranch: null,
    });
    vi.spyOn(authServices.loopRunService, "getBranchRename").mockResolvedValue(state);
    const update = vi
      .spyOn(authServices.workItemService, "update")
      .mockResolvedValue(makeWorkItem({ currentLoopRunId: "run-1" }));
    const onDone = vi.fn();
    const onSave = vi.fn();
    render(
      <EditPanel
        workItem={makeWorkItem({ currentLoopRunId: "run-1" })}
        detail={makeDetail()}
        onSave={onSave}
        onDone={onDone}
      />,
    );
    return { update, onDone, onSave };
  }

  test("an eligible run offers the rename, and ticking it renames before the save", async () => {
    const rename = vi
      .spyOn(authServices.loopRunService, "renameBranch")
      .mockResolvedValue({ branchName: "feature/x", pending: true, note: null });
    const { onDone, update } = setup({ ...eligible });

    const box = await screen.findByLabelText(/Also rename the current run's branch/);
    fireEvent.change(screen.getByLabelText("Branch name (optional)"), {
      target: { value: " feature/x " },
    });
    fireEvent.click(box);
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
    });

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(rename).toHaveBeenCalledWith("run-1", "feature/x");
    expect(rename.mock.invocationCallOrder[0]).toBeLessThan(update.mock.invocationCallOrder[0]);
  });

  test("without the tick the run is not renamed", async () => {
    const rename = vi.spyOn(authServices.loopRunService, "renameBranch");
    const { onDone } = setup({ ...eligible });
    await screen.findByLabelText(/Also rename the current run's branch/);

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
    });

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(rename).not.toHaveBeenCalled();
  });

  test("a refused rename saves nothing, keeps the form open and says why", async () => {
    vi.spyOn(authServices.loopRunService, "renameBranch").mockRejectedValue(
      new Error("The branch is already pushed"),
    );
    const { onDone, update } = setup({ ...eligible });
    fireEvent.click(await screen.findByLabelText(/Also rename the current run's branch/));

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
    });

    expect(await screen.findByText(/was not renamed: The branch is already pushed/)).toBeTruthy();
    expect(update).not.toHaveBeenCalled();
    expect(onDone).not.toHaveBeenCalled();
  });

  test("a pushed branch shows why it is locked and offers nothing", async () => {
    setup({
      ...eligible,
      eligible: false,
      lockedReason: "pushed",
      lockedMessage: "pushed",
    });

    expect(await screen.findByText(/it has already been pushed/)).toBeTruthy();
    expect(screen.queryByLabelText(/Also rename the current run's branch/)).toBeNull();
  });
});

describe("EditPanel with no repository", () => {
  const renderCreate = (detail: WorkItemDetail) =>
    render(
      <MemoryRouter>
        <EditPanel workItem={null} detail={detail} onSave={vi.fn()} onDone={vi.fn()} />
      </MemoryRouter>,
    );

  test("offers a link to add one once the list has loaded empty", () => {
    renderCreate({ ...makeDetail(), repositories: [], repositoriesLoaded: true } as WorkItemDetail);
    expect(screen.getByRole("link", { name: "Add a repository" }).getAttribute("href")).toBe(
      "/settings/repositories",
    );
  });

  test("offers nothing while the list is still loading or has repositories", () => {
    renderCreate({
      ...makeDetail(),
      repositories: [],
      repositoriesLoaded: false,
    } as WorkItemDetail);
    expect(screen.queryByRole("link", { name: "Add a repository" })).toBeNull();
    cleanup();
    renderCreate({ ...makeDetail(), repositoriesLoaded: true } as WorkItemDetail);
    expect(screen.queryByRole("link", { name: "Add a repository" })).toBeNull();
  });
});

describe("EditPanel loop and tags", () => {
  function template(name: string, extra: Partial<LoopTemplate> = {}): LoopTemplate {
    return {
      id: `t-${name}`,
      name,
      description: `${name} description`,
      version: 1,
      recoveryPolicy: "None",
      nodes: [],
      edges: [],
      createdAt: "2025-01-01T00:00:00Z",
      updatedAt: "2025-01-01T00:00:00Z",
      isArchived: false,
      ...extra,
    } as unknown as LoopTemplate;
  }

  function detailWithLoops(...templates: LoopTemplate[]): WorkItemDetail {
    const detail = makeDetail();
    detail.templates = templates;
    return detail;
  }

  function setup(workItem: WorkItem | null, detail: WorkItemDetail) {
    vi.spyOn(authServices.workItemService, "checkBranchName").mockResolvedValue({
      error: null,
      warning: null,
      state: "new",
      baseBranch: null,
    });
    vi.spyOn(authServices.workItemService, "getTagSuggestions").mockResolvedValue([
      "frontend",
      "urgent",
    ]);
    vi.spyOn(authServices.workItemService, "getPage").mockResolvedValue({
      items: [],
      total: 0,
    } as never);
    const onDone = vi.fn();
    render(<EditPanel workItem={workItem} detail={detail} onSave={vi.fn()} onDone={onDone} />);
    return onDone;
  }

  const developer = template("Developer");
  const reviewer = template("Reviewer");
  const archived = template("Old", { isArchived: true });

  const fillRequired = () => {
    fireEvent.change(screen.getByLabelText("Title"), { target: { value: "New" } });
    fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-a" } });
  };
  const loopCard = (name: string) => screen.getByRole("radio", { name: new RegExp(name) });

  test("shows a card per loop that is not archived, with its description", () => {
    setup(null, detailWithLoops(developer, reviewer, archived));

    expect(screen.getAllByRole("radio", { name: /description/ })).toHaveLength(2);
    expect(screen.getByText("Developer description")).toBeTruthy();
    expect(screen.queryByText("Old")).toBeNull();
  });

  test("picking a loop sets its tag and the other tags are kept", async () => {
    const create = vi
      .spyOn(authServices.workItemService, "create")
      .mockResolvedValue(makeWorkItem());
    const onDone = setup(null, detailWithLoops(developer, reviewer));
    fillRequired();
    fireEvent.change(screen.getByLabelText("Tags"), { target: { value: "frontend, urgent" } });
    fireEvent.click(loopCard("Reviewer"));

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Save to backlog" }));
    });

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(create.mock.calls[0][0]).toMatchObject({
      title: "New",
      repositoryId: "repo-a",
      tags: ["Reviewer", "frontend", "urgent"],
    });
  });

  const press = (name: string) =>
    act(async () => {
      fireEvent.click(screen.getByRole("button", { name }));
    });
  const missingLoop = () => screen.queryByText("Pick the loop that runs it.");
  const tagsField = () => screen.getByLabelText("Tags") as HTMLInputElement;

  test("an item without a loop is saved to the backlog, but not created and queued", async () => {
    const create = vi
      .spyOn(authServices.workItemService, "create")
      .mockResolvedValue(makeWorkItem());
    const moveTo = vi.spyOn(authServices.workItemService, "moveTo");
    const onDone = setup(null, detailWithLoops(developer, reviewer));
    fillRequired();
    expect(screen.getByText("(needed to queue)")).toBeTruthy();

    await press("Create and queue");
    expect(missingLoop()).toBeTruthy();
    expect(create).not.toHaveBeenCalled();

    await press("Save to backlog");
    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(create.mock.calls[0][0]).toMatchObject({ tags: [] });
    expect(moveTo).not.toHaveBeenCalled();
  });

  test("with no loops at all, Create and queue still says one is needed", async () => {
    const create = vi.spyOn(authServices.workItemService, "create");
    setup(null, detailWithLoops());
    fillRequired();

    await press("Create and queue");

    expect(missingLoop()).toBeTruthy();
    expect(create).not.toHaveBeenCalled();
  });

  test("a backlog item without a loop can have its title edited", async () => {
    const update = vi
      .spyOn(authServices.workItemService, "update")
      .mockResolvedValue(makeWorkItem());
    const onDone = setup(makeWorkItem(), detailWithLoops(developer, reviewer));
    fireEvent.change(screen.getByLabelText("Title"), { target: { value: "Renamed" } });

    await press("Update");

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(update.mock.calls[0][1]).toEqual({ title: "Renamed" });
  });

  test("a queued item without a loop has none chosen, even when a tag names one, until it is picked", async () => {
    const item = makeWorkItem({
      status: WorkItemStatus.Ready,
      tags: ["Developer"],
      loopName: null,
    });
    const update = vi.spyOn(authServices.workItemService, "update").mockResolvedValue(item);
    setup(item, detailWithLoops(developer, reviewer));
    expect((loopCard("Developer") as HTMLInputElement).checked).toBe(false);
    expect(screen.queryByRole("alert")).toBeNull();

    fireEvent.change(screen.getByLabelText("Title"), { target: { value: "Renamed" } });
    await press("Update");
    fireEvent.click(loopCard("Developer"));
    await press("Update");

    expect(update.mock.calls.map(([, sent]) => sent)).toEqual([
      { title: "Renamed" },
      { tags: ["Developer"] },
    ]);
  });

  test("picking the loop a backlog item's tags already name sends them", async () => {
    const item = makeWorkItem({ tags: ["Developer", "frontend"], loopName: null });
    const update = vi.spyOn(authServices.workItemService, "update").mockResolvedValue(item);
    setup(item, detailWithLoops(developer, reviewer));
    fireEvent.click(loopCard("Reviewer"));
    fireEvent.click(loopCard("Developer"));
    await press("Update");

    expect(update.mock.calls[0][1]).toEqual({ tags: ["Developer", "frontend"] });
  });

  describe("a loop this ILD does not have", () => {
    const theirs = makeWorkItem({
      status: WorkItemStatus.Ready,
      tags: ["Fast", "frontend"],
      loopName: "Fast",
    });
    const sentAfter = async (edit: () => void) => {
      const update = vi.spyOn(authServices.workItemService, "update").mockResolvedValue(theirs);
      setup(theirs, detailWithLoops(developer, reviewer));
      expect((loopCard("Fast \\(not on this ILD\\)") as HTMLInputElement).checked).toBe(true);
      expect(tagsField().value).toBe("frontend");
      edit();
      await press("Update");
      return update.mock.calls[0][1];
    };

    test("stays when the other tags change", async () => {
      const sent = await sentAfter(() =>
        fireEvent.change(tagsField(), { target: { value: "frontend, urgent" } }),
      );
      expect(sent).toEqual({ tags: ["Fast", "frontend", "urgent"] });
    });

    test("leaves with its tag when another is picked", async () => {
      const sent = await sentAfter(() => fireEvent.click(loopCard("Developer")));
      expect(sent).toEqual({ tags: ["Developer", "frontend"] });
    });

    test("can be picked again, which sends nothing", async () => {
      const sent = await sentAfter(() => {
        fireEvent.click(loopCard("Developer"));
        fireEvent.click(loopCard("Fast"));
      });
      expect(sent).toEqual({});
    });

    test("is said to be replaced by a tag that names a loop here", async () => {
      await sentAfter(() => {
        fireEvent.change(tagsField(), { target: { value: "frontend, developer" } });
        expect(screen.getByRole("alert").textContent).toMatch(/would replace “Fast”/);
      });
    });
  });

  test("a loop renamed since the item was queued is not added to its tags", async () => {
    const item = makeWorkItem({ tags: ["Old name"], loopName: "Developer" });
    const update = vi.spyOn(authServices.workItemService, "update").mockResolvedValue(item);
    setup(item, detailWithLoops(developer, reviewer));
    expect((loopCard("Developer") as HTMLInputElement).checked).toBe(true);

    fireEvent.change(tagsField(), { target: { value: "Old name, urgent" } });
    await press("Update");

    expect(update.mock.calls[0][1]).toEqual({ tags: ["Old name", "urgent"] });
  });

  test("picking a loop removes its name from Tags", () => {
    setup(null, detailWithLoops(developer, reviewer));
    fireEvent.change(tagsField(), { target: { value: "frontend, developer" } });

    fireEvent.click(loopCard("Developer"));

    expect(tagsField().value).toBe("frontend");
  });

  test("a loop preselected after its name was typed as a tag takes it out of Tags", async () => {
    setup(null, detailWithLoops(developer, reviewer));
    vi.spyOn(authServices.workItemService, "getPage").mockResolvedValue({
      items: [makeWorkItem({ tags: ["Developer"] })],
      total: 1,
    } as never);
    fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-a" } });
    // Typed before the lookup of the recent items has answered.
    fireEvent.change(tagsField(), { target: { value: "frontend, developer" } });
    expect(tagsField().value).toBe("frontend, developer");

    await waitFor(() => expect(tagsField().value).toBe("frontend"));
    expect((loopCard("Developer") as HTMLInputElement).checked).toBe(true);
  });

  test("the chosen loop's name typed as a tag is taken out on leaving the field", async () => {
    const create = vi
      .spyOn(authServices.workItemService, "create")
      .mockResolvedValue(makeWorkItem());
    const onDone = setup(null, detailWithLoops(developer, reviewer));
    fillRequired();
    fireEvent.click(loopCard("Developer"));
    fireEvent.change(tagsField(), { target: { value: "frontend, developer" } });
    expect(tagsField().value).toBe("frontend, developer");

    fireEvent.blur(tagsField());
    expect(tagsField().value).toBe("frontend");

    fireEvent.change(tagsField(), { target: { value: "DEVELOPER" } });
    await press("Save to backlog");
    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(create.mock.calls[0][0]).toMatchObject({ tags: ["Developer"] });
  });

  test("the only loop is preselected", () => {
    setup(null, detailWithLoops(developer));

    expect((loopCard("Developer") as HTMLInputElement).checked).toBe(true);
  });

  test("the loop most of the repository's recent items use is preselected", async () => {
    const item = (tags: string[]) => makeWorkItem({ tags: tags });
    setup(null, detailWithLoops(developer, reviewer));
    vi.spyOn(authServices.workItemService, "getPage").mockResolvedValue({
      items: [item(["Reviewer"]), item(["developer"]), item(["x", "Reviewer"])],
      total: 3,
    } as never);

    fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-a" } });

    await waitFor(() => expect((loopCard("Reviewer") as HTMLInputElement).checked).toBe(true));
    expect((loopCard("Developer") as HTMLInputElement).checked).toBe(false);
  });

  test("a tag that names a different loop is flagged and says neither runs", () => {
    setup(null, detailWithLoops(developer, reviewer));
    fireEvent.click(loopCard("Developer"));
    expect(screen.queryByRole("alert")).toBeNull();

    fireEvent.change(screen.getByLabelText("Tags"), { target: { value: "frontend, reviewer" } });

    const alert = screen.getByRole("alert");
    expect(alert.textContent).toMatch(/Reviewer.*also a loop.*neither runs/);
    // The tag is kept, not silently swapped for the picker's loop.
    expect((screen.getByLabelText("Tags") as HTMLInputElement).value).toBe("frontend, reviewer");
    expect((loopCard("Developer") as HTMLInputElement).checked).toBe(true);
  });

  test.each([
    ["on leaving the field", true],
    ["on saving without leaving it", false],
  ])("with no loop chosen, the one loop typed as a tag becomes it %s", async (_, leave) => {
    const create = vi
      .spyOn(authServices.workItemService, "create")
      .mockResolvedValue(makeWorkItem());
    const onDone = setup(null, detailWithLoops(developer, reviewer));
    fillRequired();
    fireEvent.change(tagsField(), { target: { value: "frontend, developer" } });
    expect(screen.queryByRole("alert")).toBeNull();
    if (leave) {
      fireEvent.blur(tagsField());
      expect((loopCard("Developer") as HTMLInputElement).checked).toBe(true);
      expect(tagsField().value).toBe("frontend");
    }

    await press("Save to backlog");

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(create.mock.calls[0][0]).toMatchObject({ tags: ["Developer", "frontend"] });
  });

  test("with no loop chosen, two loops typed as tags are flagged and neither is chosen", () => {
    setup(null, detailWithLoops(developer, reviewer));

    fireEvent.change(tagsField(), { target: { value: "developer, reviewer" } });
    fireEvent.blur(tagsField());

    expect(screen.getAllByRole("alert")).toHaveLength(2);
    expect(tagsField().value).toBe("developer, reviewer");
    expect((loopCard("Developer") as HTMLInputElement).checked).toBe(false);
    expect((loopCard("Reviewer") as HTMLInputElement).checked).toBe(false);
  });

  test.each([
    [false, "Loading the loops…"],
    [true, "The loops could not be loaded. Reload the page to try again."],
  ])(
    "without the list of loops (failed: %s) Create and queue says why, not to pick one",
    async (templatesFailed, reason) => {
      const create = vi.spyOn(authServices.workItemService, "create");
      setup(null, { ...makeDetail(), templatesLoaded: false, templatesFailed });
      fillRequired();

      await press("Create and queue");

      expect(screen.getByText(reason)).toBeTruthy();
      expect(document.activeElement).toBe(screen.getByText(reason));
      expect(screen.queryByText(/no loops yet/)).toBeNull();
      expect(missingLoop()).toBeNull();
      expect(create).not.toHaveBeenCalled();
    },
  );

  test.each<[string, Partial<WorkItem>]>([
    ["AI agent override", { aiProviderOverride: AiProviderOverrideMode.OverrideAll }],
    ["base branch", { baseBranchOverride: "release/1.0" }],
  ])("Overrides opens by itself for an item that sets the %s", (_, field) => {
    setup(makeWorkItem(field), detailWithLoops(developer));

    expect(screen.getByText(/^Overrides:/).closest("details")!.open).toBe(true);
  });

  test("editing splits the loop tag from the other tags and keeps both on save", async () => {
    const workItem = makeWorkItem({ tags: ["frontend", "Reviewer", "urgent"] });
    const update = vi
      .spyOn(authServices.workItemService, "update")
      .mockResolvedValue(makeWorkItem());
    const onDone = setup(workItem, detailWithLoops(developer, reviewer));

    expect((loopCard("Reviewer") as HTMLInputElement).checked).toBe(true);
    expect((screen.getByLabelText("Tags") as HTMLInputElement).value).toBe("frontend, urgent");
    expect(screen.queryByText(/^Permissions:/)).toBeNull();
    expect(screen.queryByLabelText("Status")).toBeNull();

    fireEvent.click(loopCard("Developer"));
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
    });

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(update.mock.calls[0][1]).toMatchObject({ tags: ["Developer", "frontend", "urgent"] });
  });

  test("editing the other tags keeps the item's loop", async () => {
    const workItem = makeWorkItem({ tags: ["Reviewer", "frontend"] });
    const update = vi
      .spyOn(authServices.workItemService, "update")
      .mockResolvedValue(makeWorkItem());
    const onDone = setup(workItem, detailWithLoops(developer, reviewer));

    fireEvent.change(screen.getByLabelText("Tags"), { target: { value: "backend" } });
    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Update" }));
    });

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(update.mock.calls[0][1]).toMatchObject({ tags: ["Reviewer", "backend"] });
  });

  describe("tags that contain a comma", () => {
    const planAndBuild = template("Plan, build");
    const tags = ["Plan, build", "frontend", "red, blue"];

    function editItem() {
      const workItem = makeWorkItem({
        status: WorkItemStatus.WorkQueue,
        tags,
        loopName: "Plan, build",
      });
      const update = vi
        .spyOn(authServices.workItemService, "update")
        .mockResolvedValue(makeWorkItem());
      const onDone = setup(workItem, detailWithLoops(planAndBuild, developer));
      const savedTags = async () => {
        await press("Update");
        await waitFor(() => expect(onDone).toHaveBeenCalled());
        return update.mock.calls[0][1].tags;
      };
      return savedTags;
    }

    test("changing only the title sends no tags", async () => {
      const savedTags = editItem();
      expect((loopCard("Plan, build") as HTMLInputElement).checked).toBe(true);

      fireEvent.focus(tagsField());
      fireEvent.blur(tagsField());
      fireEvent.change(screen.getByLabelText("Title"), { target: { value: "Renamed" } });

      expect(await savedTags()).toBeUndefined();
    });

    test("picking another loop keeps the other tags whole", async () => {
      const savedTags = editItem();

      fireEvent.click(loopCard("Developer"));

      expect(await savedTags()).toEqual(["Developer", "frontend", "red, blue"]);
    });

    test("editing the other tags keeps the loop", async () => {
      const savedTags = editItem();

      fireEvent.change(tagsField(), { target: { value: "backend" } });

      expect(await savedTags()).toEqual(["Plan, build", "backend"]);
    });
  });

  test("Create and queue creates the item, then moves it to the work queue", async () => {
    const created = makeWorkItem({ id: "wi-new" });
    const create = vi.spyOn(authServices.workItemService, "create").mockResolvedValue(created);
    const moveTo = vi
      .spyOn(authServices.workItemService, "moveTo")
      .mockResolvedValue(makeWorkItem({ id: "wi-new", status: WorkItemStatus.WorkQueue }));
    const onDone = setup(null, detailWithLoops(developer));
    fillRequired();

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Create and queue" }));
    });

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(create).toHaveBeenCalledTimes(1);
    expect(moveTo).toHaveBeenCalledWith("wi-new", WorkItemStatus.WorkQueue);
  });

  test("the Tags field offers the suggested tags", async () => {
    setup(null, detailWithLoops(developer, reviewer));
    await act(async () => {});

    fireEvent.change(tagsField(), { target: { value: "fr" } });

    expect(screen.getByText("frontend")).toBeTruthy();
  });

  test("when queueing fails the error shows, the form stays, and pressing again moves without a second create", async () => {
    const created = makeWorkItem({ id: "wi-new" });
    const create = vi.spyOn(authServices.workItemService, "create").mockResolvedValue(created);
    const update = vi.spyOn(authServices.workItemService, "update").mockResolvedValue(created);
    vi.spyOn(authServices.workItemService, "setPermissions").mockResolvedValue(
      DEFAULT_WORK_ITEM_PERMISSIONS,
    );
    const moveTo = vi
      .spyOn(authServices.workItemService, "moveTo")
      .mockRejectedValueOnce({ status: 400, message: "limit reached" })
      .mockResolvedValue(makeWorkItem({ id: "wi-new", status: WorkItemStatus.WorkQueue }));
    const onDone = setup(null, detailWithLoops(developer));
    fillRequired();

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Create and queue" }));
    });
    expect(screen.getByRole("alert").textContent).toContain(
      "Created, but not queued: limit reached",
    );
    expect(onDone).not.toHaveBeenCalled();

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Create and queue" }));
    });
    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(create).toHaveBeenCalledTimes(1);
    expect(update).toHaveBeenCalledWith("wi-new", expect.anything());
    expect(moveTo).toHaveBeenCalledTimes(2);
  });

  describe("pressing again after queueing failed", () => {
    const press = async (name: string) => {
      await act(async () => {
        fireEvent.click(screen.getByRole("button", { name }));
      });
    };

    const mergeAllowed = { ...DEFAULT_WORK_ITEM_PERMISSIONS, merge: "allow" as const };

    function detailAllowingMerge() {
      const detail = detailWithLoops(developer);
      detail.repositories = [
        { ...repo("repo-a", "alpha"), defaultWorkItemPermissions: mergeAllowed },
      ];
      return detail;
    }

    const askBeforeMerging = () => {
      fireEvent.click(screen.getByText(/^Permissions:/));
      fireEvent.click(
        within(screen.getByRole("radiogroup", { name: "Merge PR" })).getByRole("radio", {
          name: "Ask",
        }),
      );
    };

    async function failToQueue(detail = detailWithLoops(developer), fill = () => {}) {
      const created = makeWorkItem({ id: "wi-new" });
      const services = authServices.workItemService;
      const calls = {
        create: vi.spyOn(services, "create").mockResolvedValue(created),
        update: vi.spyOn(services, "update").mockResolvedValue(created),
        setPermissions: vi
          .spyOn(services, "setPermissions")
          .mockResolvedValue(DEFAULT_WORK_ITEM_PERMISSIONS),
        moveTo: vi
          .spyOn(services, "moveTo")
          .mockRejectedValueOnce({ status: 400, message: "limit reached" })
          .mockResolvedValue(makeWorkItem({ id: "wi-new", status: WorkItemStatus.WorkQueue })),
      };
      const onDone = setup(null, detail);
      fillRequired();
      fill();
      await press("Create and queue");
      return { ...calls, onDone };
    }

    test("a changed permission is saved before the item is queued", async () => {
      const { create, update, setPermissions, moveTo, onDone } =
        await failToQueue(detailAllowingMerge());
      askBeforeMerging();

      await press("Create and queue");

      await waitFor(() => expect(onDone).toHaveBeenCalled());
      expect(setPermissions).toHaveBeenCalledWith("wi-new", {
        ...mergeAllowed,
        merge: "ask",
      });
      expect(update.mock.calls[0][1]).not.toHaveProperty("permissions");
      expect(setPermissions.mock.invocationCallOrder[0]).toBeLessThan(
        moveTo.mock.invocationCallOrder[1],
      );
      expect(create).toHaveBeenCalledTimes(1);
    });

    test.each([
      ["Create and queue", "Created, but not queued: the permissions were not saved: refused"],
      ["Save to backlog", "Created, but the permissions were not saved: refused"],
    ])("when saving the permissions fails, %s stops and says why", async (button, message) => {
      const { update, setPermissions, moveTo, onDone } = await failToQueue(detailAllowingMerge());
      setPermissions.mockRejectedValueOnce({ status: 500, message: "refused" });
      askBeforeMerging();

      await press(button);

      expect(screen.getByRole("alert").textContent).toBe(message);
      expect(update).not.toHaveBeenCalled();
      expect(moveTo).toHaveBeenCalledTimes(1);
      expect(onDone).not.toHaveBeenCalled();

      await press(button);
      await waitFor(() => expect(onDone).toHaveBeenCalled());
    });

    test("a changed repository is saved, with its default permissions", async () => {
      const detail = detailWithLoops(developer);
      const betaDefaults = { ...DEFAULT_WORK_ITEM_PERMISSIONS, openPr: "ask" as const };
      detail.repositories = [
        repo("repo-a", "alpha"),
        { ...repo("repo-b", "beta"), defaultWorkItemPermissions: betaDefaults },
      ];
      const { update, setPermissions, onDone } = await failToQueue(detail);
      fireEvent.change(screen.getByLabelText("Repository"), { target: { value: "repo-b" } });

      await press("Create and queue");

      await waitFor(() => expect(onDone).toHaveBeenCalled());
      expect(update).toHaveBeenCalledWith(
        "wi-new",
        expect.objectContaining({ repositoryId: "repo-b" }),
      );
      expect(setPermissions).toHaveBeenCalledWith("wi-new", betaDefaults);
    });

    test("a cleared linked issue is unlinked", async () => {
      vi.spyOn(authServices.workItemService, "checkIssueUrl").mockResolvedValue({
        error: null,
        covered: true,
      });
      const link = (value: string) =>
        fireEvent.change(screen.getByLabelText("Linked issue (optional)"), { target: { value } });
      const { create, update, onDone } = await failToQueue(undefined, () =>
        link("https://github.example.test/o/r/issues/7"),
      );
      expect(create.mock.calls[0][0]).toHaveProperty("issueUrl");
      link("");

      await press("Create and queue");

      await waitFor(() => expect(onDone).toHaveBeenCalled());
      expect(update.mock.calls[0][1]).toMatchObject({ issueUrl: "" });
    });

    test("the branch name is not checked against the item itself", async () => {
      const check = vi
        .spyOn(authServices.workItemService, "checkBranchName")
        .mockResolvedValue({ error: null, warning: null, state: "new", baseBranch: null });
      await failToQueue(undefined, () =>
        fireEvent.change(screen.getByLabelText("Branch name (optional)"), {
          target: { value: "feature/export" },
        }),
      );

      await waitFor(() =>
        expect(check).toHaveBeenLastCalledWith(
          "feature/export",
          expect.objectContaining({ workItemId: "wi-new" }),
        ),
      );
    });
  });

  test("Save to backlog does not queue the item", async () => {
    vi.spyOn(authServices.workItemService, "create").mockResolvedValue(makeWorkItem());
    const moveTo = vi.spyOn(authServices.workItemService, "moveTo");
    const onDone = setup(null, detailWithLoops(developer));
    fillRequired();

    await act(async () => {
      fireEvent.click(screen.getByRole("button", { name: "Save to backlog" }));
    });

    await waitFor(() => expect(onDone).toHaveBeenCalled());
    expect(moveTo).not.toHaveBeenCalled();
  });

  test("the branch name is always shown, the base branch and agent under Overrides", () => {
    setup(null, detailWithLoops(developer));

    const overrides = screen.getByText(/^Overrides:/).closest("details")!;
    expect(overrides.open).toBe(false);
    expect(overrides.contains(screen.getByLabelText("Linked issue (optional)"))).toBe(false);
    expect(overrides.contains(screen.getByLabelText("Branch name (optional)"))).toBe(false);
    expect(overrides.contains(screen.getByLabelText("Base branch (optional)"))).toBe(true);
  });
});
