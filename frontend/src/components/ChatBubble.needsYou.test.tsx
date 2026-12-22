import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { PANEL_SIZE_KEY } from "./chatPlacement";
import { deferred, makeEditProposal, requestCardAround, signalRHub } from "../test-support";
import {
  chatMessage,
  chatServer,
  chatSession,
  chatSummary,
  openChatPanel,
  renderChatBubble,
  stubChatServices,
} from "../test-support.chatBubble";
import { requestOfEdit } from "../test-support.requests";
import type { AiRequest, ChatSession } from "../types";
import { setPreference } from "../utils/userPreferences";

vi.mock("../hooks/useSignalR", async () => (await import("../test-support")).fakeSignalRModule());

const services = stubChatServices();
const server = chatServer(services);

function request(title: string, minute: number, status: "Pending" | "Approved" = "Pending") {
  return requestOfEdit(
    makeEditProposal({
      id: title,
      status,
      proposed: { title },
      createdByChatSessionId: "a",
      chatReplySequence: 1,
      createdAt: `2026-01-01T10:0${minute}:00Z`,
    }),
  );
}

/** The titles of the cards scrolled to, in turn. */
let scrolled: string[] = [];
let original: PropertyDescriptor | undefined;

beforeEach(() => {
  scrolled = [];
  original = Object.getOwnPropertyDescriptor(Element.prototype, "scrollIntoView");
  Element.prototype.scrollIntoView = function (this: Element) {
    const title = this.textContent?.match(/(Oldest|Middle|Newest|Decided) change/)?.[0];
    if (this.matches('[data-testid="request-card"]') && title) scrolled.push(title);
  };
  server.chats = [chatSummary("a", "Alpha", { needsYou: true }), chatSummary("b", "Beta")];
  server.sessions.a = chatSession({
    id: "a",
    name: "Alpha",
    messages: [chatMessage({ id: "a1", sequence: 1, content: "A reply in Alpha." })],
  });
  server.sessions.b = chatSession({ id: "b", name: "Beta" });
  serve([
    request("Newest change", 3),
    request("Middle change", 2),
    request("Oldest change", 1),
    request("Decided change", 0, "Approved"),
  ]);
});

afterEach(() => {
  if (original) Object.defineProperty(Element.prototype, "scrollIntoView", original);
  else delete (Element.prototype as { scrollIntoView?: unknown }).scrollIntoView;
  signalRHub.reset();
  localStorage.clear();
});

function serve(requests: AiRequest[]) {
  services.requestService.list.mockImplementation((filter) =>
    Promise.resolve(filter?.chatSessionId === "a" ? requests : []),
  );
}

const list = () => screen.getByRole("complementary", { name: "Chats" });
const row = (name: string) => within(list()).getByText(name).closest("li") as HTMLElement;
const mark = () =>
  within(row("Alpha")).getByRole("button", {
    name: "Needs you: show the request waiting for your decision",
  });
const cardOf = (title: string) => requestCardAround(screen.getByText(title));

/** The panel, wide enough for the list beside the chat unless `narrow`. */
async function openPanel({ narrow = false } = {}) {
  if (!narrow) setPreference(PANEL_SIZE_KEY, JSON.stringify({ width: 800, height: 600 }));
  await renderChatBubble();
  await openChatPanel();
  if (narrow) fireEvent.click(screen.getByRole("button", { name: "Chat list" }));
  await waitFor(() => expect(within(list()).getByText("Alpha")).toBeTruthy());
}

async function openFromRow(name: string) {
  fireEvent.click(within(list()).getByText(name));
  await screen.findByLabelText("Chat message");
}

function scrollTranscript() {
  const view = document.querySelector(".chat-panel-body")!;
  Object.defineProperties(view, {
    scrollHeight: { configurable: true, value: 1000 },
    clientHeight: { configurable: true, value: 300 },
    scrollTop: { configurable: true, writable: true, value: 100 },
  });
  fireEvent.scroll(view);
}

function sendAMessage() {
  const box = screen.getByLabelText("Chat message");
  fireEvent.change(box, { target: { value: "Never mind" } });
  fireEvent.submit(box.closest("form")!);
}

const READER_ACTIONS = [
  ["scrolls", scrollTranscript],
  ["sends a message", sendAMessage],
] as const;

