import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, within } from "storybook/test";
import { heldBy } from "../test-fixtures/claims";
import { workItem } from "../test-fixtures/runs";
import { WorkItemStatus } from "../types";
import TaskboardColumn from "./TaskboardColumn";

const queued = (id: string, more: Parameters<typeof workItem>[0]) =>
  workItem({ id, status: WorkItemStatus.Ready, title: "Add the export button", ...more });

const meta = {
  title: "Taskboard/TaskboardColumn",
  component: TaskboardColumn,
  args: {
    status: WorkItemStatus.WorkQueue,
    label: "Work queue",
    workItems: [
      queued("41", { startBlock: { kind: "missingLoop", name: "Fast", reason: "No such loop." } }),
      queued("42", {}),
      queued("43", {
        status: WorkItemStatus.WorkQueue,
        startBlock: { kind: "noLoopSet", reason: "No loop set." },
      }),
    ],
    total: 3,
    onWorkItemUpdate: () => {},
    foldChoice: false,
    onFoldChange: () => {},
  },
  decorators: [
    (Story) => (
      <div style={{ display: "flex", width: 190 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof TaskboardColumn>;

export default meta;
type Story = StoryObj<typeof meta>;

export const SomeCannotStartHere: Story = {
  play: async ({ canvasElement }) => {
    const note = within(canvasElement).getByText("2 cannot start here");
    const title = within(canvasElement).getByRole("heading", { name: "Work queue" });
    await expect(note.getBoundingClientRect().top).toBeGreaterThanOrEqual(
      title.getBoundingClientRect().bottom,
    );
  },
};

export const AllCanStart: Story = {
  args: { workItems: [queued("42", {})], total: 1 },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).queryByText(/cannot start here/)).toBeNull();
  },
};

export const SomeWaitOnOtherIlds: Story = {
  args: {
    status: WorkItemStatus.HumanFeedback,
    label: "Waiting for you",
    workItems: [
      queued("51", { status: WorkItemStatus.HumanFeedback, claim: heldBy("Gaming PC") }),
      queued("52", {
        status: WorkItemStatus.HumanFeedback,
        humanFeedbackReason: "Human Input Needed",
      }),
    ],
    total: 2,
  },
  play: async ({ canvasElement }) => {
    await expect(within(canvasElement).getByText("1 on other ILDs")).toBeVisible();
  },
};
