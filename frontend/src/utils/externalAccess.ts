import type { ExternalAgentGrantScope } from "../types";

export const mcpUrl = (baseUrl: string) => `${baseUrl}/mcp`;

export const agentApiUrl = (baseUrl: string) => `${baseUrl}/api/v1/agent`;

export const discoveryUrl = (baseUrl: string) => `${agentApiUrl(baseUrl)}/_about`;

/** The levels a grant can have, in the order the operator is offered them, with what each allows. */
export const GRANT_SCOPES: { value: ExternalAgentGrantScope; label: string; allows: string }[] = [
  {
    value: "ReadOnly",
    label: "Read only",
    allows: "Can look at work items, repositories and loops, but not create work items or propose.",
  },
  {
    value: "Full",
    label: "Read, create and propose",
    allows:
      "Can also create work items in the Backlog, edit its own, and propose edits to others. It cannot start work.",
  },
  {
    value: "Control",
    label:
      "Control of work (start, reorder, answer, merge, pause and stop; reads their code, conversation, review and CI)",
    allows:
      "Can also start, queue and reorder any work item (within its status), answer its human-feedback questions and merge the pull request of an item parked on its PR node once CI has passed, and pause, resume or stop a run (a stop sends the item back to Backlog and removes the run's worktree), so it can drive work to done without you. It can also read what it steers on any work item: the worktree, the latest run's conversation, the pull request review and its CI checks (read-only). Starting work spends AI provider money. Its answers never refill the AI step budget, so a run it keeps answering stops at the step limit, which only you can continue. Settings stay with you.",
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
    "You are your own session: you may edit or delete only the work items you created. Propose edits to anything else; a human approves or rejects each proposal.",
    scope === "ReadOnly"
      ? "This access is read-only: you can read but not create work items or make proposals."
      : scope === "Control"
        ? "You can read, create work items, and make proposals. You can also start, queue or reorder any work item (reordering keeps its status; the lowest priority runs first) and answer its human-feedback stops (give input, respond, reject, pick an edge). You can also merge the pull request of a work item parked on its PR node (merge_pull_request) once CI has passed, with no changes requested or conflict. You can also pause (pause_run), resume (resume_run) or stop (stop_run) the current run of any work item by its run id; use stop to undo a start: the item goes back to Backlog and the run's worktree, local branch and AI session data are removed (the remote branch and pull request stay). You can also read, for any work item, its worktree (get_worktree_status, get_worktree_diff, read_worktree_file, search_worktree, get_worktree_log, get_worktree_commit), the latest run's conversation (get_workitem with includeConversation), the pull request review (get_pr_review) and a failing check's log (get_ci_log, with the checkId from get_loop_run's pr.failedChecks); get_loop_run with fullText returns feedback texts whole. Your answers never refill the AI step budget: a run stopped at the AI step limit (Max AI Steps Reached) cannot be answered or resumed by you, only by the operator. Other status changes, apart from the move to Backlog that stop_run makes, stay with the operator."
        : "You can read, create work items in the Backlog, and make proposals. You cannot start work.",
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
