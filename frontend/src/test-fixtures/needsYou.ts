import {
  EdgeType,
  LoopRunNodeStatus,
  NodeType,
  WorkItemStatus,
  type LoopNode,
  type LoopNodeEdge,
  type LoopRunNode,
  type WorkItem,
} from "../types";

export const TEMPLATE = { loopTemplateId: "tmpl-1", templateVersion: 4 };
const NOW = Date.now();
export const AGO = (minutes: number) => new Date(NOW - minutes * 60_000).toISOString();

export const node = (id: string, label: string, type = NodeType.AI, config = {}): LoopNode => ({
  id,
  label,
  type,
  config,
});
export const edge = (
  id: string,
  from: string,
  to: string,
  edgeType: EdgeType,
  name?: string,
): LoopNodeEdge => ({ id, sourceNodeId: from, targetNodeId: to, edgeType, name });

export const graph = (review: LoopNode) => ({
  nodes: [node("triage", "Triage"), node("plan", "Plan"), review, node("develop", "Develop")],
  edges: [
    edge("e1", "triage", "plan", EdgeType.OnSuccess),
    edge("e2", "plan", "review", EdgeType.OnSuccess),
    edge("e3", "review", "develop", EdgeType.OnSuccess),
    edge("e4", "review", "plan", EdgeType.Custom, "Needs Work"),
  ],
});

export const reviewNode = node("review", "Review Proposal", NodeType.Human, {
  outputs: [{ name: "OnSuccess", default: true }, { name: "Needs Work" }],
});

export const visited = (...labels: string[]): LoopRunNode[] =>
  labels.map((label, i) => ({
    id: `rn-${i}`,
    nodeId: label.toLowerCase().split(" ")[0],
    nodeLabel: label,
    status: LoopRunNodeStatus.Succeeded,
    effectiveInput: null,
    output: null,
    error: null,
    startedAt: AGO(60 - i * 5),
    completedAt: AGO(58 - i * 5),
    executionCount: 1,
  }));

export function item(id: string, overrides: Partial<WorkItem> = {}): WorkItem {
  return {
    id,
    title: `Proposal ${id}`,
    status: WorkItemStatus.HumanFeedback,
    repositoryId: "repo-1",
    createdAt: AGO(120),
    statusReasonAt: AGO(12),
    humanFeedbackReason: "Human Input Needed",
    humanFeedbackActions: "OnSuccess,Needs Work,OnFailure",
    currentLoopRunId: `run-${id}`,
    latestLoopRunId: `run-${id}`,
    branchName: `ild/wi-${id}`,
    worktreePath: "/work/tree",
    previewState: "stopped",
    ...overrides,
  } as WorkItem;
}
