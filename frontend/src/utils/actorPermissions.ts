import type { ActorPermissions, ActorPermissionState, ActorScope } from "../types";

/**
 * How far a chat reaches into work items it did not create, for its status icon:
 * - `edit-all` / `edit-selected`: Edit is Allow and the scope reaches past its own items;
 * - `create`: it creates work items, but edits others only by asking (the new-chat default);
 * - `asks`: some permission is Ask, and nothing edits past its own items without asking;
 * - `none`: nothing to show (every permission Off, or only Manage runs on Allow, which `chatRuns` shows).
 */
export type ChatReach = "none" | "asks" | "create" | "edit-selected" | "edit-all";

export function chatReach(p: ActorPermissions): ChatReach {
  if (p.editWorkItems === "allow" && p.scope !== "own")
    return p.scope === "all" ? "edit-all" : "edit-selected";
  if (p.createWorkItems === "allow") return "create";
  const states = [p.createWorkItems, p.editWorkItems, p.manageRuns];
  if (states.includes("ask") || p.editWorkItems === "allow") return "asks";
  return "none";
}

/** One line per reach, said first in the reach icon's label and tooltip. */
export const CHAT_REACH_LINES: Record<Exclude<ChatReach, "none">, string> = {
  asks: "Asks before it edits work items it did not create",
  create: "Creates work items; edits others only by asking",
  "edit-selected": "Edits the work items on its selected list",
  "edit-all": "Edits any work item",
};

/**
 * Whether a chat manages runs on its own, for the ILD flame: `runs` when Manage runs is Allow,
 * `override` when the override of work item permissions (ADR-0052) is on as well, which only then has an effect.
 */
export type ChatRuns = "none" | "runs" | "override";

export function chatRuns(p: ActorPermissions, overrideWorkItemPermissions: boolean): ChatRuns {
  if (p.manageRuns !== "allow") return "none";
  return overrideWorkItemPermissions ? "override" : "runs";
}

export const CHAT_RUNS_LINES: Record<Exclude<ChatRuns, "none">, string> = {
  runs: "Manages runs as each work item's own permissions say",
  override: "Manages runs; merges and comments even where a work item says Ask",
};

export type ActorPermissionKey = Exclude<keyof ActorPermissions, "scope">;

export interface ActorPermissionInfo {
  key: ActorPermissionKey;
  label: string;
  /** What each state means for this permission, one line each. */
  means: Record<ActorPermissionState, string>;
}

/** The three actor permissions in the order they are shown (ADR-0047, ADR-0050, ADR-0051). */
export const ACTOR_PERMISSIONS: readonly ActorPermissionInfo[] = [
  {
    key: "createWorkItems",
    label: "Create new work items",
    means: {
      off: "Cannot create work items.",
      ask: "Each new work item in the Backlog is a request a person approves.",
      allow: "Creates new work items in the Backlog.",
    },
  },
  {
    key: "editWorkItems",
    label: "Edit work items",
    means: {
      off: "Cannot edit work items.",
      ask: "Each change to a title, description, tag or dependency, and each delete of a work item, is a request.",
      allow:
        "Changes titles, descriptions, tags and dependencies, and deletes the items it created. Deleting any other item is a request.",
    },
  },
  {
    key: "manageRuns",
    label: "Manage runs",
    means: {
      off: "Cannot queue, start, reorder, pause, resume, stop, answer a run, merge, comment on the pull request or the issue, pull the branch or use the preview.",
      ask: "Asks a person before it queues, starts, reorders, pauses, resumes, stops or answers a run, merges or comments. It pulls the branch and uses the preview inside its scope without asking.",
      allow:
        "Manages runs as each work item's own permissions say. Starting a run spends AI provider money.",
    },
  },
];

/** Said under Scope: what no choice changes (ADR-0051). */
export const ACTOR_SCOPE_LINE = "Outside its scope it can only ask.";

/** Said last in the panel: what no choice changes (ADR-0051). */
export const ACTOR_CLOSING_LINE = "Changing variables and loop templates always asks you.";

/** The override of work item permissions (ADR-0052) is Off or Allow, never Ask; the stored setting stays true/false. */
export const OVERRIDE_OPTIONS: readonly { value: string; label: string }[] = [
  { value: "off", label: "Off" },
  { value: "allow", label: "Allow" },
];

export const OVERRIDE_MEANS = {
  off: "A work item that says Ask makes a merge or comment a request you decide.",
  on: "Merges and comments at once, even where a work item says Ask. Merging still needs green CI, no conflict and no requested changes.",
};

/** A chat's Repositories permission is Off or Allow (the repositories key in its tool allowlist). */
export const REPOSITORIES_MEANS = {
  off: "Cannot clone repositories.",
  on: "Clones any repository into the chat's folder.",
};

/** Said at the override while Manage runs is not Allow: the choice is kept, it just does nothing. */
export const OVERRIDE_MEANS_NEEDS_ALLOW = "No effect unless Manage runs is Allow.";

/** What Manage runs on Allow means while the override is on. */
export const MANAGE_RUNS_ALLOW_OVERRIDDEN =
  "Manages runs; merges and comments at once, even where a work item says Ask. Starting a run spends AI provider money.";

