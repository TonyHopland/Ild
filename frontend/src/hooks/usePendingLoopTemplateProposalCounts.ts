import { usePendingRequestCount, type RequestCountKind } from "./usePendingRequestCount";
import { loopTemplateProposalService } from "../services/auth";

const NONE: Record<string, number> = {};

const pendingLoopTemplateProposals: RequestCountKind<Record<string, number>> = {
  key: "loop-template",
  read: async () => (await loopTemplateProposalService.pendingCounts()) ?? NONE,
  empty: NONE,
  hints: ["RequestCreated", "RequestDecided"],
  matches: (payload) => (payload as { kind?: string }).kind === "loopTemplate",
};

/**
 * How many loop template requests wait for a human, per template id, read on
 * every (re)connect once the hub group is joined and on every request hint for
 * them. Only the latest read counts; one that fails shows no counts rather than old ones.
 */
export function usePendingLoopTemplateProposalCounts(): Record<string, number> {
  return usePendingRequestCount(pendingLoopTemplateProposals);
}
