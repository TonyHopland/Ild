import type { Node, Edge } from "@xyflow/react";
import type { LoopTemplate, LoopNodeEdge, LoopNode } from "../types";
import { EdgeType, NodeType } from "../types";
import { LOOP_EDGE_TYPE } from "./edgeUtils";
import type { RoomPushes } from "./loopGroups";

function layoutPosition(index: number): { x: number; y: number } {
  const columns = 2;
  const col = index % columns;
  const row = Math.floor(index / columns);
  return {
    x: 100 + col * 260,
    y: 80 + row * 140,
  };
}

/** The React Flow node type of the frame (or collapsed box) a group is drawn as. */
export const LOOP_GROUP_NODE_TYPE = "loopGroup";

/** What a member node stores under `config.__group`: visual only, the engine ignores it. */
export interface StoredLoopGroup {
  id: string;
  name: string;
  collapsed: boolean;
}

export interface LoopGroupData extends Record<string, unknown> {
  groupId: string;
  name: string;
  collapsed: boolean;
  memberCount: number;
}

export const GROUP_NODE_PREFIX = "group:";
/** Space between a group's members and its frame. */
export const GROUP_PADDING = 32;
/** Room above the members for the frame's title. */
export const GROUP_HEADER = 36;
/** The size of a collapsed group's box. */
export const COLLAPSED_GROUP_SIZE = { width: 240, height: 108 };
/** Used until React Flow has measured a node. */
export const DEFAULT_NODE_SIZE = { width: 180, height: 80 };

export function groupNodeId(groupId: string): string {
  return `${GROUP_NODE_PREFIX}${groupId}`;
}

export function isGroupNode(node: Pick<Node, "type">): boolean {
  return node.type === LOOP_GROUP_NODE_TYPE;
}

/** The id of the group a member node belongs to, if any. */
export function groupIdOf(node: Pick<Node, "data">): string | undefined {
  const id = (node.data as { groupId?: unknown } | undefined)?.groupId;
  return typeof id === "string" ? id : undefined;
}

export function sizeOf(node: Node): { width: number; height: number } {
  return {
    width: node.measured?.width ?? node.width ?? DEFAULT_NODE_SIZE.width,
    height: node.measured?.height ?? node.height ?? DEFAULT_NODE_SIZE.height,
  };
}

function readStoredGroup(config: Record<string, unknown> | undefined): StoredLoopGroup | null {
  const raw = config?.__group as Partial<StoredLoopGroup> | undefined;
  if (!raw || typeof raw !== "object" || typeof raw.id !== "string" || raw.id === "") return null;
  return {
    id: raw.id,
    name: typeof raw.name === "string" ? raw.name : "",
    collapsed: raw.collapsed === true,
  };
}

/** What a pushed node stores under `config.__pushed`: how far each open group moved it. */
type StoredPushes = Record<string, RoomPushes[string]>;

/** What the open groups of a stored loop hold pushed aside, by group id. */
export function storedPushes(nodes: readonly LoopNode[]): Map<string, RoomPushes> {
  const collapsed = new Map<string, boolean>();
  for (const node of nodes) {
    const group = readStoredGroup(node.config as Record<string, unknown> | undefined);
    // As in templateToNodes, the first member of a group says whether it is collapsed.
    if (group && !collapsed.has(group.id)) collapsed.set(group.id, group.collapsed);
  }
  const pushes = new Map<string, RoomPushes>();
  for (const node of nodes) {
    const stored = (node.config as { __pushed?: StoredPushes } | undefined)?.__pushed;
    for (const [groupId, push] of Object.entries(stored ?? {})) {
      if (collapsed.get(groupId) !== false) continue;
      if (typeof push?.dx !== "number" || typeof push.dy !== "number") continue;
      pushes.set(groupId, { ...pushes.get(groupId), [node.id]: { dx: push.dx, dy: push.dy } });
    }
  }
  return pushes;
}

/**
 * Sizes and places every group node from its members: an expanded group is a
 * frame around them, a collapsed one a fixed box centred on where they were,
 * and its members are hidden. Nodes that need no change are returned as they are.
 */
