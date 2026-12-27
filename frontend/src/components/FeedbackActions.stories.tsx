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

/** Only Approve and Reject, with an optional reason. */
export const ApproveOrReject: Story = {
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

/** A pull request waiting to be merged, each button saying where the run goes. */
export const MergeWithDestinations: Story = {
  args: {
    onMerge: fn(),
    destinationOf: (name: string) => (name === "OnFailure" ? "→ run stops" : "→ Cleanup"),
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByRole("button", { name: "Merge" })).toHaveTextContent("→ Cleanup");
  },
};
