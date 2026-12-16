import { createContext, useContext, useSyncExternalStore } from "react";

export type NodeRole = "none" | "active" | "end";
export type EdgeRole = "none" | "out" | "in" | "hovered";
/** `node`: a node's lines are highlighted and the rest is dimmed. `edge`: one line is hovered. */
export type HighlightMode = "none" | "node" | "edge";

export interface HighlightInput {
  hoverNode: string | null;
  hoverEdge: string | null;
  focusNode: string | null;
  selectedNode: string | null;
  /** True while a node is dragged or a new line is drawn: nothing is highlighted. */
  suppressed: boolean;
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
 * Which nodes and lines are highlighted. A hovered node wins over a hovered line, which wins
 * over the keyboard-focused node, which wins over the selected one. A line from a node to
 * itself leaves it.
 */
export function highlightOf(
  edges: readonly HighlightEdge[],
  input: HighlightInput,
): HighlightResult {
  if (input.suppressed) return NONE;
  const nodeId =
    input.hoverNode ?? (input.hoverEdge ? null : (input.focusNode ?? input.selectedNode));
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
    return { mode: "node", nodes, edges: lines };
  }
  const hovered = input.hoverEdge ? edges.find((edge) => edge.id === input.hoverEdge) : undefined;
  if (!hovered) return NONE;
  return {
    mode: "edge",
    nodes: new Map<string, NodeRole>([
      [hovered.source, "end"],
      [hovered.target, "end"],
    ]),
    edges: new Map<string, EdgeRole>([[hovered.id, "hovered"]]),
  };
}

// Moving the pointer across the canvas must not flash a highlight at every node it crosses.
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
  };
  let result = NONE;
  let timer: ReturnType<typeof setTimeout> | undefined;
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
  const setHoverNode = (id: string | null) => {
    clearTimeout(timer);
    timer = undefined;
    if (id === null || hoverDelayMs <= 0) update({ hoverNode: id });
    else timer = setTimeout(() => update({ hoverNode: id }), hoverDelayMs);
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
    setHoverNode,
    setHoverEdge: (id: string | null) => update({ hoverEdge: id }),
    setFocusNode: (id: string | null) => update({ focusNode: id }),
    setSelectedNode: (id: string | null) => update({ selectedNode: id }),
    setSuppressed: (suppressed: boolean) => update({ suppressed }),
    dispose: () => clearTimeout(timer),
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
