/**
 * What the UI calls each status, reason and review state. The enums carry the
 * server's names (HumanFeedback, WaitingHuman, CHANGES_REQUESTED); nothing on
 * screen shows those directly, it goes through these maps instead.
 */
import {
  LoopRunNodeStatus,
  LoopRunStatus,
  type RepositoryParallelismHold,
  type ConcurrencyLimitHold,
  type StartBlock,
  type WorkItem,
  WorkItemStatus,
} from "../types";

/** The tone a pill takes: the four status colours, the accent, or muted grey. */
export type Tone = "attention" | "danger" | "info" | "success" | "accent" | "muted";

const WORK_ITEM_STATUS: Record<WorkItemStatus, { label: string; tone: Tone }> = {
  [WorkItemStatus.Backlog]: { label: "Backlog", tone: "muted" },
  [WorkItemStatus.WorkQueue]: { label: "Work queue", tone: "muted" },
  [WorkItemStatus.Ready]: { label: "Ready", tone: "info" },
  [WorkItemStatus.Running]: { label: "Running", tone: "accent" },
  [WorkItemStatus.HumanFeedback]: { label: "Waiting for you", tone: "attention" },
  [WorkItemStatus.WaitingForIld]: { label: "Waiting for ILD", tone: "info" },
  [WorkItemStatus.Done]: { label: "Done", tone: "success" },
};

/**
 * The statuses in the order a work item moves through them. The board's columns
 * follow it, left to right, with Ready items in the Work queue column.
 */
export const WORK_ITEM_STATUS_ORDER: readonly WorkItemStatus[] = [
  WorkItemStatus.Backlog,
  WorkItemStatus.WorkQueue,
  WorkItemStatus.Ready,
  WorkItemStatus.Running,
  WorkItemStatus.HumanFeedback,
  WorkItemStatus.WaitingForIld,
  WorkItemStatus.Done,
];

export function workItemStatusLabel(status: WorkItemStatus | string): string {
  return WORK_ITEM_STATUS[status as WorkItemStatus]?.label ?? splitWords(status);
}

export function workItemStatusTone(status: WorkItemStatus | string): Tone {
  return WORK_ITEM_STATUS[status as WorkItemStatus]?.tone ?? "muted";
}

/** The feedback reasons the UI acts on, as the engine writes them. */
export const FEEDBACK_REASON = {
  NodeFailed: "Node Failed",
  DeadEnd: "Dead End",
  OutOfMemory: "Out of Memory",
  HumanInputNeeded: "Human Input Needed",
  PrAwaitingMerge: "PR Awaiting Merge",
} as const;

/** The setting that sets a run's memory limit. */
export const RUN_MEMORY_LIMIT_SETTING = "ILD_RUN_MEMORY_LIMIT";

/**
 * Why an item waits in Needs you. The reasons are a fixed set the engine writes
 * (HumanFeedbackReasons), each listed here; anything else is free text and is shown as written.
 */
const FEEDBACK_REASON_DISPLAY: Record<string, { label: string; tone: Tone }> = {
  [FEEDBACK_REASON.HumanInputNeeded]: { label: "Human input needed", tone: "attention" },
  [FEEDBACK_REASON.NodeFailed]: { label: "Node failed", tone: "danger" },
  [FEEDBACK_REASON.DeadEnd]: { label: "Dead end", tone: "danger" },
  [FEEDBACK_REASON.OutOfMemory]: { label: "Out of memory", tone: "danger" },
  [FEEDBACK_REASON.PrAwaitingMerge]: { label: "PR awaiting merge", tone: "info" },
  "PR Awaiting Approval": { label: "PR awaiting approval", tone: "attention" },
  "Checks Failing Unchanged": { label: "Checks failing unchanged", tone: "attention" },
  "Checks Without Result": { label: "Checks without result", tone: "attention" },
  "Run Crashed": { label: "Run crashed", tone: "danger" },
  "Run Halted": { label: "Run halted", tone: "attention" },
  "Run Cancelled": { label: "Run cancelled", tone: "attention" },
  "AI Provider Throttled": { label: "AI provider interrupted", tone: "attention" },
  "Max AI Steps Reached": { label: "Max AI steps reached", tone: "attention" },
  "Global Variable Missing": { label: "Global variable missing", tone: "attention" },
  "Recovery requires review": { label: "Recovery requires review", tone: "attention" },
  manual: { label: "Manual", tone: "attention" },
  "Rebase Conflict": { label: "Rebase conflict", tone: "attention" },
  "Waiting for ILD": { label: "Waiting for ILD", tone: "info" },
};

