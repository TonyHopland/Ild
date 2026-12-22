// Stages the three reads the work item dialog needs to know the outputs of the
// node a run is parked on. Not a test file itself, so it is never collected as
// a suite.
import { vi } from "vite-plus/test";
import { loopRunService, loopTemplateService } from "./services/auth";
import { NodeType } from "./types";
import {
  FIXED_NODE_OUTPUTS,
  graphNode,
  parkedRun,
  type ParkedNode,
} from "./test-fixtures/parkedNode";

export {
  FIXED_NODE_OUTPUTS,
  graphNode,
  parkedRun,
  PINNED_VERSION,
  RESERVED_PR_OUTPUTS,
  type ParkedNode,
} from "./test-fixtures/parkedNode";

/**
 * Every run read answers with a run parked on `node`, whose pinned version
 * graph holds that node, and the fixed outputs load. The default node is a
 * Human node that hides nothing.
 */
export function stageParkedNode(node: ParkedNode = { type: NodeType.Human }) {
  const parked = graphNode(node);
  return {
    getRun: vi.spyOn(loopRunService, "getById").mockResolvedValue(parkedRun(parked.id)),
    getVersionGraph: vi
      .spyOn(loopTemplateService, "getVersionGraph")
      .mockResolvedValue({ nodes: [parked], edges: [] }),
    getNodeOutputs: vi
      .spyOn(loopTemplateService, "getNodeOutputs")
      .mockResolvedValue(FIXED_NODE_OUTPUTS),
  };
}
