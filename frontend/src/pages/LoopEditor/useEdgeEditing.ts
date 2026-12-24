import {
  useState,
  useEffect,
  useCallback,
  type Dispatch,
  type RefObject,
  type SetStateAction,
} from "react";
import type { Node, Edge, Connection, OnEdgesChange } from "@xyflow/react";
import { isGroupNode } from "../../utils/loopGraphConverter";
import { isKeyForElsewhere } from "../../utils/keyboard";
import { checkEdgeConstraints, buildEdge, appendEdge } from "../../utils/edgeUtils";
import { EdgeType, type NodeType } from "../../types";
import { useOpeningState, type Opening } from "./useOpening";

interface EdgeEditingOptions {
  opening: Opening;
  nodes: Node[];
  edges: Edge[];
  edgesRef: RefObject<Edge[]>;
  setEdges: Dispatch<SetStateAction<Edge[]>>;
  selectedEdge: Edge | null;
  setSelectedEdge: Dispatch<SetStateAction<Edge | null>>;
  setSelectedNode: Dispatch<SetStateAction<Node | null>>;
  setShowEdgeDeletePanel: Dispatch<SetStateAction<boolean>>;
  setShowNodeSettingsModal: Dispatch<SetStateAction<boolean>>;
  canvasRef: RefObject<HTMLDivElement | null>;
}