/** Whether the reason is one of the fixed set, as against free text. */
export function isFeedbackReason(reason: string): boolean {
  return Object.prototype.hasOwnProperty.call(FEEDBACK_REASON_DISPLAY, reason);
}

export function feedbackReasonLabel(reason: string): string {
  return FEEDBACK_REASON_DISPLAY[reason]?.label ?? reason;
}

export function feedbackReasonTone(reason: string): Tone {
  return FEEDBACK_REASON_DISPLAY[reason]?.tone ?? "attention";
}

const RUN_STATUS: Record<LoopRunStatus, { label: string; tone: Tone }> = {
  [LoopRunStatus.Running]: { label: "Running", tone: "accent" },
  [LoopRunStatus.Completed]: { label: "Completed", tone: "success" },
  [LoopRunStatus.Failed]: { label: "Failed", tone: "danger" },
  [LoopRunStatus.Cancelled]: { label: "Cancelled", tone: "muted" },
  [LoopRunStatus.WaitingHuman]: { label: "Waiting for you", tone: "attention" },
};

export function runStatusLabel(status: LoopRunStatus | string): string {
  return RUN_STATUS[status as LoopRunStatus]?.label ?? splitWords(status);
}

export function runStatusTone(status: LoopRunStatus | string): Tone {
  return RUN_STATUS[status as LoopRunStatus]?.tone ?? "muted";
}

const NODE_STATUS: Record<LoopRunNodeStatus, string> = {
  [LoopRunNodeStatus.Pending]: "Pending",
  [LoopRunNodeStatus.Running]: "Running",
  [LoopRunNodeStatus.Succeeded]: "Succeeded",
  [LoopRunNodeStatus.Failed]: "Failed",
  [LoopRunNodeStatus.Skipped]: "Skipped",
  [LoopRunNodeStatus.WaitingHuman]: "Waiting for you",
  [LoopRunNodeStatus.Interrupted]: "Interrupted",
  [LoopRunNodeStatus.WaitingIld]: "Waiting for ILD",
};

export function nodeStatusLabel(status: LoopRunNodeStatus | string): string {
  return NODE_STATUS[status as LoopRunNodeStatus] ?? splitWords(status);
}

/**
 * A pull request review's state as the forge reports it (CHANGES_REQUESTED,
 * APPROVED, …), in words.
 */
export function reviewStateLabel(state: string): string {
  if (!state) return state;
  const words = state.toLowerCase().replace(/_/g, " ");
  return words.charAt(0).toUpperCase() + words.slice(1);
}

/** Waiting changes none of these. `named` ones say which; an address is shown beside them already. Amber where only a person here can, muted where another ILD may be the one to run it. */
const START_BLOCK: Record<StartBlock["kind"], { label: string; tone: Tone; named?: boolean }> = {
  missingRepository: { label: "Missing repository", tone: "muted" },
  noRepositoryAddress: { label: "Confirm repository", tone: "attention" },
  severalRepositoriesMatch: { label: "Several repositories match", tone: "attention" },
  noRepositorySet: { label: "No repository set", tone: "attention" },
  missingLoop: { label: "Missing loop", tone: "muted", named: true },
  noLoopSet: { label: "No loop set", tone: "attention" },
  severalLoopsMatch: { label: "Several loops match", tone: "attention", named: true },
  missingAgent: { label: "Missing AI agent", tone: "muted", named: true },
  severalAgentsMatch: { label: "Several AI agents match", tone: "attention", named: true },
};