export const ACTOR_SCOPES: { value: ActorScope; label: string; means: string }[] = [
  { value: "own", label: "Own", means: "Reaches only the work items it created." },
  {
    value: "selected",
    label: "Selected",
    means: "Reaches its own work items and the ones on the list below.",
  },
  { value: "all", label: "All", means: "Reaches every work item." },
];

export function actorStateLabel(state: ActorPermissionState): string {
  return state === "off" ? "Off" : state === "ask" ? "Ask" : "Allow";
}

const permissions = (
  create: ActorPermissionState,
  edit: ActorPermissionState,
  manage: ActorPermissionState,
  scope: ActorScope,
): ActorPermissions => ({
  createWorkItems: create,
  editWorkItems: edit,
  manageRuns: manage,
  scope,
});

/** What a new chat or schedule starts with (ADR-0051). */
export const CHAT_PERMISSIONS: ActorPermissions = permissions("allow", "allow", "ask", "own");

/** What a schedule's chats start with: the same as a new chat. */
export const SCHEDULE_PERMISSIONS: ActorPermissions = CHAT_PERMISSIONS;

/** What a new grant starts with, until the operator picks (ADR-0051). */
export const GRANT_PERMISSIONS: ActorPermissions = permissions("off", "off", "off", "own");

/** The presets the grant form offers; each only fills in the panel. */
export const GRANT_PRESETS: { label: string; permissions: ActorPermissions }[] = [
  { label: "Read only", permissions: GRANT_PERMISSIONS },
  { label: "Drive work", permissions: permissions("allow", "allow", "allow", "own") },
];

const SCOPE_WORDS: Record<ActorScope, string> = {
  own: "own",
  selected: "own and selected",
  all: "all",
};

/** In a few words, what `held` may do, for a badge: "Edits own · asks to manage runs". */
export function actorSummary(held: ActorPermissions): string {
  const parts: string[] = [];
  const scope = SCOPE_WORDS[held.scope];
  if (held.editWorkItems === "allow") parts.push(`edits ${scope}`);
  else if (held.editWorkItems === "ask") parts.push(`asks to edit ${scope}`);
  if (held.manageRuns === "allow") parts.push("manages runs");
  else if (held.manageRuns === "ask") parts.push("asks to manage runs");
  if (parts.length === 0) {
    // Creating is what is left to say; with nothing on, a settings change is still a request the actor may make.
    if (held.createWorkItems === "allow") return "Creates work items";
    if (held.createWorkItems === "ask") return "Asks to create work items";
    return "Reads · asks for settings changes";
  }
  const text = parts.join(" · ");
  return text.charAt(0).toUpperCase() + text.slice(1);
}

/** Every permission and the scope of `held` in one line each, for a title. */
export function actorDetails(held: ActorPermissions): string {
  return [
    ...ACTOR_PERMISSIONS.map((p) => `${p.label}: ${actorStateLabel(held[p.key])}`),
    `Scope: ${ACTOR_SCOPES.find((s) => s.value === held.scope)?.label ?? held.scope}`,
  ].join("\n");
}

/** Whether `a` and `b` hold the same permissions and scope. */
export function sameActorPermissions(a: ActorPermissions, b: ActorPermissions): boolean {
  return a.scope === b.scope && ACTOR_PERMISSIONS.every((p) => a[p.key] === b[p.key]);
}

/** Only the permissions of `next` that differ from `held`, so a change never overwrites what someone else changed meanwhile. */
export function changedActorParts(
  held: ActorPermissions,
  next: ActorPermissions,
): Partial<ActorPermissions> {
  const changed: Record<string, unknown> = {};
  for (const key of Object.keys(next) as (keyof ActorPermissions)[]) {
    if (held[key] !== next[key]) changed[key] = next[key];
  }
  return changed as Partial<ActorPermissions>;
}

/** The work item ids a save adds to and takes off an actor's selected list. */
export interface ListChange {
  add: string[];
  remove: string[];
}

/** Two list changes made one after the other as one: an id added then removed, or the reverse, is not sent. */
export function mergedListChange(first: ListChange, next: ListChange): ListChange {
  const without = (ids: string[], gone: string[]) => ids.filter((id) => !gone.includes(id));
  return {
    add: [...without(first.add, next.remove), ...without(next.add, first.add)],
    remove: [...without(first.remove, next.add), ...without(next.remove, first.remove)],
  };
}

/** Why saves failed, per switch. */
export type SaveErrors = Readonly<Record<string, readonly string[]>>;

/** The errors with a failed save's message on its switches, after the ones there on the switches in `keepOn`. */
export function withSaveError(
  errors: SaveErrors,
  keys: string[],
  message: string,
  keepOn: ReadonlySet<string>,
): SaveErrors {
  const next = { ...errors };
  for (const key of keys)
    next[key] = [...new Set([...((keepOn.has(key) && errors[key]) || []), message])];
  return next;
}

/** Every distinct message, as one line. */
export const saveErrorText = (errors: SaveErrors) =>
  [...new Set(Object.values(errors).flat())].join(" ");
