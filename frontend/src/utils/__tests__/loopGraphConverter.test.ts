import { describe, expect, test } from "vite-plus/test";
import type { Node } from "@xyflow/react";
import { EdgeType, NodeType, type LoopNode, type LoopNodeEdge } from "../../types";
import {
  groupNodeId,
  isGroupNode,
  LOOP_GROUP_NODE_TYPE,
  nodesToLoopNodes,
  templateToNodes,
  type LoopGroupData,
} from "../loopGraphConverter";
import { displayEdges, groupDragsToMembers, groupNodes, ungroup, updateGroup } from "../loopGroups";
import { templateToEdges } from "../loopGraphConverter";

const stored = (id: string, name: string, collapsed: boolean) => ({ id, name, collapsed });

function loopNode(id: string, x: number, group?: ReturnType<typeof stored>): LoopNode {
  return {
    id,
    type: NodeType.Cmd,
    label: id,
    config: { command: `run ${id}`, __pos: { x, y: 0 }, ...(group ? { __group: group } : {}) },
  };
}

const template = (...nodes: LoopNode[]) => ({ nodes });

const groupOf = (nodes: Node[], groupId: string) =>
  nodes.find((node) => node.id === groupNodeId(groupId))!;

describe("groups in the graph converter", () => {
  test("a group in node config becomes a group node, and writing the nodes back restores it", () => {
    const g = stored("g1", "Summarize", false);
    const source = template(loopNode("a", 0, g), loopNode("b", 300, g), loopNode("c", 900));
    const nodes = templateToNodes(source);

    const frame = groupOf(nodes, "g1");
    expect(frame.type).toBe(LOOP_GROUP_NODE_TYPE);
    expect(frame.data).toMatchObject({
      groupId: "g1",
      name: "Summarize",
      collapsed: false,
      memberCount: 2,
    });
    // It frames both members and not the third node.
    expect(frame.position.x).toBeLessThan(0);
    expect(frame.position.x + (frame.width ?? 0)).toBeGreaterThan(300);
    expect(frame.position.x + (frame.width ?? 0)).toBeLessThan(900);

    const written = nodesToLoopNodes(nodes);
    expect(written).toHaveLength(3);
    expect(written.map((node) => node.config.__group)).toEqual([g, g, undefined]);
    expect(written[0].config.command).toBe("run a");
    expect(written[1].config.__pos).toEqual({ x: 300, y: 0 });
  });

  test("a collapsed group hides its members and is one box; the real nodes are still written", () => {
    const g = stored("g1", "Summarize", true);
    const nodes = templateToNodes(
      template(loopNode("a", 0, g), loopNode("b", 300, g), loopNode("c", 900)),
    );

    expect(nodes.filter((node) => node.hidden).map((node) => node.id)).toEqual(["a", "b"]);
    const box = groupOf(nodes, "g1");
    expect(box.width).toBe(240);
    expect(
      nodesToLoopNodes(nodes).map(
        (node) => (node.config.__group as { collapsed: boolean } | undefined)?.collapsed,
      ),
    ).toEqual([true, true, undefined]);
  });

  test("the group nodes are left out when asked, and the members are all shown", () => {
    const g = stored("g1", "Summarize", true);
    const nodes = templateToNodes(template(loopNode("a", 0, g), loopNode("b", 300)), {
      groups: false,
    });
    expect(nodes.some(isGroupNode)).toBe(false);
    expect(nodes.some((node) => node.hidden)).toBe(false);
  });

  test("a loop without groups is converted as it always was", () => {
    const nodes = templateToNodes(template(loopNode("a", 0), loopNode("b", 300)));
    expect(nodes).toHaveLength(2);
    expect(nodesToLoopNodes(nodes).every((node) => node.config.__group === undefined)).toBe(true);
  });

  test("renaming and collapsing a group is written to its members", () => {
    const nodes = templateToNodes(
      template(loopNode("a", 0, stored("g1", "Old", false)), loopNode("b", 300)),
    );
    const next = updateGroup(updateGroup(nodes, "g1", { name: "New" }), "g1", { collapsed: true });
    expect(nodesToLoopNodes(next)[0].config.__group).toEqual(stored("g1", "New", true));
    expect(next.find((node) => node.id === "a")?.hidden).toBe(true);
  });

  test("collapsing a group leaves none of its members selected, so Delete cannot remove them unseen", () => {
    const nodes = templateToNodes(
      template(loopNode("a", 0, stored("g1", "One", false)), loopNode("b", 300)),
    );
    const picked = nodes.map((node) => (node.id === "a" ? { ...node, selected: true } : node));
    const next = updateGroup(picked, "g1", { collapsed: true });
    expect(next.find((node) => node.id === "a")).toMatchObject({ hidden: true, selected: false });
  });

  test("grouping selected nodes and ungrouping them", () => {
    const nodes = templateToNodes(
      template(loopNode("a", 0), loopNode("b", 300), loopNode("c", 600)),
    );
    const grouped = groupNodes(nodes, ["a", "b"], "Pair");
    const written = nodesToLoopNodes(grouped);
    expect((written[0].config.__group as { name: string }).name).toBe("Pair");
    expect(written[2].config.__group).toBeUndefined();

    const id = (grouped.find(isGroupNode)!.data as LoopGroupData).groupId;
    const apart = ungroup(grouped, id);
    expect(apart.some(isGroupNode)).toBe(false);
    expect(nodesToLoopNodes(apart).every((node) => node.config.__group === undefined)).toBe(true);
  });

  test("a node already in a group is not taken into another", () => {
    const nodes = templateToNodes(
      template(loopNode("a", 0, stored("g1", "One", false)), loopNode("b", 300)),
    );
    const grouped = groupNodes(nodes, ["a", "b"], "Two");
    expect(
      nodesToLoopNodes(grouped).map(
        (node) => (node.config.__group as { id: string } | undefined)?.id,
      ),
    ).toEqual(["g1", expect.stringMatching(/^g-/)]);
  });

  test("a group whose members are all gone is dropped", () => {
    const nodes = templateToNodes(
      template(loopNode("a", 0, stored("g1", "One", false)), loopNode("b", 300)),
    );
    const left = ungroup(
      nodes.filter((node) => node.id !== "a"),
      "nothing",
    );
    expect(left.some(isGroupNode)).toBe(false);
  });

  test("dragging a group moves its members by the same distance", () => {
    const nodes = templateToNodes(
      template(loopNode("a", 0, stored("g1", "One", false)), loopNode("b", 300)),
    );
    const frame = groupOf(nodes, "g1");
    const changes = groupDragsToMembers(
      [
        {
          id: frame.id,
          type: "position",
          dragging: true,
          position: { x: frame.position.x + 50, y: frame.position.y + 20 },
        },
      ],
      nodes,
    );
    expect(changes).toEqual([
      { id: "a", type: "position", dragging: true, position: { x: 50, y: 20 } },
    ]);
  });
});

