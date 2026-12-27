import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect } from "storybook/test";
import "./workitem-v2.css";
import StartBlockNotice from "./StartBlockNotice";

const meta = {
  title: "WorkItem/StartBlockNotice",
  component: StartBlockNotice,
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

const ADDRESS = "dev.azure.com/example-org/a-project-with-a-long-name/example-repository";

export const WithThePageThatPutsItRight: Story = {
  args: {
    block: {
      kind: "missingRepository",
      name: ADDRESS,
      reason: `This ILD has no repository with the address ${ADDRESS}. A person can choose a repository on the item's Action tab, or add it or correct its URL under Settings → Repositories.`,
    },
  },
};

export const PutRightOnTheItem: Story = {
  args: {
    block: {
      kind: "noLoopSet",
      reason: "The work item has no loop set. Edit it and choose a loop.",
    },
  },
};
