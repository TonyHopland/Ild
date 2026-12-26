import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, within } from "storybook/test";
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
    await expect(within(canvasElement).getByRole("link")).toHaveAttribute(
      "href",
      "/settings/repositories",
    );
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
