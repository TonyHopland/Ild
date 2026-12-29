import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, waitFor, within } from "storybook/test";
import "../Settings.css";
import AgentInstructionsSettings from "./AgentInstructionsSettings";
import { AgentInstructionSettingKeys, settingsService } from "../../../services/auth";

const stores = (texts: Record<string, string>) => () => {
  spyOn(settingsService, "get").mockImplementation(async (key: string) => ({
    key,
    value: texts[key] ?? "",
  }));
};

const meta = {
  title: "Settings/AgentInstructionsSettings",
  component: AgentInstructionsSettings,
} satisfies Meta<typeof AgentInstructionsSettings>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Empty: Story = {
  beforeEach: stores({}),
};

export const Filled: Story = {
  beforeEach: stores({
    [AgentInstructionSettingKeys.CreateWorkItem]:
      "Always set a branch name in the form feature/<short-name>.",
    [AgentInstructionSettingKeys.Comment]: "Write comments in English.",
  }),
  play: async ({ canvasElement }) => {
    const box = await within(canvasElement).findByRole("textbox", {
      name: "Creating a work item",
    });
    await waitFor(() =>
      expect(box).toHaveValue("Always set a branch name in the form feature/<short-name>."),
    );
  },
};
