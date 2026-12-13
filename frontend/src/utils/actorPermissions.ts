import type {
  ActorPermissions,
  ActorPermissionState,
  ChatControlLevel,
  ExternalAgentGrantScope,
} from "../types";

const permissions = (
  actAndCreate: ActorPermissionState,
  controlAndAnswer: ActorPermissionState,
  other: ActorPermissionState,
  scope: ActorPermissions["scope"],
): ActorPermissions => ({
  actOnWorkItems: actAndCreate,
  createWorkItems: actAndCreate,
  controlRuns: controlAndAnswer,
  answerRuns: controlAndAnswer,
  changeGlobalVariables: other,
  changeLoopTemplates: other,
  scope,
});

const CHAT_LEVEL_SHAPE: Record<
  ChatControlLevel,
  { control: ActorPermissionState; scope: ActorPermissions["scope"] }
> = {
  CreateAndPropose: { control: "ask", scope: "own" },
  OwnAndSelected: { control: "allow", scope: "selected" },
  All: { control: "allow", scope: "all" },
};

/** What a chat holds at `level`, with creating work items on or off. */
export function chatPermissionsFor(
  level: ChatControlLevel,
  allowCreate: boolean,
): ActorPermissions {
  const { control, scope } = CHAT_LEVEL_SHAPE[level];
  return {
    ...permissions("allow", control, "ask", scope),
    createWorkItems: allowCreate ? "allow" : "off",
  };
}

export function chatLevelOf(held: ActorPermissions | undefined): ChatControlLevel {
  return held?.scope === "all"
    ? "All"
    : held?.scope === "selected"
      ? "OwnAndSelected"
      : "CreateAndPropose";
}

export function chatAllowsCreate(held: ActorPermissions | undefined): boolean {
  return (held?.createWorkItems ?? "allow") !== "off";
}

/** What a schedule's chats start with: today's behaviour. */
export const SCHEDULE_PERMISSIONS: ActorPermissions = {
  ...permissions("allow", "off", "ask", "own"),
};

export function grantPermissionsFor(scope: ExternalAgentGrantScope): ActorPermissions {
  if (scope === "ReadOnly") return permissions("off", "off", "off", "own");
  if (scope === "Control") return permissions("allow", "allow", "ask", "all");
  return permissions("allow", "ask", "ask", "own");
}

export function grantScopeOf(held: ActorPermissions | undefined): ExternalAgentGrantScope {
  if (!held) return "Full";
  const states = Object.values({ ...held, scope: "off" });
  if (states.every((s) => s === "off")) return "ReadOnly";
  return held.controlRuns === "allow" || held.answerRuns === "allow" ? "Control" : "Full";
}
