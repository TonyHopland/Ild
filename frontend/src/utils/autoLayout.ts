import dagre from "@dagrejs/dagre";
import type { Edge, Node } from "@xyflow/react";
import {
  COLLAPSED_GROUP_SIZE,
  GROUP_HEADER,
  GROUP_PADDING,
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

interface Item {
  id: string;
  width: number;
  height: number;
}

/** Lays `items` out left to right; the top-left corner of each, and the size of the whole. */
function layoutLeftToRight(items: Item[], links: Array<[string, string]>) {
  const graph = new dagre.graphlib.Graph();
  graph.setGraph({ rankdir: "LR", nodesep: 36, ranksep: 64, marginx: 0, marginy: 0 });
  graph.setDefaultEdgeLabel(() => ({}));
  for (const item of items) graph.setNode(item.id, { width: item.width, height: item.height });
  for (const [from, to] of links) {
    if (from !== to && graph.hasNode(from) && graph.hasNode(to)) graph.setEdge(from, to);
  }
  dagre.layout(graph);

  const corners = new Map<string, { x: number; y: number }>();
  let width = 0;
  let height = 0;
  for (const item of items) {
    const placed = graph.node(item.id);
    const x = placed.x - item.width / 2;
    const y = placed.y - item.height / 2;
    corners.set(item.id, { x, y });
    width = Math.max(width, x + item.width);
    height = Math.max(height, y + item.height);
  }
  return { corners, width, height };
}

/**
 * Lays the graph out left to right. A collapsed group is laid out as the one
 * box it is drawn as, and its members move together. An expanded group is laid
 * out inside, then placed as one frame, so no other node lands in it.
 */
export function tidyUp(nodes: Node[], edges: Edge[]): Node[] {
  const groups = groupNodesById(nodes);
  const members = nodes.filter((node) => !isGroupNode(node));
  const byId = new Map(members.map((node) => [node.id, node]));
  const collapsed = (groupId: string) =>
    (groups.get(groupId)?.data as LoopGroupData | undefined)?.collapsed;
  const unitOf = (node: Node): string => {
    const groupId = groupIdOf(node);
    return groupId !== undefined && groups.has(groupId) ? groupNodeId(groupId) : node.id;
  };

  // Inside each expanded group: where its members go, relative to the frame's corner.
  const inside = new Map<
    string,
    { corners: Map<string, { x: number; y: number }>; width: number; height: number }
  >();
  for (const [groupId, frame] of groups) {
    if (collapsed(groupId)) continue;
    const own = members.filter((node) => groupIdOf(node) === groupId);
    const ownIds = new Set(own.map((node) => node.id));
    const layout = layoutLeftToRight(
      own.map((node) => ({ id: node.id, ...sizeOf(node) })),
      edges
        .filter((edge) => ownIds.has(edge.source) && ownIds.has(edge.target))
        .map((edge) => [edge.source, edge.target]),
    );
    inside.set(frame.id, {
      corners: new Map(
        [...layout.corners].map(([id, c]) => [
          id,
          { x: c.x + GROUP_PADDING, y: c.y + GROUP_PADDING + GROUP_HEADER },
        ]),
      ),
      width: layout.width + 2 * GROUP_PADDING,
      height: layout.height + 2 * GROUP_PADDING + GROUP_HEADER,
    });
  }

  const items = new Map<string, Item>();
  for (const node of members) {
    const unit = unitOf(node);
    if (items.has(unit)) continue;
    const frame = inside.get(unit);
    const size = frame ?? (unit === node.id ? sizeOf(node) : COLLAPSED_GROUP_SIZE);
    items.set(unit, { id: unit, width: size.width, height: size.height });
  }
  const outer = layoutLeftToRight(
    [...items.values()],
    edges.flatMap((edge) => {
      const source = byId.get(edge.source);
      const target = byId.get(edge.target);
      return source && target ? [[unitOf(source), unitOf(target)] as [string, string]] : [];
    }),
  );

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
      const corner = outer.corners.get(unit)!;
      const frame = inside.get(unit);
      if (frame) {
        const own = frame.corners.get(node.id)!;
        return { ...node, position: { x: corner.x + own.x, y: corner.y + own.y } };
      }
      if (unit === node.id) return { ...node, position: { ...corner } };
      const box = boxes.get(unit)!;
      return {
        ...node,
        position: {
          x: node.position.x + corner.x - box.position.x,
          y: node.position.y + corner.y - box.position.y,
        },
      };
    }),
  );
}
