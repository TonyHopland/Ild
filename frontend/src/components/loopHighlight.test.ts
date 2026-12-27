import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import {
  createLoopHighlightStore,
  highlightOf,
  type HighlightEdge,
  type HighlightInput,
} from "./loopHighlight";

const edges: HighlightEdge[] = [
  { id: "ab-success", source: "a", target: "b" },
  { id: "ab-failure", source: "a", target: "b" },
  { id: "ca", source: "c", target: "a" },
  { id: "aa", source: "a", target: "a" },
  { id: "cd", source: "c", target: "d" },
];

const idle: HighlightInput = {
  hoverNode: null,
  hoverEdge: null,
  focusNode: null,
  selectedNode: null,
  suppressed: false,
  path: null,
};

describe("highlightOf", () => {
  const path = { nodes: ["a", "b"], edges: ["ab-success"], current: "b" };

  test("marks a run's path, and its current node apart, when nothing is hovered", () => {
    const result = highlightOf(edges, { ...idle, path });
    expect(result.mode).toBe("path");
    expect(Object.fromEntries(result.nodes)).toEqual({ a: "visited", b: "current" });
    expect(Object.fromEntries(result.edges)).toEqual({ "ab-success": "visited" });
  });

  test("a hovered node wins over the path, and the path returns when the pointer leaves", () => {
    expect(highlightOf(edges, { ...idle, path, hoverNode: "c" }).mode).toBe("node");
    expect(highlightOf(edges, { ...idle, path, hoverEdge: "cd" }).mode).toBe("edge");
    expect(highlightOf(edges, { ...idle, path, suppressed: true }).mode).toBe("none");
  });

  test("highlights nothing without a hovered or selected node", () => {
    expect(highlightOf(edges, idle).mode).toBe("none");
  });

  test("marks leaving and entering lines and the nodes at their other ends", () => {
    const result = highlightOf(edges, { ...idle, hoverNode: "b" });
    expect(result.mode).toBe("node");
    expect(Object.fromEntries(result.edges)).toEqual({ "ab-success": "in", "ab-failure": "in" });
    expect(Object.fromEntries(result.nodes)).toEqual({ b: "active", a: "end" });
  });

  test("a node with several lines to the same target leaves through all of them", () => {
    const result = highlightOf(edges, { ...idle, hoverNode: "d" });
    expect(Object.fromEntries(result.edges)).toEqual({ cd: "in" });
    const fromA = highlightOf(edges, { ...idle, hoverNode: "a" });
    expect(fromA.edges.get("ab-success")).toBe("out");
    expect(fromA.edges.get("ab-failure")).toBe("out");
    expect(fromA.edges.get("ca")).toBe("in");
    expect(fromA.edges.has("cd")).toBe(false);
    expect([...fromA.nodes.keys()].sort()).toEqual(["a", "b", "c"]);
  });

  test("a line from a node to itself leaves it", () => {
    const result = highlightOf(edges, { ...idle, hoverNode: "a" });
    expect(result.edges.get("aa")).toBe("out");
    expect(result.nodes.get("a")).toBe("active");
  });

  test("a hovered line highlights itself and the two nodes it joins", () => {
    const result = highlightOf(edges, { ...idle, hoverEdge: "ca" });
    expect(result.mode).toBe("edge");
    expect(Object.fromEntries(result.edges)).toEqual({ ca: "hovered" });
    expect(Object.fromEntries(result.nodes)).toEqual({ c: "end", a: "end" });
  });

  test("a selected node stays highlighted, and a hovered node wins over it", () => {
    expect(highlightOf(edges, { ...idle, selectedNode: "c" }).nodes.get("c")).toBe("active");
    const result = highlightOf(edges, { ...idle, selectedNode: "c", hoverNode: "b" });
    expect(result.nodes.get("b")).toBe("active");
    expect(result.nodes.has("c")).toBe(false);
  });

  test("a hovered line leaves the highlight of the selected node and marks its own two nodes", () => {
    const result = highlightOf(edges, { ...idle, selectedNode: "a", hoverEdge: "cd" });
    expect(result.mode).toBe("node");
    expect(result.nodes.get("a")).toBe("active");
    expect(result.nodes.get("c")).toBe("end");
    expect(result.nodes.get("d")).toBe("end");
    expect(result.edges.get("cd")).toBe("hovered");
    expect(result.edges.get("ab-success")).toBe("out");
  });

  test("a hovered line that belongs to the node keeps its direction", () => {
    const result = highlightOf(edges, { ...idle, hoverNode: "a", hoverEdge: "ca" });
    expect(result.edges.get("ca")).toBe("in");
    expect(result.nodes.get("a")).toBe("active");
  });

  test("a focused node wins over the selected one", () => {
    const result = highlightOf(edges, { ...idle, selectedNode: "c", focusNode: "d" });
    expect(result.nodes.get("d")).toBe("active");
  });

  test("nothing is highlighted while suppressed", () => {
    const input = { ...idle, hoverNode: "a", selectedNode: "c", suppressed: true };
    expect(highlightOf(edges, input).mode).toBe("none");
  });
});

