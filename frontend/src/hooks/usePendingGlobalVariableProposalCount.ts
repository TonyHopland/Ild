import { usePendingProposalCount, type ProposalCountKind } from "./usePendingProposalCount";
import { globalVariableService } from "../services/auth";

const pendingGlobalVariableProposals: ProposalCountKind<number> = {
  key: "global-variable",
  read: () => globalVariableService.pendingProposalCount(),
  empty: 0,
  hints: ["RequestCreated", "RequestDecided"],
  matches: (payload) => (payload as { kind?: string }).kind === "globalVariable",
};

/**
 * How many global variable requests wait for a human, read on every
 * (re)connect once the hub group is joined and on every request hint for them.
 * Only the latest read counts; one that fails shows no count rather than an old one.
 */
export function usePendingGlobalVariableProposalCount(): number {
  return usePendingProposalCount(pendingGlobalVariableProposals);
}
