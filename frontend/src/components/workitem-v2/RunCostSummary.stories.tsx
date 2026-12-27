import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, within } from "storybook/test";
import RunCostSummary from "./RunCostSummary";
import { LoopRun, LoopRunStatus } from "../../types";

const run: LoopRun = {
  id: "run-1",
  workItemId: "wi-1",
  loopTemplateId: "t-1",
  templateVersion: 1,
  status: LoopRunStatus.Completed,
  currentNodeId: null,
  isPaused: false,
  nodeExecutionCount: 4,
  startedAt: "2026-06-01T00:00:00Z",
  completedAt: "2026-06-01T00:05:00Z",
  nodes: [],
  totalInputTokens: 1_250_000,
  totalOutputTokens: 48_000,
  totalCostUsd: 3.2,
};

const meta = {
  component: RunCostSummary,
  args: { run },
} satisfies Meta<typeof RunCostSummary>;

export default meta;
type Story = StoryObj<typeof meta>;

export const StepsOnly: Story = {};

export const WithOpenAgent: Story = {
  args: {
    run: {
      ...run,
      agentTerminalUsage: [
        { agent: "Opus", inputTokens: 210_000, outputTokens: 9_000, costUsd: 0.74 },
        { agent: "Codex", inputTokens: 80_000, outputTokens: 3_000, costUsd: null },
      ],
    },
  },
};

export const NarrowWithLongAgentName: Story = {
  args: {
    run: {
      ...run,
      agentTerminalUsage: [
        {
          agent: "a-very-long-agent-name-without-any-break-in-it-for-review-work",
          inputTokens: 210_000,
          outputTokens: 9_000,
          costUsd: 0.74,
        },
      ],
    },
  },
  decorators: [
    (Story) => (
      <div style={{ width: 240 }}>
        <Story />
      </div>
    ),
  ],
  play: async ({ canvasElement }) => {
    const summary = within(canvasElement).getByLabelText("AI cost and token usage for this run");
    await expect(summary.scrollWidth).toBeLessThanOrEqual(summary.clientWidth);
  },
};
