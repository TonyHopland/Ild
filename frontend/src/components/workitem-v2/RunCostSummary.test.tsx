import { afterEach, describe, expect, test } from "vite-plus/test";
import { render, screen, cleanup } from "@testing-library/react";
import RunCostSummary from "./RunCostSummary";
import { LoopRun, LoopRunStatus } from "../../types";

afterEach(() => {
  cleanup();
});

function makeRun(overrides: Partial<LoopRun> = {}): LoopRun {
  return {
    id: "run-1",
    workItemId: "wi-1",
    loopTemplateId: "t-1",
    templateVersion: 1,
    status: LoopRunStatus.Completed,
    currentNodeId: null,
    isPaused: false,
    nodeExecutionCount: 0,
    startedAt: "2026-06-01T00:00:00Z",
    completedAt: "2026-06-01T00:05:00Z",
    nodes: [],
    ...overrides,
  };
}

describe("RunCostSummary", () => {
  test("renders cost and token totals for a run with usage", () => {
    render(
      <RunCostSummary
        run={makeRun({ totalInputTokens: 12_300, totalOutputTokens: 4_000, totalCostUsd: 1.25 })}
      />,
    );

    expect(screen.getByText("$1.25")).toBeTruthy();
    expect(screen.getByText("12.3k")).toBeTruthy();
    expect(screen.getByText("4.0k")).toBeTruthy();
  });

  test("renders tokens without a cost figure when cost was not reported", () => {
    render(
      <RunCostSummary
        run={makeRun({ totalInputTokens: 50, totalOutputTokens: 10, totalCostUsd: null })}
      />,
    );

    expect(screen.queryByText("cost")).toBeNull();
    expect(screen.getByText("50")).toBeTruthy();
    expect(screen.getByText("10")).toBeTruthy();
  });

  test("says which part of the totals Open agent spent, leaving out an unknown cost", () => {
    render(
      <RunCostSummary
        run={makeRun({
          totalInputTokens: 900,
          totalOutputTokens: 90,
          agentTerminalUsage: [
            { agent: "Opus", inputTokens: 500, outputTokens: 50, costUsd: 0.5 },
            { agent: "Codex", inputTokens: 100, outputTokens: 10, costUsd: null },
          ],
        })}
      />,
    );

    expect(screen.getByText(/Open agent \(Opus\)/).textContent).toBe(
      "of which Open agent (Opus): $0.50 · 500 in · 50 out",
    );
    expect(screen.getByText(/Open agent \(Codex\)/).textContent).toBe(
      "of which Open agent (Codex): 100 in · 10 out",
    );
  });

  test("renders nothing when the run has no token or cost data", () => {
    const { container } = render(<RunCostSummary run={makeRun()} />);
    expect(container.firstChild).toBeNull();
  });
});
