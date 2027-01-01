using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ILD.McpServer.Tools;

/// <summary>
/// MCP tools that change work items. Each is one tool whatever the answer is: under the caller's permission Allow it acts, under Ask it creates a
/// request and answers that it is waiting for a person, with the request's id, and under Off it is refused with the reason (ADR-0047, ADR-0050, ADR-0051).
/// An agent deletes the items its own session created when its permission to edit allows it. It is still NOT allowed to start, move, or otherwise
/// transition work items via the tools of this class.
/// </summary>
[McpServerToolType]
public sealed class WorkItemTools
{
    private readonly IldClient _ild;

    public WorkItemTools(IldClient ild) { _ild = ild; }

    [McpServerTool(Name = "create_workitem")]
    [ToolPermission(ToolPermissions.Create)]
    [Description("Create a new work item in the Backlog column. The new item is stamped with the originating loop-run id (read from the ILD_LOOP_RUN_ID env var unless overridden) so a user can later batch-clean items if the agent goes rogue. You MUST call list_repositories first and pass a valid repositoryId — it is required, and refused when that repository has no address. Dependencies must reference existing work item ids; cycles are rejected by the server. A tag that is the name of a loop picks the loop that runs the item; every other tag is a label. The item stores that loop's name (loopName) when it is queued, so a tag may also name a loop only another ILD has, but queueing it here needs one of this ILD's loops. A chat or a grant creates at once when its create new work items permission is Allow and answers `request created` when it is Ask. A loop run creates at once unless the work item it works on has Create follow-up work items on Ask; then the answer says `request created`, nothing is created until a person approves it, you do not wait for it, and list_requests or get_request says what became of it.")]
    public Task<string> CreateWorkItem(
        [Description("Title (1..512 chars).")] string title,
        [Description("Required Repository GUID. Use list_repositories to discover ids.")] string repositoryId,
        [Description("Description (markdown).")] string description = "",
        [Description("Optional list of work item ids this item depends on.")]
        string[]? dependencies = null,
        [Description("Optional originating LoopRun GUID. Defaults to the ILD_LOOP_RUN_ID env var.")]
        string? createdByLoopRunId = null,
        [Description("Optional list of tags. Include the name of exactly one loop to choose what runs the item; other tags are labels.")]
        string[]? tags = null,
        [Description("Optional custom branch name used verbatim by every run of the item, instead of the generated ild/wi-<id>-run-<n> name. If the branch is already on the remote, a run continues it: it starts at its latest commit, commits on top and pushes fast-forward only, is not rebased onto the base, and reuses an open PR. Otherwise the run creates it from the base branch. Must be a valid git branch name and neither the base branch nor the repository's default branch. Omit for the default.")]
        string? branchNameOverride = null,
        [Description("Optional base branch, instead of the repository's default branch: new branches start from it and PRs target it. A continued custom branch does not start from it. Must exist on the remote when the run starts. Omit for the default.")]
        string? baseBranchOverride = null,
        [Description("Optional web address of an issue to link the new item to. It must be an issue on the issue provider or code provider of the item's repository (the same host and, on Azure DevOps, organisation); the issue may be in another repository or project of that provider. Anything else is refused: only a person can link an issue elsewhere. Read the issue first with get_issue. Omit for no link.")]
        string? issueUrl = null)
    {
        var body = new
        {
            title,
            description,
            repositoryId,
            dependencies,
            createdByLoopRunId = createdByLoopRunId ?? _ild.LoopRunId,
            tags,
            branchNameOverride,
            baseBranchOverride,
            issueUrl,
        };
        return _ild.PostJsonAsync("api/v1/agent/workitems", body);
    }

