import {
  useCallback,
  useLayoutEffect,
  useRef,
  type Dispatch,
  type ReactNode,
  type RefObject,
  type SetStateAction,
} from "react";
import {
  ReactFlow,
  Background,
  Controls,
  MiniMap,
  Panel,
  type Node,
  type Edge,
  type Connection,
  type OnNodesChange,
  type OnEdgesChange,
} from "@xyflow/react";
import LoopNodeComponent from "../../../components/LoopNodeComponent";
import LoopEdgeComponent from "../../../components/LoopEdgeComponent";
import LoopGroupNode from "../../../components/LoopGroupNode";
import {
  LoopGroupActionsContext,
  type LoopGroupActions,
} from "../../../components/loopGroupActions";
import { LoopEdgeInteractionContext } from "../../../components/loopEdgeInteraction";
import { LoopHighlightLayer, LoopHighlightProvider } from "../../../components/LoopHighlightLayer";
import {
  groupIdOf,
  groupNodesById,
  LOOP_GROUP_NODE_TYPE,
  sizeOf,
  type LoopGroupData,
} from "../../../utils/loopGraphConverter";
import type { LayoutUndo } from "../../../utils/loopGroups";
import { isKeyForElsewhere } from "../../../utils/keyboard";
import { LOOP_EDGE_TYPE } from "../../../utils/edgeUtils";
import type { NodeType } from "../../../types";
import {
  groupSelectionHelp,
  miniMapColor,
  multiSelectionKeys,
  paletteItems,
  readOnlyTitle,
  type GroupPrompt,
} from "../utils/canvas";
import { NodeSearch } from "./NodeSearch";

const nodeTypes = {
  loopNode: LoopNodeComponent,
  [LOOP_GROUP_NODE_TYPE]: LoopGroupNode,
};

const edgeTypes = {
  [LOOP_EDGE_TYPE]: LoopEdgeComponent,
};

interface LoopCanvasProps {
  hasLoop: boolean;
  canvasKey: string;
  isPhone: boolean;
  canEdit: boolean;
  nodes: Node[];
  shownEdges: Edge[];
  canvasRef: RefObject<HTMLDivElement | null>;
  reactFlowInstance: RefObject<any>;
  nodesRef: RefObject<Node[]>;
  setNodes: Dispatch<SetStateAction<Node[]>>;
  openGroup: (groupId: string) => Node[];
  groupActions: LoopGroupActions;
  onNodesChange: OnNodesChange<Node>;
  onEdgesChange: OnEdgesChange;
  onConnect: (connection: Connection) => void;
  onNodeClick: (event: React.MouseEvent, node: Node) => void;
  selectEdge: (edge: Edge) => void;
  onEdgeClick: (event: React.MouseEvent, edge: Edge) => void;
  onDrop: (event: React.DragEvent) => void;
  onDragOver: (event: React.DragEvent) => void;
  layoutUndo: LayoutUndo | null;
  handleTidyUp: () => void;
  handleUndoLayout: () => void;
  groupPrompt: GroupPrompt | null;
  setGroupPrompt: Dispatch<SetStateAction<GroupPrompt | null>>;
  selectedGroupable: string[];
  canGroupSelection: boolean;
  confirmGroup: () => void;
  searchOpen: boolean;
  setSearchOpen: Dispatch<SetStateAction<boolean>>;
  validationErrors: string[];
  children: ReactNode;
}

