import type { WorkItemPermissionState, WorkItemPermissions } from "../types";

/** What a work item without a repository starts with, and what a repository defaults to until changed (ADR-0047, ADR-0051). */
export const DEFAULT_WORK_ITEM_PERMISSIONS: WorkItemPermissions = {
  openPr: "allow",
  merge: "ask",
  prComments: "allow",
  issueComments: "ask",
  createWorkItems: "allow",
};

export interface PermissionInfo {
  key: keyof WorkItemPermissions;
  label: string;
  /** What each state means for this permission, one line each. */
  means: Record<WorkItemPermissionState, string>;
}

/** The five work item permissions in the order they are shown. */
export const PERMISSIONS: readonly PermissionInfo[] = [
  {
    key: "openPr",
    label: "Open PR",
    means: {
      ask: "The run waits for a person to approve publishing its branch as a pull request.",
      allow: "The run publishes its branch as a pull request.",
    },
  },
  {
    key: "merge",
    label: "Merge PR",
    means: {
      ask: "A person approves the merge.",
      allow: "The pull request merges once the merge checks pass.",
    },
  },
  {
    key: "prComments",
    label: "Comment on PR",
    means: {
      ask: "A person approves each reply, resolve or comment before it is sent.",
      allow: "Replies on the pull request are queued and sent unless a person drops them.",
    },
  },
  {
    key: "issueComments",
    label: "Comment on issue",
    means: {
      ask: "A person approves each comment on the linked issue.",
      allow: "Comments go to the linked issue.",
    },
  },
  {
    key: "createWorkItems",
    label: "Create follow-up work items",
    means: {
      ask: "Each follow-up item the run creates, and each edit of one it created, is a request a person decides. The run does not wait.",
      allow: "The run creates work items in the Backlog and edits the ones it created.",
    },
  },
];

export function permissionStateLabel(state: string): string {
  if (state === "allow") return "Allow";
  if (state === "ask") return "Ask";
  return "Unknown";
}

/** The permissions in `value` that differ from `defaults`. */
export function differingPermissions(
  value: WorkItemPermissions,
  defaults: WorkItemPermissions,
): PermissionInfo[] {
  return PERMISSIONS.filter((p) => value[p.key] !== defaults[p.key]);
}
