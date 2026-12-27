import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, spyOn, waitFor, within } from "storybook/test";
import { aiAgentService } from "../services/auth";
import { makeAgent } from "../test-fixtures/aiAgents";
import { ChatMissingAgent } from "./ChatMissingAgent";
import "./ChatBubble.css";

const meta = {
  title: "Chat/Deleted agent",
  component: ChatMissingAgent,
  // A bubble's narrowest width.
  decorators: [(Story) => <div style={{ width: 320 }}>{Story()}</div>],
  args: { providerType: "claude-code", replaceable: true, onPick: fn(async () => {}) },
  beforeEach: () => {
    spyOn(aiAgentService, "getAll").mockResolvedValue([
      makeAgent({ id: "a1", name: "An agent with rather a long name for a narrow bubble" }),
    ]);
  },
} satisfies Meta<typeof ChatMissingAgent>;

export default meta;
type Story = StoryObj<typeof meta>;

const says =
  (advice: string, picker: boolean): Story["play"] =>
  async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const notice = canvas.getByRole("status");
    await waitFor(() => expect(notice).toHaveTextContent(advice));
    await expect(canvas.queryByRole("combobox") !== null).toBe(picker);
    await expect(canvas.queryByRole("button", { name: "Carry on" }) !== null).toBe(picker);
    await expect(notice.scrollWidth).toBeLessThanOrEqual(notice.clientWidth);
  };

export const PickAnother: Story = { play: says("Pick another agent to carry on.", true) };

export const NoAgentOfItsType: Story = {
  args: { providerType: "codex" },
  play: says("Start a new chat to carry on.", false),
};

export const CannotContinue: Story = {
  args: { replaceable: false },
  play: says("Start a new chat to carry on.", false),
};
