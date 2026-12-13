import type { ExternalAgentGrantScope } from "../types";

export const mcpUrl = (baseUrl: string) => `${baseUrl}/mcp`;

export const agentApiUrl = (baseUrl: string) => `${baseUrl}/api/v1/agent`;

export const discoveryUrl = (baseUrl: string) => `${agentApiUrl(baseUrl)}/_about`;

/** The levels a grant can have, in the order the operator is offered them, with what each allows. */
export const GRANT_SCOPES: { value: ExternalAgentGrantScope; label: string; allows: string }[] = [
  {
    value: "ReadOnly",
    label: "Read only",
    allows:
      "Can look at work items, repositories and loops, but not create work items or ask for changes.",
  },
  {
    value: "Full",
    label: "Read, create and ask",
    allows:
      "Can also create work items in the Backlog, edit its own, and ask for edits to others. It cannot start work.",
  },
  {
    value: "Control",
    label: "Control of work",
    allows:
      "Can also start, queue and reorder work items (within their status), answer their human-feedback questions, ask to merge the pull request of an item parked on its PR node (it merges at once only where the item's Merge permission is Allow, once CI has passed), and pause, resume or stop a run (a stop sends the item back to Backlog and removes the run's worktree), so it can drive work to done without you. Starting work spends AI provider money. Its answers never refill the AI step budget, so a run it keeps answering stops at the step limit, which only you can continue. Settings stay with you.",
  },
];

/** What an AI session needs, in the words it can act on, to use the access it was handed. */
export function buildAccessInstructions(access: {
  baseUrl: string;
  token: string;
  expiresAt: string;
  scope: ExternalAgentGrantScope;
}): string {
  const { baseUrl, token, expiresAt, scope } = access;
  return [
    `You have temporary access to ILD, a coding-agent orchestrator, until ${new Date(expiresAt).toISOString()}.`,
    `Base URL: ${baseUrl}`,
    `Token: ${token}`,
    `REST: ${agentApiUrl(baseUrl)}/... with the header "Authorization: Bearer ${token}".`,
    `MCP (Streamable HTTP): ${mcpUrl(baseUrl)} with the same Authorization header.`,
    `Docs: GET ${discoveryUrl(baseUrl)} describes the API and needs no token.`,
    "You are your own session: you may delete only the work items you created; every other change follows your permissions. Each tool does one thing whether the answer is done or asked: with your permission allowed it acts, with it set to ask it creates a request and answers that it is waiting for a person (follow it with list_requests or get_request), with it off it is refused with the reason. Call get_permissions (REST: GET permissions) to see yours, also for a given work item.",
    scope === "ReadOnly"
      ? "This access is read-only: you can read but not create work items or ask for changes."
      : scope === "Control"
        ? "You can read, create work items, and ask for changes. You can also start, queue or reorder work items (reordering keeps its status; the lowest priority runs first) and answer its human-feedback stops (give input, respond, reject, pick an edge). You can also ask to merge the pull request of a work item parked on its PR node (merge_pull_request): it merges at once only where the work item's Merge permission is Allow, once CI has passed with no changes requested or conflict, and otherwise creates a request the operator decides. You can also pause (pause_run), resume (resume_run) or stop (stop_run) the current run of any work item by its run id; use stop to undo a start: the item goes back to Backlog and the run's worktree, local branch and AI session data are removed (the remote branch and pull request stay). Your answers never refill the AI step budget: a run stopped at the AI step limit (Max AI Steps Reached) cannot be answered or resumed by you, only by the operator. Other status changes, apart from the move to Backlog that stop_run makes, stay with the operator."
        : "You can read, create work items in the Backlog, and ask for changes with update_workitem, comment_on_issue, set_global_variable and change_loop_template. You cannot start work yourself; starting, queuing, reordering and answering are asked of the operator.",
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
