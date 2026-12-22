import { describe, expect, test } from "vite-plus/test";
import type { Node } from "@xyflow/react";
import { groupNodeId, sizeOf, templateToNodes } from "../loopGraphConverter";
import {
  makeRoom,
  makeRoomForOpenGroups,
  moveBack,
  restoreLayout,
  updateGroup,
  type RoomPushes,
} from "../loopGroups";
import { snapshotPositions } from "../autoLayout";
import { NodeType } from "../../types";

const g = { id: "g1", name: "G", collapsed: true };
const loopNode = (id: string, x: number, y: number, grouped = false) => ({
  id,
  type: NodeType.Cmd,
  label: id,
  config: { __pos: { x, y }, ...(grouped ? { __group: g } : {}) },
});

/** A collapsed group of two nodes with loose nodes: one under where its frame will be, two clear of it. */
const loop = () =>
  templateToNodes({
    nodes: [
      loopNode("m1", 500, 500, true),
      loopNode("m2", 800, 500, true),
      loopNode("under", 600, 600),
      loopNode("right", 1300, 500),
      loopNode("far", 3000, 3000),
    ],
  });

const positions = (nodes: Node[]) =>
  Object.fromEntries(nodes.map((node) => [node.id, { ...node.position }]));
const rectOf = (node: Node) => ({
  left: node.position.x,
  top: node.position.y,
  right: node.position.x + (node.width ?? sizeOf(node).width),
  bottom: node.position.y + (node.height ?? sizeOf(node).height),
});

describe("making room for an opened group", () => {
  test("only the nodes the frame would cover are moved, and they end up clear of it", () => {
    const before = loop();
    const opened = updateGroup(before, "g1", { collapsed: false });
    const frame = opened.find((node) => node.id === groupNodeId("g1"))!;
    const covered = rectOf(opened.find((node) => node.id === "under")!);
    const mine = rectOf(frame);
    // The frame does lie over "under" before anything is moved.
    expect(
      covered.left < mine.right && covered.top < mine.bottom && covered.bottom > mine.top,
    ).toBe(true);

    const room = makeRoom(opened, "g1");
    expect(Object.keys(room.pushes)).toEqual(["under"]);

    const after = positions(room.nodes);
    const was = positions(opened);
    expect(after.right).toEqual(was.right);
    expect(after.far).toEqual(was.far);
    expect(after.m1).toEqual(was.m1);
    expect(after.m2).toEqual(was.m2);
    expect(after.under).not.toEqual(was.under);

    const newFrame = rectOf(room.nodes.find((node) => node.id === groupNodeId("g1"))!);
    const moved = rectOf(room.nodes.find((node) => node.id === "under")!);
    const apart =
      moved.left >= newFrame.right ||
      moved.right <= newFrame.left ||
      moved.top >= newFrame.bottom ||
      moved.bottom <= newFrame.top;
    expect(apart).toBe(true);
  });

  test("opening a group and closing it again leaves every node where it was", () => {
    const before = loop();
    const room = makeRoom(updateGroup(before, "g1", { collapsed: false }), "g1");
    const closed = moveBack(updateGroup(room.nodes, "g1", { collapsed: true }), room.pushes);
    expect(positions(closed)).toEqual(positions(before));
  });

  test("a pushed node that lands on another pushes it too, and closing undoes both", () => {
    const before = templateToNodes({
      nodes: [
        loopNode("m1", 500, 500, true),
        loopNode("m2", 800, 500, true),
        loopNode("under", 600, 600),
        loopNode("next", 600, 680),
      ],
    });
    const room = makeRoom(updateGroup(before, "g1", { collapsed: false }), "g1");
    expect(Object.keys(room.pushes).sort()).toEqual(["next", "under"]);
    const next = rectOf(room.nodes.find((node) => node.id === "next")!);
    const under = rectOf(room.nodes.find((node) => node.id === "under")!);
    expect(next.top >= under.bottom || next.left >= under.right).toBe(true);

    const closed = moveBack(updateGroup(room.nodes, "g1", { collapsed: true }), room.pushes);
    expect(positions(closed)).toEqual(positions(before));
  });

  test("a group with nothing under it moves nothing", () => {
    const before = templateToNodes({
      nodes: [loopNode("m1", 500, 500, true), loopNode("m2", 800, 500, true)],
    });
    const opened = updateGroup(before, "g1", { collapsed: false });
    const room = makeRoom(opened, "g1");
    expect(room.pushes).toEqual({});
    expect(room.nodes).toBe(opened);
  });
});

