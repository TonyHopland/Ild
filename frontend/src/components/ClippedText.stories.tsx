import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, userEvent, within } from "storybook/test";
import { ClippedText } from "./ClippedText";

const meta = { title: "Components/ClippedText", component: ClippedText } satisfies Meta<
  typeof ClippedText
>;
export default meta;
type Story = StoryObj<typeof meta>;

const line = "A line of a long loop variable value that goes on and on.\n";

export const Short: Story = { args: { text: "A short value." } };

export const ThreeHundredKilobytes: Story = {
  args: { text: line.repeat(5500) },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const pre = canvasElement.querySelector("pre")!;
    await expect(pre.textContent!.length).toBeLessThanOrEqual(4000);
    await userEvent.click(canvas.getByRole("button", { name: /Show all \(/ }));
    await expect(canvasElement.querySelector("pre")!.textContent!.length).toBe(
      line.length * 5500,
    );
  },
};
