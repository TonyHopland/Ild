import { useCallback, useEffect, useMemo, useRef, useState, type RefObject } from "react";
import {
  ReactFlow,
  ReactFlowProvider,
  useNodesStore,
  useReactFlow,
  useViewportStore,
  getViewportForBounds,
  type Edge,
  type Node,
  type NodeChangeset,
} from "@xyflow/react";
import "@xyflow/react/dist/style.css";
import "../../pages/LoopEditor/LoopEditor.css";
import type { LoopRunNode } from "../../types";
import { useFocusTrap } from "../../hooks/useFocusTrap";
import {
  groupNodesById,
  isGroupNode,
  layoutGroups,
  storedPushes,
  templateToEdges,
  templateToNodes,
  type LoopGroupData,
} from "../../utils/loopGraphConverter";
import {
  closeGroupAndMoveBack,
  collapsedBoxes,
  displayLines,
  openGroupWithRoom,
} from "../../utils/loopGroups";
import { LOOP_EDGE_TYPE } from "../../utils/edgeUtils";
import LoopNodeComponent from "../LoopNodeComponent";
import LoopEdgeComponent from "../LoopEdgeComponent";
import LoopGroupNode from "../LoopGroupNode";
import { LoopGroupActionsContext } from "../loopGroupActions";
import { LoopHighlightLayer, LoopHighlightProvider } from "../LoopHighlightLayer";
import type { HighlightPath } from "../loopHighlight";
import type { VersionGraph } from "./useWorkItemDetail";

const nodeTypes = { loopNode: LoopNodeComponent, loopGroup: LoopGroupNode };
const edgeTypes = { [LOOP_EDGE_TYPE]: LoopEdgeComponent };
// Low enough that the visited part of a wide loop still fits the map on a phone.
const MIN_ZOOM = 0.1;

/** How many times each node was visited: the entries the run recorded, or the count an entry carries if higher. */
export function visitCounts(runNodes: readonly LoopRunNode[]): Map<string, number> {
  const counts = new Map<string, number>();
  const entries = new Map<string, number>();
  for (const node of runNodes) {
    entries.set(node.nodeId, (entries.get(node.nodeId) ?? 0) + 1);
    counts.set(node.nodeId, Math.max(entries.get(node.nodeId)!, node.executionCount ?? 0));
  }
  return counts;
}

/**
 * The lines to draw for `nodes`, and the run's path over what is drawn: a closed group's box stands
 * for its members, as the one at now while the run is at any of them.
 */
export function shownPath(
  nodes: Node[],
  edges: Edge[],
  runNodes: readonly LoopRunNode[],
  currentNodeId: string | null,
): { edges: Edge[]; path: HighlightPath } {
  const boxOf = collapsedBoxes(nodes);
  const shownAs = (id: string) => boxOf.get(id) ?? id;
  const visited = visitCounts(runNodes);
  const taken = new Set(runNodes.map((node) => node.incomingEdgeId));
  const lines = displayLines(nodes, edges);
  return {
    edges: lines.edges,
    path: {
      nodes: [...new Set([...visited.keys()].map(shownAs))],
      edges: lines.edges
        .filter((line) => (lines.merged.get(line.id) ?? [line.id]).some((id) => taken.has(id)))
        .map((line) => line.id),
      current: currentNodeId && visited.has(currentNodeId) ? shownAs(currentNodeId) : null,
    },
  };
}

/** The map's groups, open or closed. Only this view changes; nothing is saved. */
function useMapGroups(graph: VersionGraph) {
  const read = () => ({
    graph,
    nodes: templateToNodes(graph),
    pushes: storedPushes(graph.nodes),
  });
  const [state, setState] = useState(read);
  if (state.graph !== graph) setState(read());

  const toggle = useCallback((groupId: string) => {
    setState((current) => {
      const frame = groupNodesById(current.nodes).get(groupId);
      if (!frame) return current;
      const pushes = new Map(current.pushes);
      const change = (frame.data as LoopGroupData).collapsed
        ? openGroupWithRoom
        : closeGroupAndMoveBack;
      return { ...current, nodes: change(current.nodes, groupId, pushes), pushes };
    });
  }, []);
  // A frame follows the measured size of its members.
  const onNodesChange = useCallback((changes: NodeChangeset) => {
    setState((current) => ({
      ...current,
      nodes: layoutGroups(changes.applyTo(current.nodes)),
    }));
  }, []);
  const actions = useMemo(() => ({ toggle }), [toggle]);

  return { nodes: state.nodes, actions, onNodesChange };
}

type MapGroups = ReturnType<typeof useMapGroups>;

/**
 * Fits the visited nodes once the map has a size and its nodes are measured, and again whenever
 * either changes, also when opening or closing a group moves them. The Runs tab mounts its map
 * while still hidden, and `fitView` cannot be asked again later: it waits for a node change, which
 * this read-only map may never make.
 */
