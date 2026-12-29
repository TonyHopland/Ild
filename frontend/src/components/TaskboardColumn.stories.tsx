import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, within } from "storybook/test";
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
    onMoveCard: () => {},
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

const dragged = (allowed: boolean) =>
  workItem({
    id: "7",
    status: WorkItemStatus.Backlog,
    moves: [{ column: WorkItemStatus.WorkQueue, allowed }],
  });

export const CardDraggedThatItTakes: Story = {
  args: { draggedItem: dragged(true) },
  play: async ({ canvasElement }) => {
    const column = canvasElement.querySelector(".taskboard-column")!;
    await expect(getComputedStyle(column).opacity).toBe("1");
  },
};

export const CardDraggedThatItRefuses: Story = {
  args: { draggedItem: dragged(false) },
  play: async ({ canvasElement }) => {
    const column = canvasElement.querySelector(".taskboard-column")!;
    await expect(getComputedStyle(column).opacity).toBe("0.4");
  },
};
