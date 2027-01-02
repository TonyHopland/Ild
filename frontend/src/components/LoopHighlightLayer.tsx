import { useEffect, useState, type ReactNode } from "react";
import { useConnectionStore, useEdgesStore, useNodesStore, useOptionsStore } from "@xyflow/react";
import {
  createLoopHighlightStore,
  type HighlightPath,
  LoopHighlightContext,
  useLoopHighlightStore,
} from "./loopHighlight";

/** Holds the highlight state for the canvas it wraps; render it around `<ReactFlow>`. */
export function LoopHighlightProvider({ children }: { children: ReactNode }) {
  const [store] = useState(() => createLoopHighlightStore());
  useEffect(() => () => store.dispose(), [store]);
  return <LoopHighlightContext.Provider value={store}>{children}</LoopHighlightContext.Provider>;
}

/**
 * Renders inside `<ReactFlow>` (and nothing itself): feeds the canvas's edges, selection, keyboard focus, drags and
 * line drawing into the highlight state (and `path`, the route a run took, shown while nothing else is), marks the canvas while something is highlighted so CSS
 * can dim the rest, and provides the layer highlighted lines are drawn on, above the others.
 */
export function LoopHighlightLayer({ path = null }: { path?: HighlightPath | null }) {
  const store = useLoopHighlightStore();
  const canvas = useOptionsStore((state) => state.domNode);

  const edges = useEdgesStore((state) => state.edges);
  const selectedNode = useNodesStore(
    (state) => state.nodes.find((node) => node.selected)?.id ?? null,
  );
  const dragging = useNodesStore((state) => state.nodes.some((node) => node.dragging));
  const drawing = useConnectionStore((state) => state.connection.inProgress);

  useEffect(() => store.setEdges(edges), [store, edges]);
  useEffect(() => store.setSelectedNode(selectedNode), [store, selectedNode]);
  useEffect(() => store.setSuppressed(dragging || drawing), [store, dragging, drawing]);
  useEffect(() => store.setPath(path), [store, path]);
  // Opening or closing a group focuses its button; its lines must not take the path's place.
  const onPath = path !== null;

  useEffect(() => {
    if (!canvas) return;
    const apply = () => {
      const mode = store.mode();
      if (mode === "none") canvas.removeAttribute("data-highlighting");
      else canvas.setAttribute("data-highlighting", mode);
    };
    apply();
    const unsubscribe = store.subscribe(apply);
    const nodeIdOf = (target: EventTarget | null) =>
      (target as Element | null)?.closest?.(".react-flow__node")?.getAttribute("data-id") ?? null;
    const onFocusIn = (event: Event) => {
      if (onPath && (event.target as Element).closest(".react-flow__node-loopGroup")) return;
      store.setFocusNode(nodeIdOf(event.target));
    };
    const onFocusOut = (event: Event) => {
      if (nodeIdOf(event.target)) store.setFocusNode(null);
    };
    canvas.addEventListener("focusin", onFocusIn);
    canvas.addEventListener("focusout", onFocusOut);
    return () => {
      unsubscribe();
      canvas.removeEventListener("focusin", onFocusIn);
      canvas.removeEventListener("focusout", onFocusOut);
      canvas.removeAttribute("data-highlighting");
    };
  }, [canvas, store, onPath]);

  // The layer for highlighted lines sits between React Flow's lines and its nodes, so a
  // highlighted line is drawn above the other lines but never over a node.
  useEffect(() => {
    const nodes = canvas?.querySelector(".react-flow__viewport > .react-flow__nodes");
    if (!nodes?.parentElement) return;
    const overlay = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    overlay.setAttribute("class", "loop-highlight-overlay");
    overlay.setAttribute("aria-hidden", "true");
    nodes.parentElement.insertBefore(overlay, nodes);
    store.setOverlay(overlay);
    return () => {
      store.setOverlay(null);
      overlay.remove();
    };
  }, [canvas, store]);

  return null;
}
