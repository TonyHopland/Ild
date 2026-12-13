using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ILD.McpServer.Tools;

/// <summary>
/// The tools of an external-agent grant with control of work (ADR-0039): start a work item, queue it, reorder it, merge its pull request, pause, resume or stop its run and answer a
/// human-feedback stop. They are offered to such a grant and to a chat while the permission that decides each tool is not off (ADR-0050); the agent API acts, asks or refuses each call by that permission and the actor's scope.
/// </summary>
[McpServerToolType]
[GrantControl]
public sealed class WorkItemControlTools
{
    private readonly IldClient _ild;

    public WorkItemControlTools(IldClient ild) { _ild = ild; }

    private static string Route(string workItemId, string action)
        => $"api/v1/agent/workitems/{Uri.EscapeDataString(workItemId)}/{action}";

    [McpServerTool(Name = "start_workitem")]
    [Description("Start a Ready work item now instead of waiting for the scheduler, as the operator's Start button does. Needs the control runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused. Starting spends AI provider budget. Refused when the item is not Ready or ILD is already running as many items as it is allowed to. Returns the work item.")]
    public Task<string> StartWorkItem([Description("The work item to start.")] string workItemId)
        => _ild.PostJsonAsync(Route(workItemId, "start"), new { });

    [McpServerTool(Name = "queue_workitem")]
    [Description("Move a work item into the work queue, where the scheduler picks it up when it is ready to run. Needs the control runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused. Queueing keeps the item's place: a new item sits above every other one, so items queued in creation order run newest first; use reorder_workitem to set the order. The lowest priority runs first. No other status change is available.")]
    public Task<string> QueueWorkItem([Description("The work item to queue.")] string workItemId)
        => _ild.PostJsonAsync(Route(workItemId, "queue"), new { });

    [McpServerTool(Name = "reorder_workitem")]
    [Description("Place a work item directly after aboveId or, without it, directly before belowId in the board order, as the operator's drag on the board does. The lowest priority runs first, so a higher place runs sooner. Needs the control runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused. It works within the item's current status and never changes it. Give at least one of aboveId and belowId; each must be another work item. Returns the work item.")]
    public Task<string> ReorderWorkItem(
        [Description("The work item to move.")] string workItemId,
        [Description("The work item it goes directly after (it then runs after that one).")] string? aboveId = null,
        [Description("The work item it goes directly before (it then runs before that one).")] string? belowId = null)
        => _ild.PostJsonAsync(Route(workItemId, "reorder"), new { aboveId, belowId });

    [McpServerTool(Name = "human_feedback_input")]
    [Description("Answer a work item parked in Human Feedback by approving: the run continues along its success edge with your optional text as the node's input. Needs the answer runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused. The run is named by runId (get_workitem shows the current run). Refused when that run is not the item's current run or is not waiting for an answer, or when it stopped at the AI step limit (Max AI Steps Reached), which only the operator can continue.")]
    public Task<string> HumanFeedbackInput(
        [Description("The work item waiting for an answer.")] string workItemId,
        [Description("The run the item is parked on.")] string runId,
        [Description("Optional text for the next step (up to 8192 chars).")] string? input = null)
        => _ild.PostJsonAsync(Route(workItemId, "human-feedback/input"), new { runId, input });

    [McpServerTool(Name = "human_feedback_respond")]
    [Description("Answer a work item parked in Human Feedback with the Respond output: your text goes back to the agent that asked. Needs the answer runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused. The run is named by runId. Refused like human_feedback_input (including at the AI step limit).")]
    public Task<string> HumanFeedbackRespond(
        [Description("The work item waiting for an answer.")] string workItemId,
        [Description("The run the item is parked on.")] string runId,
        [Description("What to tell the agent (up to 8192 chars).")] string input)
        => _ild.PostJsonAsync(Route(workItemId, "human-feedback/respond"), new { runId, input });

    [McpServerTool(Name = "human_feedback_reject")]
    [Description("Answer a work item parked in Human Feedback by rejecting: the run continues along its failure edge with your optional reason. Needs the answer runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused. The run is named by runId. Refused like human_feedback_input (including at the AI step limit).")]
    public Task<string> HumanFeedbackReject(
        [Description("The work item waiting for an answer.")] string workItemId,
        [Description("The run the item is parked on.")] string runId,
        [Description("Optional reason (up to 8192 chars).")] string? input = null)
        => _ild.PostJsonAsync(Route(workItemId, "human-feedback/reject"), new { runId, input });

