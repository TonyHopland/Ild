import type { Node } from "@xyflow/react";
import { isGroupNode } from "./loopGraphConverter";

/** The text a person reads in a node: its label and the top-level text values of its config (prompt, command, ...). */
function searchableText(node: Node): string[] {
  const data = node.data as { label?: unknown; config?: Record<string, unknown> };
  const texts = [typeof data.label === "string" ? data.label : ""];
  for (const [key, value] of Object.entries(data.config ?? {})) {
    if (!key.startsWith("__") && typeof value === "string") texts.push(value);
  }
  return texts;
}

/** The ids of the nodes whose label or text contains `query`, ignoring case, in node order. */
export function findNodes(nodes: Node[], query: string): string[] {
  const needle = query.trim().toLowerCase();
  if (needle === "") return [];
  return nodes
    .filter(
      (node) =>
        !isGroupNode(node) &&
        searchableText(node).some((text) => text.toLowerCase().includes(needle)),
    )
    .map((node) => node.id);
}
