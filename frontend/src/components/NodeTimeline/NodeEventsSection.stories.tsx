import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, within } from "storybook/test";
import NodeEventsSection from "./NodeEventsSection";

const timestamp = new Date(2026, 11, 25, 21, 30).toISOString();

const meta = {
  title: "NodeTimeline/NodeEventsSection",
  component: NodeEventsSection,
} satisfies Meta<typeof NodeEventsSection>;

export default meta;
type Story = StoryObj<typeof meta>;

export const LongText: Story = {
  args: {
    events: [
      "The build failed and the run is retrying the node. ".repeat(4),
      `/work/${"a-very-long-directory-name/".repeat(5)}file.ts`,
    ].map((payload, id) => ({
      id,
      runId: "run-1",
      eventType: "HumanFeedbackRequested",
      nodeId: "node-1",
      runNodeId: "run-node-1",
      payload,
      timestamp,
    })),
  },
  play: async ({ canvasElement }) => {
    const dates = within(canvasElement).getAllByText(new Date(timestamp).toLocaleString());
    await expect(dates).toHaveLength(2);
  },
};
