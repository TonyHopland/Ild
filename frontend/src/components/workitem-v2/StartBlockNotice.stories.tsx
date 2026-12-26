import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect } from "storybook/test";
import "./workitem-v2.css";
import StartBlockNotice from "./StartBlockNotice";

const meta = {
  title: "WorkItem/StartBlockNotice",
  component: StartBlockNotice,
  args: { address: "dev.azure.com/example-org/a-project-with-a-long-name/example-repository" },
  decorators: [
    (Story) => (
      <div style={{ width: 340 }}>
        <Story />
      </div>
    ),
  ],
  play: async ({ canvasElement }) => {
    const notice = canvasElement.querySelector(".wiv2-start-block")!;
    await expect(notice.scrollWidth).toBeLessThanOrEqual(notice.clientWidth);
  },
} satisfies Meta<typeof StartBlockNotice>;

export default meta;
type Story = StoryObj<typeof meta>;

export const MissingRepository: Story = { args: { block: { kind: "missingRepository" } } };

export const NoRepositoryAddress: Story = {
  args: { block: { kind: "noRepositoryAddress" }, address: null },
};

export const SeveralRepositoriesMatch: Story = {
  args: { block: { kind: "severalRepositoriesMatch" } },
};

export const NoRepositorySet: Story = {
  args: { block: { kind: "noRepositorySet" }, address: null },
};

const LONG_NAME = "a-loop-that-somebody-gave-a-rather-long-name-without-spaces";

export const MissingLoop: Story = {
  args: { block: { kind: "missingLoop", name: LONG_NAME } },
};

export const NoLoopSet: Story = { args: { block: { kind: "noLoopSet" } } };

export const SeveralLoopsMatchTheTags: Story = { args: { block: { kind: "severalLoopsMatch" } } };

export const SeveralLoopsWithItsName: Story = {
  args: { block: { kind: "severalLoopsMatch", name: "Fast" } },
};

export const MissingAgent: Story = { args: { block: { kind: "missingAgent", name: "Max" } } };

export const SeveralAgentsMatch: Story = {
  args: { block: { kind: "severalAgentsMatch", name: "Max" } },
};