export function layoutGroups(nodes: Node[]): Node[] {
  const members = new Map<string, Node[]>();
  for (const node of nodes) {
    const id = groupIdOf(node);
    if (id === undefined || isGroupNode(node)) continue;
    members.set(id, [...(members.get(id) ?? []), node]);
  }

  const collapsedIds = new Set<string>();
  for (const node of nodes) {
    if (isGroupNode(node) && (node.data as LoopGroupData).collapsed) {
      collapsedIds.add((node.data as LoopGroupData).groupId);
    }
  }

  return nodes.flatMap((node) => {
    if (isGroupNode(node)) {
      const data = node.data as LoopGroupData;
      const own = members.get(data.groupId) ?? [];
      // A group whose last member is gone has nothing left to frame.
      if (own.length === 0) return [];
      const left = Math.min(...own.map((member) => member.position.x));
      const top = Math.min(...own.map((member) => member.position.y));
      const right = Math.max(...own.map((member) => member.position.x + sizeOf(member).width));
      const bottom = Math.max(...own.map((member) => member.position.y + sizeOf(member).height));
      const frame = data.collapsed
        ? {
            position: {
              x: (left + right) / 2 - COLLAPSED_GROUP_SIZE.width / 2,
              y: (top + bottom) / 2 - COLLAPSED_GROUP_SIZE.height / 2,
            },
            width: COLLAPSED_GROUP_SIZE.width,
            height: COLLAPSED_GROUP_SIZE.height,
          }
        : {
            position: { x: left - GROUP_PADDING, y: top - GROUP_PADDING - GROUP_HEADER },
            width: right - left + 2 * GROUP_PADDING,
            height: bottom - top + 2 * GROUP_PADDING + GROUP_HEADER,
          };
      const nextData =
        own.length === data.memberCount ? data : { ...data, memberCount: own.length };
      const unchanged =
        nextData === data &&
        node.position.x === frame.position.x &&
        node.position.y === frame.position.y &&
        node.width === frame.width &&
        node.height === frame.height;
      return [
        unchanged
          ? node
          : {
              ...node,
              data: nextData,
              position: frame.position,
              width: frame.width,
              height: frame.height,
              zIndex: data.collapsed ? 0 : -1,
            },
      ];
    }
    const id = groupIdOf(node);
    const hidden = id !== undefined && collapsedIds.has(id);
    // A node that is hidden must not stay selected: Delete would remove it unseen.
    if (Boolean(node.hidden) === hidden && !(hidden && node.selected)) return [node];
    return [{ ...node, hidden, ...(hidden ? { selected: false } : {}) }];
  });
}

/**
 * The editor's nodes for `template`: one per loop node, and one per group that
 * its nodes name in `config.__group`. A collapsed group hides its members. Pass
 * `groups: false` to get the loop nodes alone, all shown.
 */
export function templateToNodes(
  template: Pick<LoopTemplate, "nodes">,
  options: { groups?: boolean } = {},
): Node[] {
  const withGroups = options.groups !== false;
  const groups = new Map<string, StoredLoopGroup>();
  const nodes: Node[] = template.nodes.map((node, index) => {
    const config = node.config as
      | (Record<string, unknown> & { __pos?: { x: number; y: number } })
      | undefined;
    const saved = config?.__pos;
    const pos =
      saved && typeof saved.x === "number" && typeof saved.y === "number"
        ? { x: saved.x, y: saved.y }
        : layoutPosition(index);
    const group = readStoredGroup(config);
    // The group the first of its members states is the group's name and state.
    if (group && !groups.has(group.id)) groups.set(group.id, group);
    const {
      __group: _group,
      __pushed: _pushed,
      ...rest
    } = (config ?? {}) as Record<string, unknown>;
    return {
      id: node.id,
      type: "loopNode",
      position: pos,
      data: {
        label: node.label,
        type: node.type,
        config: config && ("__group" in config || "__pushed" in config) ? rest : node.config,
        ...(withGroups && group ? { groupId: group.id } : {}),
      },
    };
  });
  if (!withGroups || groups.size === 0) return nodes;

  const frames: Node[] = [...groups.values()].map((group) => ({
    id: groupNodeId(group.id),
    type: LOOP_GROUP_NODE_TYPE,
    position: { x: 0, y: 0 },
    dragHandle: ".loop-group-drag",
    deletable: false,
    selectable: false,
    data: {
      groupId: group.id,
      name: group.name,
      collapsed: group.collapsed,
      memberCount: 0,
    } satisfies LoopGroupData,
  }));
  return layoutGroups([...frames, ...nodes]);
}

