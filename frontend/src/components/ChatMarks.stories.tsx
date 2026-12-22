import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, spyOn, within } from "storybook/test";
import { aiProviderService, chatService } from "../services/auth";
import type { ChatSession, ChatSessionSummary } from "../types";
import ChatSidebar from "./ChatSidebar";
import ChatWorkspace from "./ChatWorkspace";
import "./ChatBubble.css";

const chat = (
  id: string,
  name: string,
  over: Partial<ChatSessionSummary> = {},
): ChatSessionSummary => ({
  id,
  name,
  createdAt: new Date(Date.now() - 3 * 3600_000).toISOString(),
  updatedAt: null,
  ...over,
});

const chats = [
  chat("working", "Working chat", { isBusy: true }),
  chat("unread", "Unread chat", { hasUnread: true }),
  chat("needs-you", "Needs you chat", { needsYou: true }),
  chat("all", "All three", { isBusy: true, hasUnread: true, needsYou: true }),
  chat("plain", "Plain chat"),
  chat("long", "A chat with a very long title that cannot possibly fit beside its three marks", {
    isBusy: true,
    hasUnread: true,
    needsYou: true,
  }),
];

const meta = {
  title: "Chat/ChatMarks",
} satisfies Meta;

export default meta;
type Story = StoryObj<typeof meta>;

/** Working, unread and needs you, each with its own mark, beside titles in a narrow list. */
export const SidebarRows: Story = {
  render: () => (
    <div style={{ width: 200, display: "flex" }}>
      <ChatSidebar
        place="bubble"
        history={chats}
        currentChatId={null}
        full
        onOpen={fn()}
        onNewChat={fn()}
        onDelete={fn()}
        onDeleteMany={fn()}
        renameChat={fn()}
        renamesInFlight={new Set()}
        onFavorite={fn()}
        favoritesInFlight={new Set()}
      />
    </div>
  ),
  play: async ({ canvasElement }) => {
    const titles = [...canvasElement.querySelectorAll<HTMLElement>(".chat-history-title")];
    await expect(titles).toHaveLength(chats.length);
    await expect(titles.map((title) => within(title).queryAllByRole("img").length)).toEqual([
      1, 1, 1, 3, 0, 3,
    ]);
    for (const title of titles) {
      const frame = title.getBoundingClientRect();
      let edge = frame.left;
      for (const part of title.children) {
        const box = part.getBoundingClientRect();
        await expect(box.width).toBeGreaterThan(0);
        await expect(box.left).toBeGreaterThanOrEqual(edge);
        await expect(box.top).toBeGreaterThanOrEqual(frame.top);
        await expect(box.bottom).toBeLessThanOrEqual(frame.bottom);
        edge = box.right;
      }
      await expect(edge).toBeLessThanOrEqual(frame.right + 0.5);
    }
    const heights = [...canvasElement.querySelectorAll(".chat-history-row")].map(
      (row) => row.getBoundingClientRect().height,
    );
    await expect(new Set(heights).size).toBe(1);
  },
};

const openChat: ChatSession = {
  id: "open",
  name: "Open chat",
  aiProviderId: "p1",
  providerType: "OpenAI",
  tools: [],
  createdAt: "2026-01-01T00:00:00Z",
  messages: [],
  activeTurnId: "turn-1",
};

const look = (dot: Element) => {
  const style = getComputedStyle(dot);
  return [
    style.width,
    style.height,
    style.borderRadius,
    style.backgroundColor,
    style.animationName,
    style.animationDuration,
    style.animationTimingFunction,
  ];
};

/** A turn running in the open chat: its inline indicator wears the same dot as a working row. */
export const Inline: Story = {
  beforeEach: () => {
    spyOn(chatService, "listHistory").mockResolvedValue([
      chat("open", "Open chat", { isBusy: true }),
      chat("working", "Working chat", { isBusy: true }),
    ]);
    spyOn(chatService, "getById").mockResolvedValue(openChat);
    spyOn(aiProviderService, "getAll").mockResolvedValue([]);
  },
  render: () => (
    <ChatWorkspace
      initialChatId="open"
      routeContext={false}
      shown
      covered={false}
      sidebarShown
      sidebarPlace="bubble"
    >
      {({ sidebar, content }) => (
        <div style={{ width: 720, height: 420, display: "flex" }}>
          {sidebar}
          <div className="chat-panel-content">{content}</div>
        </div>
      )}
    </ChatWorkspace>
  ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const status = await canvas.findByRole("status");
    await expect(status).toHaveTextContent("Thinking");
    const rows = await canvas.findAllByRole("img", { name: "Working…" });
    // The open chat's own row has none: its status is on screen beside the list.
    await expect(rows).toHaveLength(1);
    const inline = status.querySelector(".chat-working-dot")!;
    await expect(look(inline)).toEqual(look(rows[0]));
    await expect(look(inline)[3]).toBe("rgb(112, 112, 144)");
  },
};
