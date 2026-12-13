import { anyOf, boardHint, useProposalList, type ProposalListKind } from "./useProposalList";
import { loopTemplateProposalService } from "../services/auth";
import type { LoopTemplateProposal } from "../types";

export type LoopTemplateProposalsTarget =
  | { workItemId: string }
  | { chatSessionId: string }
  | { templateId: string };

type Mode = "item" | "template" | "chat";

function modeOf(target: LoopTemplateProposalsTarget) {
  if ("workItemId" in target) return ["item", target.workItemId] as const;
  if ("templateId" in target) return ["template", target.templateId] as const;
  return ["chat", target.chatSessionId] as const;
}

const loopTemplateProposals: ProposalListKind<Mode, LoopTemplateProposal> = {
  key: "loop-template",
  read: (mode, id) =>
    loopTemplateProposalService.list(
      mode === "item"
        ? { workItemId: id }
        : mode === "template"
          ? { templateId: id, status: "Pending" }
          : { chatSessionId: id },
    ),
  hint: () => {
    const aboutLoopTemplates = (payload: { kind: string }) => payload.kind === "loopTemplate";
    return anyOf([
      boardHint("RequestCreated", aboutLoopTemplates),
      boardHint("RequestDecided", aboutLoopTemplates),
    ]);
  },
};

/**
 * The loop template requests one work item's loop runs made, those one chat
 * made, or those pending for one template, kept current by snapshot reads: on
 * every (re)connect once the hub group is joined, on a hint for this target, and
 * on `refresh`. Any such hint reaches every list, since it does not say which
 * run or chat made it.
 */
export function useLoopTemplateProposals(target: LoopTemplateProposalsTarget) {
  const [mode, id] = modeOf(target);
  return useProposalList(loopTemplateProposals, mode, id);
}