    [McpServerTool(Name = "update_workitem")]
    [ToolPermission(ToolPermissions.Edit)]
    [Description("Edit any work item: change only the fields you pass, and leave the rest as they are. What the call comes to depends on your permissions (get_permissions tells you, for a work item): a chat or a grant edits at once when its edit work items permission is Allow and the item is in its scope, and asks otherwise (also for an item it created, when that permission is Ask); a loop run edits at once an item it created, unless the work item it works on has Create follow-up work items on Ask, and asks for any other item; when it asks the answer says `request created` with the request id, nothing changes until a person approves it, and list_requests or get_request says what became of it; under Off it is refused with the reason and no request is made. Changes the title and description, and optionally replaces the tags (a tag that is the name of a loop picks the loop that runs the item, stored as its loopName; when the new tags name other loops than the old ones, the loop is chosen again, and tags that name none or several leave the item without one). Dependencies are changed with add_workitem_dependency and remove_workitem_dependency, which follow the same rule.")]
    public Task<string> UpdateWorkItem(
        [Description("Work item id.")] string id,
        [Description("New title (1..512 chars). Omit to leave the title as it is.")] string? title = null,
        [Description("New description (markdown). Omit to leave it as it is; an empty string clears it.")] string? description = null,
        [Description("Optional replacement list of tags. Omit to leave tags unchanged.")]
        string[]? tags = null,
        [Description("Optional replacement custom branch name. A run continues it if it is already on the remote and creates it from the base branch otherwise; it may not be the base branch or the repository's default branch. Omit to leave it unchanged; pass an empty string to go back to the generated per-run branch name. Only the item's next run is affected.")]
        string? branchNameOverride = null,
        [Description("Optional replacement base branch: new branches start from it and PRs target it; a continued custom branch does not start from it. Omit to leave it unchanged; pass an empty string to go back to the repository's default branch. Only the item's next run is affected.")]
        string? baseBranchOverride = null,
        [Description("Optional web address of the issue the item is linked to, on the issue provider or code provider of its repository. Omit to leave the link unchanged; pass an empty string to remove it. A URL on another provider is refused, unless it is the link the item already has.")]
        string? issueUrl = null,
        [Description("Optional short reason for the edit (up to 2000 chars), shown to the person deciding when the call becomes a request.")]
        string? rationale = null)
    {
        var body = new { title, description, tags, branchNameOverride, baseBranchOverride, issueUrl, rationale };
        return _ild.PutJsonAsync($"api/v1/agent/workitems/{Uri.EscapeDataString(id)}", body);
    }

    [McpServerTool(Name = "delete_workitem")]
    [ToolPermission(ToolPermissions.Edit)]
    [Description("Delete a work item. One THIS session created (in a loop run createdByLoopRunId matches the current run, in a chat createdByChatSessionId the current chat) is deleted at once, unless an edit of it would ask a person. For any other item the call deletes nothing: the answer says `request created` with the request id and a person decides, also when you may edit it at once. Asking again for the same item replaces your earlier request. Refused when editing it is off.")]
    public Task<string> DeleteWorkItem(
        [Description("Work item id.")] string id,
        [Description("Optional short reason for the deletion (up to 2000 chars), shown to the person deciding when the call becomes a request.")]
        string? rationale = null)
        => _ild.DeleteJsonAsync($"api/v1/agent/workitems/{Uri.EscapeDataString(id)}", new { rationale });

    [McpServerTool(Name = "add_workitem_dependency")]
    [ToolPermission(ToolPermissions.Edit)]
    [Description("Make a work item wait on another work item: workItemId will depend on dependsOnWorkItemId. It follows the same rule as update_workitem for workItemId (the item that waits): made at once, or the answer says `request created` with the request id and a person decides; refused under Off. dependsOnWorkItemId may be any existing work item and is not changed. An edge that would create a cycle, an unknown item, or an item depending on itself is refused with 400. Adding an edge that already exists changes nothing and says so (changed=false). Returns the item's dependencies after the call, each with id, title and status.")]
    public Task<string> AddWorkItemDependency(
        [Description("Work item id of the dependent work item (the one that waits).")] string workItemId,
        [Description("Work item id of the work item it should wait on. Any existing work item.")] string dependsOnWorkItemId)
        => _ild.PostJsonAsync(
            $"api/v1/agent/workitems/{Uri.EscapeDataString(workItemId)}/dependencies",
            new { dependsOnWorkItemId });

    [McpServerTool(Name = "remove_workitem_dependency")]
    [ToolPermission(ToolPermissions.Edit)]
    [Description("Stop a work item from waiting on another work item: removes the edge workItemId -> dependsOnWorkItemId. It follows the same rule as update_workitem for workItemId: made at once, or the answer says `request created` with the request id and a person decides; refused under Off. dependsOnWorkItemId is not changed. Removing an edge that does not exist changes nothing and says so (changed=false). Returns the item's dependencies after the call, each with id, title and status.")]
    public Task<string> RemoveWorkItemDependency(
        [Description("Work item id of the dependent work item (the one that waits).")] string workItemId,
        [Description("Work item id of the work item it should no longer wait on.")] string dependsOnWorkItemId)
        => _ild.DeleteAsync(
            $"api/v1/agent/workitems/{Uri.EscapeDataString(workItemId)}/dependencies/{Uri.EscapeDataString(dependsOnWorkItemId)}");
}