describe("two open groups", () => {
  const second = { id: "g2", name: "H", collapsed: true };
  const inH = (id: string, x: number, y: number) => ({
    id,
    type: NodeType.Cmd,
    label: id,
    config: { __pos: { x, y }, __group: second },
  });

  test("closing the first leaves nothing under the second that is still open", () => {
    // X lies under A's frame; B sits further down-right, where X is pushed to.
    const before = templateToNodes({
      nodes: [
        loopNode("m1", 500, 500, true),
        loopNode("m2", 800, 500, true),
        loopNode("x", 600, 600),
        inH("h1", 500, 780),
        inH("h2", 800, 780),
      ],
    });
    const pushes = new Map<string, RoomPushes>();
    const open = (nodes: Node[], groupId: string) => {
      const room = makeRoom(updateGroup(nodes, groupId, { collapsed: false }), groupId);
      pushes.set(groupId, room.pushes);
      return room.nodes;
    };
    const both = open(open(before, "g1"), "g2");

    // Close A, putting its pushes back, then make room again for B, which is open.
    const pushedByA = pushes.get("g1")!;
    pushes.delete("g1");
    const afterClose = makeRoomForOpenGroups(
      moveBack(updateGroup(both, "g1", { collapsed: true }), pushedByA),
      pushes,
    );

    const frameB = rectOf(afterClose.find((node) => node.id === groupNodeId("g2"))!);
    const x = rectOf(afterClose.find((node) => node.id === "x")!);
    const apart =
      x.left >= frameB.right ||
      x.right <= frameB.left ||
      x.top >= frameB.bottom ||
      x.bottom <= frameB.top;
    expect(apart).toBe(true);

    // Closing B too puts everything back where it began.
    const closed = moveBack(
      updateGroup(afterClose, "g2", { collapsed: true }),
      pushes.get("g2") ?? {},
    );
    expect(positions(closed)).toEqual(positions(before));
  });
});

describe("Undo layout after closing a group", () => {
  test("a node going back to where an open group now lies is moved clear of it", () => {
    const member = (id: string, x: number, y: number, group: string) => ({
      ...loopNode(id, x, y),
      config: { __pos: { x, y }, __group: { id: group, name: group, collapsed: true } },
    });
    const pushes = new Map<string, RoomPushes>();
    const open = (nodes: Node[], groupId: string) => {
      const room = makeRoom(updateGroup(nodes, groupId, { collapsed: false }), groupId);
      pushes.set(groupId, room.pushes);
      return room.nodes;
    };
    const loaded = templateToNodes({
      nodes: [
        member("g1", 0, 0, "g"),
        member("g2", 0, 300, "g"),
        member("k1", -200, -340, "k"),
        member("k2", 8, 0, "k"),
        loopNode("x", 195, 0),
      ],
    });
    // G pushes X aside; K then moves G down, and lies over where X was.
    const both = open(open(loaded, "g"), "k");
    expect(Object.keys(pushes.get("g")!)).toEqual(["x"]);
    const undo = {
      positions: snapshotPositions(both),
      pushes: new Map(pushes),
      closed: new Set<string>(),
    };
    pushes.clear();

    const after = restoreLayout(updateGroup(both, "g", { collapsed: true }), undo, pushes);

    const x = rectOf(after.find((node) => node.id === "x")!);
    const k = rectOf(after.find((node) => node.id === groupNodeId("k"))!);
    expect(x.left < k.right && x.right > k.left && x.top < k.bottom && x.bottom > k.top).toBe(
      false,
    );
    expect(pushes.get("k")).toHaveProperty("x");
  });
});
