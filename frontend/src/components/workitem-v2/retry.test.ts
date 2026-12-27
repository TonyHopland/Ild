import { describe, expect, test } from "vite-plus/test";
import { LoopRunNodeStatus, LoopRunStatus, NodeType, WorkItemStatus } from "../../types";
import {
  nodeOffersResume,
  nodeTakesRetry,
  resumeDisabledReason,
  retryableRunNodeId,
  runOffersRetry,
  runReopensOnRetry,
  runTakesRetryNow,
} from "./retry";

describe("when a run can go back to a node", () => {
  test.each([
    [LoopRunStatus.WaitingHuman, false, true, true],
    [LoopRunStatus.Running, true, true, true],
    [LoopRunStatus.Running, false, true, false],
    [LoopRunStatus.Completed, false, false, false],
    [LoopRunStatus.Failed, false, false, false],
  ])(
    "a %s run (paused: %s) offers a retry: %s, takes one now: %s",
    (status, isPaused, offers, now) => {
      expect(runOffersRetry({ status })).toBe(offers);
      expect(runTakesRetryNow({ status, isPaused })).toBe(now);
    },
  );

  const waiting = {
    status: WorkItemStatus.HumanFeedback,
    humanFeedbackReason: "Node Failed",
    currentLoopRunId: "run-1",
  };
  test.each([
    ["a run that ended on its failed node", LoopRunStatus.Failed, waiting, true],
    ["a completed run", LoopRunStatus.Completed, waiting, false],
    ["a cancelled run", LoopRunStatus.Cancelled, waiting, false],
    [
      "a run that failed for another reason",
      LoopRunStatus.Failed,
      { ...waiting, humanFeedbackReason: "Run Crashed" },
      false,
    ],
    [
      "a run its item no longer waits on",
      LoopRunStatus.Failed,
      { ...waiting, status: WorkItemStatus.Backlog },
      false,
    ],
    [
      "a run that is not its item's current run",
      LoopRunStatus.Failed,
      { ...waiting, currentLoopRunId: "run-2" },
      false,
    ],
  ])("whether a retry reopens %s", (_, status, workItem, reopens) => {
    expect(runReopensOnRetry({ id: "run-1", status }, workItem)).toBe(reopens);
  });

  test.each(Object.values(NodeType))("a failed %s node is retried", (nodeType) => {
    expect(nodeTakesRetry(LoopRunNodeStatus.Failed, nodeType)).toBe(true);
  });

  test("a Start or Cleanup that did not fail and the node running now are never retried; any other node is", () => {
    expect(nodeTakesRetry(LoopRunNodeStatus.Succeeded, NodeType.Start)).toBe(false);
    expect(nodeTakesRetry(LoopRunNodeStatus.Succeeded, NodeType.Cleanup)).toBe(false);
    expect(nodeTakesRetry(LoopRunNodeStatus.Running, NodeType.Start)).toBe(false);
    expect(nodeTakesRetry(LoopRunNodeStatus.Running, NodeType.AI)).toBe(false);
    expect(nodeTakesRetry(LoopRunNodeStatus.Succeeded, NodeType.AI)).toBe(true);
    expect(nodeTakesRetry(LoopRunNodeStatus.Succeeded, undefined)).toBe(true);
  });
});

describe("when an attempt offers Resume", () => {
  test.each([
    [LoopRunNodeStatus.Failed, NodeType.AI, true],
    [LoopRunNodeStatus.Interrupted, NodeType.AI, true],
    [LoopRunNodeStatus.Succeeded, NodeType.AI, false],
    [LoopRunNodeStatus.Failed, NodeType.Cmd, false],
  ])("a %s %s node: %s", (status, nodeType, offered) => {
    expect(nodeOffersResume({ status, nodeType })).toBe(offered);
  });

  test("it is disabled with the server's reason, and enabled without one", () => {
    expect(resumeDisabledReason({ canResume: true })).toBeNull();
    const reason = resumeDisabledReason({
      canResume: false,
      resumeUnavailableReason: "no session recorded",
    });
    expect(reason).toBe("no session recorded");
    expect(resumeDisabledReason({})).toBe("Resume is not available for this attempt");
  });
});

describe("the attempt that offers a retry", () => {
  const at = (id: string, nodeId: string, status: LoopRunNodeStatus) =>
    ({ id, nodeId, status }) as never;

  test("is the node the run is parked on, at its last visit", () => {
    const nodes = [
      at("r1", "plan", LoopRunNodeStatus.Succeeded),
      at("r2", "build", LoopRunNodeStatus.Succeeded),
      at("r3", "plan", LoopRunNodeStatus.Succeeded),
      at("r4", "build", LoopRunNodeStatus.Failed),
    ];
    expect(retryableRunNodeId({ currentNodeId: "build", nodes })).toBe("r4");
    expect(retryableRunNodeId({ currentNodeId: "plan", nodes })).toBe("r3");
  });

  test("is the latest failed or interrupted attempt when the run is not on a node", () => {
    const nodes = [
      at("r1", "plan", LoopRunNodeStatus.Failed),
      at("r2", "plan", LoopRunNodeStatus.Interrupted),
      at("r3", "build", LoopRunNodeStatus.Succeeded),
    ];
    expect(retryableRunNodeId({ currentNodeId: null, nodes })).toBe("r2");
  });

  test("is none when every attempt completed and the run is on none", () => {
    const nodes = [at("r1", "plan", LoopRunNodeStatus.Succeeded)];
    expect(retryableRunNodeId({ currentNodeId: null, nodes })).toBeUndefined();
  });
});