describe("the chat list's Needs you mark", () => {
  test("opens the chat at its oldest pending request, then each next one, and starts over", async () => {
    await openPanel();

    fireEvent.click(mark());
    await waitFor(() => expect(scrolled).toEqual(["Oldest change"]));
    expect(cardOf("Oldest change").hasAttribute("data-revealed")).toBe(true);

    for (const count of [2, 3, 4]) {
      fireEvent.click(mark());
      await waitFor(() => expect(scrolled).toHaveLength(count));
    }
    expect(scrolled).toEqual(["Oldest change", "Middle change", "Newest change", "Oldest change"]);
  });

  test("works on the chat already open, and scrolls again on each click", async () => {
    serve([request("Oldest change", 1)]);
    await openPanel();
    await openFromRow("Alpha");
    await screen.findByText("Oldest change");
    expect(scrolled).toEqual([]);

    const reads = services.chatService.getById.mock.calls.length;

    fireEvent.click(mark());
    await waitFor(() => expect(scrolled).toEqual(["Oldest change"]));
    fireEvent.click(mark());
    await waitFor(() => expect(scrolled).toEqual(["Oldest change", "Oldest change"]));
    expect(services.chatService.getById).toHaveBeenCalledTimes(reads);
  });

  test("a click on the rest of the row only opens the chat", async () => {
    await openPanel();
    await openFromRow("Alpha");
    await screen.findByText("Oldest change");
    expect(scrolled).toEqual([]);
    expect(cardOf("Oldest change").hasAttribute("data-revealed")).toBe(false);
  });

  test("the highlight goes away", async () => {
    await openPanel();
    await openFromRow("Alpha");
    await screen.findByText("Oldest change");
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      fireEvent.click(mark());
      await waitFor(() => expect(cardOf("Oldest change").dataset.revealed).toBe(""));
      act(() => {
        vi.advanceTimersByTime(2000);
      });
      expect(cardOf("Oldest change").dataset.revealed).toBeUndefined();
    } finally {
      vi.useRealTimers();
    }
  });

  test("opens the chat as usual when the request has been decided", async () => {
    serve([request("Decided change", 0, "Approved")]);
    await openPanel();
    fireEvent.click(mark());
    await screen.findByText("Decided change");
    expect(screen.getByText("A reply in Alpha.")).toBeTruthy();

    // The click is answered, so a request made later is not jumped to.
    serve([request("Decided change", 0, "Approved"), request("Newest change", 3)]);
    await signalRHub.emit("RequestCreated", { requestId: "r", kind: "workItemEdit" });
    await screen.findByText("Newest change");
    expect(scrolled).toEqual([]);
  });

  test.each(READER_ACTIONS)(
    "a click the requests never answered is dropped once the reader %s",
    async (_, readerActs) => {
      const logged = vi.spyOn(console, "error").mockImplementation(() => {});
      services.requestService.list.mockRejectedValue(new Error("offline"));
      await openPanel();
      fireEvent.click(mark());
      await screen.findByText("A reply in Alpha.");
      await waitFor(() => expect(logged).toHaveBeenCalled());

      readerActs();
      serve([request("Oldest change", 1)]);
      await signalRHub.emit("RequestCreated", { requestId: "r", kind: "workItemEdit" });
      await screen.findByText("Oldest change");
      expect(scrolled).toEqual([]);
      logged.mockRestore();
    },
  );

  test("a narrow panel folds its list and shows the card, once", async () => {
    await openPanel({ narrow: true });
    fireEvent.click(mark());
    await waitFor(() => expect(scrolled).toEqual(["Oldest change"]));
    expect(screen.queryByRole("complementary", { name: "Chats" })).toBeNull();

    // Behind the list the transcript is unmounted; coming back must not reveal again.
    const toggle = screen.getByRole("button", { name: "Chat list" });
    fireEvent.click(toggle);
    fireEvent.click(toggle);
    await screen.findByText("Oldest change");
    expect(scrolled).toEqual(["Oldest change"]);

    fireEvent.click(toggle);
    fireEvent.click(mark());
    await waitFor(() => expect(scrolled).toEqual(["Oldest change", "Middle change"]));
  });

  test("a click on the row calls off a reveal still waiting for the requests", async () => {
    const held = deferred<AiRequest[]>();
    services.requestService.list.mockReturnValue(held.promise);
    await openPanel();
    fireEvent.click(mark());
    await screen.findByText("A reply in Alpha.");
    fireEvent.click(within(list()).getByText("Alpha"));
    held.resolve([request("Oldest change", 1)]);
    await screen.findByText("Oldest change");
    expect(scrolled).toEqual([]);
  });

  test.each(READER_ACTIONS)(
    "a click on another chat's mark survives the reader who %s in the open one",
    async (_, readerActs) => {
      const beta = deferred<ChatSession>();
      services.chatService.getById.mockImplementation((id) =>
        id === "b" ? beta.promise : Promise.resolve(server.sessions[id]),
      );
      server.chats = [chatSummary("a", "Alpha"), chatSummary("b", "Beta", { needsYou: true })];
      services.requestService.list.mockImplementation((filter) =>
        Promise.resolve(filter?.chatSessionId === "b" ? [request("Oldest change", 1)] : []),
      );
      await openPanel();
      await openFromRow("Alpha");
      await screen.findByText("A reply in Alpha.");

      fireEvent.click(within(row("Beta")).getByRole("button", { name: /^Needs you:/ }));
      readerActs();
      await act(async () => beta.resolve(server.sessions.b));

      await waitFor(() => expect(scrolled).toEqual(["Oldest change"]));
    },
  );

  test("is not a button while chats are being selected", async () => {
    await openPanel();
    fireEvent.click(within(list()).getByRole("button", { name: "Select" }));
    expect(within(row("Alpha")).queryByRole("button", { name: /^Needs you:/ })).toBeNull();
    expect(within(row("Alpha")).getByRole("img", { name: /^Needs you:/ })).toBeTruthy();
  });
});
