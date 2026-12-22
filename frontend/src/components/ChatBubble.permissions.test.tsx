import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { screen, fireEvent, waitFor, within } from "@testing-library/react";
import { workItemService } from "../services/auth";
import { WorkItemStatus, type ActorPermissions, type ChatSession, type WorkItem } from "../types";
import { CHAT_PERMISSIONS } from "../utils/actorPermissions";
import {
  deferred,
  emitHubEvent,
  openChatFromList,
  openChatList,
  signalRHub,
  sendFirstMessage,
} from "../test-support";
import {
  chatMessage,
  chatServer,
  chatSession,
  chatSummary,
  openChatPanel,
  renderChatBubble,
  resumeChat,
  startNewChat,
  stubChatServices,
} from "../test-support.chatBubble";

vi.mock("../hooks/useSignalR", async () => (await import("../test-support")).fakeSignalRModule());
vi.mock("../utils/openLoopDocument", () => ({ getOpenLoopDocument: vi.fn() }));
vi.mock("../services/chatSessionStore", () => ({ setCurrentChatSessionId: vi.fn() }));

const services = stubChatServices();
const { chatService } = services;
const server = chatServer(services);

afterEach(() => {
  signalRHub.reset();
  vi.clearAllMocks();
  vi.restoreAllMocks();
  localStorage.clear();
});

const panel = () => screen.getByRole("dialog");
const header = () => panel().querySelector<HTMLElement>(".chat-panel-heading")!;

const workItem = (id: string, title: string): WorkItem =>
  ({ id, title, status: WorkItemStatus.Ready }) as WorkItem;

/** What a chat holds: a new chat's permissions with `changes` on top. */
const held = (changes: Partial<ActorPermissions> = {}): ActorPermissions => ({
  ...CHAT_PERMISSIONS,
  ...changes,
});
const controlsSelected = held({ manageRuns: "allow", scope: "selected" });
const controlsAll = held({ manageRuns: "allow", scope: "all" });

function openChatAt(permissions: ActorPermissions, extra: Partial<ChatSession> = {}) {
  server.chats = [chatSummary("a", "Alpha", { permissions })];
  server.sessions.a = chatSession({ id: "a", name: "Alpha", permissions, ...extra });
}

const scopeGroup = () => within(panel()).getByRole("radiogroup", { name: "Scope" });
const permissionGroup = (name: string) => within(panel()).getByRole("radiogroup", { name });
const permission = (group: string, label: string) =>
  within(permissionGroup(group)).getByLabelText(label) as HTMLInputElement;

