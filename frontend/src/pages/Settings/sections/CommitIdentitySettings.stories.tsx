import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, spyOn, userEvent, within } from "storybook/test";
import "../Settings.css";
import CommitIdentitySettings from "./CommitIdentitySettings";
import { settingsService } from "../../../services/auth";

const fallback = { name: "ILD Developer", email: "ild@localhost" };

const reads = (name: string, email: string) => () => {
  spyOn(settingsService, "getCommitIdentity").mockResolvedValue({ name, email, fallback });
};

const meta = {
  title: "Settings/CommitIdentitySettings",
  component: CommitIdentitySettings,
} satisfies Meta<typeof CommitIdentitySettings>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Empty: Story = {
  beforeEach: reads("", ""),
  play: async ({ canvasElement }) => {
    const name = await within(canvasElement).findByPlaceholderText("ILD Developer");
    await expect(name).toHaveValue("");
  },
};

export const Filled: Story = {
  beforeEach: reads("Ada Lovelace", "ada@example.test"),
  play: async ({ canvasElement }) => {
    const name = await within(canvasElement).findByDisplayValue("Ada Lovelace");
    await expect(name).toBeEnabled();
  },
};

export const Refused: Story = {
  beforeEach: () => {
    reads("Ada Lovelace", "")();
    spyOn(settingsService, "saveCommitIdentity").mockRejectedValue({
      status: 400,
      message: "Fill in both the commit name and email, or leave both empty.",
    });
  },
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await canvas.findByDisplayValue("Ada Lovelace");
    await userEvent.click(canvas.getByRole("button", { name: "Save" }));
    await expect(await canvas.findByRole("alert")).toHaveTextContent("Fill in both");
  },
};
