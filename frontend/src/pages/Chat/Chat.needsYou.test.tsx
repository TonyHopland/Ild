import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter, Route, Routes, useLocation } from "react-router";
import ChatPage from ".";
import { ChatInboxProvider } from "../../components/ChatInbox";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";
import { chatScheduleService } from "../../services/auth";
import {
  deferred,
  makeEditProposal,
  makeGlobalVariableProposal,
  signalRHub,
} from "../../test-support";
import {
  chatServer,
  chatSession,
  chatSummary,
  stubChatServices,
} from "../../test-support.chatBubble";
import { requestOfEdit, requestOfGlobalVariable } from "../../test-support.requests";
import { MOBILE_QUERY } from "../../hooks/useIsMobile";
import type { AiRequest } from "../../types";

vi.mock("../../hooks/useSignalR", async () =>
  (await import("../../test-support")).fakeSignalRModule(),
);

const services = stubChatServices();
const server = chatServer(services);

let scrolled = 0;
/** The text of each card scrolled to, in turn. */
let cards: string[] = [];
let original: PropertyDescriptor | undefined;

beforeEach(() => {
  scrolled = 0;
  cards = [];
  original = Object.getOwnPropertyDescriptor(Element.prototype, "scrollIntoView");
  Element.prototype.scrollIntoView = function (this: Element) {
    if (!this.matches('[data-testid="request-card"]')) return;
    scrolled += 1;
    cards.push(this.textContent ?? "");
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
  vi.unstubAllGlobals();
});

function onAPhone() {
  vi.stubGlobal("matchMedia", (query: string) => ({
    matches: query === MOBILE_QUERY,
    media: query,
    addEventListener: () => {},
    removeEventListener: () => {},
  }));
}

const listIsUp = () => document.querySelector(".chat-page--list") !== null;

let visit: { pathname: string; state: unknown };
function Visit() {
  visit = useLocation();
  return null;
}

function renderPage(path: string | { pathname: string; state: unknown }) {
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

  test("a link's own card is scrolled to again on each click of the mark", async () => {
    services.requestService.list.mockResolvedValue([
      requestOfGlobalVariable(
        makeGlobalVariableProposal({
          id: "gp-1",
          createdByLoopRunId: null,
          createdByChatSessionId: "a",
          source: { kind: "chat", workItemId: null, chatSessionId: "a", linkable: true },
        }),
      ),
    ]);
    renderPage("/chat/a?globalRequest=gp-1");
    await waitFor(() => expect(scrolled).toBe(1));
    fireEvent.click(await mark());
    await waitFor(() => expect(scrolled).toBe(2));
    fireEvent.click(await mark());
    await waitFor(() => expect(scrolled).toBe(3));
  });

  test("on a phone, retrying a chat that failed to open leaves the list for it", async () => {
    onAPhone();
    services.chatService.getById.mockRejectedValueOnce(new Error("offline"));
    renderPage({ pathname: "/chat/a", state: { fromTab: true } });
    await screen.findByText("offline");
    expect(listIsUp()).toBe(true);

    fireEvent.click(await mark());
    expect(listIsUp()).toBe(false);
    await waitFor(() => expect(scrolled).toBe(1));
  });

  test("on a phone, nothing is revealed while the list is in front of the chat", async () => {
    onAPhone();
    const held = deferred<AiRequest[]>();
    services.requestService.list.mockReturnValue(held.promise);
    renderPage({ pathname: "/chat/a", state: { fromTab: true } });
    fireEvent.click(await mark());
    fireEvent.click(await screen.findByRole("button", { name: "Chats" }));
    const titled = (title: string, minute: number) =>
      requestOfEdit(
        makeEditProposal({
          id: title,
          proposed: { title },
          createdByChatSessionId: "a",
          createdAt: `2026-01-01T10:0${minute}:00Z`,
        }),
      );
    await act(async () => held.resolve([titled("Older change", 1), titled("Newer change", 2)]));
    await screen.findByText("Newer change");
    expect(scrolled).toBe(0);

    // The unseen reveal did not count: the next click still starts at the oldest.
    fireEvent.click(await mark());
    await waitFor(() => expect(scrolled).toBe(1));
    expect(cards[0]).toContain("Older change");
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
