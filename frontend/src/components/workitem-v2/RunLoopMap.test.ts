import { describe, expect, it } from "vite-plus/test";
import { LoopRunNodeStatus } from "../../types";
import { groupedGraph, visitsOf } from "../../test-fixtures/runs";
import { templateToEdges, templateToNodes } from "../../utils/loopGraphConverter";
import { shownPath } from "./RunLoopMap";

const S = LoopRunNodeStatus;
const nodes = templateToNodes(groupedGraph);
const edges = templateToEdges(groupedGraph);
const visits = visitsOf(groupedGraph);

describe("shownPath with closed groups", () => {
  it("marks a box as visited from its members, and as current while the run is at one", () => {
    const run = visits(
      ["start", S.Succeeded],
      ["plan", S.Succeeded],
      ["build", S.Succeeded],
      ["test", S.Running],
    );

    expect(shownPath(nodes, edges, run, "test").path).toMatchObject({
      nodes: ["start", "plan", "group:dev"],
      current: "group:dev",
    });
  });

  it("marks the lines into and out of a box, also one drawn as part of another", () => {
    const run = visits(
      ["start", S.Succeeded],
      ["plan", S.Succeeded],
      ["build", S.Succeeded],
      ["test", S.Failed],
      ["cleanup", S.Succeeded],
    );

    const shown = shownPath(nodes, edges, run, "cleanup");

    // e-fail is drawn as part of e-give-up; e-build lies inside the box.
    expect(shown.path.edges).toEqual(["e-start", "e-plan", "e-give-up"]);
    expect(shown.edges.map((edge) => edge.id)).toEqual([
      "e-start",
      "e-plan",
      "e-side",
      "e-give-up",
    ]);
  });
});
