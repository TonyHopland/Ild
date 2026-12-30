import type { Node } from "@xyflow/react";
import { nodeStyleOf } from "../../../utils/nodeStyles";
import {
  templateToNodes,
  templateToEdges,
  nodesToLoopNodes,
  storedPushes,
  edgesToLoopNodeEdges,
  groupIdOf,
  isGroupNode,
} from "../../../utils/loopGraphConverter";
import { serializeForExport } from "../../../utils/loopTemplateExport";
import { type LoopTemplate, NodeType } from "../../../types";
import type { SessionPlaceholderUsage } from "../types";
import { isTemplatedSessionName } from "./sessionPlaceholder";
import { unsavedFingerprint } from "./unsavedFingerprint";

/**
 * The fingerprint of `template` as the canvas holds it right after opening it,
 * so it can be told apart from a canvas that has been edited since.
 */
export function canvasFingerprintOf(template: LoopTemplate): string {
  return unsavedFingerprint(
    serializeForExport({
      ...template,
      nodes: nodesToLoopNodes(templateToNodes(template), storedPushes(template.nodes)),
      edges: edgesToLoopNodeEdges(templateToEdges(template)),
    }),
  );
}

export function miniMapColor(node: Node): string {
  return isGroupNode(node)
    ? "var(--node-group)"
    : nodeStyleOf((node.data as { type: string }).type).border;
}

export const paletteItems = [
  { type: NodeType.Start, label: "Start" },
  { type: NodeType.Cmd, label: "Cmd" },
  { type: NodeType.AI, label: "AI" },
  { type: NodeType.Human, label: "Human" },
  { type: NodeType.Prompt, label: "Prompt" },
  { type: NodeType.SetVariable, label: "Set Variable" },
  { type: NodeType.Check, label: "Check" },
  { type: NodeType.PR, label: "PR" },
  { type: NodeType.Condition, label: "Condition" },
  { type: NodeType.Cleanup, label: "Cleanup" },
];

// React Flow's default is Ctrl/Cmd only. Shift also draws the selection box, which
// skips whatever has its `nokey` class, so a Shift+click on a node stays a click.
export const multiSelectionKeys = ["Shift", "Meta", "Control"];

export const readOnlyTitle = "Old versions can't be edited";

export type GroupPrompt = { kind: "name"; name: string } | { kind: "message" };

/** Why Group cannot frame the selection yet, when `groupable` of its nodes are free. */
export function groupSelectionHelp(nodes: Node[], groupable: number): string {
  const grouped = nodes.some(
    (node) => node.selected && !node.hidden && !isGroupNode(node) && groupIdOf(node) !== undefined,
  );
  const howTo = "Shift+click the nodes you want to group, or Shift+drag around them.";
  if (!grouped) return howTo;
  return groupable === 0
    ? "The selected nodes are already in a group."
    : `Some selected nodes are already in a group. ${howTo}`;
}

export function collectSessionPlaceholderUsages(nodes: Node[]): SessionPlaceholderUsage[] {
  const counts = new Map<string, number>();

  for (const node of nodes) {
    const data = node.data as { type?: string; config?: Record<string, unknown> };
    if (data.type !== NodeType.AI) continue;

    const config = data.config || {};
    const rawPlaceholder =
      typeof config.sessionPlaceholder === "string" ? config.sessionPlaceholder : "";
    const placeholder = rawPlaceholder.trim();
    if (!placeholder) continue;

    counts.set(placeholder, (counts.get(placeholder) ?? 0) + 1);
  }

  // Lanes are keyed by the authored string, template and all. That is the right
  // key: two nodes naming "ticket_{{Var.n}}" do share a session at run time (one
  // per value of n), and two different templates never do. A templated lane is
  // flagged rather than rewritten, so the picker can say it expands per run
  // instead of pretending it is one conversation.
  return Array.from(counts.entries())
    .map(([name, count]) => ({ name, count, templated: isTemplatedSessionName(name) }))
    .sort((left, right) => left.name.localeCompare(right.name));
}
