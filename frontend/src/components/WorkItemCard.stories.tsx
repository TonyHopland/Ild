import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, within } from "storybook/test";
import { heldBy, lapsedFrom } from "../test-fixtures/claims";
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

export const NoRepositoryAddress: Story = {
  args: { workItem: blocked("noRepositoryAddress") },
  play: shows("Confirm repository"),
};

export const SeveralRepositoriesMatch: Story = {
  args: {
    workItem: blocked("severalRepositoriesMatch"),
    repositoryName: "git.example.com/example/ild-web",
  },
  play: shows("Several repositories match"),
};

export const MissingLoop: Story = {
  args: {
    workItem: workItem({
      status: WorkItemStatus.Ready,
      startBlock: { kind: "missingLoop", name: "a-loop-with-a-rather-long-name", reason: "" },
    }),
  },
  play: shows("Missing loop: a-loop-with-a-rather-long-name"),
};

export const WaitingForItsBranch: Story = {
  args: {
    workItem: workItem({
      status: WorkItemStatus.Ready,
      branchNameOverride: "feature/x",
      branchHold: { reason: "The branch feature/x is in use by #12" },
    }),
  },
  play: shows("Waiting for branch feature/x"),
};

export const ClaimedByAnotherIld: Story = {
  args: { workItem: workItem({ claim: heldBy("the-machine-under-the-desk-in-the-attic-room") }) },
  play: shows("Claimed by the-machine-under-the-desk-in-the-attic-room"),
};

export const ItsIldStoppedAnswering: Story = {
  args: {
    workItem: workItem({
      status: WorkItemStatus.HumanFeedback,
      currentLoopRunId: null,
      claim: lapsedFrom("Gaming PC"),
    }),
  },
  play: shows("Gaming PC stopped answering"),
};
