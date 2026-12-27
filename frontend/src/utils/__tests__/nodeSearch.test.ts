import { describe, expect, test } from "vite-plus/test";
import type { Node } from "@xyflow/react";
import { findNodes } from "../nodeSearch";
import { templateToNodes } from "../loopGraphConverter";
import { NodeType } from "../../types";

const nodes: Node[] = templateToNodes({
  nodes: [
    { id: "1", type: NodeType.Start, label: "Begin", config: {} },
    { id: "2", type: NodeType.AI, label: "Write Code", config: { prompt: "Fix the Flaky test" } },
    {
      id: "3",
      type: NodeType.Cmd,
      label: "Run",
      config: { command: "npm test", __pos: { x: 0, y: 0 }, __note: "hidden zebra" },
    },
    {
      id: "4",
      type: NodeType.Human,
      label: "Ask",
      config: { humanPrompt: "Is the flaky one fixed?" },
    },
  ],
});

describe("findNodes", () => {
  test("finds a node by its label, ignoring case", () => {
    expect(findNodes(nodes, "write")).toEqual(["2"]);
    expect(findNodes(nodes, "BEGIN")).toEqual(["1"]);
  });

  test("finds nodes by prompt, command and other text, in node order", () => {
    expect(findNodes(nodes, "flaky")).toEqual(["2", "4"]);
    expect(findNodes(nodes, "npm")).toEqual(["3"]);
  });

  test("a blank query and a missing text find nothing; layout keys are not text", () => {
    expect(findNodes(nodes, "  ")).toEqual([]);
    expect(findNodes(nodes, "zzz")).toEqual([]);
    expect(findNodes(nodes, "zebra")).toEqual([]);
  });
});