function FitWhenShown({
  visited,
  moved,
}: {
  visited: readonly string[];
  /** The person has zoomed or panned, so the view is theirs. */
  moved: RefObject<boolean>;
}) {
  const width = useViewportStore((state) => state.width);
  const height = useViewportStore((state) => state.height);
  // Not useNodesInitialized: it is only worked out again when the nodes themselves change.
  // Read from the store, which is behind the props until React Flow has taken them in.
  const places = useNodesStore((state) => {
    const found = visited.map((id) => state.nodeLookup.get(id));
    if (!found.every((node) => node?.measured.width)) return "";
    return found
      .map((node) => {
        const { x, y } = node!.internals.positionAbsolute;
        return `${x},${y},${node!.measured.width},${node!.measured.height}`;
      })
      .join(" ");
  });
  const { getNodesBounds, setViewport } = useReactFlow();
  useEffect(() => {
    if (moved.current || !places || width === 0 || height === 0) return;
    const bounds = getNodesBounds([...visited]);
    void setViewport(getViewportForBounds(bounds, width, height, MIN_ZOOM, 1, "40px"));
  }, [visited, moved, places, width, height, getNodesBounds, setViewport]);
  return null;
}

function Canvas({
  graph,
  groups,
  runNodes,
  currentNodeId,
  onSelectNode,
}: {
  graph: VersionGraph;
  groups: MapGroups;
  runNodes: readonly LoopRunNode[];
  currentNodeId: string | null;
  onSelectNode: (nodeId: string) => void;
}) {
  const counts = useMemo(() => visitCounts(runNodes), [runNodes]);
  const nodes = useMemo(
    () =>
      groups.nodes.map((node) =>
        isGroupNode(node) ? node : { ...node, data: { ...node.data, visits: counts.get(node.id) } },
      ),
    [groups.nodes, counts],
  );
  const allEdges = useMemo(() => templateToEdges(graph), [graph]);
  const { edges, path } = useMemo(
    () => shownPath(groups.nodes, allEdges, runNodes, currentNodeId),
    [groups.nodes, allEdges, runNodes, currentNodeId],
  );
  // Keyed by its ids, so that measuring a node does not count as a change of what to fit.
  const visitedKey = JSON.stringify(path.nodes);
  const visited = useMemo(() => JSON.parse(visitedKey) as string[], [visitedKey]);
  const moved = useRef(false);

  return (
    <ReactFlowProvider>
      <LoopGroupActionsContext.Provider value={groups.actions}>
        <LoopHighlightProvider>
          <ReactFlow
            nodes={nodes}
            edges={edges}
            onNodesChange={groups.onNodesChange}
            nodeTypes={nodeTypes}
            edgeTypes={edgeTypes}
            minZoom={MIN_ZOOM}
            // Programmatic moves carry no event.
            onMove={(event) => {
              if (event) moved.current = true;
            }}
            nodesDraggable={false}
            nodesConnectable={false}
            elementsSelectable={false}
            edgesFocusable={false}
            proOptions={{ hideAttribution: true }}
            onNodeClick={(_, node) => {
              if (counts.has(node.id)) onSelectNode(node.id);
            }}
          >
            <FitWhenShown visited={visited} moved={moved} />
            <LoopHighlightLayer path={path} />
          </ReactFlow>
        </LoopHighlightProvider>
      </LoopGroupActionsContext.Provider>
    </ReactFlowProvider>
  );
}

/**
 * Read-only map of the loop version a run was pinned to: the nodes the run visited and the lines it
 * took are marked, the node it is at now stands apart, and a node visited more than once carries
 * its count. Groups show as in the Loop Editor and can be opened and closed. It is fitted to the
 * visited part and can be zoomed, panned and enlarged.
 */
export default function RunLoopMap({
  graph,
  runNodes,
  currentNodeId,
  onSelectNode,
}: {
  graph: VersionGraph;
  runNodes: readonly LoopRunNode[];
  currentNodeId: string | null;
  onSelectNode: (nodeId: string) => void;
}) {
  const [expanded, setExpanded] = useState(false);
  const expandRef = useRef<HTMLButtonElement>(null);
  const overlayRef = useRef<HTMLDivElement>(null);
  useFocusTrap(expanded, overlayRef, { returnTo: expandRef });
  const groups = useMapGroups(graph);

  useEffect(() => {
    if (!expanded) return;
    const onKey = (event: KeyboardEvent) => {
      if (event.key !== "Escape") return;
      event.stopPropagation();
      setExpanded(false);
    };
    document.addEventListener("keydown", onKey, true);
    return () => document.removeEventListener("keydown", onKey, true);
  }, [expanded]);

  if (runNodes.length === 0) return null;

  return (
    <>
      <div className="wiv2-run-map" role="group" aria-label="Loop map of this run">
        <button
          ref={expandRef}
          type="button"
          className="btn btn-sm btn-secondary wiv2-run-map-expand"
          onClick={() => setExpanded(true)}
        >
          Enlarge
        </button>
        <Canvas
          graph={graph}
          groups={groups}
          runNodes={runNodes}
          currentNodeId={currentNodeId}
          onSelectNode={onSelectNode}
        />
      </div>
      {expanded && (
        <div className="modal-overlay" onMouseDown={() => setExpanded(false)}>
          <div
            ref={overlayRef}
            className="wiv2-run-map-overlay"
            role="dialog"
            aria-modal="true"
            aria-label="Loop map of this run, enlarged"
            onMouseDown={(event) => event.stopPropagation()}
          >
            <button
              type="button"
              className="btn btn-sm btn-secondary wiv2-run-map-expand"
              onClick={() => setExpanded(false)}
            >
              Close map
            </button>
            <Canvas
              graph={graph}
              groups={groups}
              runNodes={runNodes}
              currentNodeId={currentNodeId}
              onSelectNode={(nodeId) => {
                setExpanded(false);
                onSelectNode(nodeId);
              }}
            />
          </div>
        </div>
      )}
    </>
  );
}
