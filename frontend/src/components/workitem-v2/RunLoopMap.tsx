import { useEffect, useMemo, useRef, useState, type RefObject } from "react";
import {
  ReactFlow,
  ReactFlowProvider,
  useNodesStore,
  useReactFlow,
  useViewportStore,
  getViewportForBounds,
} from "@xyflow/react";
import "@xyflow/react/dist/style.css";
import "../../pages/LoopEditor/LoopEditor.css";
import type { LoopRunNode } from "../../types";
import { useFocusTrap } from "../../hooks/useFocusTrap";
import { templateToEdges, templateToNodes } from "../../utils/loopGraphConverter";
import { LOOP_EDGE_TYPE } from "../../utils/edgeUtils";
import LoopNodeComponent from "../LoopNodeComponent";
import LoopEdgeComponent from "../LoopEdgeComponent";
import { LoopHighlightLayer, LoopHighlightProvider } from "../LoopHighlightLayer";
import type { HighlightPath } from "../loopHighlight";
import type { VersionGraph } from "./useWorkItemDetail";

const nodeTypes = { loopNode: LoopNodeComponent };
const edgeTypes = { [LOOP_EDGE_TYPE]: LoopEdgeComponent };
// Low enough that the visited part of a wide loop still fits the map on a phone.
const MIN_ZOOM = 0.2;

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
 * Fits the visited nodes once the map has a size and its nodes are measured, and again whenever
 * either changes. The Runs tab mounts its map while still hidden, and `fitView` cannot be asked
 * again later: it waits for a node change, which this read-only map never makes.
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
  const measured = useNodesStore((state) =>
    visited.every((id) => !!state.nodeLookup.get(id)?.measured.width),
  );
  const { getNodesBounds, setViewport } = useReactFlow();
  useEffect(() => {
    if (moved.current || !measured || width === 0 || height === 0) return;
    const bounds = getNodesBounds([...visited]);
    void setViewport(getViewportForBounds(bounds, width, height, MIN_ZOOM, 1, "40px"));
  }, [visited, moved, measured, width, height, getNodesBounds, setViewport]);
  return null;
}

function Canvas({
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
  const counts = useMemo(() => visitCounts(runNodes), [runNodes]);
  const nodes = useMemo(
    () =>
      templateToNodes(graph, { groups: false }).map((node) => ({
        ...node,
        data: { ...node.data, visits: counts.get(node.id) },
      })),
    [graph, counts],
  );
  const edges = useMemo(() => templateToEdges(graph), [graph]);
  const path = useMemo<HighlightPath>(() => {
    const known = new Set(edges.map((edge) => edge.id));
    return {
      nodes: [...counts.keys()],
      edges: [
        ...new Set(
          runNodes.flatMap((node) =>
            node.incomingEdgeId && known.has(node.incomingEdgeId) ? [node.incomingEdgeId] : [],
          ),
        ),
      ],
      current: currentNodeId && counts.has(currentNodeId) ? currentNodeId : null,
    };
  }, [edges, counts, runNodes, currentNodeId]);
  const visited = useMemo(() => [...counts.keys()], [counts]);
  const moved = useRef(false);

  return (
    <ReactFlowProvider>
      <LoopHighlightProvider>
        <ReactFlow
          nodes={nodes}
          edges={edges}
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
    </ReactFlowProvider>
  );
}

/**
 * Read-only map of the loop version a run was pinned to: the nodes the run visited and the lines it
 * took are marked, the node it is at now stands apart, and a node visited more than once carries
 * its count. It is fitted to the visited part and can be zoomed, panned and opened larger.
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
          Expand
        </button>
        <Canvas
          graph={graph}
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
