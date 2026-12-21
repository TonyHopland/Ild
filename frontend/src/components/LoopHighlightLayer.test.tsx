import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { act, cleanup, fireEvent, render } from "@testing-library/react";
import type { Edge, Node } from "@xyflow/react";

// React Flow's canvas cannot mount under jsdom, so its stores are stood in for: the layer is
// fed nodes, edges and a connection by hand, and the canvas element is a plain div.
const feed = vi.hoisted(() => ({
  canvas: null as HTMLDivElement | null,
  nodes: [] as Node[],
  edges: [] as Edge[],
  inProgress: false,
}));

vi.mock("@xyflow/react", () => ({
  useOptionsStore: (select: (state: { domNode: HTMLDivElement | null }) => unknown) =>
    select({ domNode: feed.canvas }),
  useNodesStore: (select: (state: { nodes: Node[] }) => unknown) => select({ nodes: feed.nodes }),
  useEdgesStore: (select: (state: { edges: Edge[] }) => unknown) => select({ edges: feed.edges }),
  useConnectionStore: (select: (state: { connection: { inProgress: boolean } }) => unknown) =>
    select({ connection: { inProgress: feed.inProgress } }),
}));

const { LoopHighlightLayer, LoopHighlightProvider } = await import("./LoopHighlightLayer");
const { useNodeRole } = await import("./loopHighlight");

function Probe({ id }: { id: string }) {
  return <span data-testid={id}>{useNodeRole(id)}</span>;
}

const node = (id: string, extra: Partial<Node> = {}): Node => ({
  id,
  position: { x: 0, y: 0 },
  data: {},
  ...extra,
});
const edge = (id: string, source: string, target: string): Edge => ({ id, source, target });

function mount() {
  const canvas = document.createElement("div");
  canvas.innerHTML = `<div class="react-flow__viewport"><div class="react-flow__edges"></div>
    <div class="react-flow__nodes"><div class="react-flow__node" data-id="b" tabindex="0"><button>b</button></div></div></div>`;
  document.body.appendChild(canvas);
  feed.canvas = canvas;
  const view = () =>
    render(
      <LoopHighlightProvider>
        <LoopHighlightLayer />
        <Probe id="a" />
        <Probe id="b" />
        <Probe id="c" />
      </LoopHighlightProvider>,
    );
  return { canvas, view };
}

describe("LoopHighlightLayer", () => {
  beforeEach(() => {
    feed.nodes = [node("a"), node("b"), node("c")];
    feed.edges = [edge("ab", "a", "b"), edge("bc", "b", "c")];
    feed.inProgress = false;
  });
  afterEach(() => {
    cleanup();
    document.body.innerHTML = "";
  });

  test("puts the layer for highlighted lines between the lines and the nodes", () => {
    const { canvas, view } = mount();
    view();
    const children = [...canvas.querySelector(".react-flow__viewport")!.children];
    expect(children.map((child) => child.getAttribute("class"))).toEqual([
      "react-flow__edges",
      "loop-highlight-overlay",
      "react-flow__nodes",
    ]);
  });

  test("a selected node is highlighted and marks the canvas", () => {
    feed.nodes = [node("a"), node("b", { selected: true }), node("c")];
    const { canvas, view } = mount();
    const { getByTestId } = view();
    expect(getByTestId("b").textContent).toBe("active");
    expect(getByTestId("a").textContent).toBe("end");
    expect(canvas.getAttribute("data-highlighting")).toBe("node");
  });

  test("focusing a node with the keyboard pins it until focus leaves", () => {
    const { canvas, view } = mount();
    const { getByTestId } = view();
    expect(canvas.hasAttribute("data-highlighting")).toBe(false);
    act(() => canvas.querySelector<HTMLElement>(".react-flow__node")!.focus());
    expect(getByTestId("b").textContent).toBe("active");
    act(() => canvas.querySelector<HTMLElement>(".react-flow__node")!.blur());
    expect(getByTestId("b").textContent).toBe("none");
    expect(canvas.hasAttribute("data-highlighting")).toBe(false);
  });

  test("nothing is highlighted while a node is dragged", () => {
    feed.nodes = [node("a"), node("b", { selected: true, dragging: true }), node("c")];
    const { canvas, view } = mount();
    const { getByTestId } = view();
    expect(getByTestId("b").textContent).toBe("none");
    expect(canvas.hasAttribute("data-highlighting")).toBe(false);
  });

  test("nothing is highlighted while a line is being drawn", () => {
    feed.nodes = [node("a"), node("b", { selected: true }), node("c")];
    feed.inProgress = true;
    const { canvas, view } = mount();
    const { getByTestId } = view();
    expect(getByTestId("b").textContent).toBe("none");
    expect(canvas.hasAttribute("data-highlighting")).toBe(false);
  });

  test("a run's path is marked, with its current node apart", () => {
    const path = { nodes: ["a", "b"], edges: ["ab"], current: "b" };
    const { canvas } = mount();
    const { getByTestId } = render(
      <LoopHighlightProvider>
        <LoopHighlightLayer path={path} />
        <Probe id="a" />
        <Probe id="b" />
        <Probe id="c" />
      </LoopHighlightProvider>,
    );
    expect(canvas.getAttribute("data-highlighting")).toBe("path");
    expect(getByTestId("a").textContent).toBe("visited");
    expect(getByTestId("b").textContent).toBe("current");
    expect(getByTestId("c").textContent).toBe("none");
  });

  test("highlighting does not change the nodes or edges it is given", () => {
    feed.nodes = [node("a"), node("b", { selected: true }), node("c")];
    const before = JSON.stringify([feed.nodes, feed.edges]);
    const { view } = mount();
    view();
    fireEvent.focusIn(document.querySelector(".react-flow__node")!);
    expect(JSON.stringify([feed.nodes, feed.edges])).toBe(before);
  });
});
