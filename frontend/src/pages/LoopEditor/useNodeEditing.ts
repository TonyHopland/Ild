import { useState, useCallback, type Dispatch, type RefObject, type SetStateAction } from "react";
import type { Node, Edge } from "@xyflow/react";
import { isGroupNode, DEFAULT_NODE_SIZE } from "../../utils/loopGraphConverter";
import type { LayoutUndo } from "../../utils/loopGroups";
import { updateOutputEdges } from "../../utils/edgeUtils";
import { initialOutputs, type FixedOutputs } from "../../utils/nodeOutputs";
import { NodeType } from "../../types";
import {
  type useNodeSettingsDraft,
  CONDITION_DEFAULT_CASE,
  CONDITION_DEFAULT_EDGE,
  CONDITION_DEFAULT_TEMPLATE,
} from "./useNodeSettingsDraft";

/** Dropping nodes on the canvas, editing their settings and deleting them. */
interface NodeEditingOptions {
  draft: ReturnType<typeof useNodeSettingsDraft>;
  nodes: Node[];
  selectedNode: Node | null;
  setSelectedNode: Dispatch<SetStateAction<Node | null>>;
  setSelectedEdge: Dispatch<SetStateAction<Edge | null>>;
  setShowEdgeDeletePanel: Dispatch<SetStateAction<boolean>>;
  setShowNodeSettingsModal: Dispatch<SetStateAction<boolean>>;
  setNodes: Dispatch<SetStateAction<Node[]>>;
  setEdges: Dispatch<SetStateAction<Edge[]>>;
  setLayoutUndo: Dispatch<SetStateAction<LayoutUndo | null>>;
  setErrorText: (text: string) => void;
  fixedOutputs: FixedOutputs;
  reactFlowInstance: RefObject<any>;
  startImport: (files: File[]) => void;
  removeEdgesOf: (nodeIds: ReadonlySet<string>) => void;
}

export function useNodeEditing({
  draft,
  nodes,
  selectedNode,
  setSelectedNode,
  setSelectedEdge,
  setShowEdgeDeletePanel,
  setShowNodeSettingsModal,
  setNodes,
  setEdges,
  setLayoutUndo,
  setErrorText,
  fixedOutputs,
  reactFlowInstance,
  startImport,
  removeEdgesOf,
}: NodeEditingOptions) {
  const [labelError, setLabelError] = useState<string | null>(null);

  const onDrop = useCallback(
    (event: React.DragEvent) => {
      event.preventDefault();
      event.stopPropagation();

      // Check for JSON file drops first
      const files = event.dataTransfer.files;
      if (files && files.length > 0) {
        const jsonFiles = Array.from(files).filter((f) => f.name.endsWith(".json"));
        if (jsonFiles.length > 0) {
          startImport(jsonFiles);
          return;
        }
      }

      // Fall back to node palette drop
      const nodeType = event.dataTransfer.getData("application/loop-node-type");
      if (!nodeType || !reactFlowInstance.current) return;

      const pointer = reactFlowInstance.current.screenToFlowPosition({
        x: event.clientX,
        y: event.clientY,
      });
      const position = {
        x: pointer.x - DEFAULT_NODE_SIZE.width / 2,
        y: pointer.y - DEFAULT_NODE_SIZE.height / 2,
      };

      // Every node starts with the fixed outputs of its type. A Condition node
      // ships with a usable default switch: one TextMatches case routing to a
      // declared "true" output and a declared "false" default, plus a
      // pass-through Output, so its outlets work out of the box.
      const initialConfig =
        nodeType === NodeType.Condition
          ? {
              cases: [{ ...CONDITION_DEFAULT_CASE }],
              defaultEdge: CONDITION_DEFAULT_EDGE,
              output: CONDITION_DEFAULT_TEMPLATE,
              outputs: initialOutputs(nodeType, fixedOutputs, [
                CONDITION_DEFAULT_CASE.edgeName,
                CONDITION_DEFAULT_EDGE,
              ]),
            }
          : { outputs: initialOutputs(nodeType, fixedOutputs) };

      const newNode: Node = {
        id: `node-${Date.now()}`,
        type: "loopNode",
        position,
        data: {
          label: nodeType,
          type: nodeType,
          config: initialConfig,
        },
      };

      setNodes((currentNodes) => currentNodes.concat(newNode));
      setLayoutUndo(null);
    },
    [setNodes, startImport, fixedOutputs],
  );

  const onDragOver = useCallback((event: React.DragEvent) => {
    event.preventDefault();
    // Show copy effect for file drops, move effect for node palette drops
    const isFileDrop = event.dataTransfer.types.includes("Files");
    event.dataTransfer.dropEffect = isFileDrop ? "copy" : "move";
  }, []);

  const onNodeClick = useCallback(
    (event: React.MouseEvent, node: Node) => {
      // A group is moved and folded from its own frame, and a click that
      // extends the selection must not also open a node.
      if (isGroupNode(node) || event.shiftKey || event.metaKey || event.ctrlKey) return;
      setSelectedNode(node);
      setSelectedEdge(null);
      setShowEdgeDeletePanel(false);
      draft.open(node);
      setShowNodeSettingsModal(true);
    },
    [draft.open],
  );

  const handleSaveNodeSettings = () => {
    if (!selectedNode) return;
    const result = draft.save(selectedNode);
    if (result.status === "problems") return;
    if (result.status === "refused") {
      setErrorText(result.error);
      return;
    }
    setNodes((currentNodes) =>
      currentNodes.map((node) => (node.id === selectedNode.id ? result.apply(node) : node)),
    );
    setEdges((currentEdges) =>
      updateOutputEdges(currentEdges, selectedNode.id, result.renames, result.deleted),
    );

    setSelectedNode(null);
    setShowNodeSettingsModal(false);
  };

  const handleCancelNodeSettings = () => {
    draft.discard();
    setSelectedNode(null);
    setShowNodeSettingsModal(false);
  };

  const validateLabel = useCallback(
    (label: string) => {
      if (!label.trim()) {
        setLabelError("Label is required");
        return false;
      }

      const duplicates = nodes.filter(
        (node) =>
          node.id !== selectedNode?.id &&
          (node.data as { label?: string }).label?.trim() === label.trim(),
      );
      if (duplicates.length > 0) {
        setLabelError("Label must be unique");
        return false;
      }

      setLabelError(null);
      return true;
    },
    [nodes, selectedNode],
  );

  const deleteSelectedNode = useCallback(() => {
    if (!selectedNode) return;
    setNodes((currentNodes) => currentNodes.filter((node) => node.id !== selectedNode.id));
    setLayoutUndo(null);
    removeEdgesOf(new Set([selectedNode.id]));
    setSelectedNode(null);
    setShowNodeSettingsModal(false);
  }, [selectedNode, removeEdgesOf, setNodes]);

  return {
    labelError,
    onDrop,
    onDragOver,
    onNodeClick,
    handleSaveNodeSettings,
    handleCancelNodeSettings,
    validateLabel,
    deleteSelectedNode,
  };
}
