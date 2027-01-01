import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, userEvent, within } from "storybook/test";
import EnvironmentPasswordWarning from "./EnvironmentPasswordWarning";

const meta = {
  title: "Components/EnvironmentPasswordWarning",
  component: EnvironmentPasswordWarning,
  args: { changeLink: true, onDismiss: fn() },
} satisfies Meta<typeof EnvironmentPasswordWarning>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Banner: Story = {
  play: async ({ canvasElement, args }) => {
    await userEvent.click(within(canvasElement).getByRole("button", { name: "Dismiss" }));
    await expect(args.onDismiss).toHaveBeenCalledOnce();
  },
};

export const Narrow: Story = {
  decorators: [(Story) => <div style={{ width: 280 }}>{Story()}</div>],
};

export const AboveTheForm: Story = {
  args: { changeLink: false, onDismiss: undefined },
};
