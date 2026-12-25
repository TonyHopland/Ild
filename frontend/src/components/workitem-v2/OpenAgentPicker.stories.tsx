import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, spyOn, userEvent, within } from "storybook/test";
import { loopRunService } from "../../services/auth";
import type { AgentTerminalOptions } from "../../types";
import OpenAgentPicker from "./OpenAgentPicker";
import "./workitem-v2.css";

const claude = {
  id: "agent-1",
  name: "Claude",
  cli: "Claude Code",
  unavailableReason: null,
  sessions: ["planner", "developer", "reviewer"].map((name) => ({
    id: `session-${name}`,
    kind: "run" as const,
    updatedAt: "2026-01-01T12:00:00Z",
    name,
    lastAgent: "Claude",
  })),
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

/** A new session or one of the run's, for the agent that last ran. */
export const Choices: Story = {
  beforeEach: answering({
    agents: [claude, codex],
    preselectedAgentId: claude.id,
    unavailableReason: null,
  }),
  play: async ({ canvasElement, args }) => {
    const canvas = within(canvasElement);
    await userEvent.click(await canvas.findByRole("radio", { name: /Continue developer/ }));
    await userEvent.click(canvas.getByRole("button", { name: "Open" }));
    await expect(args.onOpen).toHaveBeenCalledWith({
      agent: claude,
      sessionId: "session-developer",
    });
  },
};

export const SessionOfAnotherAgent: Story = {
  beforeEach: answering({
    agents: [
      { ...claude, sessions: claude.sessions.map((s) => ({ ...s, lastAgent: "Claude Opus" })) },
    ],
    preselectedAgentId: claude.id,
    unavailableReason: null,
  }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await userEvent.click(
      await canvas.findByRole("radio", { name: /Continue planner · Claude Opus/ }),
    );
    await expect(canvas.getByText(/It continues with Claude and its model/)).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Open" })).toBeEnabled();
  },
};

export const AgentNotAvailable: Story = {
  beforeEach: answering({ agents: [codex], preselectedAgentId: null, unavailableReason: null }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByRole("radio", { name: /Codex/ })).toBeDisabled();
    await expect(canvas.getByText(/No adapter is registered/)).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Open" })).toBeDisabled();
  },
};

export const NoAgentConfigured: Story = {
  beforeEach: answering({ agents: [], preselectedAgentId: null, unavailableReason: null }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByText(/No AI agent is configured/)).toBeVisible();
    await expect(canvas.getByRole("button", { name: "Open" })).toBeDisabled();
  },
};

export const NoTerminalOnTheRun: Story = {
  beforeEach: answering({
    agents: [],
    preselectedAgentId: null,
    unavailableReason: "The terminal opens once the run stops executing.",
  }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByRole("alert")).toHaveTextContent("stops executing");
    await expect(canvas.queryByText(/No AI agent is configured/)).toBeNull();
    await expect(canvas.getByRole("button", { name: "Open" })).toBeDisabled();
  },
};

export const NoSessionToContinue: Story = {
  beforeEach: answering({
    agents: [{ ...claude, sessions: [] }],
    preselectedAgentId: claude.id,
    unavailableReason: null,
  }),
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    await expect(await canvas.findByRole("radio", { name: "New session" })).toBeChecked();
    await expect(canvas.getByText(/no Claude Code session to continue/)).toBeVisible();
  },
};
