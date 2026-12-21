import dagre from "@dagrejs/dagre";
import type { Edge, Node } from "@xyflow/react";
import {
  COLLAPSED_GROUP_SIZE,
  groupIdOf,
  groupNodeId,
  groupNodesById,
  isGroupNode,
  layoutGroups,
  sizeOf,
  type LoopGroupData,
} from "./loopGraphConverter";

export type NodePositions = Map<string, { x: number; y: number }>;

/** Where every node is now, to put it back after a layout. */
export function snapshotPositions(nodes: Node[]): NodePositions {
  return new Map(
    nodes.filter((node) => !isGroupNode(node)).map((node) => [node.id, { ...node.position }]),
  );
}

/** Puts the nodes of `positions` back where they were. */
export function restorePositions(nodes: Node[], positions: NodePositions): Node[] {
  return layoutGroups(
    nodes.map((node) => {
      const saved = positions.get(node.id);
      return saved ? { ...node, position: { ...saved } } : node;
    }),
  );
}

/**
 * Lays the graph out left to right. A collapsed group is laid out as the one
 * box it is drawn as, and its members move together; the members of an expanded
 * group are laid out one by one.
 */
export function tidyUp(nodes: Node[], edges: Edge[]): Node[] {
  const groups = groupNodesById(nodes);
  const unitOf = (node: Node): string => {
    const groupId = groupIdOf(node);
    const frame = groupId === undefined ? undefined : groups.get(groupId);
    return frame && (frame.data as LoopGroupData).collapsed ? groupNodeId(groupId!) : node.id;
  };

  const graph = new dagre.graphlib.Graph();
  graph.setGraph({ rankdir: "LR", nodesep: 36, ranksep: 64, marginx: 40, marginy: 40 });
  graph.setDefaultEdgeLabel(() => ({}));

  const members = nodes.filter((node) => !isGroupNode(node));
  for (const node of members) {
    const unit = unitOf(node);
    if (graph.hasNode(unit)) continue;
    const size = unit === node.id ? sizeOf(node) : COLLAPSED_GROUP_SIZE;
    graph.setNode(unit, { width: size.width, height: size.height });
  }
  const byId = new Map(members.map((node) => [node.id, node]));
  for (const edge of edges) {
    const source = byId.get(edge.source);
    const target = byId.get(edge.target);
    if (!source || !target) continue;
    const from = unitOf(source);
    const to = unitOf(target);
    if (from !== to) graph.setEdge(from, to);
  }

  dagre.layout(graph);

  // A collapsed group's members keep their arrangement and move by how far its box moved.
  const boxes = new Map(
    layoutGroups(nodes)
      .filter(isGroupNode)
      .map((node) => [node.id, node]),
  );
  return layoutGroups(
    nodes.map((node) => {
      if (isGroupNode(node)) return node;
      const unit = unitOf(node);
      const placed = graph.node(unit);
      if (unit === node.id) {
        const size = sizeOf(node);
        return {
          ...node,
          position: { x: placed.x - size.width / 2, y: placed.y - size.height / 2 },
        };
      }
      const box = boxes.get(unit)!;
      const dx = placed.x - COLLAPSED_GROUP_SIZE.width / 2 - box.position.x;
      const dy = placed.y - COLLAPSED_GROUP_SIZE.height / 2 - box.position.y;
      return { ...node, position: { x: node.position.x + dx, y: node.position.y + dy } };
    }),
  );
}
