import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, userEvent, within } from "storybook/test";
import FeedbackActions from "./FeedbackActions";

const meta = {
  title: "Components/FeedbackActions",
  component: FeedbackActions,
  args: {
    actions: "OnSuccess,OnFailure",
    onApprove: fn(),
    onReject: fn(),
    onEdge: fn(),
    isVisible: () => true,
  },
} satisfies Meta<typeof FeedbackActions>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The ask to open a pull request (Open PR = Ask): only Approve and Reject, with an optional reason. */
export const AskToOpenPullRequest: Story = {
  args: {
    input: {
      value: "",
      onChange: fn(),
      placeholder: "Optional reason, sent on if you reject...",
      rows: 3,
    },
  },
  play: async ({ canvasElement, args }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getAllByRole("button")).toHaveLength(2);
    await userEvent.click(canvas.getByRole("button", { name: "Reject" }));
    await expect(args.onReject).toHaveBeenCalled();
  },
};
