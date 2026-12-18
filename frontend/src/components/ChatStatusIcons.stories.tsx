import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, within } from "storybook/test";
import ChatStatusIcons from "./ChatStatusIcons";
import ChatSidebar from "./ChatSidebar";
import type { ActorPermissions, ChatSessionSummary } from "../types";
import { CHAT_PERMISSIONS } from "../utils/actorPermissions";
import "./ChatBubble.css";

const ALL_OFF: ActorPermissions = {
  ...CHAT_PERMISSIONS,
  createWorkItems: "off",
  editWorkItems: "off",
  manageRuns: "off",
};

const meta = {
  title: "Chat/ChatStatusIcons",
  component: ChatStatusIcons,
  args: { permissions: CHAT_PERMISSIONS, followedCount: 0 },
} satisfies Meta<typeof ChatStatusIcons>;

export default meta;
type Story = StoryObj<typeof meta>;

export const HighestAllow: Story = {
  play: async ({ canvasElement }) => {
    const icons = within(canvasElement).getAllByRole("img");
    await expect(icons).toHaveLength(1);
    await expect(icons[0]).toHaveAttribute("data-highest", "allow");
  },
};

export const HighestAsk: Story = {
  args: { permissions: { ...ALL_OFF, manageRuns: "ask" } },
  play: async ({ canvasElement }) => {
    const icons = within(canvasElement).getAllByRole("img");
    await expect(icons).toHaveLength(1);
    await expect(icons[0]).toHaveAttribute("data-highest", "ask");
  },
};

export const AllOff: Story = {
  args: { permissions: ALL_OFF },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).queryAllByRole("img")).toHaveLength(0);
  },
};

export const Following: Story = {
  args: { permissions: ALL_OFF, followedCount: 3 },
  play: async ({ canvasElement }) => {
    await expect(
      within(canvasElement).getByRole("img", { name: "Following 3 work items" }),
    ).toBeInTheDocument();
  },
};

export const PencilAndEye: Story = {
  args: { followedCount: 3 },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getAllByRole("img")).toHaveLength(2);
  },
};

const chat = (over: Partial<ChatSessionSummary>): ChatSessionSummary => ({
  id: "c1",
  name: "A chat with a very long title that cannot possibly fit in a narrow panel next to its date",
  createdAt: new Date(Date.now() - 3 * 3600_000).toISOString(),
  updatedAt: new Date(Date.now() - 2 * 3600_000).toISOString(),
  permissions: CHAT_PERMISSIONS,
  followedCount: 12,
  ...over,
});

/** A sidebar row in a narrow panel: the date and both icons stay on one line and nothing overflows. */
export const SidebarRowNarrow: Story = {
  render: () => (
    <div style={{ width: 200 }}>
      <ChatSidebar
        place="bubble"
        history={[chat({})]}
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
    const meta = canvasElement.querySelector<HTMLElement>(".chat-history-meta")!;
    const date = meta.querySelector<HTMLElement>(".chat-history-date")!;
    const icons = [...meta.querySelectorAll<HTMLElement>(".chat-status-icon")];
    await expect(icons).toHaveLength(2);
    for (const icon of icons) {
      // One line: the icon's middle is within the date's own line, not on a line below it.
      const iconBox = icon.getBoundingClientRect();
      const dateBox = date.getBoundingClientRect();
      const middle = iconBox.top + iconBox.height / 2;
      await expect(middle).toBeGreaterThan(dateBox.top);
      await expect(middle).toBeLessThan(dateBox.bottom);
      await expect(icon.getBoundingClientRect().right).toBeLessThanOrEqual(
        meta.getBoundingClientRect().right + 0.5,
      );
    }
    const row = canvasElement.querySelector<HTMLElement>(".chat-history-open")!;
    await expect(row.scrollWidth).toBeLessThanOrEqual(row.clientWidth);
  },
};
