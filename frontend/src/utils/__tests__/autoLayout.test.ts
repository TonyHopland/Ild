import { describe, expect, test } from "vite-plus/test";
import type { Edge, Node } from "@xyflow/react";
import { restorePositions, snapshotPositions, tidyUp } from "../autoLayout";
import { groupNodeId, templateToNodes } from "../loopGraphConverter";
import { NodeType } from "../../types";

const loopNode = (
  id: string,
  x: number,
  y: number,
  group?: { id: string; name: string; collapsed: boolean },
) => ({
  id,
  type: NodeType.Cmd,
  label: id,
  config: { __pos: { x, y }, ...(group ? { __group: group } : {}) },
});
const edge = (source: string, target: string): Edge => ({
  id: `${source}-${target}`,
  source,
  target,
});
const at = (nodes: Node[], id: string) => nodes.find((node) => node.id === id)!.position;

describe("tidyUp", () => {
  test("lays a chain out left to right, in order, on one line", () => {
    const nodes = templateToNodes({
      nodes: [loopNode("c", 0, 0), loopNode("a", 900, 500), loopNode("b", 20, 700)],
    });
    const tidy = tidyUp(nodes, [edge("a", "b"), edge("b", "c")]);

    expect(at(tidy, "a").x).toBeLessThan(at(tidy, "b").x);
    expect(at(tidy, "b").x).toBeLessThan(at(tidy, "c").x);
    expect(at(tidy, "a").y).toBe(at(tidy, "b").y);
  });

  test("puts the targets of a fork one above the other", () => {
    const nodes = templateToNodes({
      nodes: [loopNode("a", 0, 0), loopNode("b", 0, 0), loopNode("c", 0, 0)],
    });
    const tidy = tidyUp(nodes, [edge("a", "b"), edge("a", "c")]);
    expect(at(tidy, "b").x).toBe(at(tidy, "c").x);
    expect(at(tidy, "b").y).not.toBe(at(tidy, "c").y);
  });

  test("lays a collapsed group out as one box and moves its members together", () => {
    const g = { id: "g1", name: "G", collapsed: true };
    const nodes = templateToNodes({
      nodes: [
        loopNode("a", 0, 0),
        loopNode("m1", 500, 900, g),
        loopNode("m2", 800, 900, g),
        loopNode("z", 100, 100),
      ],
    });
    const tidy = tidyUp(nodes, [edge("a", "m1"), edge("m2", "z")]);

    const box = tidy.find((node) => node.id === groupNodeId("g1"))!;
    expect(box.position.x).toBeGreaterThan(at(tidy, "a").x);
    expect(box.position.x + (box.width ?? 0)).toBeLessThan(at(tidy, "z").x + 1);
    // The members kept their distance from each other.
    expect(at(tidy, "m2").x - at(tidy, "m1").x).toBe(300);
    expect(at(tidy, "m2").y - at(tidy, "m1").y).toBe(0);
  });

  test("no node outside an expanded group lands inside its frame", () => {
    const g = { id: "g1", name: "G", collapsed: false };
    const nodes = templateToNodes({
      nodes: [
        loopNode("a", 0, 0),
        loopNode("m1", 0, 300, g),
        loopNode("m2", 0, 600, g),
        loopNode("m3", 0, 900, g),
        loopNode("side", 0, 1200),
        loopNode("z", 0, 1500),
      ],
    });
    const tidy = tidyUp(nodes, [
      edge("a", "m1"),
      edge("m1", "m2"),
      edge("m1", "m3"),
      edge("a", "side"),
      edge("m2", "z"),
      edge("side", "z"),
    ]);

    const frame = tidy.find((node) => node.id === groupNodeId("g1"))!;
    const inFrame = (node: Node) =>
      node.position.x + 180 > frame.position.x &&
      node.position.x < frame.position.x + (frame.width ?? 0) &&
      node.position.y + 80 > frame.position.y &&
      node.position.y < frame.position.y + (frame.height ?? 0);
    expect(
      tidy
        .filter((node) => node !== frame && inFrame(node))
        .map((node) => node.id)
        .sort(),
    ).toEqual(["m1", "m2", "m3"]);
  });

  test("restoring the snapshot puts every node back", () => {
    const nodes = templateToNodes({ nodes: [loopNode("a", 10, 20), loopNode("b", 700, 5)] });
    const before = snapshotPositions(nodes);
    const tidy = tidyUp(nodes, [edge("a", "b")]);
    expect(at(tidy, "b")).not.toEqual({ x: 700, y: 5 });

    const restored = restorePositions(tidy, before);
    expect(at(restored, "a")).toEqual({ x: 10, y: 20 });
    expect(at(restored, "b")).toEqual({ x: 700, y: 5 });
  });
});