    [McpServerTool(Name = "human_feedback_edge")]
    [Description("Answer a work item parked in Human Feedback by taking one of the parked node's named outputs (its buttons). Needs the answer runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused. The run is named by runId. Refused like human_feedback_input (including at the AI step limit), and when the node has no such output.")]
    public Task<string> HumanFeedbackEdge(
        [Description("The work item waiting for an answer.")] string workItemId,
        [Description("The run the item is parked on.")] string runId,
        [Description("The name of the output to take.")] string name,
        [Description("Optional text for the output's successor (up to 8192 chars).")] string? input = null)
        => _ild.PostJsonAsync(Route(workItemId, "human-feedback/edge"), new { runId, name, input });

    [McpServerTool(Name = "merge_pull_request")]
    [Description("Merge the pull request of a work item parked on its PR node, as the operator's Merge button does; the run then continues along on_merged. Needs the act on work items permission and the work item's own merge permission: it merges at once only when both allow and the work item is inside your scope; otherwise it makes a request the operator decides and answers that it did; with the permission off, it is refused. Refused, with the reason, when the run is not parked on the PR node, CI has not passed (pending, failed or no checks all count), the pull request has changes requested or a merge conflict, is a draft or closed, or the provider blocks the merge; and when the head moved on while merging, as CI must then pass again. The merge is recorded under your grant's name (a chat's title). Returns { workItem, branchDeleted, warning }. When the work item's Merge permission is Ask, nothing is merged: the call creates a request pinned to the pull request's current head commit and answers 202 with { requestId }; a person approves or rejects it, and list_requests shows how it came out (it goes stale if the pull request is closed, merged or its head moves).")]
    public Task<string> MergePullRequest(
        [Description("The work item whose pull request to merge.")] string workItemId,
        [Description("Delete the source branch after the merge (default true; best effort).")] bool deleteBranch = true)
        => _ild.PostJsonAsync(Route(workItemId, "pr/merge"), new { deleteBranch });

    [McpServerTool(Name = "pause_run")]
    [Description("Pause a work item's current run, as the operator's Pause does. The run is named by runId (get_workitem shows the current run). Needs the control runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused. Refused when that run is not the item's current run, has ended, or is already paused. The pause shows up in the run's events under your grant's name (a chat's title), not in the item's history. Returns the work item.")]
    public Task<string> PauseRun(
        [Description("The work item whose run to pause.")] string workItemId,
        [Description("The item's current run.")] string runId)
        => _ild.PostJsonAsync(Route(workItemId, "runs/pause"), new { runId });

    [McpServerTool(Name = "resume_run")]
    [Description("Resume a paused run, as the operator's Resume does. Needs the control runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused. The run is named by runId. Refused when that run is not the item's current run, has ended, is not paused, or is waiting for a human answer (answer it with the human_feedback tools instead), or stopped at the AI step limit (Max AI Steps Reached), which only the operator can continue. The resume shows up in the run's events under your grant's name (a chat's title), not in the item's history. Returns the work item.")]
    public Task<string> ResumeRun(
        [Description("The work item whose run to resume.")] string workItemId,
        [Description("The item's current run.")] string runId)
        => _ild.PostJsonAsync(Route(workItemId, "runs/resume"), new { runId });

    [McpServerTool(Name = "stop_run")]
    [Description("Stop a work item's current run the way the operator's Abandon does. The item goes back to Backlog (in its history under your grant's name, or a chat's title) and the run ends but is kept. The run's worktree, local branch and AI session data are removed unless the run is pinned; the remote branch and any pull request stay. Needs the control runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused. The run is named by runId; refused when it is not the item's current run or has already ended. Returns the work item.")]
    public Task<string> StopRun(
        [Description("The work item whose run to stop.")] string workItemId,
        [Description("The item's current run.")] string runId)
        => _ild.PostJsonAsync(Route(workItemId, "runs/stop"), new { runId });
}
