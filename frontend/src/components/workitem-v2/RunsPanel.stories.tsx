import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, fn, spyOn, userEvent, waitFor, within } from "storybook/test";
import "./workitem-v2.css";
import RunsPanel from "./RunsPanel";
import { loopRunService } from "../../services/auth";
import {
  EdgeType,
  LoopRunNodeStatus,
  LoopRunStatus,
  NodeType,
  WorkItemStatus,
  type LoopRun,
  type LoopRunNode,
  type WorkItem,
} from "../../types";
import type { VersionGraph } from "./useWorkItemDetail";

const RUN_ID = "11111111-aaaa-bbbb-cccc-000000000001";

// start → plan → build → test; a failed test goes back to build, a passed one to cleanup.
const graph: VersionGraph = {
  nodes: [
    { id: "start", type: NodeType.Start, label: "Start", config: { __pos: { x: 0, y: 60 } } },
    { id: "plan", type: NodeType.AI, label: "Plan", config: { __pos: { x: 220, y: 60 } } },
    { id: "build", type: NodeType.AI, label: "Build", config: { __pos: { x: 440, y: 60 } } },
    { id: "test", type: NodeType.Cmd, label: "Run tests", config: { __pos: { x: 660, y: 60 } } },
    {
      id: "cleanup",
      type: NodeType.Cleanup,
      label: "Cleanup",
      config: { __pos: { x: 880, y: 60 } },
    },
    {
      id: "unused",
      type: NodeType.AI,
      label: "Never visited",
      config: { __pos: { x: 440, y: 260 } },
    },
  ],
  edges: [
    { id: "e-start", sourceNodeId: "start", targetNodeId: "plan", edgeType: EdgeType.OnSuccess },
    { id: "e-plan", sourceNodeId: "plan", targetNodeId: "build", edgeType: EdgeType.OnSuccess },
    { id: "e-build", sourceNodeId: "build", targetNodeId: "test", edgeType: EdgeType.OnSuccess },
    { id: "e-pass", sourceNodeId: "test", targetNodeId: "cleanup", edgeType: EdgeType.OnSuccess },
    { id: "e-fail", sourceNodeId: "test", targetNodeId: "build", edgeType: EdgeType.OnFailure },
    { id: "e-side", sourceNodeId: "plan", targetNodeId: "unused", edgeType: EdgeType.OnFailure },
  ],
};

const labelOf = (nodeId: string) => graph.nodes.find((n) => n.id === nodeId)!.label;

/** The run's visits in order: each is a node and the status it ended with. */
function visits(...steps: [string, LoopRunNodeStatus][]): LoopRunNode[] {
  const seen = new Map<string, number>();
  return steps.map(([nodeId, status], i) => {
    const count = (seen.get(nodeId) ?? 0) + 1;
    seen.set(nodeId, count);
    const into = i > 0 ? steps[i - 1][0] : null;
    const edge = graph.edges.find((e) => e.sourceNodeId === into && e.targetNodeId === nodeId);
    return {
      id: `rn-${i + 1}`,
      nodeId,
      nodeLabel: labelOf(nodeId),
      status,
      effectiveInput: null,
      output: null,
      error: status === LoopRunNodeStatus.Failed ? "2 tests failed" : null,
      startedAt: "2026-06-01T10:00:00Z",
      completedAt: status === LoopRunNodeStatus.Running ? null : "2026-06-01T10:05:00Z",
      executionCount: count,
      incomingEdgeId: edge?.id ?? null,
    } as LoopRunNode;
  });
}

function runOf(overrides: Partial<LoopRun>): LoopRun {
  return {
    id: RUN_ID,
    workItemId: "wi-1",
    loopTemplateId: "tmpl-1",
    templateVersion: 3,
    status: LoopRunStatus.Running,
    currentNodeId: null,
    isPaused: false,
    nodeExecutionCount: 0,
    hasLocalGitState: true,
    startedAt: "2026-06-01T10:00:00Z",
    completedAt: null,
    totalInputTokens: 182000,
    totalOutputTokens: 24000,
    totalCostUsd: 3.42,
    nodes: [],
    ...overrides,
  } as LoopRun;
}

const workItem = (overrides: Partial<WorkItem>): WorkItem =>
  ({
    id: "wi-1",
    title: "Add the export button",
    description: "",
    status: WorkItemStatus.Running,
    priority: 0,
    tags: [],
    loopTemplateId: "tmpl-1",
    loopTemplateVersion: "v3",
    repositoryId: "repo-1",
    currentLoopRunId: RUN_ID,
    latestLoopRunId: RUN_ID,
    dependencyIds: [],
    dependentIds: [],
    ...overrides,
  }) as WorkItem;

const S = LoopRunNodeStatus;

interface Scenario {
  run: LoopRun;
  workItem: WorkItem;
}

