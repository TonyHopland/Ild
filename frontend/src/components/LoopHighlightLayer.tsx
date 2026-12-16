import { useCallback, useEffect, useState, type ReactNode } from "react";
import { useConnectionStore, useEdgesStore, useNodesStore, ViewportPortal } from "@xyflow/react";
import {
  createLoopHighlightStore,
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
 * Renders inside `<ReactFlow>`: feeds the canvas's edges, selection, keyboard focus, drags and
 * line drawing into the highlight state, marks the canvas while something is highlighted so CSS
 * can dim the rest, and provides the layer highlighted lines are drawn on, above the others.
 */
export function LoopHighlightLayer() {
  const store = useLoopHighlightStore();
  const [canvas, setCanvas] = useState<Element | null>(null);

  const edges = useEdgesStore((state) => state.edges);
  const selectedNode = useNodesStore(
    (state) => state.nodes.find((node) => node.selected)?.id ?? null,
  );
  const dragging = useNodesStore((state) => state.nodes.some((node) => node.dragging));
  const drawing = useConnectionStore((state) => state.connection.inProgress);

  useEffect(() => store.setEdges(edges), [store, edges]);
  useEffect(() => store.setSelectedNode(selectedNode), [store, selectedNode]);
  useEffect(() => store.setSuppressed(dragging || drawing), [store, dragging, drawing]);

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
    const onFocusIn = (event: Event) => store.setFocusNode(nodeIdOf(event.target));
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
  }, [canvas, store]);

  const overlayRef = useCallback(
    (element: SVGSVGElement | null) => {
      store.setOverlay(element);
      setCanvas(element?.closest(".react-flow") ?? null);
    },
    [store],
  );

  return (
    <ViewportPortal>
      <svg className="loop-highlight-overlay" aria-hidden="true" ref={overlayRef} />
    </ViewportPortal>
  );
}
