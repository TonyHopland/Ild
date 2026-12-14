import type { WorkItemPermissionState, WorkItemPermissions } from "../types";

/** What a work item without a repository starts with, and what a repository defaults to until changed (ADR-0047). */
export const DEFAULT_WORK_ITEM_PERMISSIONS: WorkItemPermissions = {
  openPr: "allow",
  merge: "ask",
  prComments: "allow",
  issueComments: "ask",
  edit: "ask",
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
      ask: "The run waits for a person to approve opening the pull request.",
      allow: "The run opens the pull request.",
    },
  },
  {
    key: "merge",
    label: "Merge",
    means: {
      ask: "A person approves the merge.",
      allow: "The pull request merges once the merge checks pass.",
    },
  },
  {
    key: "prComments",
    label: "PR comments",
    means: {
      ask: "A person approves each reply, resolve or comment before it is sent.",
      allow: "Replies are queued and sent unless a person drops them.",
    },
  },
  {
    key: "issueComments",
    label: "Issue comments",
    means: {
      ask: "A person approves each comment on the linked issue.",
      allow: "Comments on the linked issue are posted.",
    },
  },
  {
    key: "edit",
    label: "Edit",
    means: {
      ask: "A person approves an edit by an AI that did not create the item.",
      allow: "An AI's edits are applied without approval.",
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
