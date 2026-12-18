import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, userEvent, waitFor } from "storybook/test";
import { Position, ReactFlow, ReactFlowProvider, type Edge, type Node } from "@xyflow/react";
import "@xyflow/react/dist/style.css";
import "../pages/LoopEditor/LoopEditor.css";
import LoopNodeComponent from "./LoopNodeComponent";
import LoopEdgeComponent from "./LoopEdgeComponent";
import { LoopHighlightLayer, LoopHighlightProvider } from "./LoopHighlightLayer";
import { LOOP_EDGE_TYPE } from "../utils/edgeUtils";

const nodeTypes = { loopNode: LoopNodeComponent };
const edgeTypes = { [LOOP_EDGE_TYPE]: LoopEdgeComponent };

// Sized and given their handles up front so the lines draw without waiting for React Flow to
// measure the nodes, which a headless browser may never do.
const W = 160;
const H = 64;
const handle = (
  id: string,
  type: "source" | "target",
  position: Position,
  x: number,
  y: number,
) => ({
  id,
  type,
  position,
  x,
  y,
  width: 6,
  height: 6,
});
const node = (id: string, type: string, x: number, y: number): Node => ({
  id,
  type: "loopNode",
  position: { x, y },
  width: W,
  height: H,
  handles: [
    handle("target-handle", "target", Position.Left, -3, H / 2 - 3),
    handle("success", "source", Position.Right, W - 3, H / 2 - 3),
    handle("fail", "source", Position.Bottom, W / 2 - 3, H - 3),
    handle("respond", "source", Position.Top, W / 2 - 3, -3),
  ],
  data: { label: id, type },
});
const edge = (
  id: string,
  source: string,
  target: string,
  label: string,
  stroke: string,
  extra: Partial<Edge> = {},
): Edge => ({
  id,
  source,
  target,
  sourceHandle: "success",
  targetHandle: "target-handle",
  type: LOOP_EDGE_TYPE,
  label,
  style: { stroke },
  ...extra,
});

const nodes = [
  node("Plan", "AI", 0, 80),
  node("Build", "AI", 300, 0),
  node("Review", "Human", 300, 160),
  node("Merge", "PR", 600, 80),
];
const edges = [
  edge("plan-build", "Plan", "Build", "success", "#10b981"),
  edge("plan-review", "Plan", "Review", "success", "#10b981"),
  edge("build-merge", "Build", "Merge", "success", "#10b981"),
  edge("review-merge", "Review", "Merge", "failure", "#ef4444"),
  edge("review-plan", "Review", "Plan", "rework", "#f59e0b", { sourceHandle: "respond" }),
];

function LoopCanvas({ selectedId }: { selectedId?: string }) {
  return (
    <div style={{ width: 900, height: 360 }}>
      <ReactFlowProvider>
        <LoopHighlightProvider>
          <ReactFlow
            nodes={nodes.map((n) => (n.id === selectedId ? { ...n, selected: true } : n))}
            edges={edges}
            nodeTypes={nodeTypes}
            edgeTypes={edgeTypes}
            fitView
            nodesDraggable={false}
          >
            <LoopHighlightLayer />
          </ReactFlow>
        </LoopHighlightProvider>
      </ReactFlowProvider>
    </div>
  );
}

// Edges draw only after React Flow has measured the nodes, which takes a moment in a cold browser.
const canvasReady = (root: HTMLElement) =>
  waitFor(
    async () => {
      await expect(root.querySelectorAll(".loop-node")).toHaveLength(4);
      await expect(root.querySelectorAll(".loop-edge")).toHaveLength(5);
    },
    { timeout: 10000 },
  );
const highlightedLines = (root: HTMLElement, direction: "in" | "out") =>
  root.querySelectorAll(`.loop-edge-highlight[data-direction='${direction}']`).length;

const meta = {
  title: "Loop editor/Canvas highlight",
  component: LoopCanvas,
} satisfies Meta<typeof LoopCanvas>;
export default meta;
type Story = StoryObj<typeof meta>;

