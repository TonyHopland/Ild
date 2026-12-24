import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, spyOn, userEvent, waitFor, within } from "storybook/test";
import ChatSettings from "./ChatSettings";
import { workItemService } from "../services/auth";
import type { ChatListedItem, WorkItem } from "../types";
import { WorkItemStatus } from "../types";
import { CHAT_PERMISSIONS } from "../utils/actorPermissions";
import { ChatPanelStage } from "./ChatPanelStage";
import "./ChatBubble.css";

const listed = (count: number, prefix: string): ChatListedItem[] =>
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
    permissions: { ...CHAT_PERMISSIONS, manageRuns: "allow", scope: "selected" },
    items: [],
    midChat: true,
    followed: [],
    onRepositoriesChange: fn(),
    onPermissions: fn(),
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

/** An open chat with the Repositories permission Off: the row says it cannot clone. */
export const RepositoriesOff: Story = {
  args: { repositories: false },
  play: async ({ canvasElement }) => {
    const row = within(canvasElement).getByRole("radiogroup", { name: "Repositories" });
    await expect(within(row).getByLabelText("Off")).toBeChecked();
    await expect(within(canvasElement).getByText("Cannot clone repositories.")).toBeVisible();
  },
};

/** An open chat with Repositories Allow. */
export const RepositoriesAllow: Story = {
  args: { repositories: true },
  play: async ({ canvasElement }) => {
    const row = within(canvasElement).getByRole("radiogroup", { name: "Repositories" });
    await expect(within(row).getByLabelText("Allow")).toBeChecked();
    await expect(
      within(canvasElement).getByText("Clones any repository into the chat's folder."),
    ).toBeVisible();
  },
};

export const StartForm: Story = { args: { midChat: false } };

export const ManySelectedAndFollowed: Story = {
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
    await userEvent.type(canvas.getByRole("combobox", { name: "Search work items to add" }), "m");
    const results = await canvas.findByRole("listbox", { name: "Matching work items" });
    await waitFor(() => expect(results.children).toHaveLength(40));
    await expect(results.scrollHeight).toBeGreaterThan(results.clientHeight);
    const rect = results.getBoundingClientRect();
    await expect(rect.left).toBeGreaterThanOrEqual(0);
    await expect(rect.right).toBeLessThanOrEqual(window.innerWidth);
    await expect(rect.height).toBeLessThan(window.innerHeight / 2);
    await expect(results.scrollWidth).toBeLessThanOrEqual(results.clientWidth);
  },
};

/** Arrows move the highlight, which scrolls into view, while the focus stays in the search box. */
export const HighlightedResult: Story = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const box = canvas.getByRole("combobox", { name: "Search work items to add" });
    await userEvent.type(box, "m");
    const results = await canvas.findByRole("listbox", { name: "Matching work items" });
    // Up from the first result wraps to the last.
    await userEvent.keyboard("{ArrowUp}");
    const last = within(results).getAllByRole("option")[39];
    await expect(last).toHaveAttribute("aria-selected", "true");
    await expect(box).toHaveAttribute("aria-activedescendant", last.id);
    await expect(box).toHaveFocus();
    const list = results.getBoundingClientRect();
    await expect(last.getBoundingClientRect().bottom).toBeLessThanOrEqual(list.bottom + 1);
    await expect(last.getBoundingClientRect().top).toBeGreaterThanOrEqual(list.top);
    // Reopened, the list is mounted anew and still shows the highlight.
    await userEvent.keyboard("{Escape}{ArrowDown}");
    const reopened = canvas.getByRole("listbox", { name: "Matching work items" });
    const again = within(reopened).getByRole("option", { selected: true });
    await expect(again.getBoundingClientRect().bottom).toBeLessThanOrEqual(
      reopened.getBoundingClientRect().bottom + 1,
    );
    await expect(reopened.scrollTop).toBeGreaterThan(0);
  },
};

const STAGE_HEIGHT = 420;

/** The open chat's frame: the stage the settings open over, and the message box under it. */
function inChatPanel(Story: () => React.ReactElement) {
  return (
    <div
      className="chat-panel-content"
      style={{ width: 420, height: STAGE_HEIGHT, border: "1px solid #3d3d5c" }}
    >
      {Story()}
      <div className="chat-input-row">
        <textarea className="chat-input" rows={1} aria-label="Chat message" />
      </div>
    </div>
  );
}

const transcript = (
  <div className="chat-panel-body">
    {Array.from({ length: 8 }, (_, i) => (
      <div key={i} className="chat-msg chat-msg-assistant">
        Transcript line {i + 1}
      </div>
    ))}
  </div>
);

/**
 * The open settings lie over the transcript, inside its stage: they scroll when there is more than the
 * stage holds, and never reach the message box (776, 781).
 */
export const OpenOverTranscript: StoryObj<typeof ChatSettings> = {
  args: { items: listed(25, "ctl"), followed: listed(25, "fol") },
  decorators: [inChatPanel],
  render: (args) => (
    <ChatPanelStage settings={<ChatSettings {...args} />}>{transcript}</ChatPanelStage>
  ),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click(canvas.getByText("Chat settings"));
    const details = canvasElement.querySelector<HTMLDetailsElement>("details.chat-settings")!;
    const stage = canvasElement.querySelector(".chat-panel-stage")!;
    const body = details.querySelector(".chat-settings-body")!;
    await expect(details.open).toBe(true);
    // The open settings are the details' ::details-content box; its box is measured through its style.
    const layer = getComputedStyle(details, "::details-content");
    const stageRect = stage.getBoundingClientRect();
    const toggleRow = details.querySelector("summary")!.getBoundingClientRect().height;
    await expect(parseFloat(layer.height)).toBeLessThanOrEqual(stageRect.height - toggleRow + 1);
    // More settings than fit, so the layer scrolls rather than growing past the stage.
    await expect(body.getBoundingClientRect().height).toBeGreaterThan(parseFloat(layer.height));
    await expect(layer.overflowY).toBe("auto");
    // And the message box under the stage is still in view, outside it.
    const box = canvas.getByRole("textbox", { name: "Chat message" }).getBoundingClientRect();
    await expect(box.top).toBeGreaterThanOrEqual(stageRect.bottom);
  },
};
