import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, fireEvent, waitFor, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router";
import type { ActorPermissions, User } from "../../types";
import { CHAT_PERMISSIONS } from "../../utils/actorPermissions";
import { deferred, openChatFromList, settle, signalRHub } from "../../test-support";
import {
  chatServer,
  chatSession,
  chatSummary,
  stubChatServices,
} from "../../test-support.chatBubble";
import { AppProviders } from "../../AppProviders";
import { AuthContext } from "../../hooks/useAuth";
import ChatPage from ".";

vi.mock("../../hooks/useSignalR", async () =>
  (await import("../../test-support")).fakeSignalRModule(),
);
vi.mock("../../utils/openLoopDocument", () => ({ getOpenLoopDocument: vi.fn() }));
vi.mock("../../services/chatSessionStore", () => ({ setCurrentChatSessionId: vi.fn() }));

const services = stubChatServices();
const { chatService } = services;
const server = chatServer(services);

afterEach(() => {
  signalRHub.reset();
  vi.clearAllMocks();
  localStorage.clear();
});

const user: User = { id: "1", username: "test", createdAt: "" };
const controlsAll: ActorPermissions = { ...CHAT_PERMISSIONS, manageRuns: "allow", scope: "all" };

function seedTwoChats() {
  server.chats = [
    chatSummary("a", "Alpha", { permissions: controlsAll }),
    chatSummary("b", "Bravo", { permissions: controlsAll }),
  ];
  server.sessions.a = chatSession({ id: "a", name: "Alpha", permissions: controlsAll });
  server.sessions.b = chatSession({ id: "b", name: "Bravo", permissions: controlsAll });
}

function renderChatPage(chatId: string) {
  const auth = {
    user,
    token: "test-token",
    isAuthenticated: true,
    isLoading: false,
    login: vi.fn(),
    logout: vi.fn(),
  };
  return render(
    <MemoryRouter initialEntries={[`/chat/${chatId}`]}>
      <AuthContext.Provider value={auth}>
        <AppProviders>
          <Routes>
            <Route path="/chat" element={<ChatPage />} />
            <Route path="/chat/:chatId" element={<ChatPage />} />
          </Routes>
        </AppProviders>
      </AuthContext.Provider>
    </MemoryRouter>,
  );
}

async function showChat(name: string) {
  await openChatFromList(name);
  await screen.findByRole("heading", { name });
  await screen.findByLabelText("Chat message");
}

const permission = (group: string, label: string) =>
  within(screen.getByRole("radiogroup", { name: group })).getByLabelText(label) as HTMLInputElement;

function applyToServer(id: string, permissions: Partial<ActorPermissions> = {}) {
  server.sessions[id] = {
    ...server.sessions[id],
    permissions: { ...server.sessions[id].permissions!, ...permissions },
  };
}

describe("a chat's settings saved on the Chat tab, across a switch of chat", () => {
  test("a save that fails while another chat is shown is reported when its chat is shown again", async () => {
    seedTwoChats();
    const save = deferred<void>();
    chatService.updateSettings.mockReturnValueOnce(save.promise);
    renderChatPage("a");
    await screen.findByRole("heading", { name: "Alpha" });
    await screen.findByLabelText("Chat message");

    fireEvent.click(permission("Create new work items", "Off"));
    await showChat("Bravo");
    save.reject(new Error("The chat refused it."));
    await settle(3);
    expect(screen.queryByText("The chat refused it.")).toBeNull();

    await showChat("Alpha");
    expect(await screen.findByText("The chat refused it.")).toBeTruthy();
    await waitFor(() => expect(permission("Create new work items", "Allow").checked).toBe(true));

    fireEvent.click(screen.getByRole("button", { name: "Dismiss" }));
    expect(screen.queryByText("The chat refused it.")).toBeNull();
  });

  test("a choice made after coming back to a chat whose save still runs waits behind it, and the newest choice is what is saved", async () => {
    seedTwoChats();
    const first = deferred<void>();
    chatService.updateSettings.mockImplementationOnce(async (id, change) => {
      await first.promise;
      applyToServer(id, change.permissions);
    });
    chatService.updateSettings.mockImplementation((id, change) => {
      applyToServer(id, change.permissions);
      return Promise.resolve();
    });
    renderChatPage("a");
    await screen.findByRole("heading", { name: "Alpha" });
    await screen.findByLabelText("Chat message");

    fireEvent.click(permission("Create new work items", "Off"));
    fireEvent.click(permission("Edit work items", "Ask"));
    await showChat("Bravo");
    await showChat("Alpha");

    expect(permission("Create new work items", "Off").checked).toBe(true);
    expect(permission("Edit work items", "Ask").checked).toBe(true);
    fireEvent.click(permission("Edit work items", "Off"));
    await settle(3);
    expect(chatService.updateSettings).toHaveBeenCalledTimes(1);
    expect(permission("Edit work items", "Off").checked).toBe(true);

    first.resolve();
    await waitFor(() => expect(chatService.updateSettings).toHaveBeenCalledTimes(2));
    expect(chatService.updateSettings).toHaveBeenLastCalledWith("a", {
      permissions: { editWorkItems: "off" },
    });
    await waitFor(() => expect(permission("Edit work items", "Off").disabled).toBe(false));
    await settle(3);
    expect(chatService.updateSettings).toHaveBeenCalledTimes(2);
    expect(server.sessions.a.permissions).toMatchObject({
      createWorkItems: "off",
      editWorkItems: "off",
    });
    expect(permission("Create new work items", "Off").checked).toBe(true);
    expect(permission("Edit work items", "Off").checked).toBe(true);
  });
});
