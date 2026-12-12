import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, spyOn, userEvent, waitFor, within } from "storybook/test";
import ChatSettings, { DEFAULT_TOOLS } from "./ChatSettings";
import { workItemService } from "../services/auth";
import type { ChatControlledItem, WorkItem } from "../types";
import { WorkItemStatus } from "../types";
import "./ChatBubble.css";

const listed = (count: number, prefix: string): ChatControlledItem[] =>
  Array.from({ length: count }, (_, i) => ({
    workItemId: `${prefix}-${i + 1}`,
    title: `${prefix} work item ${i + 1} with a title long enough to wrap in a narrow panel`,
    status: "InProgress",
    gone: i % 9 === 8,
  }));

const matches = (count: number): WorkItem[] =>
  Array.from(
    { length: count },
    (_, i) =>
      ({
        id: `wi-${i + 100}`,
        title: `Matching work item ${i + 1}`,
        status: WorkItemStatus.Backlog,
      }) as WorkItem,
  );

const meta = {
  title: "Chat/ChatSettings",
  component: ChatSettings,
  decorators: [(Story) => <div style={{ width: 420 }}>{Story()}</div>],
  args: {
    tools: DEFAULT_TOOLS(),
    level: "OwnAndSelected",
    allowCreate: true,
    items: [],
    midChat: true,
    followed: [],
    onToggleTool: fn(),
    onLevel: fn(),
    onAllowCreate: fn(),
    onAdd: fn(),
    onRemove: fn(),
    onFollow: fn(),
    onStopFollowing: fn(),
  },
  // The picker searches work items through the service; this stands in for the server.
  beforeEach: () => {
    spyOn(workItemService, "getPage").mockResolvedValue({ items: matches(40), total: 40 });
  },
} satisfies Meta<typeof ChatSettings>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Empty: Story = {};

export const StartForm: Story = { args: { midChat: false } };

export const ManyControlledAndFollowed: Story = {
  args: { items: listed(25, "ctl"), followed: listed(25, "fol") },
};

export const Narrow: Story = {
  args: { items: listed(6, "ctl"), followed: listed(6, "fol") },
  decorators: [(Story) => <div style={{ width: 260 }}>{Story()}</div>],
};

/** The search results list is capped and scrolls, and stays inside the viewport however many match. */
export const SearchResultsOverflow: Story = {
  args: { items: listed(25, "ctl"), followed: listed(25, "fol") },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.type(canvas.getByRole("searchbox", { name: "Search work items to add" }), "m");
    const results = await canvas.findByRole("list", { name: "Matching work items" });
    await waitFor(() => expect(results.children).toHaveLength(40));
    await expect(results.scrollHeight).toBeGreaterThan(results.clientHeight);
    const rect = results.getBoundingClientRect();
    await expect(rect.left).toBeGreaterThanOrEqual(0);
    await expect(rect.right).toBeLessThanOrEqual(window.innerWidth);
    await expect(rect.height).toBeLessThan(window.innerHeight / 2);
    await expect(results.scrollWidth).toBeLessThanOrEqual(results.clientWidth);
  },
};