describe("edges of a collapsed group", () => {
  const edge = (id: string, from: string, to: string): LoopNodeEdge => ({
    id,
    sourceNodeId: from,
    targetNodeId: to,
    edgeType: EdgeType.OnSuccess,
  });

  test("attach to the box, and those inside the group are left out; the edges themselves are unchanged", () => {
    const g = stored("g1", "Group", true);
    const nodes = templateToNodes(
      template(
        loopNode("in", 0),
        loopNode("a", 300, g),
        loopNode("b", 600, g),
        loopNode("out", 900),
      ),
    );
    const edges = templateToEdges({
      edges: [edge("e1", "in", "a"), edge("e2", "a", "b"), edge("e3", "b", "out")],
    });

    const shown = displayEdges(nodes, edges);
    expect(shown.map((e) => [e.id, e.source, e.target])).toEqual([
      ["e1", "in", groupNodeId("g1")],
      ["e3", groupNodeId("g1"), "out"],
    ]);
    expect(edges.map((e) => [e.source, e.target])).toEqual([
      ["in", "a"],
      ["a", "b"],
      ["b", "out"],
    ]);
  });

  test("are the edges as they are when nothing is collapsed", () => {
    const nodes = templateToNodes(
      template(loopNode("a", 0, stored("g1", "Group", false)), loopNode("b", 300)),
    );
    const edges = templateToEdges({ edges: [edge("e1", "a", "b")] });
    expect(displayEdges(nodes, edges)).toBe(edges);
  });
});
