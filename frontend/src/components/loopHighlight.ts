import { createContext, useContext, useSyncExternalStore } from "react";

export type NodeRole = "none" | "active" | "end" | "visited" | "current";
export type EdgeRole = "none" | "out" | "in" | "hovered" | "visited";
/**
 * `node`: a node's lines are highlighted and the rest is dimmed. `edge`: one line is hovered.
 * `path`: a run's visited nodes and lines are marked and the rest is dimmed.
 */
export type HighlightMode = "none" | "node" | "edge" | "path";

/** The route a run took through the loop, marked while nothing is hovered, focused or selected. */
export interface HighlightPath {
  nodes: readonly string[];
  edges: readonly string[];
  /** The node the run is at now, marked apart from the other visited ones. */
  current: string | null;
}

export interface HighlightInput {
  hoverNode: string | null;
  hoverEdge: string | null;
  focusNode: string | null;
  selectedNode: string | null;
  /** True while a node is dragged or a new line is drawn: nothing is highlighted. */
  suppressed: boolean;
  path: HighlightPath | null;
}

export interface HighlightResult {
  mode: HighlightMode;
  nodes: ReadonlyMap<string, NodeRole>;
  edges: ReadonlyMap<string, EdgeRole>;
}

export interface HighlightEdge {
  id: string;
  source: string;
  target: string;
}

const NONE: HighlightResult = { mode: "none", nodes: new Map(), edges: new Map() };

/**
 * Which nodes and lines are highlighted. A hovered node wins over the keyboard-focused
 * node, which wins over the selected one. A hovered line does not replace that node's
 * highlight: its own two nodes are marked as well, and without a node it is highlighted alone.
 * A line from a node to itself leaves it.
 */
export function highlightOf(
  edges: readonly HighlightEdge[],
  input: HighlightInput,
): HighlightResult {
  if (input.suppressed) return NONE;
  const hoveredLine = input.hoverEdge
    ? edges.find((edge) => edge.id === input.hoverEdge)
    : undefined;
  const nodeId = input.hoverNode ?? input.focusNode ?? input.selectedNode;
  if (nodeId) {
    const nodes = new Map<string, NodeRole>([[nodeId, "active"]]);
    const lines = new Map<string, EdgeRole>();
    for (const edge of edges) {
      if (edge.source === nodeId) lines.set(edge.id, "out");
      else if (edge.target === nodeId) lines.set(edge.id, "in");
      else continue;
      const other = edge.source === nodeId ? edge.target : edge.source;
      if (!nodes.has(other)) nodes.set(other, "end");
    }
    // A hovered line joins the picture without replacing it: its own two nodes are marked too.
    if (hoveredLine) {
      if (!lines.has(hoveredLine.id)) lines.set(hoveredLine.id, "hovered");
      for (const end of [hoveredLine.source, hoveredLine.target]) {
        if (!nodes.has(end)) nodes.set(end, "end");
      }
    }
    return { mode: "node", nodes, edges: lines };
  }
  if (!hoveredLine) return input.path ? pathResult(input.path) : NONE;
  return {
    mode: "edge",
    nodes: new Map<string, NodeRole>([
      [hoveredLine.source, "end"],
      [hoveredLine.target, "end"],
    ]),
    edges: new Map<string, EdgeRole>([[hoveredLine.id, "hovered"]]),
  };
}

function pathResult(path: HighlightPath): HighlightResult {
  const nodes = new Map<string, NodeRole>(path.nodes.map((id) => [id, "visited"]));
  if (path.current) nodes.set(path.current, "current");
  return { mode: "path", nodes, edges: new Map(path.edges.map((id) => [id, "visited"])) };
}

// A change of the hovered node or line waits this long, so moving the pointer across the canvas
// neither flashes a highlight at everything it crosses nor drops back to the selection in between.
export const HOVER_IN_DELAY_MS = 80;

/**
 * Highlight state outside React state, so a hover re-renders only the few nodes and lines
 * whose role changes (each reads its own role) and never the editor or the node and edge lists.
 */
export function createLoopHighlightStore(hoverDelayMs = HOVER_IN_DELAY_MS) {
  let edges: readonly HighlightEdge[] = [];
  let input: HighlightInput = {
    hoverNode: null,
    hoverEdge: null,
    focusNode: null,
    selectedNode: null,
    suppressed: false,
    path: null,
  };
  let result = NONE;
  const timers: { node?: ReturnType<typeof setTimeout>; edge?: ReturnType<typeof setTimeout> } = {};
  let overlay: SVGSVGElement | null = null;
  const listeners = new Set<() => void>();

  const recompute = () => {
    result = highlightOf(edges, input);
    listeners.forEach((listener) => listener());
  };
  const update = (patch: Partial<HighlightInput>) => {
    const next = { ...input, ...patch };
    if ((Object.keys(next) as (keyof HighlightInput)[]).every((key) => next[key] === input[key]))
      return;
    input = next;
    recompute();
  };
  const delayed =
    (key: "node" | "edge", field: "hoverNode" | "hoverEdge") => (id: string | null) => {
      clearTimeout(timers[key]);
      timers[key] = undefined;
      if (hoverDelayMs <= 0) update({ [field]: id });
      else timers[key] = setTimeout(() => update({ [field]: id }), hoverDelayMs);
    };

  return {
    subscribe: (listener: () => void) => {
      listeners.add(listener);
      return () => void listeners.delete(listener);
    },
    mode: () => result.mode,
    nodeRole: (id: string): NodeRole => result.nodes.get(id) ?? "none",
    edgeRole: (id: string): EdgeRole => result.edges.get(id) ?? "none",
    overlay: () => overlay,
    /** The layer that draws highlighted lines again, above the others. */
    setOverlay: (element: SVGSVGElement | null) => {
      if (element === overlay) return;
      overlay = element;
      listeners.forEach((listener) => listener());
    },
    setEdges: (next: readonly HighlightEdge[]) => {
      edges = next;
      recompute();
    },
    setHoverNode: delayed("node", "hoverNode"),
    setHoverEdge: delayed("edge", "hoverEdge"),
    setFocusNode: (id: string | null) => update({ focusNode: id }),
    setSelectedNode: (id: string | null) => update({ selectedNode: id }),
    setSuppressed: (suppressed: boolean) => update({ suppressed }),
    setPath: (path: HighlightPath | null) => update({ path }),
    dispose: () => {
      clearTimeout(timers.node);
      clearTimeout(timers.edge);
    },
  };
}

export type LoopHighlightStore = ReturnType<typeof createLoopHighlightStore>;

// Outside the editor's provider (stories of a single node, unit tests) nothing is highlighted.
const inertStore = createLoopHighlightStore(0);

export const LoopHighlightContext = createContext<LoopHighlightStore>(inertStore);

export function useLoopHighlightStore(): LoopHighlightStore {
  return useContext(LoopHighlightContext);
}

export function useNodeRole(id: string): NodeRole {
  const store = useLoopHighlightStore();
  return useSyncExternalStore(store.subscribe, () => store.nodeRole(id));
}

export function useEdgeRole(id: string): EdgeRole {
  const store = useLoopHighlightStore();
  return useSyncExternalStore(store.subscribe, () => store.edgeRole(id));
}

export function useHighlightOverlay(): SVGSVGElement | null {
  const store = useLoopHighlightStore();
  return useSyncExternalStore(store.subscribe, store.overlay);
}
