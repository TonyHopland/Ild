import { useState, useCallback } from "react";
import type { WorkItem } from "../../types";
import { workItemService } from "../../services/auth";

/** A person's merge of one work item's pull request, with its own wait and outcome. */
export function usePullRequestMerge(workItem: WorkItem | null, onSave: (wi: WorkItem) => void) {
  const [mergeLoading, setMergeLoading] = useState(false);
  const [mergeError, setMergeError] = useState<string | null>(null);
  const [mergeMessage, setMergeMessage] = useState<string | null>(null);
  // An edge the refused merge proposes instead; nothing fired until it is chosen.
  const [mergeSuggestedEdge, setMergeSuggestedEdge] = useState<string | null>(null);

  // Merge the linked PR on the remote (and optionally delete the branch), then
  // continue along on_merged. A refusal fires the edge the pull request's state
  // names (on_merge_conflict, on_ci_failed) or leaves the item parked with the
  // error, so the error is surfaced rather than swallowed like the other actions.
  const handleMerge = useCallback(
    async (deleteBranch: boolean) => {
      if (!workItem) return;
      setMergeLoading(true);
      setMergeError(null);
      setMergeMessage(null);
      setMergeSuggestedEdge(null);
      try {
        const result = await workItemService.mergePr(workItem.id, deleteBranch);
        setMergeMessage(
          result.edge
            ? result.output && result.output !== result.edge
              ? `The PR was not merged; ${result.edge} isn't wired, so the run continued along ${result.output}.`
              : `The PR was not merged; the run continued along ${result.edge}.`
            : (result.warning ?? (deleteBranch ? "PR merged and branch deleted." : "PR merged.")),
        );
        // Best effort: the merge went through whether or not this read does.
        await workItemService
          .getById(workItem.id)
          .then(onSave)
          .catch(() => {});
      } catch (error) {
        setMergeError((error as { message?: string })?.message ?? "Failed to merge PR.");
        const details = (error as { details?: { suggestedEdge?: string | null } })?.details;
        setMergeSuggestedEdge(details?.suggestedEdge ?? null);
      } finally {
        setMergeLoading(false);
      }
    },
    [workItem?.id, onSave],
  );

  return { mergeLoading, mergeError, mergeMessage, mergeSuggestedEdge, handleMerge };
}

export type PullRequestMergeAct = ReturnType<typeof usePullRequestMerge>;
