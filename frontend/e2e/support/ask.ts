import { graph, reviewNode, TEMPLATE, visited } from "../../src/test-fixtures/needsYou";
import { parkedRun } from "../../src/test-fixtures/parkedNode";
import { LoopRunNodeStatus, type WorkItem } from "../../src/types";
import type { FakeServer } from "./app";

export const PLAN = "I drafted the plan. Is this the scope you want?";

/** The item's run waits at a Human node that asks with the agent's last message. */
export function ask(server: FakeServer, ...parked: WorkItem[]) {
  server.items = parked;
  server.loops[0] = { ...server.loops[0], ...graph(reviewNode) };
  server.runs = parked.map((i) =>
    parkedRun("review", {
      id: i.currentLoopRunId!,
      workItemId: i.id,
      ...TEMPLATE,
      loopTemplateId: "tmpl-1",
      waitingRunNodeId: "exec-review",
      nodes: [
        ...visited("Triage", "Plan"),
        {
          ...visited("Review Proposal")[0],
          id: "exec-review",
          status: LoopRunNodeStatus.WaitingHuman,
        },
      ],
    }),
  );
  server.prompt = `Review this:\n\n${PLAN}`;
  server.message = PLAN;
}