describe("createLoopHighlightStore", () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  test("hover-in and hover-out each wait a moment", () => {
    const store = createLoopHighlightStore(80);
    store.setEdges(edges);
    store.setHoverNode("a");
    expect(store.nodeRole("a")).toBe("none");
    vi.advanceTimersByTime(80);
    expect(store.nodeRole("a")).toBe("active");
    store.setHoverNode(null);
    expect(store.nodeRole("a")).toBe("active");
    vi.advanceTimersByTime(80);
    expect(store.nodeRole("a")).toBe("none");
  });

  test("moving from one node to another never falls back to the selection in between", () => {
    const store = createLoopHighlightStore(80);
    store.setEdges(edges);
    store.setSelectedNode("c");
    store.setHoverNode("a");
    vi.advanceTimersByTime(80);
    const seen: string[] = [];
    store.subscribe(() => seen.push(store.nodeRole("a") + "/" + store.nodeRole("b")));
    store.setHoverNode(null);
    vi.advanceTimersByTime(40);
    store.setHoverNode("b");
    vi.advanceTimersByTime(80);
    expect(store.nodeRole("b")).toBe("active");
    expect(store.nodeRole("c")).toBe("none");
    expect(seen).toEqual(["end/active"]);
  });

  test("a pointer crossing lines does not turn the selection's highlight off", () => {
    const store = createLoopHighlightStore(80);
    store.setEdges(edges);
    store.setSelectedNode("a");
    store.setHoverEdge("cd");
    vi.advanceTimersByTime(40);
    store.setHoverEdge(null);
    vi.advanceTimersByTime(200);
    expect(store.mode()).toBe("node");
    store.setHoverEdge("cd");
    vi.advanceTimersByTime(80);
    expect(store.mode()).toBe("node");
    expect(store.nodeRole("d")).toBe("end");
    expect(store.nodeRole("a")).toBe("active");
  });

  test("a pointer that only crosses a node never highlights it", () => {
    const store = createLoopHighlightStore(80);
    store.setEdges(edges);
    store.setHoverNode("a");
    vi.advanceTimersByTime(30);
    store.setHoverNode(null);
    vi.advanceTimersByTime(200);
    expect(store.mode()).toBe("none");
  });

  test("the selection stays after the pointer leaves, and hovering another node shows that one", () => {
    const store = createLoopHighlightStore(0);
    store.setEdges(edges);
    store.setSelectedNode("c");
    store.setHoverNode("a");
    expect(store.nodeRole("a")).toBe("active");
    expect(store.nodeRole("c")).toBe("end");
    store.setHoverNode(null);
    expect(store.nodeRole("c")).toBe("active");
    store.setSelectedNode(null);
    expect(store.mode()).toBe("none");
  });

  test("drawing or dragging suppresses the highlight and releasing brings it back", () => {
    const store = createLoopHighlightStore(0);
    store.setEdges(edges);
    store.setSelectedNode("c");
    store.setSuppressed(true);
    expect(store.mode()).toBe("none");
    store.setSuppressed(false);
    expect(store.nodeRole("c")).toBe("active");
  });

  test("notifies subscribers only when the state changes", () => {
    const store = createLoopHighlightStore(0);
    const listener = vi.fn();
    store.subscribe(listener);
    store.setHoverNode("a");
    store.setHoverNode("a");
    expect(listener).toHaveBeenCalledTimes(1);
  });
});
