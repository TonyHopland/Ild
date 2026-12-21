import type { Edge, Node, NodeChange } from "@xyflow/react";
import {
  groupIdOf,
  groupNodeId,
  groupNodesById,
  isGroupNode,
  layoutGroups,
  LOOP_GROUP_NODE_TYPE,
  sizeOf,
  type LoopGroupData,
} from "./loopGraphConverter";

/** The group node that `node` is hidden inside, when that group is collapsed. */
function collapsedGroupOf(node: Node, groups: Map<string, Node>): string | undefined {
  const id = groupIdOf(node);
  if (id === undefined) return undefined;
  const frame = groups.get(id);
  return frame && (frame.data as LoopGroupData).collapsed ? frame.id : undefined;
}

/**
 * The edges as the canvas draws them: an edge into or out of a collapsed group
 * attaches to the group's box, and an edge between two members of one collapsed
 * group is left out. The edges in state are untouched, so saving is unchanged.
 */
export function displayEdges(nodes: Node[], edges: Edge[]): Edge[] {
  const groups = groupNodesById(nodes);
  const boxOf = new Map<string, string>();
  for (const node of nodes) {
    const box = isGroupNode(node) ? undefined : collapsedGroupOf(node, groups);
    if (box) boxOf.set(node.id, box);
  }
  if (boxOf.size === 0) return edges;

  const seen = new Set<string>();
  const shown: Edge[] = [];
  for (const edge of edges) {
    const source = boxOf.get(edge.source) ?? edge.source;
    const target = boxOf.get(edge.target) ?? edge.target;
    if (source === edge.source && target === edge.target) {
      shown.push(edge);
      continue;
    }
    if (source === target) continue;
    // Several lines of one kind into the same box read as one.
    const key = `${source}|${target}|${edge.sourceHandle}|${JSON.stringify(edge.data ?? null)}`;
    if (seen.has(key)) continue;
    seen.add(key);
    shown.push({ ...edge, source, target });
  }
  return shown;
}

let groupCounter = 0;

/** A fresh id for a group: unique among the loop's groups, and not meant to be read. */
function newGroupId(nodes: Node[]): string {
  const taken = new Set(
    nodes.filter(isGroupNode).map((node) => (node.data as LoopGroupData).groupId),
  );
  let id: string;
  do {
    groupCounter += 1;
    id = `g-${Date.now().toString(36)}-${groupCounter}`;
  } while (taken.has(id));
  return id;
}

/** The nodes of `ids` that a new group can take: loop nodes not already in a group. */
export function groupableIds(nodes: Node[], ids: readonly string[]): string[] {
  const wanted = new Set(ids);
  return nodes
    .filter((node) => !isGroupNode(node) && wanted.has(node.id) && groupIdOf(node) === undefined)
    .map((node) => node.id);
}

/** Frames the nodes of `ids` in a new, expanded group called `name`. */
export function groupNodes(nodes: Node[], ids: readonly string[], name: string): Node[] {
  const members = new Set(groupableIds(nodes, ids));
  if (members.size === 0) return nodes;
  const groupId = newGroupId(nodes);
  const frame: Node = {
    id: groupNodeId(groupId),
    type: LOOP_GROUP_NODE_TYPE,
    position: { x: 0, y: 0 },
    dragHandle: ".loop-group-drag",
    deletable: false,
    selectable: false,
    data: { groupId, name, collapsed: false, memberCount: members.size } satisfies LoopGroupData,
  };
  const grouped = nodes.map((node) =>
    members.has(node.id) ? { ...node, selected: false, data: { ...node.data, groupId } } : node,
  );
  return layoutGroups([frame, ...grouped]);
}

/** Takes the group apart: its members stay, its frame goes. */
export function ungroup(nodes: Node[], groupId: string): Node[] {
  return layoutGroups(
    nodes
      .filter((node) => !(isGroupNode(node) && (node.data as LoopGroupData).groupId === groupId))
      .map((node) => {
        if (groupIdOf(node) !== groupId) return node;
        const { groupId: _gone, ...data } = node.data as Record<string, unknown>;
        return { ...node, hidden: false, data };
      }),
  );
}

/** Changes what the group's own node says: its name or whether it is collapsed. */
export function updateGroup(
  nodes: Node[],
  groupId: string,
  change: Partial<Pick<LoopGroupData, "name" | "collapsed">>,
): Node[] {
  return layoutGroups(
    nodes.map((node) =>
      isGroupNode(node) && (node.data as LoopGroupData).groupId === groupId
        ? { ...node, data: { ...node.data, ...change } }
        : node,
    ),
  );
}

/**
 * Dragging a group's frame or box moves its members: the group's own position
 * is derived from them. Changes to a group's position become changes to its
 * members', everything else passes through.
 */
export function groupDragsToMembers(changes: NodeChange[], nodes: Node[]): NodeChange[] {
  const byId = new Map(nodes.map((node) => [node.id, node]));
  const result: NodeChange[] = [];
  for (const change of changes) {
    const frame = change.type === "position" ? byId.get(change.id) : undefined;
    if (change.type !== "position" || !frame || !isGroupNode(frame)) {
      result.push(change);
      continue;
    }
    if (!change.position) continue;
    const dx = change.position.x - frame.position.x;
    const dy = change.position.y - frame.position.y;
    const groupId = (frame.data as LoopGroupData).groupId;
    for (const member of nodes) {
      if (groupIdOf(member) !== groupId || isGroupNode(member)) continue;
      result.push({
        id: member.id,
        type: "position",
        dragging: change.dragging,
        position: { x: member.position.x + dx, y: member.position.y + dy },
      });
    }
  }
  return result;
}

/** Whether the frame of `groupId` lies over a node or another group that is shown. */
export function frameOverlapsOthers(nodes: Node[], groupId: string): boolean {
  const frame = groupNodesById(nodes).get(groupId);
  if (!frame) return false;
  const rect = (node: Node) => ({
    left: node.position.x,
    top: node.position.y,
    right: node.position.x + (isGroupNode(node) ? (node.width ?? 0) : sizeOf(node).width),
    bottom: node.position.y + (isGroupNode(node) ? (node.height ?? 0) : sizeOf(node).height),
  });
  const mine = rect(frame);
  return nodes.some((node) => {
    if (node === frame || node.hidden || groupIdOf(node) === groupId) return false;
    const other = rect(node);
    return (
      other.left < mine.right &&
      other.right > mine.left &&
      other.top < mine.bottom &&
      other.bottom > mine.top
    );
  });
}
