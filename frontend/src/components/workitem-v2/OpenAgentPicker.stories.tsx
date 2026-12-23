import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, spyOn, userEvent, within } from "storybook/test";
import { loopRunService } from "../../services/auth";
import type { AgentTerminalOptions } from "../../types";
import OpenAgentPicker from "./OpenAgentPicker";

const claude = {
  id: "agent-1",
  name: "Claude",
  cli: "Claude Code",
  unavailableReason: null,
  sessions: [{ id: "session-1", kind: "run" as const, updatedAt: "2026-01-01T12:00:00Z" }],
};

const codex = {
  id: "agent-2",
  name: "Codex",
  cli: "Codex",
  unavailableReason: "No adapter is registered for provider type codex.",
  sessions: [],
};

function answering(options: AgentTerminalOptions) {
  return () => {
    spyOn(loopRunService, "getAgentTerminalOptions").mockResolvedValue(options);
  };
}

const meta = {
  title: "WorkItem/OpenAgentPicker",
  component: OpenAgentPicker,
  args: { loopRunId: "run-1", onOpen: fn(), onCancel: fn() },
} satisfies Meta<typeof OpenAgentPicker>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A new session or the run's own, for the agent that last ran. */
export const Choices: Story = {
  beforeEach: answering({ agents: [claude, codex], preselectedAgentId: claude.id }),
  play: async ({ canvasElement, args }) => {
    const canvas = within(canvasElement);
    await userEvent.click(await canvas.findByRole("radio", { name: /Continue the run's session/ }));
    await userEvent.click(canvas.getByRole("button", { name: "Open" }));
    await expect(args.onOpen).toHaveBeenCalledWith({ agent: claude, sessionId: "session-1" });
  },
};

export const AgentNotAvailable: Story = {
  beforeEach: answering({ agents: [codex], preselectedAgentId: null }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByRole("radio", { name: /Codex/ })).toBeDisabled();
    await expect(canvas.getByText(/No adapter is registered/)).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Open" })).toBeDisabled();
  },
};

export const NoAgentConfigured: Story = {
  beforeEach: answering({ agents: [], preselectedAgentId: null }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText(/No AI agent is configured/)).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Open" })).toBeDisabled();
  },
};

export const NoSessionToContinue: Story = {
  beforeEach: answering({
    agents: [{ ...claude, sessions: [] }],
    preselectedAgentId: claude.id,
  }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByRole("radio", { name: "New session" })).toBeChecked();
    await expect(canvas.getByText(/no Claude Code session to continue/)).toBeVisible();
  },
};