export const Resting: Story = {
  play: async ({ canvasElement }) => {
    await canvasReady(canvasElement);
    await expect(canvasElement.querySelector("[data-hl]")).toBeNull();
    await expect(canvasElement.querySelector("[data-highlighting]")).toBeNull();
  },
};

/** The pointer is on Plan: its lines and the nodes at their ends are marked, the rest is dimmed. */
export const HoveringANode: Story = {
  play: async ({ canvasElement }) => {
    await canvasReady(canvasElement);
    const plan = [...canvasElement.querySelectorAll<HTMLElement>(".loop-node")].find((n) =>
      n.textContent?.includes("Plan"),
    )!;
    await userEvent.hover(plan);
    await waitFor(() =>
      expect(canvasElement.querySelector(".react-flow")).toHaveAttribute(
        "data-highlighting",
        "node",
      ),
    );
    await expect(plan).toHaveAttribute("data-hl", "active");
    await expect(canvasElement.querySelectorAll(".loop-node[data-hl='end']")).toHaveLength(2);
    await waitFor(() => expect(highlightedLines(canvasElement, "out")).toBe(2));
    await waitFor(() => expect(highlightedLines(canvasElement, "in")).toBe(1));
    const dimmed = canvasElement.querySelector<HTMLElement>(".loop-edge:not([data-hl])")!;
    await waitFor(() => expect(Number(getComputedStyle(dimmed).opacity)).toBeLessThan(0.5));
    await expect(Number(getComputedStyle(dimmed).opacity)).toBeGreaterThan(0.2);
    // Forward arrow sits right of the label text, backward arrow left of it.
    const outLabel = await waitFor(async () => {
      const el = canvasElement.querySelector<HTMLElement>(".loop-edge-label[data-hl='out']");
      await expect(el).not.toBeNull();
      return el!;
    });
    await expect(getComputedStyle(outLabel, "::after").content).toContain("→");
    await expect(getComputedStyle(outLabel, "::before").content).not.toContain("→");
    const inLabel = canvasElement.querySelector<HTMLElement>(".loop-edge-label[data-hl='in']")!;
    await expect(getComputedStyle(inLabel, "::before").content).toContain("←");
    await expect(getComputedStyle(inLabel, "::after").content).not.toContain("←");
    await userEvent.unhover(plan);
    await waitFor(() => expect(canvasElement.querySelector("[data-highlighting]")).toBeNull());
  },
};

/** A selected node keeps its highlight with no pointer on the canvas. */
export const SelectedNode: Story = {
  args: { selectedId: "Merge" },
  play: async ({ canvasElement }) => {
    await canvasReady(canvasElement);
    await waitFor(() =>
      expect(canvasElement.querySelector(".react-flow")).toHaveAttribute(
        "data-highlighting",
        "node",
      ),
    );
    await expect(canvasElement.querySelectorAll(".loop-node[data-hl='active']")).toHaveLength(1);
    await expect(canvasElement.querySelectorAll(".loop-node[data-hl='end']")).toHaveLength(2);
    await waitFor(() => expect(highlightedLines(canvasElement, "in")).toBe(2));
    await expect(highlightedLines(canvasElement, "out")).toBe(0);
  },
};

/** Focusing a node, as the keyboard does, pins its highlight with no pointer involved. */
export const FocusedNode: Story = {
  play: async ({ canvasElement }) => {
    await canvasReady(canvasElement);
    const node = canvasElement.querySelector<HTMLElement>(".react-flow__node")!;
    node.focus();
    await expect(node).toHaveFocus();
    await waitFor(() =>
      expect(canvasElement.querySelector(".react-flow")).toHaveAttribute(
        "data-highlighting",
        "node",
      ),
    );
    await expect(node.querySelector(".loop-node")).toHaveAttribute("data-hl", "active");
  },
};
