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

const reachOf = (canvasElement: HTMLElement) =>
  within(canvasElement)
    .getAllByRole("img")
    .map((i) => i.getAttribute("data-reach"));

/** A new chat: creates work items and edits only its own. */
export const Create: Story = {
  play: async ({ canvasElement }) => {
    await expect(reachOf(canvasElement)).toEqual(["create"]);
  },
};

export const Asks: Story = {
  args: { permissions: { ...ALL_OFF, manageRuns: "ask" } },
  play: async ({ canvasElement }) => {
    await expect(reachOf(canvasElement)).toEqual(["asks"]);
  },
};

export const EditSelected: Story = {
  args: {
    permissions: { ...CHAT_PERMISSIONS, scope: "selected" as const },
  },
  play: async ({ canvasElement }) => {
    await expect(reachOf(canvasElement)).toEqual(["edit-selected"]);
  },
};

export const EditAll: Story = {
  args: { permissions: { ...CHAT_PERMISSIONS, scope: "all" as const } },
  play: async ({ canvasElement }) => {
    await expect(reachOf(canvasElement)).toEqual(["edit-all"]);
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

/** Manage runs on Allow: the grey ILD flame, between the eye and the reach icon. */
export const ManagesRuns: Story = {
  args: { permissions: { ...CHAT_PERMISSIONS, manageRuns: "allow" as const }, followedCount: 2 },
  play: async ({ canvasElement }) => {
    const icons = within(canvasElement).getAllByRole("img");
    await expect(icons.map((i) => i.getAttribute("data-runs"))).toEqual([null, "runs", null]);
  },
};

/** Manage runs on Allow and the override on: the flame in the logo's own colours. */
export const OverridesItemPermissions: Story = {
  args: {
    permissions: { ...CHAT_PERMISSIONS, manageRuns: "allow" as const },
    followedCount: 0,
    overrideWorkItemPermissions: true,
  },
  play: async ({ canvasElement }) => {
    await expect(canvasElement.querySelector("[data-runs=override]")).not.toBeNull();
  },
};

/** A chat a schedule started: the clock comes first, naming the schedule. */
export const Scheduled: Story = {
  args: { followedCount: 1, scheduleName: "Morning digest" },
  play: async ({ canvasElement }) => {
    const icons = within(canvasElement).getAllByRole("img");
    await expect(icons[0]).toHaveAccessibleName("Started by the schedule Morning digest");
    await expect(reachOf(canvasElement)).toEqual([null, null, "create"]);
  },
};

/** The eye comes first, so the permission icon stays at the end of the row. */
export const EyeThenPermission: Story = {
  args: { followedCount: 3 },
  play: async ({ canvasElement }) => {
    await expect(reachOf(canvasElement)).toEqual([null, "create"]);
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
        onShowRequest={fn()}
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
    const icons = [...meta.querySelectorAll<HTMLElement>(".chat-status-icon[role=img]")];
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

const row = (over: Partial<ChatSessionSummary>, id: string, name: string) =>
  chat({ ...over, id, name });

/** Several rows: each shows only the icons it has, with no gaps, always clock, eye, flame, then permission. */
export const SidebarRowsInOrder: Story = {
  render: () => (
    <div style={{ width: 260 }}>
      <ChatSidebar
        place="bubble"
        history={[
          row({ followedCount: 0 }, "c1", "New chat defaults"),
          row(
            { followedCount: 1, scheduleId: "s1", scheduleName: "Morning digest" },
            "c5",
            "Started by a schedule",
          ),
          row(
            {
              followedCount: 2,
              permissions: { ...CHAT_PERMISSIONS, scope: "all", manageRuns: "allow" },
            },
            "c2",
            "Edits any item",
          ),
          row(
            {
              followedCount: 1,
              permissions: { ...CHAT_PERMISSIONS, scope: "selected", manageRuns: "allow" },
              overrideWorkItemPermissions: true,
            },
            "c3",
            "Edits its list",
          ),
          row(
            {
              followedCount: 0,
              permissions: { ...ALL_OFF, manageRuns: "ask" },
              scheduleId: "s2",
              scheduleName: "Weekly report",
            },
            "c4",
            "Only asks",
          ),
        ]}
        currentChatId={null}
        full
        onOpen={fn()}
        onShowRequest={fn()}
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
    const kind = (icon: Element) =>
      icon.classList.contains("chat-status-icon--schedule")
        ? 0
        : icon.classList.contains("chat-status-icon--follow")
          ? 1
          : icon.hasAttribute("data-runs")
            ? 2
            : 3;
    const rows = [...canvasElement.querySelectorAll<HTMLElement>(".chat-status-icons")];
    await expect(rows.length).toBeGreaterThan(1);
    for (const row of rows) {
      const icons = [...row.children];
      // No empty placeholders: every child is a real icon.
      for (const icon of icons) await expect(icon.getAttribute("role")).toBe("img");
      const kinds = icons.map(kind);
      await expect(kinds).toEqual([...kinds].sort((a, b) => a - b));
      // Neighbours sit next to each other, the row's gap apart and no more.
      for (let n = 1; n < icons.length; n++) {
        const gap =
          icons[n].getBoundingClientRect().left - icons[n - 1].getBoundingClientRect().right;
        await expect(gap).toBeLessThan(6);
      }
    }
  },
};
