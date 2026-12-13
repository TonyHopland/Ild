import type { ActorPermissions, ActorPermissionState, ActorScope } from "../types";

export type ActorPermissionKey = Exclude<keyof ActorPermissions, "scope">;

export interface ActorPermissionInfo {
  key: ActorPermissionKey;
  label: string;
  /** What each state means for this permission, one line each. */
  means: Record<ActorPermissionState, string>;
}

/** The six actor permissions in the order they are shown (ADR-0047, ADR-0050). */
export const ACTOR_PERMISSIONS: readonly ActorPermissionInfo[] = [
  {
    key: "actOnWorkItems",
    label: "Act on work items",
    means: {
      off: "Cannot edit, comment on or merge work items, and asks for nothing.",
      ask: "Every edit, comment or merge becomes a request a person decides.",
      allow: "Acts on work items in scope as each item's own permissions say.",
    },
  },
  {
    key: "createWorkItems",
    label: "Create work items",
    means: {
      off: "Cannot create work items.",
      ask: "Each new work item is a request a person approves.",
      allow: "Creates work items.",
    },
  },
  {
    key: "controlRuns",
    label: "Control runs",
    means: {
      off: "Cannot start, queue, reorder, pause, resume or stop work.",
      ask: "Each start, queue, reorder, pause, resume or stop is a request.",
      allow:
        "Starts, queues, reorders, pauses, resumes and stops work. Starting spends AI provider money.",
    },
  },
  {
    key: "answerRuns",
    label: "Answer runs",
    means: {
      off: "Cannot answer a waiting run.",
      ask: "Each answer to a waiting run is a request.",
      allow: "Answers a waiting run's questions and halt controls.",
    },
  },
  {
    key: "changeGlobalVariables",
    label: "Change variables",
    means: {
      off: "Cannot change global variables.",
      ask: "Each change to a global variable is a request.",
      allow: "Changes global variables.",
    },
  },
  {
    key: "changeLoopTemplates",
    label: "Change templates",
    means: {
      off: "Cannot change loop templates.",
      ask: "Each change to a loop template is a request.",
      allow: "Changes loop templates.",
    },
  },
];

export const ACTOR_SCOPES: { value: ActorScope; label: string; means: string }[] = [
  { value: "own", label: "Own", means: "Only the work items it created." },
  {
    value: "selected",
    label: "Selected",
    means: "Its own work items and the ones on the list below.",
  },
  { value: "all", label: "All", means: "Every work item." },
];

export function actorStateLabel(state: ActorPermissionState): string {
  return state === "off" ? "Off" : state === "ask" ? "Ask" : "Allow";
}

const permissions = (
  actAndCreate: ActorPermissionState,
  controlAndAnswer: ActorPermissionState,
  other: ActorPermissionState,
  scope: ActorScope,
): ActorPermissions => ({
  actOnWorkItems: actAndCreate,
  createWorkItems: actAndCreate,
  controlRuns: controlAndAnswer,
  answerRuns: controlAndAnswer,
  changeGlobalVariables: other,
  changeLoopTemplates: other,
  scope,
});

/** What a new chat starts with (ADR-0050). */
export const CHAT_PERMISSIONS: ActorPermissions = permissions("allow", "ask", "ask", "own");

/** What a schedule's chats start with: today's behaviour. */
export const SCHEDULE_PERMISSIONS: ActorPermissions = permissions("allow", "off", "ask", "own");

/** What a new grant starts with, until the operator picks (ADR-0050). */
export const GRANT_PERMISSIONS: ActorPermissions = permissions("off", "off", "off", "own");

/** The presets the grant form offers; each only fills in the panel. */
export const GRANT_PRESETS: { label: string; permissions: ActorPermissions }[] = [
  { label: "Read only", permissions: permissions("off", "off", "off", "own") },
  {
    label: "Drive work",
    permissions: { ...permissions("allow", "allow", "ask", "own") },
  },
];

const SCOPE_WORDS: Record<ActorScope, string> = {
  own: "own",
  selected: "own and selected",
  all: "all",
};

/** In a few words, what `held` may do, for a badge: "Acts on own · asks to control". */
export function actorSummary(held: ActorPermissions): string {
  const parts: string[] = [];
  const scope = SCOPE_WORDS[held.scope];
  if (held.actOnWorkItems === "allow") parts.push(`acts on ${scope}`);
  else if (held.actOnWorkItems === "ask") parts.push(`asks to act on ${scope}`);
  if (held.controlRuns === "allow") parts.push("controls");
  else if (held.controlRuns === "ask") parts.push("asks to control");
  if (parts.length === 0) {
    return ACTOR_PERMISSIONS.every((p) => held[p.key] === "off") ? "Read only" : "Does not act";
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
