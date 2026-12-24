import {
  useEffect,
  useCallback,
  useMemo,
  type Dispatch,
  type RefObject,
  type SetStateAction,
} from "react";
import { NodeChangeset, type Node, type Edge, type OnNodesChange } from "@xyflow/react";
import type { LoopGroupActions } from "../../components/loopGroupActions";
import {
  groupIdOf,
  groupNodesById,
  layoutGroups,
  type LoopGroupData,
} from "../../utils/loopGraphConverter";
import {
  displayEdges,
  forgetMovedPushes,
  groupableIds,
  groupDragsToMembers,
  makeRoom,
  makeRoomForOpenGroups,
  moveBack,
  type RoomPushes,
  restoreLayout,
  type LayoutUndo,
  groupNodes,
  ungroup,
  updateGroup,
} from "../../utils/loopGroups";
import { snapshotPositions, tidyUp } from "../../utils/autoLayout";
import type { GroupPrompt } from "./utils/canvas";

/** Node groups on the canvas, and tidying the layout up and undoing it. */
interface LoopGroupsOptions {
  nodes: Node[];
  edges: Edge[];
  nodesRef: RefObject<Node[]>;
  edgesRef: RefObject<Edge[]>;
  setNodes: Dispatch<SetStateAction<Node[]>>;
  setEdges: Dispatch<SetStateAction<Edge[]>>;
  onNodesChangeRaw: OnNodesChange<Node>;
  removeEdgesOf: (nodeIds: ReadonlySet<string>) => void;
  roomPushes: RefObject<Map<string, RoomPushes>>;
  setSelectedEdge: Dispatch<SetStateAction<Edge | null>>;
  layoutUndo: LayoutUndo | null;
  setLayoutUndo: Dispatch<SetStateAction<LayoutUndo | null>>;
  groupPrompt: GroupPrompt | null;
  setGroupPrompt: Dispatch<SetStateAction<GroupPrompt | null>>;
  canEdit: boolean;
  isPhone: boolean;
  fitCanvas: () => void;
}

