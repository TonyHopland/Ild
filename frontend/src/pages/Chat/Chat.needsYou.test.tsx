import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter, Route, Routes, useLocation } from "react-router";
import ChatPage from ".";
import { ChatInboxProvider } from "../../components/ChatInbox";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";
import { chatScheduleService } from "../../services/auth";
import { makeEditProposal, signalRHub } from "../../test-support";
import {
  chatServer,
  chatSession,
  chatSummary,
  stubChatServices,
} from "../../test-support.chatBubble";
import { requestOfEdit } from "../../test-support.requests";

vi.mock("../../hooks/useSignalR", async () =>
  (await import("../../test-support")).fakeSignalRModule(),
);

const services = stubChatServices();
const server = chatServer(services);

let scrolled = 0;
let original: PropertyDescriptor | undefined;

beforeEach(() => {
  scrolled = 0;
  original = Object.getOwnPropertyDescriptor(Element.prototype, "scrollIntoView");
  Element.prototype.scrollIntoView = function (this: Element) {
    if (this.matches('[data-testid="request-card"]')) scrolled += 1;
  };
  server.chats = [chatSummary("a", "Alpha", { needsYou: true }), chatSummary("b", "Beta")];
  server.sessions.a = chatSession({ id: "a", name: "Alpha" });
  server.sessions.b = chatSession({ id: "b", name: "Beta" });
  services.requestService.list.mockImplementation((filter) =>
    Promise.resolve(
      filter?.chatSessionId === "a"
        ? [requestOfEdit(makeEditProposal({ createdByChatSessionId: "a" }))]
        : [],
    ),
  );
});

afterEach(() => {
  cleanup();
  if (original) Object.defineProperty(Element.prototype, "scrollIntoView", original);
  else delete (Element.prototype as { scrollIntoView?: unknown }).scrollIntoView;
  signalRHub.reset();
  localStorage.clear();
});

let visit: { pathname: string; state: unknown };
function Visit() {
  visit = useLocation();
  return null;
}

function renderPage(path: string) {
  render(
    <MemoryRouter initialEntries={[path]}>
      <ChatInboxProvider>
        <Visit />
        <Routes>
          <Route path="/chat/schedules" element={<ChatPage view="schedules" />} />
          <Route path="/chat/:chatId" element={<ChatPage />} />
        </Routes>
      </ChatInboxProvider>
    </MemoryRouter>,
    { wrapper: WorkItemHubProvider },
  );
}

const mark = () => screen.findByRole("button", { name: /^Needs you:/ });

describe("the Needs you mark on the Chat page", () => {
  test("goes to another chat at its request, once, and again from there", async () => {
    renderPage("/chat/b");
    fireEvent.click(await mark());
    await waitFor(() => expect(scrolled).toBe(1));
    expect(visit.pathname).toBe("/chat/a");
    // Read once: a reload or a return to the chat does not scroll again.
    await waitFor(() => expect(visit.state).not.toHaveProperty("showRequest"));

    fireEvent.click(await mark());
    await waitFor(() => expect(scrolled).toBe(2));
  });

  test("goes from the schedules to the chat at its request", async () => {
    vi.spyOn(chatScheduleService, "list").mockResolvedValue({
      schedules: [],
      schedulerPaused: false,
    });
    renderPage("/chat/schedules");
    fireEvent.click(await mark());
    await waitFor(() => expect(scrolled).toBe(1));
    expect(visit.pathname).toBe("/chat/a");
  });
});
