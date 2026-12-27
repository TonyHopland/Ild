import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, within } from "storybook/test";
import { workItem } from "../test-fixtures/runs";
import { WorkItemStatus, type StartBlock } from "../types";
import WorkItemCard from "./WorkItemCard";

const blocked = (kind: StartBlock["kind"]) =>
  workItem({ status: WorkItemStatus.Ready, repositoryId: null, startBlock: { kind, reason: "" } });

const meta = {
  title: "Taskboard/WorkItemCard",
  component: WorkItemCard,
  args: { workItem: blocked("missingRepository") },
  decorators: [
    (Story) => (
      <div style={{ width: 170 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof WorkItemCard>;

export default meta;
type Story = StoryObj<typeof meta>;

const shows =
  (label: string): Story["play"] =>
  async ({ canvasElement }) => {
    await expect(within(canvasElement).getByText(label)).toBeVisible();
    const card = canvasElement.querySelector(".work-item-card")!;
    await expect(card.scrollWidth).toBeLessThanOrEqual(card.clientWidth);
  };

export const MissingRepository: Story = {
  args: { repositoryName: "dev.azure.com/example-org/example-project/example-web" },
  play: shows("Missing repository"),
};

export const AtConcurrencyLimit: Story = {
  args: {
    workItem: workItem({
      status: WorkItemStatus.Ready,
      concurrencyLimitHold: { inUse: 4, limit: 4, waitingForPerson: 4 },
    }),
  },
  play: shows("Waiting for a free slot: 4 of 4 in use, 4 waiting for you"),
};
