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
import { restorePositions, type NodePositions } from "./autoLayout";

/** The group node that `node` is hidden inside, when that group is collapsed. */
function collapsedGroupOf(node: Node, groups: Map<string, Node>): string | undefined {
  const id = groupIdOf(node);
  if (id === undefined) return undefined;
  const frame = groups.get(id);
  return frame && (frame.data as LoopGroupData).collapsed ? frame.id : undefined;
}

/** The box that stands for each node hidden inside a collapsed group. */
export function collapsedBoxes(nodes: Node[]): Map<string, string> {
  const groups = groupNodesById(nodes);
  const boxOf = new Map<string, string>();
  for (const node of nodes) {
    const box = isGroupNode(node) ? undefined : collapsedGroupOf(node, groups);
    if (box) boxOf.set(node.id, box);
  }
  return boxOf;
}

/**
 * The edges as the canvas draws them: an edge into or out of a collapsed group
 * attaches to the group's box, and an edge between two members of one collapsed
 * group is left out. A line that stands for several edges can't be selected or
 * deleted. `merged` holds, by the id of each such line, the ids of its edges.
 * The edges in state are untouched, so saving is unchanged.
 */
export function displayLines(
  nodes: Node[],
  edges: Edge[],
): { edges: Edge[]; merged: ReadonlyMap<string, readonly string[]> } {
  const boxOf = collapsedBoxes(nodes);
  const merged = new Map<string, string[]>();
  if (boxOf.size === 0) return { edges, merged };

  // Where in `shown` the line of each kind into a box is.
  const lines = new Map<string, number>();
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
    const line = lines.get(key);
    if (line !== undefined) {
      // A change to this line would reach only one of the edges it stands for.
      shown[line] = { ...shown[line], selectable: false, deletable: false, selected: false };
      const { id } = shown[line];
      merged.set(id, [...(merged.get(id) ?? [id]), edge.id]);
      continue;
    }
    lines.set(key, shown.length);
    shown.push({ ...edge, source, target });
  }
  return { edges: shown, merged };
}

