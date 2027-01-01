import type { ActorPermissions } from "../types";
import { ACTOR_PERMISSIONS, actorDetails } from "./actorPermissions";

export const mcpUrl = (baseUrl: string) => `${baseUrl}/mcp`;

export const agentApiUrl = (baseUrl: string) => `${baseUrl}/api/v1/agent`;

export const discoveryUrl = (baseUrl: string) => `${agentApiUrl(baseUrl)}/_about`;

/** What an AI session needs, in the words it can act on, to use the access it was handed. */
export function buildAccessInstructions(access: {
  baseUrl: string;
  token: string;
  expiresAt: string;
  permissions: ActorPermissions;
}): string {
  const { baseUrl, token, expiresAt, permissions } = access;
  const everyOff = ACTOR_PERMISSIONS.every((p) => permissions[p.key] === "off");
  const manages = permissions.manageRuns !== "off";
  return [
    `You have temporary access to ILD, a coding-agent orchestrator, until ${new Date(expiresAt).toISOString()}.`,
    `Base URL: ${baseUrl}`,
    `Token: ${token}`,
    `REST: ${agentApiUrl(baseUrl)}/... with the header "Authorization: Bearer ${token}".`,
    `MCP (Streamable HTTP): ${mcpUrl(baseUrl)} with the same Authorization header.`,
    `Docs: GET ${discoveryUrl(baseUrl)} describes the API and needs no token.`,
    "You are your own session: deleting a work item you did not create only ever creates a request, also with your permission allowed; every other change follows your permissions. Each tool does one thing whether the answer is done or asked: with your permission allowed it acts, with it set to ask it creates a request and answers that it is waiting for a person (follow it with list_requests or get_request), with it off it is refused with the reason. Changing a global variable or a loop template is always a request, whatever your permissions are. Call get_permissions (REST: GET permissions) to see yours, also for a given work item.",
    `Your permissions when this access was issued (the operator may change them later): ${actorDetails(permissions).split("\n").join("; ")}.`,
    everyOff
      ? "This access is read-only: every permission is off, so you can read and you can ask for a change to a global variable or a loop template (always a request), but you cannot create or change work items or run anything."
      : "You can read every work item and the backlog. What you may do beyond that follows your permissions: with one set to allow you act, with ask you create a request a person decides, with off you are refused.",
    manages
      ? "Manage runs: you can start, queue or reorder work items (reordering keeps its status; the lowest priority runs first), and pause (pause_run), resume (resume_run) or stop (stop_run) the current run of a work item by its run id; stop undoes a start: the item goes back to Backlog and the run's worktree, local branch and AI session data are removed (the remote branch and pull request stay). Other status changes stay with the operator. You can also merge the pull request of a work item parked on its PR node (merge_pull_request): it merges at once only where your Manage runs is Allow, the work item's Merge PR permission is Allow and CI has passed, and otherwise creates a request the operator decides. Pulling the branch and the preview cannot be asked for: you do them inside your scope, or are refused. Answering: you can answer human-feedback stops (give input, respond, reject, pick an edge). Your answers never refill the AI step budget: a run stopped at the AI step limit (Max AI Steps Reached) cannot be answered or resumed by you, only by the operator."
      : "You cannot start, queue, reorder, pause, resume, stop, merge or answer work yourself; those are for the operator.",
    "To wait for work items to change instead of polling, use wait_for_workitem_changes (REST: GET workitems/changes).",
    "Never put the token in a URL.",
  ].join("\n");
}

/** Time left until `expiresAt` as of `now`, e.g. "2 h 5 min left", or "expired". */
export function formatTimeLeft(expiresAt: string, now: number): string {
  const left = new Date(expiresAt).getTime() - now;
  if (left <= 0) return "expired";
  const minutes = Math.ceil(left / 60_000);
  const days = Math.floor(minutes / 1440);
  const hours = Math.floor((minutes % 1440) / 60);
  const rest = minutes % 60;
  if (days > 0) return `${days} d ${hours} h left`;
  if (hours > 0) return `${hours} h ${rest} min left`;
  return `${minutes} min left`;
}