/** The React Flow canvas with its toolbar, node search and keyboard handling. */
export function LoopCanvas({
  hasLoop,
  canvasKey,
  isPhone,
  canEdit,
  nodes,
  shownEdges,
  canvasRef,
  reactFlowInstance,
  nodesRef,
  setNodes,
  openGroup,
  groupActions,
  onNodesChange,
  onEdgesChange,
  onConnect,
  onNodeClick,
  selectEdge,
  onEdgeClick,
  onDrop,
  onDragOver,
  layoutUndo,
  handleTidyUp,
  handleUndoLayout,
  groupPrompt,
  setGroupPrompt,
  selectedGroupable,
  canGroupSelection,
  confirmGroup,
  searchOpen,
  setSearchOpen,
  validationErrors,
  children,
}: LoopCanvasProps) {
  const searchInputRef = useRef<HTMLInputElement>(null);

  const onInit = useCallback((flow: any) => {
    reactFlowInstance.current = flow;
  }, []);

  const onPaletteDragStart = useCallback(
    (nodeType: NodeType, event: React.DragEvent<HTMLDivElement>) => {
      event.dataTransfer.setData("application/loop-node-type", nodeType);
    },
    [],
  );

  // Pans to a search hit. A hit inside a collapsed group is shown by panning to
  // the group's box; only when asked to `reveal` it is the group opened.
  const showNode = useCallback(
    (nodeId: string, reveal: boolean) => {
      const node = nodesRef.current.find((candidate) => candidate.id === nodeId);
      if (!node) return;
      const groupId = groupIdOf(node);
      const frame =
        groupId === undefined ? undefined : groupNodesById(nodesRef.current).get(groupId);
      const inClosedGroup = Boolean(frame && (frame.data as LoopGroupData).collapsed);
      const flow = reactFlowInstance.current;
      const panTo = (target: Node, width: number, height: number) =>
        flow?.setCenter?.(target.position.x + width / 2, target.position.y + height / 2, {
          zoom: Math.max(flow.getZoom?.() ?? 1, 0.8),
          duration: 250,
        });

      if (inClosedGroup && !reveal) {
        panTo(frame!, frame!.width ?? 0, frame!.height ?? 0);
        return;
      }
      const opened = inClosedGroup ? openGroup(groupId!) : nodesRef.current;
      setNodes(
        opened.map((candidate) =>
          Boolean(candidate.selected) === (candidate.id === nodeId)
            ? candidate
            : { ...candidate, selected: candidate.id === nodeId },
        ),
      );
      const placed = opened.find((candidate) => candidate.id === nodeId) ?? node;
      const size = sizeOf(placed);
      panTo(placed, size.width, size.height);
    },
    [setNodes, openGroup],
  );

  const onCanvasKeyDown = (event: React.KeyboardEvent) => {
    // Typing in a field, such as a node's prompt, keeps its own shortcuts.
    if (isKeyForElsewhere(event.nativeEvent, canvasRef.current)) return;
    if (event.key === "Escape" && groupPrompt?.kind === "message") setGroupPrompt(null);
    const modifier = event.ctrlKey || event.metaKey;
    if (modifier && event.key.toLowerCase() === "z" && !event.shiftKey && layoutUndo) {
      event.preventDefault();
      handleUndoLayout();
    }
  };

  // On the window, so node search takes the browser's place before the canvas has
  // been touched. A layout effect: listening as soon as the loop is on screen.
  useLayoutEffect(() => {
    if (!hasLoop) return;
    const openSearch = (event: KeyboardEvent) => {
      if (!(event.ctrlKey || event.metaKey) || event.key.toLowerCase() !== "f") return;
      const inDialog = (event.target as Partial<Element>).closest?.('[role="dialog"]');
      if (inDialog || document.querySelector('[aria-modal="true"]')) return;
      event.preventDefault();
      setSearchOpen(true);
      searchInputRef.current?.select();
      searchInputRef.current?.focus();
    };
    window.addEventListener("keydown", openSearch);
    return () => window.removeEventListener("keydown", openSearch);
  }, [hasLoop]);

  return (
    <div
      ref={canvasRef}
      className="loop-canvas-container"
      tabIndex={-1}
      onDrop={onDrop}
      onDragOver={onDragOver}
      onKeyDown={onCanvasKeyDown}
    >
      {hasLoop ? (
        <LoopEdgeInteractionContext.Provider value={selectEdge}>
          <LoopGroupActionsContext.Provider value={groupActions}>
            <LoopHighlightProvider>
              <ReactFlow
                key={canvasKey}
                nodes={nodes}
                edges={shownEdges}
                onNodesChange={onNodesChange}
                onEdgesChange={onEdgesChange}
                nodeTypes={nodeTypes}
                edgeTypes={edgeTypes}
                onInit={onInit}
                onNodeClick={onNodeClick}
                multiSelectionKeyCode={multiSelectionKeys}
                // A click that slips a few pixels stays a click, and toggles the selection.
                nodeDragThreshold={5}
                onConnect={onConnect}
                onEdgeClick={onEdgeClick}
                // Not on a new loop: it would move the first node dropped away from the pointer.
                fitView={canvasKey !== "new"}
                minZoom={0.1}
                nodesDraggable={!isPhone}
                nodesConnectable={!isPhone}
                panOnDrag={true}
                zoomOnScroll={true}
                elementsSelectable={true}
              >
                <Background />
                <Controls />
                <MiniMap
                  pannable
                  zoomable
                  nodeColor={miniMapColor}
                  bgColor="var(--surface)"
                  maskColor="color-mix(in srgb, var(--backdrop) 55%, transparent)"
                  className="loop-minimap"
                />
                <LoopHighlightLayer />

                {!isPhone && (
                  <Panel position="top-left" className="node-palette-panel">
                    <div className="node-palette">
                      {paletteItems.map((item) => (
                        <div
                          key={item.type}
                          className={`palette-item ${canEdit ? "" : "palette-disabled"}`}
                          draggable={canEdit}
                          title={`Drag onto the canvas to add a ${item.label} node`}
                          onDragStart={(event) => onPaletteDragStart(item.type, event)}
                        >
                          {item.label}
                        </div>
                      ))}
                      <span className="palette-divider" aria-hidden="true" />
                      <button
                        type="button"
                        className="palette-action"
                        onClick={handleTidyUp}
                        disabled={!canEdit || nodes.length === 0}
                        title={canEdit ? "Lay the graph out left to right" : readOnlyTitle}
                      >
                        Tidy up
                      </button>
                      <button
                        type="button"
                        className="palette-action"
                        onClick={handleUndoLayout}
                        disabled={!canEdit || !layoutUndo}
                        title={
                          !canEdit
                            ? readOnlyTitle
                            : layoutUndo
                              ? "Put the nodes back where they were before the last Tidy up (Ctrl+Z). Other edits are not undone."
                              : "Nothing to undo. After Tidy up, this puts the nodes back."
                        }
                      >
                        Undo layout
                      </button>
                      <button
                        type="button"
                        className="palette-action"
                        onClick={() =>
                          setGroupPrompt(
                            canGroupSelection ? { kind: "name", name: "" } : { kind: "message" },
                          )
                        }
                        disabled={!canEdit}
                        title={
                          canEdit
                            ? "Frame nodes in a group. Select them with Shift+click or Shift+drag."
                            : readOnlyTitle
                        }
                      >
                        Group
                      </button>
                      <button
                        type="button"
                        className="palette-action"
                        onClick={() => setSearchOpen(true)}
                        title="Find a node (Ctrl+F)"
                      >
                        Find
                      </button>
                    </div>
                    {groupPrompt?.kind === "name" && (
                      <form
                        className="loop-group-prompt"
                        onSubmit={(event) => {
                          event.preventDefault();
                          confirmGroup();
                        }}
                      >
                        <span className="loop-group-prompt-text">
                          {selectedGroupable.length} nodes
                        </span>
                        <input
                          autoFocus
                          aria-label="Group name"
                          placeholder="Group name"
                          value={groupPrompt.name}
                          onChange={(event) =>
                            setGroupPrompt({ kind: "name", name: event.target.value })
                          }
                          onKeyDown={(event) => {
                            if (event.key === "Escape") setGroupPrompt(null);
                          }}
                        />
                        <button type="submit" disabled={groupPrompt.name.trim() === ""}>
                          Create group
                        </button>
                      </form>
                    )}
                    {groupPrompt?.kind === "message" && (
                      <div className="loop-group-prompt">
                        <span className="loop-group-prompt-text" role="status">
                          {groupSelectionHelp(nodes, selectedGroupable.length)}
                        </span>
                        <button
                          type="button"
                          className="loop-group-prompt-dismiss"
                          aria-label="Dismiss"
                          onClick={() => setGroupPrompt(null)}
                        >
                          ×
                        </button>
                      </div>
                    )}
                  </Panel>
                )}

                {searchOpen && (
                  <Panel position="top-right" className="loop-search-panel">
                    <NodeSearch
                      inputRef={searchInputRef}
                      nodes={nodes}
                      onClose={() => setSearchOpen(false)}
                      onShowNode={showNode}
                      isHidden={(nodeId) =>
                        nodes.find((node) => node.id === nodeId)?.hidden === true
                      }
                    />
                  </Panel>
                )}

                {validationErrors.length > 0 && (
                  <Panel position="top-center" className="validation-errors-panel">
                    <div className="validation-errors-header">Validation Errors</div>
                    {validationErrors.map((error, index) => (
                      <div key={index} className="validation-error-badge">
                        {error}
                      </div>
                    ))}
                  </Panel>
                )}

                {children}
              </ReactFlow>
            </LoopHighlightProvider>
          </LoopGroupActionsContext.Provider>
        </LoopEdgeInteractionContext.Provider>
      ) : (
        <div className="loop-canvas-empty">Select a template to view its graph</div>
      )}
    </div>
  );
}
