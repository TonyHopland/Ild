import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { screen, fireEvent, waitFor, within } from "@testing-library/react";
import { workItemService } from "../services/auth";
import { WorkItemStatus, type ChatControlLevel, type ChatSession, type WorkItem } from "../types";
import { chatPermissionsFor } from "../utils/actorPermissions";
import { deferred, emitHubEvent, openChatList, signalRHub } from "../test-support";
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

function openChatAt(level: ChatControlLevel, extra: Partial<ChatSession> = {}) {
  server.chats = [chatSummary("a", "Alpha", { permissions: chatPermissionsFor(level, true) })];
  server.sessions.a = chatSession({
    id: "a",
    name: "Alpha",
    permissions: chatPermissionsFor(level, true),
    ...extra,
  });
}

describe("chat control level", () => {
  test("a chat at level 2 or 3 shows its level in the header and in the list, and a chat at level 1 none", async () => {
    server.chats = [
      chatSummary("a", "Alpha", { permissions: chatPermissionsFor("OwnAndSelected", true) }),
      chatSummary("b", "Beta", { permissions: chatPermissionsFor("All", true) }),
      chatSummary("c", "Gamma", { permissions: chatPermissionsFor("CreateAndPropose", true) }),
      chatSummary("d", "Delta"),
    ];
    server.sessions.a = chatSession({
      id: "a",
      name: "Alpha",
      permissions: chatPermissionsFor("OwnAndSelected", true),
    });
    await renderChatBubble();
    await openChatPanel();
    await openChatList();

    const badges = (name: string) =>
      within(screen.getByText(name).closest("li")!).queryAllByText(/^Control:/);
    expect(badges("Alpha").map((b) => b.textContent)).toEqual(["Control: Limited"]);
    expect(badges("Beta").map((b) => b.textContent)).toEqual(["Control: All"]);
    expect(badges("Gamma")).toHaveLength(0);
    expect(badges("Delta")).toHaveLength(0);
    // On the date line, not beside the name, so a long title is not squeezed by it.
    const [badge] = badges("Alpha");
    expect(badge.closest(".chat-history-title")).toBeNull();
    expect(badge.parentElement!.querySelector(".chat-history-date")).not.toBeNull();
    expect(badge.getAttribute("title")).toBe(
      "Full control of the work items this chat created and the ones on its list",
    );

    await resumeChat("Alpha");
    expect(within(header()).getByText("Control: Limited")).toBeTruthy();
  });

  test("the badge follows a change made in another tab, announced by the settings hint", async () => {
    openChatAt("CreateAndPropose");
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");
    expect(within(header()).queryByText("Control: All")).toBeNull();

    server.update("a", { permissions: chatPermissionsFor("All", true) });
    server.sessions.a = { ...server.sessions.a, permissions: chatPermissionsFor("All", true) };
    emitHubEvent("ChatSettingsChanged", { chatSessionId: "a" });
    await waitFor(() => expect(within(header()).getByText("Control: All")).toBeTruthy());

    server.update("a", { permissions: chatPermissionsFor("CreateAndPropose", true) });
    server.sessions.a = {
      ...server.sessions.a,
      permissions: chatPermissionsFor("CreateAndPropose", true),
    };
    emitHubEvent("ChatSettingsChanged", { chatSessionId: "a" });
    await waitFor(() => expect(within(header()).queryByText("Control: All")).toBeNull());
  });

  test("a chat is started at the chosen level with the picked work items", async () => {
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

    fireEvent.click(await screen.findByLabelText(/Full control: own and selected/));
    fireEvent.change(screen.getByLabelText("Search work items to add"), {
      target: { value: "login" },
    });
    fireEvent.click(await screen.findByRole("button", { name: /WI-7/ }));
    fireEvent.click(screen.getByRole("button", { name: "Start chat" }));

    await waitFor(() =>
      expect(chatService.start).toHaveBeenCalledWith(
        "p1",
        ["ild"],
        chatPermissionsFor("OwnAndSelected", true),
        ["WI-7"],
      ),
    );
  });

  test("the picker searches by id or title one page at a time, and picking adds the item to the list", async () => {
    openChatAt("OwnAndSelected", { controlledItems: [] });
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
        controlledItems: [{ workItemId: "WI-7", title: "Fix login", status: "Ready", gone: false }],
      };
      return Promise.resolve();
    });
    const box = screen.getByLabelText("Search work items to add");

    fireEvent.change(box, { target: { value: "login" } });
    expect(screen.queryByText("No matching work items.")).toBeNull();
    await screen.findByRole("button", { name: /Fix login/ });
    expect(getPage).toHaveBeenLastCalledWith({ statuses: [], search: "login", skip: 0, take: 20 });
    fireEvent.change(box, { target: { value: "WI-7" } });
    fireEvent.click(await screen.findByRole("button", { name: /Fix login/ }));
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
    openChatAt("OwnAndSelected", {
      controlledItems: [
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

  test("a change of level or tools is sent from the open chat, and each change shows as a line in the transcript", async () => {
    openChatAt("CreateAndPropose");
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
        tools: change.tools ?? session.tools,
        settingChanges: [
          ...(session.settingChanges ?? []),
          ...(change.permissions
            ? [line("Control level", "Create and propose", "All")]
            : [line("Tools", "ild", "ild, read")]),
        ],
      };
      return Promise.resolve();
    });
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    expect(within(panel()).queryByText(/Control level:/)).toBeNull();
    fireEvent.click(within(panel()).getByLabelText(/Full control: all/));
    await within(panel()).findByText(/Control level: Create and propose → All/);
    expect(chatService.updateSettings).toHaveBeenCalledWith("a", {
      permissions: chatPermissionsFor("All", true),
    });

    await waitFor(() =>
      expect((within(panel()).getByLabelText("Read") as HTMLInputElement).disabled).toBe(false),
    );
    fireEvent.click(within(panel()).getByLabelText("Read"));
    await within(panel()).findByText(/Tools: ild → ild, read/);
    expect(chatService.updateSettings).toHaveBeenCalledWith("a", { tools: ["ild", "read"] });
  });

  test("creating work items is on by default on the start form and can be turned off before starting", async () => {
    services.aiProviderService.getAll.mockResolvedValue([
      { id: "p1", name: "Claude", type: "claude-code", isDefault: true },
    ] as never);
    chatService.start.mockResolvedValue(chatSession({ id: "n", name: null }));
    await renderChatBubble();
    await openChatPanel();
    await startNewChat();

    const allow = (await screen.findByLabelText(/Allow creating work items/)) as HTMLInputElement;
    expect(allow.checked).toBe(true);
    fireEvent.click(screen.getByLabelText(/Full control: all/));
    fireEvent.click(allow);
    expect(allow.checked).toBe(false);
    fireEvent.click(screen.getByRole("button", { name: "Start chat" }));

    await waitFor(() =>
      expect(chatService.start).toHaveBeenCalledWith(
        "p1",
        ["ild"],
        chatPermissionsFor("All", false),
        [],
      ),
    );
  });

  test("turning creating work items off and on in the open chat is sent and shown", async () => {
    openChatAt("All");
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
    const allow = () =>
      within(panel()).getByLabelText(/Allow creating work items/) as HTMLInputElement;
    expect(allow().checked).toBe(true);

    fireEvent.click(allow());
    expect(chatService.updateSettings).toHaveBeenCalledWith("a", {
      permissions: { createWorkItems: "off" },
    });
    await waitFor(() => expect(allow().checked).toBe(false));
    await waitFor(() => expect(allow().disabled).toBe(false));

    fireEvent.click(allow());
    expect(chatService.updateSettings).toHaveBeenCalledWith("a", {
      permissions: { createWorkItems: "allow" },
    });
    await waitFor(() => expect(allow().checked).toBe(true));
  });

  test("the settings are off while a change is on its way, so two quick tool changes cannot overwrite each other", async () => {
    openChatAt("CreateAndPropose");
    const release = deferred<void>();
    chatService.updateSettings.mockReturnValue(release.promise);
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    fireEvent.click(within(panel()).getByLabelText("Read"));
    await waitFor(() =>
      expect((within(panel()).getByLabelText("Write") as HTMLInputElement).disabled).toBe(true),
    );
    release.resolve();
    await waitFor(() =>
      expect((within(panel()).getByLabelText("Write") as HTMLInputElement).disabled).toBe(false),
    );
  });

  test("a change still on its way locks only its own chat's settings, until it has been read back", async () => {
    openChatAt("CreateAndPropose");
    server.chats = [...server.chats, chatSummary("b", "Bravo")];
    server.sessions.b = chatSession({ id: "b", name: "Bravo" });
    const release = deferred<void>();
    chatService.updateSettings.mockReturnValue(release.promise);
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    fireEvent.click(within(panel()).getByLabelText("Read"));
    await waitFor(() =>
      expect((within(panel()).getByLabelText("Write") as HTMLInputElement).disabled).toBe(true),
    );
    await resumeChat("Bravo");
    expect((within(panel()).getByLabelText("Write") as HTMLInputElement).disabled).toBe(false);

    const bravoRelease = deferred<void>();
    chatService.updateSettings.mockReturnValue(bravoRelease.promise);
    fireEvent.click(within(panel()).getByLabelText("Read"));
    await waitFor(() =>
      expect((within(panel()).getByLabelText("Write") as HTMLInputElement).disabled).toBe(true),
    );
    await resumeChat("Alpha");
    expect((within(panel()).getByLabelText("Write") as HTMLInputElement).disabled).toBe(true);

    release.resolve();
    await waitFor(() =>
      expect((within(panel()).getByLabelText("Write") as HTMLInputElement).disabled).toBe(false),
    );
    bravoRelease.resolve();
  });

  test("a turn a followed work item started is shown as a system event, not as a message from either side", async () => {
    openChatAt("All", {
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
    openChatAt("All", {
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
    openChatAt("All", { followedItems: [] });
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
    fireEvent.click(await within(panel()).findByRole("button", { name: /WI-7/ }));

    await waitFor(() =>
      expect(within(panel()).getByRole("button", { name: "Stop following WI-7" })).toBeTruthy(),
    );
    expect(within(panel()).queryByText("Nothing followed.")).toBeNull();
  });

  test("a failed settings change is announced outside the folded settings", async () => {
    openChatAt("All", {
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
    expect(alert.textContent).toBe("The work item server is unreachable.");
    expect(details.contains(alert)).toBe(false);
  });

  test("a chat at level 1 has no following list", async () => {
    openChatAt("CreateAndPropose");
    await renderChatBubble();
    await openChatPanel();
    await resumeChat("Alpha");

    expect(within(panel()).queryByText("Following")).toBeNull();
  });

  describe("the open settings lie over the transcript", () => {
    async function openSettings() {
      openChatAt("OwnAndSelected");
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

      fireEvent.keyDown(within(panel()).getByRole("radio", { name: /Create and propose/ }), {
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

      fireEvent.pointerDown(within(panel()).getByRole("radio", { name: /Create and propose/ }));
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
