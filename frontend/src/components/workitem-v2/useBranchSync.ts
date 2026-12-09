import { useState, useEffect, useCallback, useRef } from "react";
import type { WorkItem } from "../../types";
import { workItemService } from "../../services/auth";

/** One work item's run branch against origin: its forge link, and a person's push and pull, each with its own wait and outcome. */
export function useBranchSync(workItem: WorkItem | null) {
  const [pushBranchLoading, setPushBranchLoading] = useState(false);
  const [pushBranchError, setPushBranchError] = useState<string | null>(null);
  const [pushBranchMessage, setPushBranchMessage] = useState<string | null>(null);
  const [pullBranchLoading, setPullBranchLoading] = useState(false);
  const [pullBranchError, setPullBranchError] = useState<string | null>(null);
  const [pullBranchMessage, setPullBranchMessage] = useState<string | null>(null);

  // The branch's forge link is computed only by the single work item read, and
  // the item the dialog shows usually comes from a board list, so the dialog
  // reads it itself. A read applies only while it is the latest one started,
  // and the link shows only for the item and branch name that read answered.
  // A latest read that fails drops the link rather than keep an unconfirmed one.
  const [branchLink, setBranchLink] = useState<{
    workItemId: string;
    branchName: string | null | undefined;
    url: string | null;
    problem: string | null;
  } | null>(null);
  const branchLinkGeneration = useRef(0);
  const [pushCount, setPushCount] = useState(0);

  useEffect(() => {
    const generation = ++branchLinkGeneration.current;
    const workItemId = workItem?.id;
    if (!workItemId || !workItem?.branchName) return;
    workItemService
      .getById(workItemId)
      .then((read) => {
        if (generation !== branchLinkGeneration.current) return;
        setBranchLink({
          workItemId,
          branchName: read.branchName,
          url: read.branchUrl ?? null,
          problem: read.worktreeProblem ?? null,
        });
      })
      .catch(() => {
        if (generation === branchLinkGeneration.current) setBranchLink(null);
      });
  }, [
    workItem?.id,
    workItem?.branchName,
    workItem?.worktreePath,
    workItem?.currentLoopRunId,
    workItem?.currentNodeLabel,
    workItem?.status,
    pushCount,
  ]);

  const branchUrl =
    workItem?.branchName &&
    branchLink?.workItemId === workItem.id &&
    branchLink.branchName === workItem.branchName &&
    branchLink.url &&
    (branchLink.url.startsWith("https://") || branchLink.url.startsWith("http://"))
      ? branchLink.url
      : null;

  const worktreeProblem =
    branchLink?.workItemId === workItem?.id ? (branchLink?.problem ?? null) : null;

  // Commit all changes and push the branch to origin — for keeping work from
  // a loop that has no PR node. Mirrors the preview action shape.
  const handlePushBranch = useCallback(async () => {
    if (!workItem) return;
    setPushBranchLoading(true);
    setPushBranchError(null);
    setPushBranchMessage(null);
    try {
      const result = await workItemService.pushBranch(workItem.id);
      setPushBranchMessage(`Pushed ${result.branch} to origin.`);
      setPushCount((count) => count + 1);
    } catch (error) {
      setPushBranchError((error as { message?: string })?.message ?? "Failed to push branch.");
    } finally {
      setPushBranchLoading(false);
    }
  }, [workItem?.id]);

  // Pick up commits pushed to this run's branch after the run started — the
  // inverse of Push branch, and the only way to get them: git inside the
  // worktree has no credentials of its own.
  const handlePullBranch = useCallback(async () => {
    if (!workItem) return;
    setPullBranchLoading(true);
    setPullBranchError(null);
    setPullBranchMessage(null);
    try {
      const result = await workItemService.pullBranch(workItem.id);
      // A dirty worktree or a conflict comes back as a successful response
      // carrying success: false — it is an outcome to act on, not a transport
      // failure — so the outcome, not the HTTP status, decides how it reads.
      if (result.success) {
        setPullBranchMessage(result.message);
      } else {
        setPullBranchError(result.message);
      }
    } catch (error) {
      setPullBranchError((error as { message?: string })?.message ?? "Failed to pull branch.");
    } finally {
      setPullBranchLoading(false);
    }
  }, [workItem?.id]);

  return {
    pushBranchLoading,
    pushBranchError,
    pushBranchMessage,
    handlePushBranch,
    branchUrl,
    worktreeProblem,
    pullBranchLoading,
    pullBranchError,
    pullBranchMessage,
    handlePullBranch,
  };
}

export type BranchSyncAct = ReturnType<typeof useBranchSync>;