describe("chat permissions", () => {
  test("a chat shows what it may do and what it follows in the header and in the list", async () => {
    server.chats = [
      chatSummary("a", "Alpha", { permissions: controlsSelected, followedCount: 2 }),
      chatSummary("b", "Beta", {
        permissions: held({ editWorkItems: "ask", createWorkItems: "ask" }),
      }),
      chatSummary("c", "Gamma", { permissions: held() }),
      chatSummary("z", "Zeta", {
        permissions: controlsSelected,
        overrideWorkItemPermissions: true,
      }),
      chatSummary("d", "Delta"),
      chatSummary("e", "Epsilon", {
        permissions: held({ createWorkItems: "off", editWorkItems: "off", manageRuns: "off" }),
      }),
    ];
    server.sessions.a = chatSession({
      id: "a",
      name: "Alpha",
      permissions: controlsSelected,
      followedItems: [
        { workItemId: "w1", title: "One", status: "Ready", gone: false },
        { workItemId: "w2", title: "Two", status: "Ready", gone: false },
      ],
    });
    await renderChatBubble();
    await openChatPanel();
    await openChatList();

    const icons = (name: string) =>
      within(screen.getByText(name).closest("li")!).queryAllByRole("img");
    const labels = (name: string) => icons(name).map((i) => i.getAttribute("aria-label"));
    // The eye, then the ILD flame for managing runs, then how far it reaches, each in its own place.
    expect(labels("Alpha")).toEqual([
      "Following 2 work items",
      "Manages runs as each work item's own permissions say",
      expect.stringContaining("Scope: Selected"),
    ]);
    expect(icons("Alpha")[1].getAttribute("data-runs")).toBe("runs");
    expect(icons("Alpha")[2].getAttribute("data-reach")).toBe("edit-selected");
    expect(icons("Alpha")[2].getAttribute("title")).toContain("Manage runs: Allow");
    // Every chat shows its icons, not only one that differs from the default.
    expect(icons("Gamma").map((i) => i.getAttribute("data-reach"))).toEqual(["create"]);
    expect(icons("Beta").map((i) => i.getAttribute("data-reach"))).toEqual(["asks"]);
    expect(icons("Zeta")[0].getAttribute("data-runs")).toBe("override");
    expect(icons("Delta")).toHaveLength(0);
    expect(icons("Epsilon")).toHaveLength(0);
    // On the date line, not beside the name, so a long title is not squeezed by it.
    const icon = icons("Alpha")[2];
    expect(icon.closest(".chat-history-title")).toBeNull();
    expect(icon.closest(".chat-history-meta")!.querySelector(".chat-history-date")).not.toBeNull();

    await resumeChat("Alpha");
    expect(within(header()).getByRole("img", { name: /Scope: Selected/ })).toBeTruthy();
    expect(within(header()).getByRole("img", { name: "Following 2 work items" })).toBeTruthy();
  }, 15000);

  test("the icons follow a change made in another tab, announced by the settings hint", async () => {
    openChatAt(held());
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");
    expect(within(header()).getByRole("img", { name: /Scope: Own/ })).toBeTruthy();
    expect(within(header()).queryByRole("img", { name: /Following/ })).toBeNull();

    server.update("a", { permissions: controlsAll });
    server.sessions.a = { ...server.sessions.a, permissions: controlsAll };
    emitHubEvent("ChatSettingsChanged", { chatSessionId: "a" });
    await waitFor(() =>
      expect(within(header()).getByRole("img", { name: /Scope: All/ })).toBeTruthy(),
    );

    server.sessions.a = {
      ...server.sessions.a,
      followedItems: [{ workItemId: "w1", title: "One", status: "Ready", gone: false }],
    };
    emitHubEvent("ChatSettingsChanged", { chatSessionId: "a" });
    await waitFor(() =>
      expect(within(header()).getByRole("img", { name: "Following 1 work item" })).toBeTruthy(),
    );
  });

  test("a chat is started with the chosen permissions and the picked work items", async () => {
    services.aiProviderService.getAll.mockResolvedValue([
      { id: "p1", name: "Claude", type: "claude-code", isDefault: true },
    ] as never);
    vi.spyOn(workItemService, "getPage").mockResolvedValue({
      items: [workItem("WI-7", "Fix login")],
      total: 1,
    });
    chatService.start.mockResolvedValue(chatSession({ id: "n", name: null }));
    await renderChatBubble();
    await openChatPanel();
    await startNewChat();

    expect(screen.queryByLabelText("Search work items to add")).toBeNull();
    fireEvent.click(
      await within(await screen.findByRole("radiogroup", { name: "Scope" })).findByLabelText(
        "Selected",
      ),
    );
    fireEvent.change(screen.getByLabelText("Search work items to add"), {
      target: { value: "login" },
    });
    fireEvent.click(await screen.findByRole("option", { name: /WI-7/ }));
    sendFirstMessage();

    await waitFor(() =>
      expect(chatService.start).toHaveBeenCalledWith(
        "p1",
        false,
        held({ scope: "selected" }),
        ["WI-7"],
        false,
      ),
    );
  }, 15000);

  test("the picker searches by id or title one page at a time, and picking adds the item to the list", async () => {
    openChatAt(controlsSelected, { selectedItems: [] });
    const getPage = vi
      .spyOn(workItemService, "getPage")
      .mockResolvedValue({ items: [workItem("WI-7", "Fix login")], total: 1 });
    const everyItem = vi.spyOn(workItemService, "getEvery");
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    chatService.updateSettings.mockImplementation(() => {
      server.sessions.a = {
        ...server.sessions.a,
        selectedItems: [{ workItemId: "WI-7", title: "Fix login", status: "Ready", gone: false }],
      };
      return Promise.resolve();
    });
    const box = screen.getByLabelText("Search work items to add");

    fireEvent.change(box, { target: { value: "login" } });
    expect(screen.queryByText("No matching work items.")).toBeNull();
    await screen.findByRole("option", { name: /Fix login/ });
    expect(getPage).toHaveBeenLastCalledWith({ statuses: [], search: "login", skip: 0, take: 20 });
    fireEvent.change(box, { target: { value: "WI-7" } });
    fireEvent.click(await screen.findByRole("option", { name: /Fix login/ }));
    expect(getPage).toHaveBeenLastCalledWith({ statuses: [], search: "WI-7", skip: 0, take: 20 });

    expect(everyItem).not.toHaveBeenCalled();
    await waitFor(() =>
      expect(chatService.updateSettings).toHaveBeenCalledWith("a", { addWorkItemIds: ["WI-7"] }),
    );
    // The listed item shows with its id, title and status once the chat is read again.
    await waitFor(() => expect(within(panel()).getByText("Fix login")).toBeTruthy());
    expect(within(panel()).getByRole("button", { name: "Remove WI-7 from the list" })).toBeTruthy();
  });

  test("listed items show id, title and status, and an item that is gone is shown as gone and can be removed", async () => {
    openChatAt(controlsSelected, {
      selectedItems: [
        { workItemId: "WI-1", title: "Fix login", status: "Ready", gone: false },
        { workItemId: "WI-9", title: null, status: null, gone: true },
      ],
    });
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    expect(within(panel()).getByText("Fix login")).toBeTruthy();
    expect(within(panel()).getByText("Ready")).toBeTruthy();
    expect(within(panel()).getByText("gone")).toBeTruthy();
    fireEvent.click(within(panel()).getByRole("button", { name: "Remove WI-9 from the list" }));

    await waitFor(() =>
      expect(chatService.updateSettings).toHaveBeenCalledWith("a", { removeWorkItemIds: ["WI-9"] }),
    );
  });

  test("a change of permissions or Repositories is sent from the open chat, and each change shows as a line in the transcript", async () => {
    openChatAt(held());
    // The server records each change as it takes it, as the real one does.
    chatService.updateSettings.mockImplementation((_id, change) => {
      const session = server.sessions.a;
      const line = (setting: string, oldValue: string, newValue: string) => ({
        id: `c${(session.settingChanges?.length ?? 0) + 1}`,
        setting,
        oldValue,
        newValue,
        at: "2026-01-01T00:00:00Z",
      });
      server.sessions.a = {
        ...session,
        permissions: change.permissions
          ? { ...session.permissions!, ...change.permissions }
          : session.permissions,
        tools:
          change.repositories === undefined
            ? session.tools
            : change.repositories
              ? [...session.tools, "repositories"]
              : session.tools.filter((t) => t !== "repositories"),
        settingChanges: [
          ...(session.settingChanges ?? []),
          ...(change.permissions
            ? [line("Scope", "Own", "All")]
            : [line("Repositories", "Off", "Allow")]),
        ],
      };
      return Promise.resolve();
    });
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    expect(within(panel()).queryByText(/Scope:/)).toBeNull();
    fireEvent.click(within(scopeGroup()).getByLabelText("All"));
    await within(panel()).findByText(/Scope: Own → All/);
    expect(chatService.updateSettings).toHaveBeenCalledWith("a", {
      permissions: { scope: "all" },
    });

    fireEvent.click(
      within(within(panel()).getByRole("radiogroup", { name: "Repositories" })).getByLabelText(
        "Allow",
      ),
    );
    await within(panel()).findByText(/Repositories: Off → Allow/);
    expect(chatService.updateSettings).toHaveBeenCalledWith("a", { repositories: true });
  });

  test("a new chat starts with the new-chat defaults, and each permission and the scope can be set before starting", async () => {
    services.aiProviderService.getAll.mockResolvedValue([
      { id: "p1", name: "Claude", type: "claude-code", isDefault: true },
    ] as never);
    chatService.start.mockResolvedValue(chatSession({ id: "n", name: null }));
    await renderChatBubble();
    await openChatPanel();
    await startNewChat();

    const state = (group: HTMLElement) =>
      within(group)
        .getAllByRole("radio")
        .find((r) => (r as HTMLInputElement).checked)!.parentElement!.textContent;
    await screen.findByRole("radiogroup", { name: "Create new work items" });
    expect(state(permissionGroup("Create new work items"))).toBe("Allow");
    expect(state(permissionGroup("Manage runs"))).toBe("Ask");
    expect(state(scopeGroup())).toBe("Own");

    fireEvent.click(within(permissionGroup("Create new work items")).getByLabelText("Off"));
    fireEvent.click(within(permissionGroup("Edit work items")).getByLabelText("Ask"));
    fireEvent.click(within(scopeGroup()).getByLabelText("All"));
    sendFirstMessage();

    await waitFor(() =>
      expect(chatService.start).toHaveBeenCalledWith(
        "p1",
        false,
        held({ createWorkItems: "off", editWorkItems: "ask", scope: "all" }),
        [],
        false,
      ),
    );
  });

  test("the new chat form shows the override off, and starting with Allow sends it with the request", async () => {
    services.aiProviderService.getAll.mockResolvedValue([
      { id: "p1", name: "Claude", type: "claude-code", isDefault: true },
    ] as never);
    chatService.start.mockResolvedValue(chatSession({ id: "n", name: null }));
    await renderChatBubble();
    await openChatPanel();
    await startNewChat();

    const override = await screen.findByRole("radiogroup", {
      name: "Override work item permissions",
    });
    expect((within(override).getByLabelText("Off") as HTMLInputElement).checked).toBe(true);
    fireEvent.click(within(override).getByLabelText("Allow"));
    sendFirstMessage();

    await waitFor(() =>
      expect(chatService.start).toHaveBeenCalledWith("p1", false, held({}), [], true),
    );
  });

  test("turning creating work items off and on in the open chat is sent and shown", async () => {
    openChatAt(controlsAll);
    chatService.updateSettings.mockImplementation((_id, change) => {
      server.sessions.a = {
        ...server.sessions.a,
        permissions: { ...server.sessions.a.permissions!, ...change.permissions },
      };
      return Promise.resolve();
    });
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");
    const input = (label: string) =>
      within(permissionGroup("Create new work items")).getByLabelText(label) as HTMLInputElement;
    expect(input("Allow").checked).toBe(true);

    fireEvent.click(input("Off"));
    expect(chatService.updateSettings).toHaveBeenCalledWith("a", {
      permissions: { createWorkItems: "off" },
    });
    await waitFor(() => expect(input("Off").checked).toBe(true));
    await waitFor(() => expect(input("Off").disabled).toBe(false));

    fireEvent.click(input("Allow"));
    expect(chatService.updateSettings).toHaveBeenCalledWith("a", {
      permissions: { createWorkItems: "allow" },
    });
    await waitFor(() => expect(input("Allow").checked).toBe(true));
  });

  test("a permission chosen while another one saves is shown at once and sent, alone, once that save has been read back", async () => {
    openChatAt(controlsAll);
    const release = deferred<void>();
    const apply: Parameters<typeof chatService.updateSettings.mockImplementation>[0] = (
      _id,
      change,
    ) => {
      server.sessions.a = {
        ...server.sessions.a,
        permissions: { ...server.sessions.a.permissions!, ...change.permissions },
      };
      return Promise.resolve();
    };
    chatService.updateSettings.mockImplementationOnce(async (id, change) => {
      await release.promise;
      return apply(id, change);
    });
    chatService.updateSettings.mockImplementation(apply);
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");
    const input = (group: string, label: string) =>
      within(permissionGroup(group)).getByLabelText(label) as HTMLInputElement;

    fireEvent.click(input("Create new work items", "Off"));
    fireEvent.click(input("Edit work items", "Ask"));

    expect(input("Edit work items", "Ask").checked).toBe(true);
    expect(chatService.updateSettings).toHaveBeenCalledTimes(1);
    release.resolve();

    await waitFor(() => expect(chatService.updateSettings).toHaveBeenCalledTimes(2));
    expect(chatService.updateSettings).toHaveBeenLastCalledWith("a", {
      permissions: { editWorkItems: "ask" },
    });
    await waitFor(() => expect(input("Edit work items", "Ask").checked).toBe(true));
    expect(input("Create new work items", "Off").checked).toBe(true);
  });

  test("an item picked while a save is on its way shows in the list at once and is sent after it", async () => {
    openChatAt(controlsSelected, { selectedItems: [] });
    vi.spyOn(workItemService, "getPage").mockResolvedValue({
      items: [workItem("WI-7", "Fix login")],
      total: 1,
    });
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");
    const release = deferred<void>();
    chatService.updateSettings.mockReturnValueOnce(release.promise);
    chatService.updateSettings.mockImplementation(() => {
      server.sessions.a = {
        ...server.sessions.a,
        selectedItems: [{ workItemId: "WI-7", title: "Fix login", status: "Ready", gone: false }],
      };
      return Promise.resolve();
    });

    fireEvent.click(within(permissionGroup("Edit work items")).getByLabelText("Ask"));
    fireEvent.change(screen.getByLabelText("Search work items to add"), {
      target: { value: "login" },
    });
    fireEvent.click(await screen.findByRole("option", { name: /Fix login/ }));

    expect(
      await within(panel()).findByRole("button", { name: "Remove WI-7 from the list" }),
    ).toBeTruthy();
    expect(chatService.updateSettings).toHaveBeenCalledTimes(1);
    release.resolve();
    await waitFor(() =>
      expect(chatService.updateSettings).toHaveBeenLastCalledWith("a", {
        addWorkItemIds: ["WI-7"],
      }),
    );
  });

  test("the message of a save that failed stays while a choice made meanwhile is being sent", async () => {
    openChatAt(controlsAll);
    const release = deferred<void>();
    chatService.updateSettings.mockReturnValueOnce(
      release.promise.then(() => {
        throw new Error("The chat refused it.");
      }),
    );
    const second = deferred<void>();
    chatService.updateSettings.mockReturnValueOnce(second.promise);
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    fireEvent.click(within(permissionGroup("Create new work items")).getByLabelText("Off"));
    fireEvent.click(within(permissionGroup("Edit work items")).getByLabelText("Ask"));
    release.resolve();

    await waitFor(() => expect(chatService.updateSettings).toHaveBeenCalledTimes(2));
    expect(await within(panel()).findByText("The chat refused it.")).toBeTruthy();
    second.resolve();
    await waitFor(() => expect(chatService.updateSettings).toHaveBeenCalledTimes(2));
    await waitFor(() => expect(permission("Edit work items", "Ask").disabled).toBe(false));
    // A save of another switch does not take the message away; only the person's dismissal, or a save of that switch.
    expect(within(panel()).getByText("The chat refused it.")).toBeTruthy();
    fireEvent.click(within(panel()).getByRole("button", { name: "Dismiss" }));
    expect(within(panel()).queryByText("The chat refused it.")).toBeNull();
  });

  test("a message of a failed save goes when that same switch is saved afterwards", async () => {
    openChatAt(controlsAll);
    chatService.updateSettings.mockRejectedValueOnce(new Error("The chat refused it."));
    chatService.updateSettings.mockResolvedValue(undefined);
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    fireEvent.click(within(permissionGroup("Create new work items")).getByLabelText("Off"));
    expect(await within(panel()).findByText("The chat refused it.")).toBeTruthy();
    await waitFor(() => expect(permission("Create new work items", "Off").disabled).toBe(false));
    fireEvent.click(within(permissionGroup("Create new work items")).getByLabelText("Ask"));

    await waitFor(() => expect(within(panel()).queryByText("The chat refused it.")).toBeNull());
  });

  test("the first choice shows at once and a second one made during the save does not flip back when the first returns", async () => {
    openChatAt(controlsAll);
    const first = deferred<void>();
    const second = deferred<void>();
    const apply = (change: { permissions?: Partial<ActorPermissions> }) => {
      server.sessions.a = {
        ...server.sessions.a,
        permissions: { ...server.sessions.a.permissions!, ...change.permissions },
      };
    };
    chatService.updateSettings.mockImplementationOnce(async (_id, change) => {
      await first.promise;
      apply(change);
    });
    chatService.updateSettings.mockImplementationOnce(async (_id, change) => {
      await second.promise;
      apply(change);
    });
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    fireEvent.click(permission("Create new work items", "Off"));
    // Shown before the save has been read back.
    expect(permission("Create new work items", "Off").checked).toBe(true);
    fireEvent.click(permission("Edit work items", "Ask"));
    first.resolve();
    await waitFor(() => expect(chatService.updateSettings).toHaveBeenCalledTimes(2));
    // The first save is read back and the second is on its way: both choices stay shown.
    await new Promise((r) => setTimeout(r, 20));
    expect(permission("Create new work items", "Off").checked).toBe(true);
    expect(permission("Edit work items", "Ask").checked).toBe(true);

    second.resolve();
    await waitFor(() => expect(permission("Edit work items", "Ask").disabled).toBe(false));
    expect(permission("Create new work items", "Off").checked).toBe(true);
    expect(permission("Edit work items", "Ask").checked).toBe(true);
  });

  test("a choice whose save failed goes back to what the chat holds", async () => {
    openChatAt(controlsAll);
    chatService.updateSettings.mockRejectedValueOnce(new Error("The chat refused it."));
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    fireEvent.click(permission("Create new work items", "Off"));

    await within(panel()).findByText("The chat refused it.");
    await waitFor(() => expect(permission("Create new work items", "Allow").checked).toBe(true));
  });

  const repositoriesChoice = (label: "Off" | "Allow") =>
    within(within(panel()).getByRole("radiogroup", { name: "Repositories" })).getByLabelText(
      label,
    ) as HTMLInputElement;

  test("a Repositories choice is sent as it is made", async () => {
    openChatAt(held());
    chatService.updateSettings.mockResolvedValue(undefined);
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    expect(repositoriesChoice("Off").checked).toBe(true);
    fireEvent.click(repositoriesChoice("Allow"));
    await waitFor(() =>
      expect(chatService.updateSettings).toHaveBeenCalledWith("a", { repositories: true }),
    );
  });

  test("each chat's waiting choice is sent after its own save, also while another chat is open, and the panel shows what the server holds", async () => {
    openChatAt(controlsAll);
    server.chats = [...server.chats, chatSummary("b", "Bravo", { permissions: controlsAll })];
    server.sessions.b = chatSession({ id: "b", name: "Bravo", permissions: controlsAll });
    const firstSave = { a: deferred<void>(), b: deferred<void>() };
    const saved = new Set<string>();
    chatService.updateSettings.mockImplementation(async (id, change) => {
      const chat = id as "a" | "b";
      if (!saved.has(chat)) {
        saved.add(chat);
        await firstSave[chat].promise;
      }
      server.sessions[chat] = {
        ...server.sessions[chat],
        permissions: { ...server.sessions[chat].permissions!, ...change.permissions },
      };
    });
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");
    fireEvent.click(permission("Create new work items", "Off"));
    fireEvent.click(permission("Manage runs", "Ask"));

    await resumeChat("Bravo");
    await waitFor(() => expect(permission("Create new work items", "Allow").checked).toBe(true));
    fireEvent.click(permission("Create new work items", "Off"));
    fireEvent.click(permission("Edit work items", "Ask"));
    firstSave.a.resolve();

    await waitFor(() =>
      expect(chatService.updateSettings).toHaveBeenCalledWith("a", {
        permissions: { manageRuns: "ask" },
      }),
    );
    firstSave.b.resolve();
    await waitFor(() =>
      expect(chatService.updateSettings).toHaveBeenCalledWith("b", {
        permissions: { editWorkItems: "ask" },
      }),
    );
    expect(chatService.updateSettings).toHaveBeenCalledWith("a", {
      permissions: { createWorkItems: "off" },
    });
    expect(chatService.updateSettings).toHaveBeenCalledTimes(4);

    await resumeChat("Alpha");
    expect(server.sessions.a.permissions).toEqual({
      ...controlsAll,
      createWorkItems: "off",
      manageRuns: "ask",
    });
    await waitFor(() => expect(permission("Manage runs", "Ask").checked).toBe(true));
    expect(permission("Create new work items", "Off").checked).toBe(true);
    expect(permission("Edit work items", "Allow").checked).toBe(true);
  });

  test("a chat opened while its save ends in the background shows what the save left, not the older answer of the open", async () => {
    openChatAt(controlsAll);
    server.chats = [...server.chats, chatSummary("b", "Bravo", { permissions: controlsAll })];
    server.sessions.b = chatSession({ id: "b", name: "Bravo", permissions: controlsAll });
    const save = deferred<void>();
    chatService.updateSettings.mockImplementationOnce(async (_id, change) => {
      await save.promise;
      server.sessions.a = {
        ...server.sessions.a,
        permissions: { ...server.sessions.a.permissions!, ...change.permissions },
      };
    });
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");
    fireEvent.click(permission("Manage runs", "Off"));
    await resumeChat("Bravo");

    const beforeSave = server.sessions.a;
    const opening = deferred<ChatSession>();
    const read = chatService.getById.getMockImplementation()!;
    let readsOfAlpha = 0;
    chatService.getById.mockImplementation((id: string) => {
      if (id !== "a") return read(id);
      return ++readsOfAlpha === 1 ? opening.promise : read(id);
    });
    // No join of its live stream either, whose own read would cover for the open.
    signalRHub.invoke.mockImplementation((method, id) =>
      method === "SubscribeToChat" && id === "a"
        ? Promise.reject(new Error("The hub is away."))
        : Promise.resolve(),
    );
    await openChatFromList("Alpha");
    save.resolve();
    // The save's own read-back, answered while the open is still on its way.
    await waitFor(() => expect(readsOfAlpha).toBe(2));
    opening.resolve(beforeSave);

    await waitFor(() => expect(permission("Manage runs", "Off").checked).toBe(true));
  });

  test("a choice waiting to be sent again stays shown when the save that carried it first fails", async () => {
    openChatAt(controlsAll);
    const firstSave = deferred<void>();
    const secondSave = deferred<void>();
    chatService.updateSettings.mockImplementationOnce(async () => {
      await firstSave.promise;
      throw new Error("The chat refused it.");
    });
    chatService.updateSettings.mockImplementationOnce(async (_id, change) => {
      await secondSave.promise;
      server.sessions.a = {
        ...server.sessions.a,
        permissions: { ...server.sessions.a.permissions!, ...change.permissions },
      };
    });
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    fireEvent.click(permission("Create new work items", "Off"));
    fireEvent.click(permission("Create new work items", "Ask"));
    fireEvent.click(permission("Create new work items", "Off"));
    firstSave.resolve();

    await within(panel()).findByText("The chat refused it.");
    await waitFor(() => expect(chatService.updateSettings).toHaveBeenCalledTimes(2));
    expect(chatService.updateSettings).toHaveBeenLastCalledWith("a", {
      permissions: { createWorkItems: "off" },
    });
    await new Promise((r) => setTimeout(r, 20));
    expect(permission("Create new work items", "Off").checked).toBe(true);

    secondSave.resolve();
    await waitFor(() => expect(permission("Create new work items", "Off").disabled).toBe(false));
    expect(permission("Create new work items", "Off").checked).toBe(true);
  });

  test("a save that fails while another chat is open shows its message, and the saved value, in its own chat", async () => {
    openChatAt(controlsAll);
    server.chats = [...server.chats, chatSummary("b", "Bravo", { permissions: controlsAll })];
    server.sessions.b = chatSession({ id: "b", name: "Bravo", permissions: controlsAll });
    const save = deferred<void>();
    chatService.updateSettings.mockReturnValueOnce(
      save.promise.then(() => {
        throw new Error("The chat refused it.");
      }),
    );
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");
    fireEvent.click(permission("Manage runs", "Off"));

    await resumeChat("Bravo");
    save.resolve();
    await waitFor(() => expect(chatService.getById).toHaveBeenLastCalledWith("a"));
    expect(within(panel()).queryByText("The chat refused it.")).toBeNull();

    await resumeChat("Alpha");
    expect(await within(panel()).findByText("The chat refused it.")).toBeTruthy();
    await waitFor(() => expect(permission("Manage runs", "Allow").checked).toBe(true));
  });

  test("a turn a followed work item started is shown as a system event, not as a message from either side", async () => {
    openChatAt(controlsAll, {
      messages: [
        chatMessage({
          id: "m1",
          role: "event",
          content: 'Work item WI-5, run r1: the run parked at the Human node "Review".',
          sequence: 0,
        }),
        chatMessage({ id: "m2", role: "assistant", content: "Looking at it.", sequence: 1 }),
      ],
    });
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    const event = within(panel()).getByRole("note");
    expect(within(event).getByText(/Work item update/)).toBeTruthy();
    expect(within(event).getByText(/parked at the Human node/)).toBeTruthy();
    expect(within(panel()).queryByText(/^You/)).toBeNull();
  });

  test("the following list shows what the chat follows and Stop ends a follow", async () => {
    openChatAt(controlsAll, {
      followedItems: [{ workItemId: "WI-5", title: "Fix login", status: "Running", gone: false }],
    });
    chatService.unfollow.mockImplementation(() => {
      server.sessions.a = { ...server.sessions.a, followedItems: [] };
      return Promise.resolve();
    });
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    expect(within(panel()).getByText("Fix login")).toBeTruthy();
    fireEvent.click(within(panel()).getByRole("button", { name: "Stop following WI-5" }));

    await waitFor(() => expect(chatService.unfollow).toHaveBeenCalledWith("a", "WI-5"));
    await waitFor(() => expect(within(panel()).getByText("Nothing followed.")).toBeTruthy());
  });

  test("the operator can make the chat follow a work item from the settings", async () => {
    openChatAt(controlsAll, { followedItems: [] });
    vi.spyOn(workItemService, "getPage").mockResolvedValue({
      items: [workItem("WI-7", "Fix login")],
      total: 1,
    });
    chatService.follow.mockImplementation(() => {
      server.sessions.a = {
        ...server.sessions.a,
        followedItems: [{ workItemId: "WI-7", title: "Fix login", status: "Ready", gone: false }],
      };
      return Promise.resolve();
    });
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    const box = within(panel()).getByLabelText("Search work items to follow");
    fireEvent.change(box, { target: { value: "login" } });
    fireEvent.click(await within(panel()).findByRole("option", { name: /WI-7/ }));

    await waitFor(() =>
      expect(within(panel()).getByRole("button", { name: "Stop following WI-7" })).toBeTruthy(),
    );
    expect(within(panel()).queryByText("Nothing followed.")).toBeNull();
  });

  const titles: Record<string, string> = { "WI-7": "Fix login", "WI-8": "Add a report" };
  const listedItem = (id: string) => ({
    workItemId: id,
    title: titles[id],
    status: "Ready",
    gone: false,
  });

  /** Searching finds the item whose id is typed. */
  function searchById() {
    vi.spyOn(workItemService, "getPage").mockImplementation(async ({ search }) => ({
      items: [workItem(search!, titles[search!])],
      total: 1,
    }));
  }

  async function pickByKeyboard(label: string, id: string) {
    const box = within(panel()).getByRole("combobox", { name: label });
    box.focus();
    fireEvent.change(box, { target: { value: id } });
    await within(panel()).findByRole("option", { name: new RegExp(id) });
    fireEvent.keyDown(box, { key: "Enter" });
    return box as HTMLInputElement;
  }

  test("two items picked while the first save is under way both end up on the list, and the box keeps the focus", async () => {
    openChatAt(controlsSelected, { selectedItems: [] });
    searchById();
    const first = deferred<void>();
    const save = (ids: string[]) => {
      server.sessions.a = {
        ...server.sessions.a,
        selectedItems: [...(server.sessions.a.selectedItems ?? []), ...ids.map(listedItem)],
      };
    };
    chatService.updateSettings.mockImplementationOnce(() =>
      first.promise.then(() => save(["WI-7"])),
    );
    chatService.updateSettings.mockImplementation(async (_, change) => {
      save(change.addWorkItemIds ?? []);
    });
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    const box = await pickByKeyboard("Search work items to add", "WI-7");
    await pickByKeyboard("Search work items to add", "WI-8");
    expect(box.value).toBe("");
    expect(box.disabled).toBe(false);
    expect(document.activeElement).toBe(box);
    expect(chatService.updateSettings).toHaveBeenCalledTimes(1);

    first.resolve();
    for (const id of ["WI-7", "WI-8"])
      await within(panel()).findByRole("button", { name: `Remove ${id} from the list` });
    await waitFor(() => expect(chatService.updateSettings).toHaveBeenCalledTimes(2));
    expect(chatService.updateSettings).toHaveBeenLastCalledWith("a", {
      addWorkItemIds: ["WI-8"],
    });
    expect(document.activeElement).toBe(box);
  });

  test("two follows picked quickly are sent one after the other, and the box keeps the focus", async () => {
    openChatAt(controlsAll, { followedItems: [] });
    searchById();
    const first = deferred<void>();
    const follow = (id: string) => {
      server.sessions.a = {
        ...server.sessions.a,
        followedItems: [...(server.sessions.a.followedItems ?? []), listedItem(id)],
      };
    };
    chatService.follow.mockImplementationOnce((_, id) => first.promise.then(() => follow(id)));
    chatService.follow.mockImplementation(async (_, id) => follow(id));
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    const box = await pickByKeyboard("Search work items to follow", "WI-7");
    await pickByKeyboard("Search work items to follow", "WI-8");
    expect(box.disabled).toBe(false);
    expect(document.activeElement).toBe(box);
    expect(chatService.follow).toHaveBeenCalledTimes(1);

    first.resolve();
    for (const id of ["WI-7", "WI-8"])
      await within(panel()).findByRole("button", { name: `Stop following ${id}` });
    expect(chatService.follow.mock.calls).toEqual([
      ["a", "WI-7"],
      ["a", "WI-8"],
    ]);
  });

  test("the message of a failed add stays when the add waiting behind it is saved, and goes with a later one", async () => {
    openChatAt(controlsSelected, { selectedItems: [] });
    searchById();
    const first = deferred<void>();
    chatService.updateSettings.mockImplementationOnce(() =>
      first.promise.then(() => {
        throw new Error("The chat refused it.");
      }),
    );
    chatService.updateSettings.mockImplementation(async (_, change) => {
      server.sessions.a = {
        ...server.sessions.a,
        selectedItems: (change.addWorkItemIds ?? []).map(listedItem),
      };
    });
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    await pickByKeyboard("Search work items to add", "WI-7");
    await pickByKeyboard("Search work items to add", "WI-8");
    first.resolve();

    await within(panel()).findByRole("button", { name: "Remove WI-8 from the list" });
    expect(within(panel()).getByRole("alert").textContent).toContain("The chat refused it.");
    expect(within(panel()).queryByRole("button", { name: "Remove WI-7 from the list" })).toBeNull();

    await pickByKeyboard("Search work items to add", "WI-7");
    await waitFor(() => expect(within(panel()).queryByRole("alert")).toBeNull());
  });

  test("a failed settings change is announced outside the folded settings", async () => {
    openChatAt(controlsAll, {
      followedItems: [{ workItemId: "WI-5", title: "Fix login", status: "Running", gone: false }],
    });
    chatService.unfollow.mockRejectedValue(new Error("The work item server is unreachable."));
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    const details = panel().querySelector<HTMLDetailsElement>("details.chat-settings")!;
    details.open = true;
    fireEvent.click(within(panel()).getByRole("button", { name: "Stop following WI-5" }));
    details.open = false;

    const alert = await within(panel()).findByRole("alert");
    expect(alert.textContent).toContain("The work item server is unreachable.");
    expect(details.contains(alert)).toBe(false);
  });

  test("a chat whose scope is its own has no following list", async () => {
    openChatAt(held());
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    expect(within(panel()).queryByText("Following")).toBeNull();
  });

  describe("the open settings lie over the transcript", () => {
    async function openSettings() {
      openChatAt(controlsSelected);
      await renderChatBubble();
      await openChatPanel();
      await resumeChat("Alpha");
      const details = panel().querySelector<HTMLDetailsElement>("details.chat-settings")!;
      details.open = true;
      return details;
    }

    test("Escape inside them folds them and returns focus to the toggle", async () => {
      const details = await openSettings();
      const toggle = details.querySelector("summary")!;
      const seen = vi.fn();
      document.addEventListener("keydown", seen);

      fireEvent.keyDown(within(panel()).getByRole("radio", { name: "Own" }), {
        key: "Escape",
      });
      document.removeEventListener("keydown", seen);

      expect(details.open).toBe(false);
      expect(document.activeElement).toBe(toggle);
      // Taken here, so it does not also close the bubble or a modal behind it.
      expect(seen).not.toHaveBeenCalled();
    });

    test("a press outside them folds them, and a press inside leaves them open", async () => {
      const details = await openSettings();

      fireEvent.pointerDown(within(panel()).getByRole("radio", { name: "Own" }));
      expect(details.open).toBe(true);

      fireEvent.pointerDown(within(panel()).getByLabelText("Chat message"));
      expect(details.open).toBe(false);
    });

    test("Escape with the settings folded is left to the rest of the page", async () => {
      const details = await openSettings();
      details.open = false;
      const seen = vi.fn();
      document.addEventListener("keydown", seen);

      fireEvent.keyDown(details.querySelector("summary")!, { key: "Escape" });
      document.removeEventListener("keydown", seen);

      expect(seen).toHaveBeenCalled();
    });
  });
});
