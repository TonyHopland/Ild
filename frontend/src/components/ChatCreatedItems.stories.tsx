import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, userEvent, within } from "storybook/test";
import { ChatCreatedItems } from "./ChatCreatedItems";
import { chatService } from "../services/auth";
import type { ChatListedItem } from "../types";
import "./ChatBubble.css";

const item = (n: number, status: string): ChatListedItem => ({
  workItemId: `${800 + n}`,
  title: `Work item ${n} with a title long enough to wrap onto a second line in a narrow panel`,
  status,
  gone: false,
});

const reads = (items: ChatListedItem[]) => () => {
  spyOn(chatService, "createdWorkItems").mockResolvedValue(items);
};

const meta = {
  title: "Chat/ChatCreatedItems",
  component: ChatCreatedItems,
  decorators: [(Story) => <div style={{ width: 300 }}>{Story()}</div>],
  args: { chatSessionId: "c1" },
} satisfies Meta<typeof ChatCreatedItems>;

export default meta;
type Story = StoryObj<typeof meta>;

export const OpenAndDone: Story = {
  beforeEach: reads([item(3, "HumanFeedback"), item(2, "Done"), item(1, "Backlog")]),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const list = await canvas.findByRole("list");
    await expect(within(list).getAllByRole("listitem")).toHaveLength(2);
    // The title wraps: nothing is cut and nothing scrolls sideways.
    const title = within(list).getByText(/Work item 3 /);
    await expect(title.scrollWidth).toBeLessThanOrEqual(title.clientWidth);
    await expect(list.scrollWidth).toBeLessThanOrEqual(list.clientWidth);
    await userEvent.click(canvas.getByRole("button", { name: "Show 1 done" }));
    await expect(within(list).getAllByRole("listitem")).toHaveLength(3);
  },
};

export const Empty: Story = {
  beforeEach: reads([]),
  play: async ({ canvasElement }) => {
    await within(canvasElement).findByText("This chat has not created any work items.");
  },
};

export const Failed: Story = {
  beforeEach: () => {
    spyOn(chatService, "createdWorkItems").mockRejectedValue(new Error("unreachable"));
  },
  play: async ({ canvasElement }) => {
    await within(canvasElement).findByRole("alert");
  },
};
