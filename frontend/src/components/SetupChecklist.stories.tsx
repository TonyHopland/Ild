import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, spyOn, userEvent, waitFor, within } from "storybook/test";
import { setupService, type SetupStatus } from "../services/auth";
import SetupChecklist from "./SetupChecklist";

const status = (done: Partial<SetupStatus>): SetupStatus => ({
  hasCodeHost: false,
  hasRepository: false,
  hasAiProvider: false,
  hasLoopTemplate: false,
  hasWorkItem: false,
  canRun: false,
  showChecklist: true,
  ...done,
});

const meta = {
  component: SetupChecklist,
  args: { onCreateWorkItem: fn(), onChanged: fn() },
} satisfies Meta<typeof SetupChecklist>;
export default meta;
type Story = StoryObj<typeof meta>;

export const Fresh: Story = { args: { status: status({}) } };

export const PartlyDone: Story = {
  args: { status: status({ hasRepository: true, hasLoopTemplate: true }) },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(canvas.getByText("2 of 4")).toBeVisible();
    await expect(
      (canvas.getByRole("button", { name: "New work item" }) as HTMLButtonElement).disabled,
    ).toBe(true);
  },
};

export const AllButTheWorkItem: Story = {
  args: {
    status: status({
      hasCodeHost: true,
      hasRepository: true,
      hasAiProvider: true,
      hasLoopTemplate: true,
      hasWorkItem: false,
      canRun: true,
    }),
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(
      (canvas.getByRole("button", { name: "New work item" }) as HTMLButtonElement).disabled,
    ).toBe(false);
  },
};

export const ImportFails: Story = {
  args: { status: status({}) },
  beforeEach: () => {
    spyOn(setupService, "importExampleLoops").mockRejectedValue(new Error("The server said no."));
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click(canvas.getByRole("button", { name: "Import example loops" }));
    await waitFor(() => expect(canvas.getByRole("alert")).toHaveTextContent("The server said no."));
  },
};
