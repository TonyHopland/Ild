using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ILD.McpServer.Tools;

/// <summary>
/// The tools with which a chat or an external-agent grant drives work (ADR-0050): start a work item, queue it, reorder it, merge its pull request and
/// pause, resume or stop its run. Each is listed while the manage runs permission is not off; the agent API acts, asks or
/// refuses each call by that permission and the actor's scope. A run is not served them.
/// </summary>
[McpServerToolType]
[ActorOnly]
public sealed class WorkItemControlTools
{
    private readonly IldClient _ild;

    public WorkItemControlTools(IldClient ild) { _ild = ild; }

    private static string Route(string workItemId, string action)
        => $"api/v1/agent/workitems/{Uri.EscapeDataString(workItemId)}/{action}";

    [McpServerTool(Name = "start_workitem")]
    [ToolPermission(ToolPermissions.Manage)]
    [Description("Start a Ready work item now instead of waiting for the scheduler, as the operator's Start button does. Needs the manage runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused. Starting spends AI provider budget. Refused when the item is not Ready, when it has a startBlock (this ILD cannot tell which repository it is about, or does not have its loop or AI agent; the answer gives the reason), or when ILD is already running as many items as it is allowed to. Returns the work item.")]
    public Task<string> StartWorkItem([Description("The work item to start (its id, a number).")] string workItemId)
        => _ild.PostJsonAsync(Route(workItemId, "start"), new { });

    [McpServerTool(Name = "queue_workitem")]
    [ToolPermission(ToolPermissions.Manage)]
    [Description("Move a work item into the work queue, where the scheduler picks it up when it is ready to run. Needs the manage runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused. An item without a loopName gets the loop its tags name; it is refused when it has neither. When its tags name several loops it is queued without one and does not start until its tags name one. An item with a startBlock can be queued, but this ILD does not start it until what startBlock names is fixed. Queueing keeps the item's place: a new item sits above every other one, so items queued in creation order run newest first; use reorder_workitem to set the order. The lowest priority runs first. No other status change is available.")]
    public Task<string> QueueWorkItem([Description("The work item to queue (its id, a number).")] string workItemId)
        => _ild.PostJsonAsync(Route(workItemId, "queue"), new { });

    [McpServerTool(Name = "reorder_workitem")]
    [ToolPermission(ToolPermissions.Manage)]
    [Description("Place a work item directly after aboveId or, without it, directly before belowId in the board order, as the operator's drag on the board does. The lowest priority runs first, so a higher place runs sooner. Needs the manage runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused. It works within the item's current status and never changes it. Give at least one of aboveId and belowId; each must be another work item. Returns the work item.")]
    public Task<string> ReorderWorkItem(
        [Description("The work item to move (its id, a number).")] string workItemId,
        [Description("The work item it goes directly after (it then runs after that one) (its id, a number).")] string? aboveId = null,
        [Description("The work item it goes directly before (it then runs before that one) (its id, a number).")] string? belowId = null)
        => _ild.PostJsonAsync(Route(workItemId, "reorder"), new { aboveId, belowId });

    [McpServerTool(Name = "merge_pull_request")]
    [ToolPermission(ToolPermissions.Manage)]
    [Description("Merge the pull request of a work item parked on its PR node, as the operator's Merge button does; the run then continues along on_merged. Needs the manage runs permission and the work item's own merge permission: it merges at once only when both allow and the work item is inside your scope; otherwise it makes a request the operator decides and answers that it did; with the permission off, it is refused. Refused, with the reason, when the run is not parked on the PR node, CI has not passed (pending, failed or no checks all count), the pull request has changes requested or a merge conflict, is a draft or closed, or the provider blocks the merge; and when the head moved on while merging, as CI must then pass again. The merge is recorded under your grant's name (a chat's title). Returns { workItem, branchDeleted, warning }. When the work item's Merge permission is Ask, nothing is merged: the call creates a request pinned to the pull request's current head commit and answers 202 with { requestId }; a person approves or rejects it, and list_requests shows how it came out (it goes stale if the pull request is closed, merged or its head moves).")]
    public Task<string> MergePullRequest(
        [Description("The work item whose pull request to merge (its id, a number).")] string workItemId,
        [Description("Delete the source branch after the merge (default true; best effort).")] bool deleteBranch = true)
        => _ild.PostJsonAsync(Route(workItemId, "pr/merge"), new { deleteBranch });

    [McpServerTool(Name = "pause_run")]
    [ToolPermission(ToolPermissions.Manage)]
    [Description("Pause a work item's current run, as the operator's Pause does. The run is named by runId (get_workitem shows the current run). Needs the manage runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused. Refused when that run is not the item's current run, has ended, or is already paused. The pause shows up in the run's events under your grant's name (a chat's title), not in the item's history. Returns the work item.")]
    public Task<string> PauseRun(
        [Description("The work item whose run to pause (its id, a number).")] string workItemId,
        [Description("The item's current run.")] string runId)
        => _ild.PostJsonAsync(Route(workItemId, "runs/pause"), new { runId });

    [McpServerTool(Name = "resume_run")]
    [ToolPermission(ToolPermissions.Manage)]
    [Description("Resume a paused run, as the operator's Resume does. Needs the manage runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused. The run is named by runId. Refused when that run is not the item's current run, has ended, is not paused, or is waiting for a human answer (answer it with the human_feedback tools instead), or stopped at the AI step limit (Max AI Steps Reached), which only the operator can continue. The resume shows up in the run's events under your grant's name (a chat's title), not in the item's history. Returns the work item.")]
    public Task<string> ResumeRun(
        [Description("The work item whose run to resume (its id, a number).")] string workItemId,
        [Description("The item's current run.")] string runId)
        => _ild.PostJsonAsync(Route(workItemId, "runs/resume"), new { runId });

    [McpServerTool(Name = "stop_run")]
    [ToolPermission(ToolPermissions.Manage)]
    [Description("Stop a work item's current run the way the operator's Abandon does. The item goes back to Backlog (in its history under your grant's name, or a chat's title) and the run ends but is kept. The run's worktree, local branch and AI session data are removed unless the run is pinned; the remote branch and any pull request stay. Needs the manage runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused. The run is named by runId; refused when it is not the item's current run or has already ended. Returns the work item.")]
    public Task<string> StopRun(
        [Description("The work item whose run to stop (its id, a number).")] string workItemId,
        [Description("The item's current run.")] string runId)
        => _ild.PostJsonAsync(Route(workItemId, "runs/stop"), new { runId });
}