function Runs({ run, workItem: item }: Scenario) {
  return (
    // Like the modal: a tab panel in a column of fixed height, so a tall detail has to scroll.
    <div style={{ width: 960, height: 520, display: "flex", flexDirection: "column" }}>
      <section className="wiv2-tabpanel">
        <RunsPanel
          workItem={item}
          runs={[run]}
          progressText=""
          readVersionGraph={() => Promise.resolve(graph)}
          onCleanupBacklog={fn()}
          onDeleteRun={fn()}
          onCancelRun={fn()}
          onPauseRun={fn()}
          onHalt={fn()}
        />
      </section>
    </div>
  );
}

const meta = {
  title: "WorkItem/RunsPanel",
  component: Runs,
  beforeEach: ({ args }) => {
    spyOn(loopRunService, "getById").mockResolvedValue(args.run);
    spyOn(loopRunService, "getChecks").mockResolvedValue({
      executions: [],
      requests: [],
      currentError: null,
      warnings: [],
      definitionWarnings: [],
    });
  },
} satisfies Meta<typeof Runs>;
export default meta;
type Story = StoryObj<typeof meta>;

// The map draws after React Flow has measured its nodes, which takes a moment in a cold browser.
const mapReady = async (root: HTMLElement) => {
  await waitFor(() => expect(root.querySelectorAll(".wiv2-run-map .loop-node")).toHaveLength(6), {
    timeout: 10000,
  });
  await waitFor(() =>
    expect(root.querySelector(".wiv2-run-map .react-flow")).toHaveAttribute(
      "data-highlighting",
      "path",
    ),
  );
  // The detail is taller than the panel; the map must keep its height rather than shrink.
  await expect(mapHeight(root)).toBeGreaterThanOrEqual(250);
};
const mapHeight = (root: HTMLElement) =>
  root.querySelector(".wiv2-run-map")!.getBoundingClientRect().height;
const nodesMarked = (root: HTMLElement, role: "visited" | "current") =>
  [...root.querySelectorAll(`.wiv2-run-map .loop-node[data-hl='${role}']`)].map(
    (el) => el.querySelector(".loop-node-label")?.textContent,
  );
const countBadges = (root: HTMLElement) =>
  [...root.querySelectorAll(".wiv2-run-map .loop-node-visits")].map((el) => el.textContent);

/** The AI node is working: the path so far is marked and Build, where the run is, stands apart. */
export const Running: Story = {
  args: {
    workItem: workItem({}),
    run: runOf({
      currentNodeId: "build",
      nodes: visits(["start", S.Succeeded], ["plan", S.Succeeded], ["build", S.Running]),
    }),
  },
  play: async ({ canvasElement }) => {
    await mapReady(canvasElement);
    await expect(nodesMarked(canvasElement, "current")).toEqual(["Build"]);
    await expect(nodesMarked(canvasElement, "visited")).toEqual(["Start", "Plan"]);
    await expect(countBadges(canvasElement)).toEqual([]);
    // Nothing to retry mid-node, and the rare actions are behind the menu.
    await expect(within(canvasElement).queryByRole("link")).toBeNull();
    await expect(within(canvasElement).queryByRole("button", { name: /abandon run/i })).toBeNull();
  },
};

/** Parked on a person: the run waits at Plan, and only that node offers Retry. */
export const Parked: Story = {
  args: {
    workItem: workItem({ status: WorkItemStatus.HumanFeedback }),
    run: runOf({
      status: LoopRunStatus.WaitingHuman,
      currentNodeId: "plan",
      nodes: visits(["start", S.Succeeded], ["plan", S.WaitingHuman]),
    }),
  },
  play: async ({ canvasElement }) => {
    await mapReady(canvasElement);
    await expect(nodesMarked(canvasElement, "current")).toEqual(["Plan"]);
    await expect(nodesMarked(canvasElement, "visited")).toEqual(["Start"]);
    await expect(
      within(canvasElement).getAllByRole("button", { name: "Retry from this node" }),
    ).toHaveLength(1);
  },
};

/** A node failed: Retry and Resume sit on it alone, not on the completed nodes before it. */
export const Failed: Story = {
  args: {
    workItem: workItem({
      status: WorkItemStatus.HumanFeedback,
      humanFeedbackReason: "Node Failed",
    }),
    run: runOf({
      status: LoopRunStatus.WaitingHuman,
      humanFeedbackReason: "Node Failed",
      currentNodeId: "test",
      nodes: visits(
        ["start", S.Succeeded],
        ["plan", S.Succeeded],
        ["build", S.Succeeded],
        ["test", S.Failed],
      ),
    }),
  },
  play: async ({ canvasElement }) => {
    await mapReady(canvasElement);
    await expect(mapHeight(canvasElement)).toBeGreaterThanOrEqual(200);
    await expect(nodesMarked(canvasElement, "current")).toEqual(["Run tests"]);
    await expect(nodesMarked(canvasElement, "visited")).toEqual(["Start", "Plan", "Build"]);
    const canvas = within(canvasElement);
    const retry = canvas.getByRole("button", { name: "Retry from this node" });
    await expect(retry.closest(".wiv2-node")).toHaveTextContent("Run tests");
    await expect(canvas.getAllByRole("button", { name: "Retry from this node" })).toHaveLength(1);
  },
};

