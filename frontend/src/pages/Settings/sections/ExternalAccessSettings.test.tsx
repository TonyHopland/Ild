import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import ExternalAccessSettings from "./ExternalAccessSettings";
import { externalGrantService } from "../../../services/externalGrants";
import { GRANT_PERMISSIONS, GRANT_PRESETS } from "../../../utils/actorPermissions";
import { WorkItemStatus } from "../../../types";
import { holdPolls } from "../../../test-support";
import { workItemService } from "../../../services/auth";
import type {
  ActorPermissions,
  ExternalAgentGrant,
  ExternalAgentGrantDetail,
  WorkItem,
} from "../../../types";

const readOnly = GRANT_PRESETS[0].permissions;
const drivesWork = GRANT_PRESETS[1].permissions;
const createsAndAsks: ActorPermissions = {
  ...GRANT_PERMISSIONS,
  createWorkItems: "allow",
  editWorkItems: "allow",
  manageRuns: "ask",
};

const group = (name: string) => screen.getByRole("radiogroup", { name });
const detailGroup = (name: string) =>
  within(screen.getByRole("heading", { name: "Permissions", level: 4 }).parentElement!).getByRole(
    "radiogroup",
    { name },
  );
const pick = (permission: string, state: string) =>
  fireEvent.click(within(group(permission)).getByLabelText(state));

const inOneHour = () => new Date(Date.now() + 60 * 60_000).toISOString();

const grant = (overrides: Partial<ExternalAgentGrant> = {}): ExternalAgentGrant => ({
  id: "g1",
  name: "Claude Code",
  permissions: createsAndAsks,
  createdBy: "admin",
  createdAt: new Date().toISOString(),
  expiresAt: inOneHour(),
  status: "active",
  ...overrides,
});

const renderPage = () =>
  render(
    <MemoryRouter>
      <ExternalAccessSettings />
    </MemoryRouter>,
  );

const writeText = vi.fn().mockResolvedValue(undefined);

beforeEach(() => {
  holdPolls();
  vi.spyOn(externalGrantService, "list").mockResolvedValue([]);
  Object.assign(navigator, { clipboard: { writeText } });
});

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