/** The edges of `displayLines`. */
export function displayEdges(nodes: Node[], edges: Edge[]): Edge[] {
  return displayLines(nodes, edges).edges;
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

/** How far a node was moved to make room for an opened group. */
export type RoomPushes = Record<string, { dx: number; dy: number }>;

/** The clear space left between an opened frame and what was pushed aside. */
export const ROOM_GAP = 32;

interface Rect {
  left: number;
  top: number;
  right: number;
  bottom: number;
}

const overlaps = (a: Rect, b: Rect) =>
  a.left < b.right && a.right > b.left && a.top < b.bottom && a.bottom > b.top;

/**
 * Takes each node that `changes` move out of `pushes`: a node moved by hand stays
 * where it was put when a group closes.
 */
export function forgetMovedPushes(
  pushes: Map<string, RoomPushes>,
  changes: readonly NodeChange[],
  nodes: Node[],
): void {
  const byId = new Map(nodes.map((node) => [node.id, node]));
  const moved = changes.flatMap((change) => {
    if (change.type !== "position" || !change.position) return [];
    const at = byId.get(change.id)?.position;
    return at && (at.x !== change.position.x || at.y !== change.position.y) ? [change.id] : [];
  });
  for (const [groupId, record] of pushes) {
    if (!moved.some((id) => record[id])) continue;
    const rest = { ...record };
    for (const id of moved) delete rest[id];
    pushes.set(groupId, rest);
  }
}

/**
 * Makes room for the opened group `groupId`. The things drawn (loose nodes,
 * collapsed boxes, other open frames) are placed one at a time from the top
 * left. One that the frame, or a thing already moved, lies over is moved right or
 * down, whichever is the shorter way, until it is clear of the frame and of all
 * placed before it. So each thing moved ends clear of the frame and of
 * everything else, and anything neither of those reaches stays where it was,
 * also if it already lay over another. Returns the nodes and how far each node
 * was moved, for `moveBack` to undo when the group closes.
 */
export function makeRoom(nodes: Node[], groupId: string): { nodes: Node[]; pushes: RoomPushes } {
  const frame = groupNodesById(nodes).get(groupId);
  if (!frame) return { nodes, pushes: {} };

  const rectOf = (node: Node): Rect => {
    const size = isGroupNode(node)
      ? { width: node.width ?? 0, height: node.height ?? 0 }
      : sizeOf(node);
    return {
      left: node.position.x,
      top: node.position.y,
      right: node.position.x + size.width,
      bottom: node.position.y + size.height,
    };
  };

  // What is drawn on the canvas: loose nodes, and each other group's frame or box.
  interface Item {
    rect: Rect;
    ids: string[];
  }
  const membersOf = new Map<string, string[]>();
  for (const node of nodes) {
    const id = groupIdOf(node);
    if (id !== undefined && !isGroupNode(node))
      membersOf.set(id, [...(membersOf.get(id) ?? []), node.id]);
  }
  const items: Item[] = [];
  for (const node of nodes) {
    if (node === frame || node.hidden) continue;
    if (isGroupNode(node)) {
      const other = (node.data as LoopGroupData).groupId;
      items.push({ rect: rectOf(node), ids: membersOf.get(other) ?? [] });
    } else if (groupIdOf(node) === undefined) {
      items.push({ rect: rectOf(node), ids: [node.id] });
    }
  }

  const pushes: RoomPushes = {};
  const frameRect = rectOf(frame);
  const placed: Rect[] = [];
  const moved: Rect[] = [frameRect];
  items.sort((a, b) => a.rect.left + a.rect.top - (b.rect.left + b.rect.top));
  for (const item of items) {
    let { rect } = item;
    if (moved.some((other) => overlaps(rect, other))) {
      // It only goes right and down, so what it has passed is not met again.
      let blocker: Rect | undefined;
      let dx = 0;
      let dy = 0;
      while ((blocker = [frameRect, ...placed].find((other) => overlaps(rect, other)))) {
        const right = blocker.right + ROOM_GAP - rect.left;
        const down = blocker.bottom + ROOM_GAP - rect.top;
        const x = right <= down ? right : 0;
        const y = right <= down ? 0 : down;
        rect = {
          left: rect.left + x,
          right: rect.right + x,
          top: rect.top + y,
          bottom: rect.bottom + y,
        };
        dx += x;
        dy += y;
      }
      moved.push(rect);
      for (const id of item.ids) pushes[id] = { dx, dy };
    }
    placed.push(rect);
  }
  if (Object.keys(pushes).length === 0) return { nodes, pushes };

  return {
    nodes: layoutGroups(
      nodes.map((node) =>
        pushes[node.id] && !isGroupNode(node)
          ? {
              ...node,
              position: {
                x: node.position.x + pushes[node.id].dx,
                y: node.position.y + pushes[node.id].dy,
              },
            }
          : node,
      ),
    ),
    pushes,
  };
}

/** Puts back what `makeRoom` pushed aside, once the group is closed again. */
export function moveBack(nodes: Node[], pushes: RoomPushes): Node[] {
  if (Object.keys(pushes).length === 0) return nodes;
  return layoutGroups(
    nodes.map((node) =>
      pushes[node.id] && !isGroupNode(node)
        ? {
            ...node,
            position: {
              x: node.position.x - pushes[node.id].dx,
              y: node.position.y - pushes[node.id].dy,
            },
          }
        : node,
    ),
  );
}

/**
 * The nodes with the group opened. Its frame is larger than its box, so what it
 * would cover is pushed aside, just far enough, and noted in `pushes` to be put
 * back on closing. Nothing else moves.
 */
export function openGroupWithRoom(
  nodes: Node[],
  groupId: string,
  pushes: Map<string, RoomPushes>,
): Node[] {
  const room = makeRoom(updateGroup(nodes, groupId, { collapsed: false }), groupId);
  // A closed group has nothing to put back, so this is always a fresh record.
  if (Object.keys(room.pushes).length > 0) pushes.set(groupId, room.pushes);
  else pushes.delete(groupId);
  return room.nodes;
}

/**
 * The nodes with the group collapsed and everything pushed aside put back, then
 * room made again for the groups still open. Putting back only what this group
 * pushed could land it on what another one has moved since.
 */
export function closeGroupAndMoveBack(
  nodes: Node[],
  groupId: string,
  pushes: Map<string, RoomPushes>,
): Node[] {
  let closed = updateGroup(nodes, groupId, { collapsed: true });
  for (const pushed of pushes.values()) closed = moveBack(closed, pushed);
  pushes.clear();
  return makeRoomForOpenGroups(closed, pushes);
}

/**
 * Makes room for every group that is open, noting in `pushes` how far each
 * group pushed each node, so that closing the group puts them back. For after
 * something has moved nodes under a group that is open: closing another group,
 * or Undo layout. Given `only`, just those groups make room.
 */
export function makeRoomForOpenGroups(
  nodes: Node[],
  pushes: Map<string, RoomPushes>,
  only?: ReadonlySet<string>,
): Node[] {
  let result = nodes;
  for (const frame of groupNodesById(nodes).values()) {
    const data = frame.data as LoopGroupData;
    if (data.collapsed || (only && !only.has(data.groupId))) continue;
    const room = makeRoom(result, data.groupId);
    if (Object.keys(room.pushes).length === 0) continue;
    const merged: RoomPushes = { ...pushes.get(data.groupId) };
    for (const [id, push] of Object.entries(room.pushes)) {
      merged[id] = { dx: (merged[id]?.dx ?? 0) + push.dx, dy: (merged[id]?.dy ?? 0) + push.dy };
    }
    pushes.set(data.groupId, merged);
    result = room.nodes;
  }
  return result;
}

/** What Undo layout goes back to. */
export interface LayoutUndo {
  positions: NodePositions;
  /** What the groups open then had pushed aside. */
  pushes: Map<string, RoomPushes>;
  /** The groups collapsed then. */
  closed: ReadonlySet<string>;
}

/**
 * The nodes as they were before the layout, with the groups open or collapsed as
 * they are now. `pushes` is replaced by what the open groups now hold aside.
 */
export function restoreLayout(
  nodes: Node[],
  undo: LayoutUndo,
  pushes: Map<string, RoomPushes>,
): Node[] {
  const groups = groupNodesById(nodes);
  let restored = restorePositions(nodes, undo.positions);
  let movedBack = false;
  pushes.clear();
  for (const [groupId, pushed] of undo.pushes) {
    const frame = groups.get(groupId);
    if (!frame) continue;
    // Closed since: what it had pushed aside goes back.
    if ((frame.data as LoopGroupData).collapsed) {
      restored = moveBack(restored, pushed);
      movedBack = true;
    } else pushes.set(groupId, pushed);
  }
  // Moving back can leave a node under any open group. Otherwise only the groups
  // opened since need room, and everything else stays exactly where it was.
  return makeRoomForOpenGroups(restored, pushes, movedBack ? undefined : undo.closed);
}