export function templateToEdges(template: Pick<LoopTemplate, "edges">): Edge[] {
  return template.edges.map((edge) => {
    const strokeStyle =
      edge.edgeType === EdgeType.OnSuccess
        ? { stroke: "var(--edge-success)" as const }
        : edge.edgeType === EdgeType.OnFailure
          ? { stroke: "var(--edge-failure)" as const, strokeDasharray: "8 4" as const }
          : { stroke: "var(--edge-custom)" as const, strokeDasharray: "4 4" as const };

    // Custom edges read by their name so overlapping outlets stay readable;
    // default/fallback edges keep their fixed role labels.
    const label =
      edge.edgeType === EdgeType.OnSuccess
        ? "success"
        : edge.edgeType === EdgeType.OnFailure
          ? "failure"
          : edge.name?.trim() || "custom";

    // The Custom edge of every named output (a PR node's reserved outputs, a
    // Condition's cases and default, a Human/AI node's own outputs) leaves the
    // single "respond" handle.
    const sourceHandle =
      edge.edgeType === EdgeType.OnSuccess
        ? "success"
        : edge.edgeType === EdgeType.OnFailure
          ? "fail"
          : "respond";

    return {
      id: edge.id,
      source: edge.sourceNodeId,
      target: edge.targetNodeId,
      sourceHandle,
      targetHandle: "target-handle",
      type: LOOP_EDGE_TYPE,
      data: {
        edgeType: edge.edgeType,
        name: edge.name ?? null,
      },
      animated: edge.edgeType === EdgeType.OnSuccess,
      style: strokeStyle,
      label,
    };
  });
}

export function edgesToLoopNodeEdges(edges: Edge[]): LoopNodeEdge[] {
  return edges.map((edge) => {
    const data = edge.data as { edgeType?: EdgeType; name?: string | null };
    const edgeType = data?.edgeType;
    if (!edgeType) {
      throw new Error(
        `Edge "${edge.id}" is missing edgeType in data. This usually means edge.data was lost during React Flow state management.`,
      );
    }
    return {
      id: edge.id,
      sourceNodeId: edge.source,
      targetNodeId: edge.target,
      edgeType,
      name: edgeType === EdgeType.Custom ? (data?.name ?? null) : null,
    };
  });
}

/** The group nodes of `nodes`, by group id. */
export function groupNodesById(nodes: Node[]): Map<string, Node> {
  return new Map(
    nodes
      .filter(isGroupNode)
      .map((node) => [(node.data as LoopGroupData).groupId, node] as [string, Node]),
  );
}

/** The loop nodes to store. `pushes` is what the open groups hold pushed aside. */
export function nodesToLoopNodes(
  nodes: Node[],
  pushes: ReadonlyMap<string, RoomPushes> = new Map(),
): LoopNode[] {
  const groups = groupNodesById(nodes);
  return nodes
    .filter((node) => !isGroupNode(node))
    .map((node) => {
      const data = node.data as {
        label: string;
        type: string;
        config?: Record<string, unknown>;
      };
      const frame = groupIdOf(node) !== undefined ? groups.get(groupIdOf(node)!) : undefined;
      const frameData = frame?.data as LoopGroupData | undefined;
      const config: Record<string, unknown> = {
        ...data.config,
        __pos: { x: node.position.x, y: node.position.y },
      };
      delete config.__group;
      delete config.__pushed;
      const pushed: StoredPushes = {};
      for (const [groupId, record] of pushes) {
        const by = groups.get(groupId)?.data as LoopGroupData | undefined;
        if (by && !by.collapsed && record[node.id]) pushed[groupId] = record[node.id];
      }
      if (Object.keys(pushed).length > 0) config.__pushed = pushed;
      if (frameData) {
        config.__group = {
          id: frameData.groupId,
          name: frameData.name,
          collapsed: frameData.collapsed,
        } satisfies StoredLoopGroup;
      }
      return {
        id: node.id,
        type: data.type as NodeType,
        label: data.label,
        config: config as Record<string, unknown>,
      };
    });
}