describe("Share access with an AI", () => {
  test("creates an access and shows the token, the URLs and the instructions to copy", async () => {
    const created = grant({ name: "Claude Code" });
    const create = vi
      .spyOn(externalGrantService, "create")
      .mockResolvedValue({ grant: created, token: "ildg_abc123" });
    renderPage();

    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Claude Code" } });
    fireEvent.change(screen.getByLabelText("Lasts"), { target: { value: "1440" } });
    fireEvent.click(screen.getByRole("button", { name: "Create access" }));

    await screen.findByText("Access for Claude Code");
    expect(create).toHaveBeenCalledWith("Claude Code", 1440, GRANT_PERMISSIONS);
    expect(screen.getByText("ildg_abc123")).toBeTruthy();
    expect(screen.getByText(`${window.location.origin}/mcp`)).toBeTruthy();
    const instructions = screen.getByLabelText("Instructions for the AI") as HTMLTextAreaElement;
    expect(instructions.value).toContain("Authorization: Bearer ildg_abc123");

    fireEvent.click(screen.getByRole("button", { name: "Copy everything" }));
    await waitFor(() => expect(writeText).toHaveBeenCalledWith(instructions.value));
  });

  test("starts with everything off and own, and creates with what was picked", async () => {
    const create = vi.spyOn(externalGrantService, "create").mockResolvedValue({
      grant: grant({ name: "Picker" }),
      token: "ildg_pick",
    });
    renderPage();

    for (const name of ["Create new work items", "Edit work items", "Manage runs"])
      expect((within(group(name)).getByLabelText("Off") as HTMLInputElement).checked).toBe(true);
    expect((within(group("Scope")).getByLabelText("Own") as HTMLInputElement).checked).toBe(true);
    expect(screen.queryByLabelText("Search work items to add")).toBeNull();
    // A grant never has the override of work item permissions.
    expect(screen.queryByRole("radiogroup", { name: "Override work item permissions" })).toBeNull();

    pick("Manage runs", "Ask");
    fireEvent.click(within(group("Scope")).getByLabelText("All"));
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Picker" } });
    fireEvent.click(screen.getByRole("button", { name: "Create access" }));

    await screen.findByText("Access for Picker");
    expect(create).toHaveBeenCalledWith("Picker", expect.any(Number), {
      ...GRANT_PERMISSIONS,
      manageRuns: "ask",
      scope: "all",
    });
  });

  test("the presets fill in the panel, and a choice after one changes only that choice", async () => {
    const create = vi.spyOn(externalGrantService, "create").mockResolvedValue({
      grant: grant({ name: "Driver", permissions: drivesWork }),
      token: "ildg_ctl",
    });
    renderPage();
    const checked = (permission: string) =>
      within(group(permission))
        .getAllByRole("radio")
        .find((r) => (r as HTMLInputElement).checked)!.parentElement!.textContent;

    fireEvent.click(screen.getByRole("button", { name: "Drive work" }));
    expect(checked("Create new work items")).toBe("Allow");
    expect(checked("Edit work items")).toBe("Allow");
    expect(checked("Manage runs")).toBe("Allow");
    expect(checked("Scope")).toBe("Own");
    expect(screen.getByText(/Starting a run spends AI provider money/)).toBeTruthy();

    pick("Manage runs", "Ask");
    fireEvent.click(screen.getByRole("button", { name: "Read only" }));
    for (const name of ["Create new work items", "Edit work items", "Manage runs"])
      expect(checked(name)).toBe("Off");

    fireEvent.click(screen.getByRole("button", { name: "Drive work" }));
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Driver" } });
    fireEvent.click(screen.getByRole("button", { name: "Create access" }));
    await screen.findByText("Access for Driver");
    expect(create).toHaveBeenCalledWith("Driver", expect.any(Number), drivesWork);
  });

  test("a selected list picked while creating is saved on the new grant", async () => {
    vi.spyOn(workItemService, "getPage").mockResolvedValue({
      items: [{ id: "WI-7", title: "Fix login", status: WorkItemStatus.Ready } as WorkItem],
      total: 1,
    });
    vi.spyOn(externalGrantService, "create").mockResolvedValue({
      grant: grant({ id: "g9", name: "Lister" }),
      token: "ildg_list",
    });
    const setPermissions = vi.spyOn(externalGrantService, "setPermissions").mockResolvedValue({
      permissions: createsAndAsks,
      selectedWorkItemIds: ["WI-7"],
    });
    renderPage();

    fireEvent.click(within(group("Scope")).getByLabelText("Selected"));
    fireEvent.change(screen.getByLabelText("Search work items to add"), {
      target: { value: "login" },
    });
    fireEvent.click(await screen.findByRole("option", { name: /WI-7/ }));
    expect(screen.getByRole("button", { name: "Remove WI-7 from the list" })).toBeTruthy();
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Lister" } });
    fireEvent.click(screen.getByRole("button", { name: "Create access" }));

    await screen.findByText("Access for Lister");
    expect(setPermissions).toHaveBeenCalledWith("g9", {}, ["WI-7"]);
  });

  test("says the list was not saved, with the reason, and clears the form, when the new grant's selected list could not be saved", async () => {
    vi.spyOn(workItemService, "getPage").mockResolvedValue({
      items: [{ id: "WI-7", title: "Fix login", status: WorkItemStatus.Ready } as WorkItem],
      total: 1,
    });
    vi.spyOn(externalGrantService, "create").mockResolvedValue({
      grant: grant({ id: "g9", name: "Lister" }),
      token: "ildg_list",
    });
    vi.spyOn(externalGrantService, "setPermissions").mockRejectedValue(new Error("list refused"));
    const list = vi.spyOn(externalGrantService, "list").mockResolvedValue([]);
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      renderPage();

      fireEvent.click(within(group("Scope")).getByLabelText("Selected"));
      fireEvent.change(screen.getByLabelText("Search work items to add"), {
        target: { value: "login" },
      });
      fireEvent.click(await screen.findByRole("option", { name: /WI-7/ }));
      fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Lister" } });
      fireEvent.click(screen.getByRole("button", { name: "Create access" }));

      await screen.findByText("Access for Lister");
      expect(
        await screen.findByText(
          "The access was created, but its selected list was not saved (list refused). Add the items in the grant's details.",
        ),
      ).toBeTruthy();
      expect(screen.queryByRole("button", { name: "Remove WI-7 from the list" })).toBeNull();

      const polls = list.mock.calls.length;
      await act(async () => {
        await vi.advanceTimersByTimeAsync(15_000);
      });
      expect(list.mock.calls.length).toBeGreaterThan(polls);
      expect(screen.getByText(/list refused/)).toBeTruthy();

      fireEvent.click(screen.getByRole("button", { name: "Dismiss" }));
      expect(screen.queryByText(/list refused/)).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  test("says in a few words what a grant may do on its row", async () => {
    vi.spyOn(externalGrantService, "list").mockResolvedValue([
      grant({ permissions: drivesWork }),
      grant({ id: "g2", name: "Reader", permissions: readOnly }),
    ]);
    renderPage();

    expect(await screen.findByText("Edits own · manages runs")).toBeTruthy();
    expect(
      screen.getByText("Reads · asks for settings changes", { selector: ".settings-badge" }),
    ).toBeTruthy();
  });

  test("will not create an access with no name", () => {
    renderPage();

    expect(
      (screen.getByRole("button", { name: "Create access" }) as HTMLButtonElement).disabled,
    ).toBe(true);
  });

  test("forgets the token once it is dismissed", async () => {
    vi.spyOn(externalGrantService, "create").mockResolvedValue({
      grant: grant(),
      token: "ildg_once",
    });
    renderPage();
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "x" } });
    fireEvent.click(screen.getByRole("button", { name: "Create access" }));
    await screen.findByText("ildg_once");

    fireEvent.click(screen.getByRole("button", { name: "Done" }));

    expect(screen.queryByText("ildg_once")).toBeNull();
  });

  test("lists what was shared with its time left and last use, and revokes a live one", async () => {
    const list = vi
      .spyOn(externalGrantService, "list")
      .mockResolvedValueOnce([
        grant({ lastUsedAt: new Date().toISOString(), lastUsedFrom: "203.0.113.7" }),
        grant({
          id: "g2",
          name: "Old session",
          status: "revoked",
          revokedAt: new Date().toISOString(),
        }),
      ])
      .mockResolvedValue([grant({ status: "revoked", revokedAt: new Date().toISOString() })]);
    const revoke = vi.spyOn(externalGrantService, "revoke").mockResolvedValue(undefined);
    renderPage();

    await screen.findByText("Claude Code");
    expect(screen.getByText(/left · last used just now from 203\.0\.113\.7/)).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Revoke Old session" })).toBeNull();

    fireEvent.click(screen.getByRole("button", { name: "Revoke Claude Code" }));
    const dialog = await screen.findByRole("dialog", { name: "Revoke Claude Code" });
    expect(revoke).not.toHaveBeenCalled();
    fireEvent.click(within(dialog).getByRole("button", { name: "Revoke" }));

    await waitFor(() => expect(revoke).toHaveBeenCalledWith("g1"));
    await waitFor(() => expect(list).toHaveBeenCalledTimes(2));
  });

  test("cancelling the confirmation leaves the grant live", async () => {
    vi.spyOn(externalGrantService, "list").mockResolvedValue([grant()]);
    const revoke = vi.spyOn(externalGrantService, "revoke").mockResolvedValue(undefined);
    renderPage();
    await screen.findByText("Claude Code");

    fireEvent.click(screen.getByRole("button", { name: "Revoke Claude Code" }));
    fireEvent.click(
      within(await screen.findByRole("dialog")).getByRole("button", { name: "Cancel" }),
    );

    expect(screen.queryByRole("dialog")).toBeNull();
    expect(revoke).not.toHaveBeenCalled();
  });

  test("a grant's permissions show in its details and a change is saved", async () => {
    vi.spyOn(externalGrantService, "list").mockResolvedValue([grant()]);
    vi.spyOn(externalGrantService, "get").mockResolvedValue({
      grant: grant(),
      pendingRequests: [],
      activity: [],
    });
    vi.spyOn(externalGrantService, "getPermissions").mockResolvedValue({
      permissions: { ...createsAndAsks, scope: "selected" },
      selectedWorkItemIds: ["WI-3"],
    });
    const setPermissions = vi.spyOn(externalGrantService, "setPermissions").mockResolvedValue({
      permissions: { ...createsAndAsks, manageRuns: "allow", scope: "selected" },
      selectedWorkItemIds: ["WI-3"],
    });
    renderPage();
    await screen.findByText("Claude Code");

    fireEvent.click(screen.getByRole("button", { name: "Details" }));
    await screen.findByRole("button", { name: "Remove WI-3 from the list" });
    expect(
      (within(detailGroup("Manage runs")).getByLabelText("Ask") as HTMLInputElement).checked,
    ).toBe(true);

    fireEvent.click(within(detailGroup("Manage runs")).getByLabelText("Allow"));
    await waitFor(() =>
      expect(setPermissions).toHaveBeenCalledWith("g1", { manageRuns: "allow" }, [], []),
    );
    await waitFor(() =>
      expect(
        (within(detailGroup("Manage runs")).getByLabelText("Allow") as HTMLInputElement).checked,
      ).toBe(true),
    );

    fireEvent.click(screen.getByRole("button", { name: "Remove WI-3 from the list" }));
    await waitFor(() => expect(setPermissions).toHaveBeenLastCalledWith("g1", {}, [], ["WI-3"]));
  });

  test("keeps the title of an item just added, reads again after a failed add, and drops a deleted item from the list", async () => {
    vi.spyOn(externalGrantService, "list").mockResolvedValue([grant()]);
    vi.spyOn(externalGrantService, "get").mockResolvedValue({
      grant: grant(),
      pendingRequests: [],
      activity: [],
    });
    const selected = { ...createsAndAsks, scope: "selected" as const };
    const getPermissions = vi
      .spyOn(externalGrantService, "getPermissions")
      .mockResolvedValue({ permissions: selected, selectedWorkItemIds: ["WI-3", "WI-9"] });
    vi.spyOn(workItemService, "getById").mockImplementation(async (id) => {
      if (id === "WI-9") throw { status: 404, message: "gone" };
      return { id, title: "Fix the login", status: WorkItemStatus.Ready } as WorkItem;
    });
    vi.spyOn(workItemService, "getPage").mockResolvedValue({
      items: [{ id: "WI-5", title: "Add a report", status: WorkItemStatus.Ready } as WorkItem],
      total: 1,
    });
    vi.spyOn(externalGrantService, "setPermissions").mockRejectedValue(new Error("refused"));
    renderPage();
    await screen.findByText("Claude Code");

    fireEvent.click(screen.getByRole("button", { name: "Details" }));
    await screen.findByText("Fix the login");
    expect(screen.queryByText("gone")).toBeNull();
    expect(screen.queryByRole("button", { name: "Remove WI-9 from the list" })).toBeNull();
    expect(screen.getByRole("button", { name: "Remove WI-3 from the list" })).toBeTruthy();

    getPermissions.mockClear();
    fireEvent.change(screen.getByLabelText("Search work items to add"), {
      target: { value: "report" },
    });
    fireEvent.click(await screen.findByRole("option", { name: /WI-5/ }));
    await screen.findByText("refused");
    await waitFor(() => expect(getPermissions).toHaveBeenCalled());
    await waitFor(() => expect(screen.queryByText("Add a report")).toBeNull());
  });

  test.each([
    ["is still saved, with the message kept", undefined, "refused"],
    ["fails too, with both messages told", "unknown item", "refused unknown item"],
  ])("an item picked while a save that fails is under way %s", async (_, second, message) => {
    const selected: ActorPermissions = { ...createsAndAsks, scope: "selected" };
    vi.spyOn(externalGrantService, "list").mockResolvedValue([grant({ permissions: selected })]);
    vi.spyOn(externalGrantService, "get").mockResolvedValue({
      grant: grant({ permissions: selected }),
      pendingRequests: [],
      activity: [],
    });
    vi.spyOn(externalGrantService, "getPermissions").mockResolvedValue({
      permissions: selected,
      selectedWorkItemIds: [],
    });
    vi.spyOn(workItemService, "getById").mockImplementation(
      async (id) => ({ id, title: `Item ${id}`, status: WorkItemStatus.Ready }) as WorkItem,
    );
    vi.spyOn(workItemService, "getPage").mockImplementation(async ({ search }) => ({
      items: [{ id: search, title: `Item ${search}`, status: WorkItemStatus.Ready } as WorkItem],
      total: 1,
    }));
    let fail: () => void = () => {};
    const setPermissions = vi
      .spyOn(externalGrantService, "setPermissions")
      .mockImplementationOnce(
        () => new Promise((_, reject) => (fail = () => reject(new Error("refused")))),
      )
      .mockImplementation(async () => {
        if (second) throw new Error(second);
        return { permissions: selected, selectedWorkItemIds: ["WI-5"] };
      });
    renderPage();
    await screen.findByText("Claude Code");
    fireEvent.click(screen.getByRole("button", { name: "Details" }));
    const box = await screen.findByRole("combobox", { name: "Search work items to add" });

    for (const id of ["WI-3", "WI-5"]) {
      fireEvent.change(box, { target: { value: id } });
      await screen.findByRole("option", { name: new RegExp(id) });
      fireEvent.keyDown(box, { key: "Enter" });
    }
    expect(setPermissions).toHaveBeenCalledTimes(1);
    await act(async () => fail());

    await waitFor(() => expect(setPermissions).toHaveBeenLastCalledWith("g1", {}, ["WI-5"], []));
    await waitFor(() =>
      expect(screen.queryByRole("button", { name: "Remove WI-3 from the list" })).toBeNull(),
    );
    await waitFor(() => expect(screen.getByRole("alert").textContent).toContain(message));
    if (!second)
      expect(screen.getByRole("button", { name: "Remove WI-5 from the list" })).toBeTruthy();
  });

  describe("a failed save's message", () => {
    const view = (permissions: ActorPermissions) => ({ permissions, selectedWorkItemIds: [] });

    async function openWithSaves(saves: string[]) {
      vi.spyOn(externalGrantService, "list").mockResolvedValue([grant()]);
      const get = vi.spyOn(externalGrantService, "get").mockResolvedValue({
        grant: grant(),
        pendingRequests: [],
        activity: [],
      });
      vi.spyOn(externalGrantService, "getPermissions").mockResolvedValue(view(createsAndAsks));
      const setPermissions = vi.spyOn(externalGrantService, "setPermissions");
      for (const save of saves) {
        if (save !== "ok") setPermissions.mockRejectedValueOnce(new Error(save));
        else setPermissions.mockResolvedValueOnce(view(createsAndAsks));
      }
      renderPage();
      await screen.findByText("Claude Code");
      fireEvent.click(screen.getByRole("button", { name: "Details" }));
      await screen.findByRole("heading", { name: "Permissions", level: 4 });
      return { get };
    }

    const choose = async (group: string, label: string, calls: number) => {
      fireEvent.click(within(detailGroup(group)).getByLabelText(label));
      await waitFor(() => expect(externalGrantService.setPermissions).toHaveBeenCalledTimes(calls));
    };

    test("is replaced when its switch fails again behind a failure of another switch", async () => {
      await openWithSaves(["old"]);
      await choose("Create new work items", "Off", 1);
      expect(await screen.findByText(/old/)).toBeTruthy();

      let fail: () => void = () => {};
      vi.mocked(externalGrantService.setPermissions)
        .mockImplementationOnce(
          () => new Promise((_, reject) => (fail = () => reject(new Error("runs")))),
        )
        .mockRejectedValueOnce(new Error("new"));
      await choose("Manage runs", "Allow", 2);
      fireEvent.click(within(detailGroup("Create new work items")).getByLabelText("Ask"));
      await act(async () => fail());

      await waitFor(() => expect(screen.getByRole("alert").textContent).toContain("new"));
      expect(screen.getByRole("alert").textContent).toContain("runs");
      expect(screen.getByRole("alert").textContent).not.toContain("old");
    });

    test("stays across a poll that succeeds and a save of another switch, and goes on Dismiss", async () => {
      vi.useFakeTimers({ shouldAdvanceTime: true });
      try {
        const { get } = await openWithSaves(["refused", "ok"]);
        await choose("Manage runs", "Allow", 1);
        expect(await screen.findByText(/refused/)).toBeTruthy();

        const polls = get.mock.calls.length;
        await act(async () => {
          await vi.advanceTimersByTimeAsync(15_000);
        });
        expect(get.mock.calls.length).toBeGreaterThan(polls);
        expect(screen.getByText(/refused/)).toBeTruthy();

        await choose("Create new work items", "Off", 2);
        await act(async () => {
          await vi.advanceTimersByTimeAsync(100);
        });
        expect(screen.getByText(/refused/)).toBeTruthy();

        fireEvent.click(screen.getByRole("button", { name: "Dismiss" }));
        expect(screen.queryByText(/refused/)).toBeNull();
      } finally {
        vi.useRealTimers();
      }
    });

    test("keeps one message per switch: a second failure does not replace the first, and a save of a switch clears only its own", async () => {
      await openWithSaves(["manage refused", "create refused", "ok"]);
      await choose("Manage runs", "Allow", 1);
      await screen.findByText(/manage refused/);
      await choose("Create new work items", "Off", 2);
      await screen.findByText(/create refused/);
      expect(screen.getByText(/manage refused/)).toBeTruthy();

      await choose("Manage runs", "Allow", 3);
      await waitFor(() => expect(screen.queryByText(/manage refused/)).toBeNull());
      expect(screen.getByText(/create refused/)).toBeTruthy();
    });
  });

  test("a choice made while a change saves is kept, sent after it, and focus stays", async () => {
    vi.spyOn(externalGrantService, "list").mockResolvedValue([grant()]);
    vi.spyOn(externalGrantService, "get").mockResolvedValue({
      grant: grant(),
      pendingRequests: [],
      activity: [],
    });
    vi.spyOn(externalGrantService, "getPermissions").mockResolvedValue({
      permissions: createsAndAsks,
      selectedWorkItemIds: [],
    });
    let finish: (view: {
      permissions: ActorPermissions;
      selectedWorkItemIds: string[];
    }) => void = () => {};
    const setPermissions = vi
      .spyOn(externalGrantService, "setPermissions")
      .mockReturnValueOnce(new Promise((resolve) => (finish = resolve)))
      .mockResolvedValue({ permissions: createsAndAsks, selectedWorkItemIds: [] });
    renderPage();
    await screen.findByText("Claude Code");
    fireEvent.click(screen.getByRole("button", { name: "Details" }));
    await screen.findByRole("heading", { name: "Permissions", level: 4 });

    const allow = within(detailGroup("Manage runs")).getByLabelText("Allow") as HTMLInputElement;
    allow.focus();
    fireEvent.click(allow);
    fireEvent.click(within(detailGroup("Manage runs")).getByLabelText("Ask"));

    expect(allow.disabled).toBe(false);
    expect(document.activeElement).toBe(allow);
    expect(setPermissions).toHaveBeenCalledTimes(1);
    finish({ permissions: { ...createsAndAsks, manageRuns: "allow" }, selectedWorkItemIds: [] });
    await waitFor(() => expect(setPermissions).toHaveBeenCalledTimes(2));
    expect(setPermissions).toHaveBeenLastCalledWith("g1", { manageRuns: "ask" }, [], []);
  });

  test("when the save and the read back both fail, the choice is rolled back and the message says so", async () => {
    vi.spyOn(externalGrantService, "list").mockResolvedValue([grant()]);
    vi.spyOn(externalGrantService, "get").mockResolvedValue({
      grant: grant(),
      pendingRequests: [],
      activity: [],
    });
    vi.spyOn(externalGrantService, "getPermissions")
      .mockResolvedValueOnce({ permissions: createsAndAsks, selectedWorkItemIds: [] })
      .mockRejectedValue(new Error("down"));
    vi.spyOn(externalGrantService, "setPermissions").mockRejectedValue(new Error("refused"));
    renderPage();
    await screen.findByText("Claude Code");
    fireEvent.click(screen.getByRole("button", { name: "Details" }));
    await screen.findByRole("heading", { name: "Permissions", level: 4 });

    fireEvent.click(within(detailGroup("Manage runs")).getByLabelText("Allow"));

    expect(
      await screen.findByText(/could not be read back, so the last saved settings/),
    ).toBeTruthy();
    expect(
      (within(detailGroup("Manage runs")).getByLabelText("Ask") as HTMLInputElement).checked,
    ).toBe(true);
    expect(
      (within(detailGroup("Manage runs")).getByLabelText("Allow") as HTMLInputElement).checked,
    ).toBe(false);
  });

  test("when a later save and its read back fail, the screen falls back to what an earlier save left", async () => {
    vi.spyOn(externalGrantService, "list").mockResolvedValue([grant()]);
    vi.spyOn(externalGrantService, "get").mockResolvedValue({
      grant: grant(),
      pendingRequests: [],
      activity: [],
    });
    vi.spyOn(externalGrantService, "getPermissions")
      .mockResolvedValueOnce({ permissions: createsAndAsks, selectedWorkItemIds: [] })
      .mockRejectedValue(new Error("down"));
    let finish: (view: {
      permissions: ActorPermissions;
      selectedWorkItemIds: string[];
    }) => void = () => {};
    vi.spyOn(externalGrantService, "setPermissions")
      .mockReturnValueOnce(new Promise((resolve) => (finish = resolve)))
      .mockRejectedValue(new Error("refused"));
    renderPage();
    await screen.findByText("Claude Code");
    fireEvent.click(screen.getByRole("button", { name: "Details" }));
    await screen.findByRole("heading", { name: "Permissions", level: 4 });

    fireEvent.click(within(detailGroup("Manage runs")).getByLabelText("Allow"));
    fireEvent.click(within(detailGroup("Edit work items")).getByLabelText("Ask"));
    finish({ permissions: { ...createsAndAsks, manageRuns: "allow" }, selectedWorkItemIds: [] });

    expect(await screen.findByText(/could not be read back/)).toBeTruthy();
    expect(
      (within(detailGroup("Manage runs")).getByLabelText("Allow") as HTMLInputElement).checked,
    ).toBe(true);
    expect(
      (within(detailGroup("Edit work items")).getByLabelText("Allow") as HTMLInputElement).checked,
    ).toBe(true);
  });

  test("reads a grant's permissions again once it is renewed", async () => {
    const later = new Date(Date.now() + 3 * 60 * 60_000).toISOString();
    vi.spyOn(externalGrantService, "list")
      .mockResolvedValueOnce([grant()])
      .mockResolvedValue([grant({ expiresAt: later })]);
    vi.spyOn(externalGrantService, "get").mockResolvedValue({
      grant: grant(),
      pendingRequests: [],
      activity: [],
    });
    const getPermissions = vi
      .spyOn(externalGrantService, "getPermissions")
      .mockResolvedValueOnce({ permissions: createsAndAsks, selectedWorkItemIds: [] })
      .mockResolvedValue({ permissions: readOnly, selectedWorkItemIds: [] });
    vi.spyOn(externalGrantService, "renew").mockResolvedValue({
      grant: grant({ expiresAt: later, permissions: readOnly }),
      token: "ildg_renewed",
    });
    renderPage();
    await screen.findByText("Claude Code");
    fireEvent.click(screen.getByRole("button", { name: "Details" }));
    await waitFor(() =>
      expect(
        (within(detailGroup("Manage runs")).getByLabelText("Ask") as HTMLInputElement).checked,
      ).toBe(true),
    );

    fireEvent.click(screen.getByRole("button", { name: "Renew Claude Code" }));
    const dialog = await screen.findByRole("dialog", { name: "Renew Claude Code" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Renew and show new token" }));

    await screen.findByText("ildg_renewed");
    await waitFor(() => expect(getPermissions).toHaveBeenCalledTimes(2));
    await waitFor(() =>
      expect(
        (within(detailGroup("Manage runs")).getByLabelText("Off") as HTMLInputElement).checked,
      ).toBe(true),
    );
  });

  test("the permissions of a grant that is no longer live cannot be changed", async () => {
    vi.spyOn(externalGrantService, "list").mockResolvedValue([
      grant({ status: "revoked", revokedAt: new Date().toISOString() }),
    ]);
    vi.spyOn(externalGrantService, "get").mockResolvedValue({
      grant: grant(),
      pendingRequests: [],
      activity: [],
    });
    vi.spyOn(externalGrantService, "getPermissions").mockResolvedValue({
      permissions: createsAndAsks,
      selectedWorkItemIds: [],
    });
    renderPage();
    await screen.findByText("Claude Code");

    fireEvent.click(screen.getByRole("button", { name: "Details" }));
    await waitFor(() =>
      expect(
        (within(detailGroup("Manage runs")).getByLabelText("Allow") as HTMLInputElement).disabled,
      ).toBe(true),
    );
  });

  test("revokes everything at once", async () => {
    vi.spyOn(externalGrantService, "list").mockResolvedValue([grant()]);
    const revokeAll = vi.spyOn(externalGrantService, "revokeAll").mockResolvedValue({ revoked: 1 });
    renderPage();
    await screen.findByText("Claude Code");

    fireEvent.click(screen.getByRole("button", { name: "Revoke all" }));

    await waitFor(() => expect(revokeAll).toHaveBeenCalled());
  });

  test("shows a grant's pending requests, linked to where they are decided, and its activity", async () => {
    vi.spyOn(externalGrantService, "list").mockResolvedValue([grant()]);
    const detail: ExternalAgentGrantDetail = {
      grant: grant(),
      pendingRequests: [
        {
          kind: "workItemEdit",
          id: "p1",
          target: "WI-7",
          summary: "Retitle the login bug",
          rationale: "clearer",
          createdAt: new Date().toISOString(),
        },
      ],
      activity: [
        {
          at: new Date().toISOString(),
          method: "GET",
          path: "/api/v1/agent/repositories",
          statusCode: 200,
        },
        { at: new Date().toISOString(), method: "GET", path: "/api/v1/settings", statusCode: 403 },
      ],
    };
    vi.spyOn(externalGrantService, "get").mockResolvedValue(detail);
    vi.spyOn(externalGrantService, "getPermissions").mockResolvedValue({
      permissions: createsAndAsks,
      selectedWorkItemIds: [],
    });
    renderPage();
    await screen.findByText("Claude Code");

    fireEvent.click(screen.getByRole("button", { name: "Details" }));

    const link = await screen.findByRole("link", { name: "Retitle the login bug" });
    expect(link.getAttribute("href")).toBe("/taskboard/WI-7");
    const activity = screen.getByText("Recent activity").parentElement!;
    expect(within(activity).getByText("403")).toBeTruthy();
  });

  test("links a pending proposal only where its target says where it is decided", async () => {
    vi.spyOn(externalGrantService, "list").mockResolvedValue([grant()]);
    const at = new Date().toISOString();
    const make = (kind: string, id: string, target: string | null, summary: string) =>
      ({ kind, id, target, summary, rationale: null, createdAt: at }) as never;
    vi.spyOn(externalGrantService, "get").mockResolvedValue({
      grant: grant(),
      pendingRequests: [
        make("merge", "a", "WI-1", "Merge WI-1"),
        make("openPr", "b", "WI-2", "Open PR WI-2"),
        make("prComment", "c", "WI-3", "Comment WI-3"),
        make("controlRun", "d", "WI-4", "Stop WI-4"),
        make("loopTemplate", "e", "tpl-9", "Change template"),
        make("createWorkItem", "f", null, "Create a work item"),
        make("somethingNew", "g", "WI-5", "Unknown kind"),
        make("loopTemplate", "h", null, "Template without target"),
      ],
      activity: [],
    });
    vi.spyOn(externalGrantService, "getPermissions").mockResolvedValue({
      permissions: createsAndAsks,
      selectedWorkItemIds: [],
    });
    renderPage();
    await screen.findByText("Claude Code");
    fireEvent.click(screen.getByRole("button", { name: "Details" }));

    const href = async (name: string) =>
      (await screen.findByRole("link", { name })).getAttribute("href");
    expect(await href("Merge WI-1")).toBe("/taskboard/WI-1");
    expect(await href("Open PR WI-2")).toBe("/taskboard/WI-2");
    expect(await href("Comment WI-3")).toBe("/taskboard/WI-3");
    expect(await href("Stop WI-4")).toBe("/taskboard/WI-4");
    expect(await href("Change template")).toBe("/loop-editor/tpl-9");
    for (const name of ["Create a work item", "Unknown kind", "Template without target"]) {
      expect(screen.getByText(name)).toBeTruthy();
      expect(screen.queryByRole("link", { name })).toBeNull();
    }
  });

  test("renews a grant with a new lifetime and permissions and shows the new token once", async () => {
    const list = vi
      .spyOn(externalGrantService, "list")
      .mockResolvedValueOnce([
        grant({
          status: "revoked",
          revokedAt: new Date().toISOString(),
          permissions: createsAndAsks,
        }),
      ])
      .mockResolvedValue([grant({ permissions: readOnly })]);
    const renew = vi.spyOn(externalGrantService, "renew").mockResolvedValue({
      grant: grant({ permissions: readOnly }),
      token: "ildg_renewed",
    });
    renderPage();
    await screen.findByText("Claude Code");

    fireEvent.click(screen.getByRole("button", { name: "Renew Claude Code" }));
    const dialog = await screen.findByRole("dialog", { name: "Renew Claude Code" });
    expect(within(dialog).getByText(/previous token stops working immediately/)).toBeTruthy();
    fireEvent.change(within(dialog).getByLabelText("Lasts"), { target: { value: "10080" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Read only" }));
    fireEvent.click(within(dialog).getByRole("button", { name: "Renew and show new token" }));

    await screen.findByText("ildg_renewed");
    expect(renew).toHaveBeenCalledWith("g1", {
      lifetimeMinutes: 10080,
      permissions: readOnly,
    });
    expect(screen.queryByRole("dialog")).toBeNull();
    await waitFor(() => expect(list).toHaveBeenCalledTimes(2));
    await waitFor(() => expect(screen.getByText("active")).toBeTruthy());

    fireEvent.click(screen.getByRole("button", { name: "Done" }));
    expect(screen.queryByText("ildg_renewed")).toBeNull();
  });

  test("cancelling the renewal leaves the grant alone", async () => {
    vi.spyOn(externalGrantService, "list").mockResolvedValue([grant()]);
    const renew = vi.spyOn(externalGrantService, "renew");
    renderPage();
    await screen.findByText("Claude Code");

    fireEvent.click(screen.getByRole("button", { name: "Renew Claude Code" }));
    fireEvent.click(await screen.findByRole("button", { name: "Cancel" }));

    expect(screen.queryByRole("dialog")).toBeNull();
    expect(renew).not.toHaveBeenCalled();
  });

  test("says so when loading fails", async () => {
    vi.spyOn(externalGrantService, "list").mockRejectedValue(new Error("boom"));

    renderPage();

    expect(await screen.findByText("boom")).toBeTruthy();
  });
});
