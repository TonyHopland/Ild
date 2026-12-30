import { NodeType } from "../types";

export interface NodeStyle {
  bg: string;
  border: string;
  icon: string;
}

const nodeStyles: Record<string, NodeStyle> = {
  [NodeType.Start]: {
    bg: "var(--node-start-bg)",
    border: "var(--node-start-border)",
    icon: "\u25B6",
  },
  [NodeType.Cmd]: {
    bg: "var(--node-cmd-bg)",
    border: "var(--node-cmd-border)",
    icon: "\u2699",
  },
  [NodeType.AI]: {
    bg: "var(--node-ai-bg)",
    border: "var(--node-ai-border)",
    icon: "\uD83E\uDD16",
  },
  [NodeType.Human]: {
    bg: "var(--node-human-bg)",
    border: "var(--node-human-border)",
    icon: "\uD83D\uDC64",
  },
  [NodeType.Prompt]: {
    bg: "var(--node-prompt-bg)",
    border: "var(--node-prompt-border)",
    icon: "\u270E",
  },
  [NodeType.SetVariable]: {
    bg: "var(--node-set-variable-bg)",
    border: "var(--node-set-variable-border)",
    icon: "\u2254",
  },
  [NodeType.Check]: {
    bg: "var(--node-check-bg)",
    border: "var(--node-check-border)",
    icon: "✓",
  },
  [NodeType.PR]: {
    bg: "var(--node-pr-bg)",
    border: "var(--node-pr-border)",
    icon: "\uD83D\uDD01",
  },
  [NodeType.Condition]: {
    bg: "var(--node-condition-bg)",
    border: "var(--node-condition-border)",
    icon: "\u25C7",
  },
  [NodeType.Cleanup]: {
    bg: "var(--node-cleanup-bg)",
    border: "var(--node-cleanup-border)",
    icon: "\uD83E\uDDD9",
  },
};

/** How a node of `type` looks on the canvas; an unknown type looks like a Cmd node. */
export function nodeStyleOf(type: string): NodeStyle {
  return nodeStyles[type] ?? nodeStyles[NodeType.Cmd];
}

/** The canvas icon of a node of `type`; undefined for a type the canvas does not know. */
export function nodeIconOf(type: string): string | undefined {
  return nodeStyles[type]?.icon;
}
