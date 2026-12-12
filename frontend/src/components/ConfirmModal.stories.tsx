import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, screen, userEvent } from "storybook/test";
import ConfirmModal from "./ConfirmModal";

const meta = {
  title: "Components/ConfirmModal",
  component: ConfirmModal,
  parameters: { layout: "fullscreen" },
  args: {
    isOpen: true,
    title: "Delete work item",
    message: "This removes the work item and its history. It cannot be undone.",
    onConfirm: fn(),
    onCancel: fn(),
  },
} satisfies Meta<typeof ConfirmModal>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};

export const WithItems: Story = {
  args: {
    title: "Delete 3 work items",
    items: ["Fix the login redirect", "Add Storybook", "Squashed Pending changes rows"],
  },
};

export const ManyLongItems: Story = {
  args: {
    title: "Delete 40 work items",
    items: Array.from(
      { length: 40 },
      (_, i) => `Work item ${i + 1}: a title long enough that it has to wrap inside the dialog`,
    ),
  },
  play: async () => {
    // The dialog has to stay inside the viewport however long its list is.
    const rect = screen.getByRole("dialog").getBoundingClientRect();
    await expect(rect.top).toBeGreaterThanOrEqual(0);
    await expect(rect.bottom).toBeLessThanOrEqual(window.innerHeight);
  },
};

export const CustomConfirmLabel: Story = {
  args: { title: "Discard changes", message: "Your edits are lost.", confirmText: "Discard" },
};

export const ConfirmAndCancel: Story = {
  play: async ({ args }) => {
    await userEvent.click(screen.getByRole("button", { name: "Delete" }));
    await expect(args.onConfirm).toHaveBeenCalledOnce();
    await userEvent.keyboard("{Escape}");
    await expect(args.onCancel).toHaveBeenCalledOnce();
  },
};