/** Connecting nodes, and selecting and deleting edges. */
export function useEdgeEditing({
  opening,
  nodes,
  edges,
  edgesRef,
  setEdges,
  selectedEdge,
  setSelectedEdge,
  setSelectedNode,
  setShowEdgeDeletePanel,
  setShowNodeSettingsModal,
  canvasRef,
}: EdgeEditingOptions) {
  const [pendingConnection, setPendingConnection] = useOpeningState<Connection | null>(
    opening,
    null,
  );
  const [edgeType, setEdgeType] = useState<EdgeType>(EdgeType.OnSuccess);
  const [edgeName, setEdgeName] = useState("");
  const [edgeError, setEdgeError] = useOpeningState<string | null>(opening, null);

  const onEdgesChangeCustom: OnEdgesChange = useCallback(
    (changes) => {
      setEdges((previousEdges) => {
        const nextEdges = changes.applyTo(previousEdges);
        return nextEdges.map((edge) => {
          const previousEdge = previousEdges.find((candidate) => candidate.id === edge.id);
          if (!previousEdge) return edge;

          let restoredEdge = edge;
          if (previousEdge.data && !edge.data) {
            restoredEdge = { ...restoredEdge, data: previousEdge.data };
          }
          if (previousEdge.sourceHandle && !edge.sourceHandle) {
            restoredEdge = { ...restoredEdge, sourceHandle: previousEdge.sourceHandle };
          }
          if (previousEdge.targetHandle && !edge.targetHandle) {
            restoredEdge = { ...restoredEdge, targetHandle: previousEdge.targetHandle };
          }
          return restoredEdge;
        });
      });
    },
    [setEdges],
  );

  // Every edge to a removed node goes, also one the canvas draws merged with others.
  const removeEdgesOf = useCallback(
    (nodeIds: ReadonlySet<string>) =>
      setEdges((currentEdges) =>
        currentEdges.filter((edge) => !nodeIds.has(edge.source) && !nodeIds.has(edge.target)),
      ),
    [setEdges],
  );

  const onConnect = useCallback(
    (connection: Connection) => {
      const sourceNode = nodes.find((node) => node.id === connection.source);
      if (!sourceNode || isGroupNode(sourceNode)) return;

      let nextEdgeType = EdgeType.OnSuccess;
      if (connection.sourceHandle === "fail") nextEdgeType = EdgeType.OnFailure;
      // The top handle is the single custom outlet; the edge name is chosen in
      // the Configure-Edge panel's "Which output?" dropdown.
      if (connection.sourceHandle === "respond") nextEdgeType = EdgeType.Custom;

      const result = checkEdgeConstraints(
        connection.source,
        sourceNode.data?.type as NodeType,
        nextEdgeType,
        edges,
      );
      if (!result.allowed) {
        setEdgeError(result.error ?? "Cannot create edge");
        return;
      }

      setEdgeType(nextEdgeType);
      setEdgeName("");
      setEdgeError(null);
      setPendingConnection(connection);
    },
    [edges, nodes, setEdges],
  );

  const confirmEdge = useCallback(() => {
    if (!pendingConnection) return;

    const trimmedName = edgeName.trim();
    if (edgeType === EdgeType.Custom) {
      if (!trimmedName) {
        setEdgeError("Select which output to connect");
        return;
      }
      if (
        edges.some(
          (edge) =>
            edge.source === pendingConnection.source &&
            edge.data?.edgeType === EdgeType.Custom &&
            ((edge.data as { name?: string | null })?.name ?? "") === trimmedName,
        )
      ) {
        setEdgeError(`The '${trimmedName}' edge is already connected from this node`);
        return;
      }
    }

    const newEdge = buildEdge({
      source: pendingConnection.source,
      target: pendingConnection.target,
      edgeType,
      name: edgeType === EdgeType.Custom ? trimmedName : null,
      sourceHandle: pendingConnection.sourceHandle ?? "success",
      targetHandle: pendingConnection.targetHandle ?? "target-handle",
    });

    setEdges((currentEdges) => appendEdge(newEdge, currentEdges));
    setPendingConnection(null);
    setEdgeName("");
    setEdgeError(null);
  }, [edgeName, edgeType, edges, pendingConnection, setEdges]);

  const cancelEdge = useCallback(() => {
    setPendingConnection(null);
    setEdgeName("");
    setEdgeError(null);
    setSelectedEdge(null);
    setShowEdgeDeletePanel(false);
  }, []);

  const selectEdge = useCallback(
    (shown: Edge) => {
      // A line drawn to a collapsed group's box stands for real ones; only those can be picked.
      const edge = edgesRef.current.find((candidate) => candidate.id === shown.id) ?? shown;
      if (edge.source !== shown.source || edge.target !== shown.target) return;
      setSelectedEdge(edge);
      setSelectedNode(null);
      setShowNodeSettingsModal(false);
      setShowEdgeDeletePanel(true);
      // Mirror React Flow's own path-click selection so a label-selected edge is
      // highlighted too, single-selecting just this one.
      setEdges((currentEdges) =>
        currentEdges.map((candidate) => {
          const shouldSelect = candidate.id === edge.id;
          return candidate.selected === shouldSelect
            ? candidate
            : { ...candidate, selected: shouldSelect };
        }),
      );
    },
    [setEdges],
  );

  const onEdgeClick = useCallback(
    (_event: React.MouseEvent, edge: Edge) => selectEdge(edge),
    [selectEdge],
  );

  const deleteSelectedEdge = useCallback(() => {
    if (!selectedEdge) return;
    setEdges((currentEdges) => currentEdges.filter((edge) => edge.id !== selectedEdge.id));
    setSelectedEdge(null);
    setShowEdgeDeletePanel(false);
  }, [selectedEdge, setEdges]);

  useEffect(() => {
    const handleKeyDown = (event: KeyboardEvent) => {
      if (isKeyForElsewhere(event, canvasRef.current)) return;
      if ((event.key === "Delete" || event.code === "Delete") && selectedEdge) {
        deleteSelectedEdge();
      }
    };

    window.addEventListener("keydown", handleKeyDown);
    return () => window.removeEventListener("keydown", handleKeyDown);
  }, [deleteSelectedEdge, selectedEdge]);

  return {
    pendingConnection,
    edgeType,
    edgeName,
    setEdgeName,
    edgeError,
    onEdgesChangeCustom,
    removeEdgesOf,
    onConnect,
    confirmEdge,
    cancelEdge,
    selectEdge,
    onEdgeClick,
    deleteSelectedEdge,
  };
}