export function useLoopGroups({
  nodes,
  edges,
  nodesRef,
  edgesRef,
  setNodes,
  setEdges,
  onNodesChangeRaw,
  removeEdgesOf,
  roomPushes,
  setSelectedEdge,
  layoutUndo,
  setLayoutUndo,
  groupPrompt,
  setGroupPrompt,
  canEdit,
  isPhone,
  fitCanvas,
}: LoopGroupsOptions) {
  // --- Groups, search, tidy up ---
  // A group moves with its frame, and a frame follows its members, so changes to
  // a group's own position become the members'.
  const onNodesChange = useCallback(
    (changes: NodeChangeset) => {
      const all = changes.toArray();
      // Moving, adding or removing nodes by hand makes the snapshot of an earlier layout stale.
      if (
        all.some(
          (change) =>
            change.type === "position" || change.type === "add" || change.type === "remove",
        )
      ) {
        setLayoutUndo(null);
      }
      const removed = all.flatMap((change) => (change.type === "remove" ? [change.id] : []));
      if (removed.length > 0) removeEdgesOf(new Set(removed));
      const applied = groupDragsToMembers(all, nodesRef.current);
      forgetMovedPushes(roomPushes.current, applied, nodesRef.current);
      onNodesChangeRaw(new NodeChangeset(applied));
    },
    [onNodesChangeRaw, removeEdgesOf],
  );

  // Frames and boxes are derived from their members: refit them when a member
  // moves, is measured, is added or removed.
  useEffect(() => {
    const fitted = layoutGroups(nodes);
    if (fitted.length !== nodes.length || fitted.some((node, index) => node !== nodes[index])) {
      setNodes(fitted);
    }
  }, [nodes, setNodes]);

  const shownEdges = useMemo(() => displayEdges(nodes, edges), [nodes, edges]);

  // The nodes with the group opened. Its frame is larger than its box, so what
  // it would cover is pushed aside, just far enough, and put back on closing.
  // Nothing else moves; Tidy up is its own button.
  const openGroup = useCallback((groupId: string): Node[] => {
    const opened = updateGroup(nodesRef.current, groupId, { collapsed: false });
    const room = makeRoom(opened, groupId);
    // A closed group has nothing to put back, so this is always a fresh record.
    if (Object.keys(room.pushes).length > 0) roomPushes.current.set(groupId, room.pushes);
    else roomPushes.current.delete(groupId);
    return room.nodes;
  }, []);

  const closeGroup = useCallback(
    (groupId: string): Node[] => {
      // An edge of a hidden member must not stay picked: Delete would remove it unseen.
      const hidden = new Set(
        nodesRef.current.filter((node) => groupIdOf(node) === groupId).map((node) => node.id),
      );
      const touches = (edge: Edge) => hidden.has(edge.source) || hidden.has(edge.target);
      setEdges((currentEdges) =>
        currentEdges.map((edge) =>
          edge.selected && touches(edge) ? { ...edge, selected: false } : edge,
        ),
      );
      setSelectedEdge((current) => (current && touches(current) ? null : current));
      const closed = updateGroup(nodesRef.current, groupId, { collapsed: true });
      const pushes = roomPushes.current.get(groupId);
      roomPushes.current.delete(groupId);
      // Putting things back can leave one under a group that is still open.
      return makeRoomForOpenGroups(pushes ? moveBack(closed, pushes) : closed, roomPushes.current);
    },
    [setEdges],
  );

  const canEditGroups = canEdit && !isPhone;
  const groupActions = useMemo<LoopGroupActions>(
    () => ({
      toggle: (groupId) => {
        const frame = groupNodesById(nodesRef.current).get(groupId);
        if (!frame) return;
        setNodes(
          (frame.data as LoopGroupData).collapsed ? openGroup(groupId) : closeGroup(groupId),
        );
      },
      edit: canEditGroups
        ? {
            rename: (groupId, name) =>
              setNodes((current) => updateGroup(current, groupId, { name })),
            ungroup: (groupId) => {
              roomPushes.current.delete(groupId);
              setNodes((current) => ungroup(current, groupId));
            },
          }
        : undefined,
    }),
    [setNodes, openGroup, closeGroup, canEditGroups],
  );

  const selectedIds = nodes.filter((node) => node.selected).map((node) => node.id);
  const selectedGroupable = groupableIds(nodes, selectedIds);
  const canGroupSelection = selectedGroupable.length >= 2;
  if (groupPrompt?.kind === "message" && canGroupSelection) setGroupPrompt(null);
  if (groupPrompt?.kind === "name" && !canGroupSelection) setGroupPrompt({ kind: "message" });

  const confirmGroup = () => {
    const name = groupPrompt?.kind === "name" ? groupPrompt.name.trim() : "";
    if (!name) return;
    setNodes((current) =>
      groupNodes(
        current,
        groupableIds(
          current,
          current.filter((node) => node.selected).map((node) => node.id),
        ),
        name,
      ),
    );
    setGroupPrompt(null);
  };

  const handleTidyUp = () => {
    setLayoutUndo({
      positions: snapshotPositions(nodesRef.current),
      pushes: new Map(roomPushes.current),
      closed: new Set(
        [...groupNodesById(nodesRef.current)]
          .filter(([, frame]) => (frame.data as LoopGroupData).collapsed)
          .map(([groupId]) => groupId),
      ),
    });
    roomPushes.current.clear();
    setNodes((current) => tidyUp(current, edgesRef.current));
    fitCanvas();
  };

  const handleUndoLayout = () => {
    if (!layoutUndo) return;
    setNodes(restoreLayout(nodesRef.current, layoutUndo, roomPushes.current));
    setLayoutUndo(null);
    fitCanvas();
  };

  return {
    onNodesChange,
    shownEdges,
    openGroup,
    groupActions,
    selectedGroupable,
    canGroupSelection,
    confirmGroup,
    handleTidyUp,
    handleUndoLayout,
  };
}
