import {
  EdgeType,
  LoopRunNodeStatus,
  LoopRunStatus,
  NodeType,
  WorkItemStatus,
  type LoopRun,
  type LoopRunNode,
  type WorkItem,
} from "../types";
import type { VersionGraph } from "../components/workitem-v2/useWorkItemDetail";

const RUN_ID = "11111111-aaaa-bbbb-cccc-000000000001";

// start → plan → build → test; a failed test goes back to build, a passed one to cleanup.
export const graph: VersionGraph = {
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

const member = (
  group: { id: string; name: string },
  node: { id: string; type: NodeType; label: string },
  x: number,
  y: number,
) => ({ ...node, config: { __pos: { x, y }, __group: { ...group, collapsed: true } } });

const development = { id: "dev", name: "Development" };
const spare = { id: "spare", name: "Spare" };

// start → plan → [build → test] → cleanup, both groups closed. Either member that fails goes to
// cleanup: two lines the closed box draws as one.
export const groupedGraph: VersionGraph = {
  nodes: [
    graph.nodes[0]!,
    graph.nodes[1]!,
    member(development, { id: "build", type: NodeType.AI, label: "Build" }, 440, 60),
    member(development, { id: "test", type: NodeType.Cmd, label: "Run tests" }, 660, 60),
    {
      id: "cleanup",
      type: NodeType.Cleanup,
      label: "Cleanup",
      config: { __pos: { x: 800, y: 60 } },
    },
    member(spare, { id: "unused", type: NodeType.AI, label: "Never visited" }, 440, 260),
  ],
  edges: [
    ...graph.edges.filter((edge) => ["e-start", "e-plan", "e-build", "e-side"].includes(edge.id)),
    {
      id: "e-give-up",
      sourceNodeId: "build",
      targetNodeId: "cleanup",
      edgeType: EdgeType.OnFailure,
    },
    { id: "e-fail", sourceNodeId: "test", targetNodeId: "cleanup", edgeType: EdgeType.OnFailure },
  ],
};

/** The run's visits in order: each is a node and the status it ended with. */
export const visitsOf =
  (of: VersionGraph) =>
  (...steps: [string, LoopRunNodeStatus][]): LoopRunNode[] => {
    const seen = new Map<string, number>();
    return steps.map(([nodeId, status], i) => {
      const count = (seen.get(nodeId) ?? 0) + 1;
      seen.set(nodeId, count);
      const into = i > 0 ? steps[i - 1][0] : null;
      const edge = of.edges.find((e) => e.sourceNodeId === into && e.targetNodeId === nodeId);
      return {
        id: `rn-${i + 1}`,
        nodeId,
        nodeLabel: of.nodes.find((n) => n.id === nodeId)!.label,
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
  };

export const visits = visitsOf(graph);

export function runOf(overrides: Partial<LoopRun>): LoopRun {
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

export const workItem = (overrides: Partial<WorkItem>): WorkItem =>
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
    ...overrides,
  }) as WorkItem;
