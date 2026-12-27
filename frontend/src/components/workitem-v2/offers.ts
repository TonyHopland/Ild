import {
  LoopRun,
  LoopRunStatus,
  WorkItem,
  WorkItemPermissionState,
  WorkItemStatus,
} from "../../types";
import { holderElsewhere } from "../../utils/claim";
import { branchHoldOf, startBlockOf } from "../../utils/labels";

// Whether the footer offers to start a Ready item early, and whether a pull
// request asks to be merged by hand. Plain rules the modal and the action
// thread share, kept out of the components.

/** Why an item waits on a person to say whether its pull request is opened (Open PR = Ask). */
export const OPEN_PR_AWAITING_APPROVAL = "PR Awaiting Approval";

/**
 * Whether a parked item waits for an answer: its run has an execution waiting on
 * a person, whatever reason the server parked it for, so a reason added later
 * keeps its answer buttons. Until the run's detail is read (`run` null, or still
 * the one from before the run stopped), an item that lists answers is taken to
 * wait for one.
 */
export function waitsForAnswer(
  workItem: Pick<WorkItem, "humanFeedbackActions">,
  run: Pick<LoopRun, "status" | "waitingRunNodeId"> | null,
): boolean {
  // The item is moved to Needs you before its run is parked.
  return run && run.status !== LoopRunStatus.Running
    ? !!run.waitingRunNodeId
    : !!workItem.humanFeedbackActions;
}

/** Whether a person can still say which repository the item belongs to, queued or not. */
export function asksWhichRepository(
  workItem: Pick<WorkItem, "status" | "startBlock" | "claim">,
): boolean {
  return (
    (workItem.startBlock?.kind === "noRepositoryAddress" ||
      workItem.startBlock?.kind === "missingRepository") &&
    workItem.status !== WorkItemStatus.Done &&
    !holderElsewhere(workItem)
  );
}

/** The repository limit holding a Ready item back, or null when it is not held or could not start anyway. */
export function repositoryHoldOf(
  workItem: Pick<WorkItem, "status" | "repositoryParallelismHold" | "startBlock" | "branchHold">,
): WorkItem["repositoryParallelismHold"] {
  return workItem.status === WorkItemStatus.Ready &&
    !startBlockOf(workItem) &&
    !branchHoldOf(workItem)
    ? (workItem.repositoryParallelismHold ?? null)
    : null;
}

/** The wait for a free slot, or null when the item is not held by it or something else is named first. */
export function concurrencyHoldOf(
  workItem: Pick<
    WorkItem,
    "status" | "concurrencyLimitHold" | "repositoryParallelismHold" | "startBlock" | "branchHold"
  >,
  schedulerPaused: boolean | undefined,
): WorkItem["concurrencyLimitHold"] {
  return workItem.status === WorkItemStatus.Ready &&
    !startBlockOf(workItem) &&
    !branchHoldOf(workItem) &&
    !repositoryHoldOf(workItem) &&
    !schedulerPaused
    ? (workItem.concurrencyLimitHold ?? null)
    : null;
}

/**
 * The start the footer offers a Ready item: "anyway" past a repository limit
 * that holds it, "now" when only a paused scheduler does, otherwise none. An
 * item this ILD cannot start, or whose branch is in use, is offered none.
 */
export function startOfferOf(
  workItem: Pick<
    WorkItem,
    "status" | "repositoryParallelismHold" | "startBlock" | "branchHold" | "claim"
  >,
  schedulerPaused: boolean | undefined,
): "anyway" | "now" | null {
  if (startBlockOf(workItem) || branchHoldOf(workItem) || holderElsewhere(workItem)) return null;
  if (repositoryHoldOf(workItem)) return "anyway";
  return workItem.status === WorkItemStatus.Ready && schedulerPaused === true ? "now" : null;
}

/**
 * An earlier version of ILD turned on the provider's own auto-merge for the
 * pull request and ILD has not yet cancelled it, so the provider may merge it
 * whatever Merge is set to.
 */
export function providerMayStillMerge(run: Pick<LoopRun, "prAutoMerge">): boolean {
  return (
    run.prAutoMerge === "Native" ||
    run.prAutoMerge === "IldPendingUnconfirmed" ||
    run.prAutoMerge === "Disarming"
  );
}

/**
 * Why ILD has not merged a pull request whose Merge permission is Allow, while
 * the run waits on it and ILD has not yet tried its head: no CI, CI not green, a block
 * at the provider. Null when nothing stands in the way, or ILD is not the one
 * to merge it.
 */
export function waitsToMerge(
  run: Pick<
    LoopRun,
    "status" | "prAutoMerge" | "prSnapshot" | "prMergeRefusal" | "prMergeOnNewHead"
  >,
  merge: WorkItemPermissionState,
): string | null {
  if (merge !== "allow" || run.status !== LoopRunStatus.WaitingHuman) return null;
  if (run.prSnapshot?.state !== "open" || run.prSnapshot.merged) return null;
  const tries =
    !run.prAutoMerge ||
    run.prAutoMerge === "IldPending" ||
    run.prAutoMerge === "Disarmed" ||
    (run.prAutoMerge === "IldFailed" && run.prMergeOnNewHead === true);
  if (!tries) return null;
  return run.prMergeRefusal ?? null;
}

/**
 * ILD tried to merge the pull request's current head and could not, so a person is
 * asked to. Only while the run still waits on that merge: a pull request closed
 * since, or a run that has moved on, needs no one to merge it, and a new head
 * gets an attempt of its own.
 */
export function asksForManualMerge(
  run: Pick<LoopRun, "status" | "prAutoMerge" | "prSnapshot" | "prMergeOnNewHead">,
): boolean {
  return (
    run.prAutoMerge === "IldFailed" &&
    run.prMergeOnNewHead !== true &&
    run.status === LoopRunStatus.WaitingHuman &&
    run.prSnapshot?.state !== "closed"
  );
}
