import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, userEvent, within } from "storybook/test";
import ErrorBanner from "./ErrorBanner";

const meta = {
  title: "Components/ErrorBanner",
  component: ErrorBanner,
  args: { message: "Could not save the work item.", onDismiss: fn() },
} satisfies Meta<typeof ErrorBanner>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Short: Story = {};

export const LongMessage: Story = {
  args: {
    message:
      "The request failed because the work-item server did not answer within the time allowed, and the change you made was not stored. Check that the server is running and try again; if it keeps failing, look at its log for the reason.",
  },
};

export const Narrow: Story = {
  args: LongMessage.args,
  decorators: [(Story) => <div style={{ width: 280 }}>{Story()}</div>],
};

export const Dismiss: Story = {
  play: async ({ canvasElement, args }) => {
    await userEvent.click(within(canvasElement).getByRole("button", { name: "Dismiss error" }));
    await expect(args.onDismiss).toHaveBeenCalledOnce();
  },
};