export function startBlockLabel(block: StartBlock): string {
  const { label, named } = START_BLOCK[block.kind] ?? { label: splitWords(block.kind) };
  return named && block.name ? `${label}: ${block.name}` : label;
}

export function startBlockTone(block: StartBlock): Tone {
  return START_BLOCK[block.kind]?.tone ?? "attention";
}

/** Why this ILD cannot start a queued item, or null when it can. */
export function startBlockOf(item: Pick<WorkItem, "status" | "startBlock">): StartBlock | null {
  const queued = item.status === WorkItemStatus.WorkQueue || item.status === WorkItemStatus.Ready;
  return queued ? (item.startBlock ?? null) : null;
}

/** Why a Ready item waits on its repository, on its card and in its dialog alike. */
export function repositoryHoldLabel(hold: RepositoryParallelismHold): string {
  return `Waiting: repository parallelism limit (${hold.inProgress}/${hold.limit} in progress)`;
}

/** Why a Ready item waits for this ILD to have a slot, on its card and in its dialog alike. */
export function concurrencyHoldLabel(hold: ConcurrencyLimitHold): string {
  return `Waiting for a free slot: ${hold.inUse} of ${hold.limit} in use, ${hold.waitingForPerson} waiting for you`;
}

type BranchHeld = Pick<WorkItem, "status" | "startBlock" | "branchHold">;

/** Why a Ready item waits for its custom branch, which no start by hand gets past; null when it does not. */
export function branchHoldOf(item: BranchHeld): { reason: string } | null {
  return item.status === WorkItemStatus.Ready && !startBlockOf(item)
    ? (item.branchHold ?? null)
    : null;
}

export function branchHoldLabel(item: Pick<WorkItem, "branchNameOverride">): string {
  return `Waiting for ${item.branchNameOverride ? `branch ${item.branchNameOverride}` : "its branch"}`;
}

/**
 * What a card in the Work queue column says about whether it can start, or null
 * for an item in any other status. `held` marks an item that cannot start yet. A
 * start block is named over everything else, then the hold on its branch, the
 * repository's, a pause and last the wait for a free slot; a pause not yet read
 * (`schedulerPaused` undefined) is not claimed.
 */
export function queueStatusPill(
  item: BranchHeld &
    Pick<WorkItem, "repositoryParallelismHold" | "concurrencyLimitHold" | "branchNameOverride">,
  schedulerPaused: boolean | undefined,
): { label: string; tone: Tone; held: boolean } | null {
  const block = startBlockOf(item);
  if (block) return { label: startBlockLabel(block), tone: startBlockTone(block), held: true };
  if (item.status === WorkItemStatus.WorkQueue)
    return { label: "Waiting on dependencies", tone: "muted", held: false };
  if (item.status !== WorkItemStatus.Ready) return null;
  if (branchHoldOf(item)) return { label: branchHoldLabel(item), tone: "muted", held: true };
  if (item.repositoryParallelismHold)
    return {
      label: repositoryHoldLabel(item.repositoryParallelismHold),
      tone: "muted",
      held: true,
    };
  if (schedulerPaused) return { label: "Scheduler paused", tone: "muted", held: true };
  if (item.concurrencyLimitHold)
    return { label: concurrencyHoldLabel(item.concurrencyLimitHold), tone: "muted", held: true };
  return {
    label: workItemStatusLabel(WorkItemStatus.Ready),
    tone: workItemStatusTone(WorkItemStatus.Ready),
    held: false,
  };
}

/** The class a pill of that tone takes. */
export function pillClass(tone: Tone): string {
  return `pill pill-${tone}`;
}

/** "WaitingForIld" → "Waiting for ild"; a fallback for values the maps don't know yet. */
function splitWords(value: string): string {
  const words = value.replace(/([a-z])([A-Z])/g, "$1 $2").toLowerCase();
  return words.charAt(0).toUpperCase() + words.slice(1);
}