/** Tests failed twice and sent the run back to Build: Build and Run tests carry ×3, and a click scrolls to the latest. */
export const WentThroughACycle: Story = {
  args: {
    workItem: workItem({ status: WorkItemStatus.Done }),
    run: runOf({
      status: LoopRunStatus.Completed,
      completedAt: "2026-06-01T11:00:00Z",
      currentNodeId: "cleanup",
      nodes: visits(
        ["start", S.Succeeded],
        ["plan", S.Succeeded],
        ["build", S.Succeeded],
        ["test", S.Failed],
        ["build", S.Succeeded],
        ["test", S.Failed],
        ["build", S.Succeeded],
        ["test", S.Succeeded],
        ["cleanup", S.Succeeded],
      ),
    }),
  },
  play: async ({ canvasElement }) => {
    await mapReady(canvasElement);
    await expect(countBadges(canvasElement)).toEqual(["×3", "×3"]);
    await expect(nodesMarked(canvasElement, "current")).toEqual(["Cleanup"]);
    await expect(nodesMarked(canvasElement, "visited")).toEqual([
      "Start",
      "Plan",
      "Build",
      "Run tests",
    ]);
    // The unvisited node is dimmed; the ones on the path are not.
    const dimmed = [
      ...canvasElement.querySelectorAll<HTMLElement>(".wiv2-run-map .loop-node"),
    ].find((el) => el.textContent?.includes("Never visited"))!;
    await waitFor(() => expect(Number(getComputedStyle(dimmed).opacity)).toBeLessThan(0.5));
    // No retry on a run that ended.
    await expect(within(canvasElement).queryByRole("button", { name: /retry/i })).toBeNull();
    // Expanding opens the same map larger.
    await userEvent.click(within(canvasElement).getByRole("button", { name: "Expand" }));
    await expect(await within(canvasElement).findByRole("dialog")).toBeInTheDocument();
  },
};

/** The enlarged map is a modal: focus moves into it, Tab stays inside, and focus returns to Expand however it closes. */
export const EnlargedMap: Story = {
  args: WentThroughACycle.args,
  play: async ({ canvasElement }) => {
    await mapReady(canvasElement);
    const canvas = within(canvasElement);
    const expand = canvas.getByRole("button", { name: "Expand" });

    await userEvent.click(expand);
    const dialog = await canvas.findByRole("dialog");
    const close = within(dialog).getByRole("button", { name: "Close map" });
    // The enlarged canvas fills the overlay.
    const flowBox = dialog.querySelector(".react-flow")!.getBoundingClientRect();
    await expect(flowBox.height).toBeGreaterThan(dialog.getBoundingClientRect().height * 0.8);
    await waitFor(() => expect(close).toHaveFocus());
    // Tabbing around the whole dialog never leaves it.
    for (let i = 0; i < 12; i++) {
      await userEvent.tab();
      await expect(dialog.contains(document.activeElement)).toBe(true);
    }
    await userEvent.tab({ shift: true });
    await expect(dialog.contains(document.activeElement)).toBe(true);

    // Escape closes it, and focus goes back to Expand.
    await userEvent.keyboard("{Escape}");
    await waitFor(() => expect(canvas.queryByRole("dialog")).toBeNull());
    await expect(expand).toHaveFocus();

    // So does Close map.
    await userEvent.click(expand);
    await userEvent.click(await canvas.findByRole("button", { name: "Close map" }));
    await waitFor(() => expect(canvas.queryByRole("dialog")).toBeNull());
    await expect(expand).toHaveFocus();

    // And so does clicking the dimmed page around it.
    await userEvent.click(expand);
    const shown = await canvas.findByRole("dialog");
    const backdrop = shown.parentElement!;
    await expect(backdrop).toHaveClass("modal-overlay");
    await userEvent.pointer({
      keys: "[MouseLeft]",
      target: backdrop,
      coords: { clientX: 2, clientY: 2 },
    });
    await waitFor(() => expect(canvas.queryByRole("dialog")).toBeNull());
    await expect(expand).toHaveFocus();

    // And so does clicking a node.
    await userEvent.click(expand);
    const open = await canvas.findByRole("dialog");
    await waitFor(() => expect(open.querySelectorAll(".loop-node")).toHaveLength(6));
    const build = [...open.querySelectorAll<HTMLElement>(".loop-node")].find((n) =>
      n.textContent?.includes("Build"),
    )!;
    await userEvent.click(build);
    await waitFor(() => expect(canvas.queryByRole("dialog")).toBeNull());
    await expect(expand).toHaveFocus();
  },
};
