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
    [Description("Create a new work item in the Backlog column. The new item is stamped with the originating loop-run id (read from the ILD_LOOP_RUN_ID env var unless overridden) so a user can later batch-clean items if the agent goes rogue. You MUST call list_repositories first and pass a valid repositoryId — it is required. Dependencies must reference existing work item ids; cycles are rejected by the server. Tags determine which loop template executes the work item — each tag must match a loop template name. A chat or a grant creates at once when its create new work items permission is Allow and answers `request created` when it is Ask. A loop run creates at once unless the work item it works on has Create follow-up work items on Ask; then the answer says `request created`, nothing is created until a person approves it, you do not wait for it, and list_requests or get_request says what became of it.")]
    public Task<string> CreateWorkItem(
        [Description("Title (1..512 chars).")] string title,
        [Description("Required Repository GUID. Use list_repositories to discover ids.")] string repositoryId,
        [Description("Description (markdown).")] string description = "",
        [Description("Optional list of WorkItem GUIDs this item depends on.")]
        string[]? dependencies = null,
        [Description("Optional originating LoopRun GUID. Defaults to the ILD_LOOP_RUN_ID env var.")]
        string? createdByLoopRunId = null,
        [Description("Optional list of tags. Each tag determines which loop template executes the work item — a tag must match a loop template name on the ILD instance.")]
        string[]? tags = null,
        [Description("Optional custom branch name used verbatim by every run of the item, instead of the generated ild/wi-<id>-run-<n> name. Must be a valid git branch name. Omit for the default.")]
        string? branchNameOverride = null,
        [Description("Optional branch every run of the item starts from and opens its PR against, instead of the repository's default branch. Must exist on the remote when the run starts. Omit for the default.")]
        string? baseBranchOverride = null,
        [Description("Optional. true makes the item continue a branch that ALREADY exists on origin: every run checks out branchNameOverride (required with this) at its latest commit, commits on top of it and pushes to that same branch, fast-forward only. ILD never force-pushes or deletes a remote branch. A run fails with a clear error if the branch is not on origin. Without it, a branchNameOverride that already exists on origin is refused as a name clash. baseBranchOverride (or the repository default) is only the branch the PR targets: the run is never rebased onto it. If a PR is already open for the branch it is reused. Omit for false.")]
        bool? useExistingBranch = null,
        [Description("Optional web address of an issue to link the new item to. It must be an issue on the remote provider of the item's repository (the same host and, on Azure DevOps, organisation); the issue may be in another repository or project of that provider. Anything else is refused. Read the issue first with get_issue. Omit for no link.")]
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
            useExistingBranch,
            issueUrl,
        };
        return _ild.PostJsonAsync("api/v1/agent/workitems", body);
    }

    [McpServerTool(Name = "update_workitem")]
    [ToolPermission(ToolPermissions.Edit)]
    [Description("Edit any work item: change only the fields you pass, and leave the rest as they are. What the call comes to depends on your permissions (get_permissions tells you, for a work item): a chat or a grant edits at once when its edit work items permission is Allow and the item is in its scope, and asks otherwise (also for an item it created, when that permission is Ask); a loop run edits at once an item it created, unless the work item it works on has Create follow-up work items on Ask, and asks for any other item; when it asks the answer says `request created` with the request id, nothing changes until a person approves it, and list_requests or get_request says what became of it; under Off it is refused with the reason and no request is made. Changes the title and description, and optionally replaces the tags (tags determine which loop template executes the item; each must match a loop template name). Dependencies are changed with add_workitem_dependency and remove_workitem_dependency, which follow the same rule.")]
    public Task<string> UpdateWorkItem(
        [Description("Work item GUID.")] string id,
        [Description("New title (1..512 chars). Omit to leave the title as it is.")] string? title = null,
        [Description("New description (markdown). Omit to leave it as it is; an empty string clears it.")] string? description = null,
        [Description("Optional replacement list of tags. Omit to leave tags unchanged.")]
        string[]? tags = null,
        [Description("Optional replacement custom branch name. Omit to leave it unchanged; pass an empty string to go back to the generated per-run branch name. Only the item's next run is affected.")]
        string? branchNameOverride = null,
        [Description("Optional replacement base branch the item's runs start from and open PRs against. Omit to leave it unchanged; pass an empty string to go back to the repository's default branch. Only the item's next run is affected.")]
        string? baseBranchOverride = null,
        [Description("Optional. Omit to leave unchanged. true makes the item continue the branch that ALREADY exists on origin named by branchNameOverride (this call's or the item's current one; required): runs check it out at its latest commit, commit on top and push to it, fast-forward only — no force-push, no deletion, and a missing branch fails the run clearly. false goes back to a fresh branch (a name that exists on origin is then refused as a clash). baseBranchOverride is only the PR target. An already-open PR for the branch is reused. Only the item's next run is affected.")]
        bool? useExistingBranch = null,
        [Description("Optional web address of the issue the item is linked to, on the remote provider of its repository. Omit to leave the link unchanged; pass an empty string to remove it. A URL on another provider is refused.")]
        string? issueUrl = null,
        [Description("Optional short reason for the edit (up to 2000 chars), shown to the person deciding when the call becomes a request.")]
        string? rationale = null)
    {
        var body = new { title, description, tags, branchNameOverride, baseBranchOverride, useExistingBranch, issueUrl, rationale };
        return _ild.PutJsonAsync($"api/v1/agent/workitems/{Uri.EscapeDataString(id)}", body);
    }

    [McpServerTool(Name = "delete_workitem")]
    [ToolPermission(ToolPermissions.Edit)]
    [Description("Delete a work item THIS session created. In a loop run that means an item whose createdByLoopRunId matches the current run (the ILD_LOOP_RUN_ID env var); in a chat session it means an item whose createdByChatSessionId matches the current chat session (the ILD_CHAT_SESSION_ID env var). You CANNOT delete pre-existing items or items created by other runs or sessions; the server rejects those with 403.")]
    public Task<string> DeleteWorkItem(
        [Description("Work item GUID. Must have been created by this session.")] string id)
        => _ild.DeleteAsync($"api/v1/agent/workitems/{Uri.EscapeDataString(id)}");

    [McpServerTool(Name = "add_workitem_dependency")]
    [ToolPermission(ToolPermissions.Edit)]
    [Description("Make a work item wait on another work item: workItemId will depend on dependsOnWorkItemId. It follows the same rule as update_workitem for workItemId (the item that waits): made at once, or the answer says `request created` with the request id and a person decides; refused under Off. dependsOnWorkItemId may be any existing work item and is not changed. An edge that would create a cycle, an unknown item, or an item depending on itself is refused with 400. Adding an edge that already exists changes nothing and says so (changed=false). Returns the item's dependencies after the call, each with id, title and status.")]
    public Task<string> AddWorkItemDependency(
        [Description("GUID of the dependent work item (the one that waits).")] string workItemId,
        [Description("GUID of the work item it should wait on. Any existing work item.")] string dependsOnWorkItemId)
        => _ild.PostJsonAsync(
            $"api/v1/agent/workitems/{Uri.EscapeDataString(workItemId)}/dependencies",
            new { dependsOnWorkItemId });

    [McpServerTool(Name = "remove_workitem_dependency")]
    [ToolPermission(ToolPermissions.Edit)]
    [Description("Stop a work item from waiting on another work item: removes the edge workItemId -> dependsOnWorkItemId. It follows the same rule as update_workitem for workItemId: made at once, or the answer says `request created` with the request id and a person decides; refused under Off. dependsOnWorkItemId is not changed. Removing an edge that does not exist changes nothing and says so (changed=false). Returns the item's dependencies after the call, each with id, title and status.")]
    public Task<string> RemoveWorkItemDependency(
        [Description("GUID of the dependent work item (the one that waits).")] string workItemId,
        [Description("GUID of the work item it should no longer wait on.")] string dependsOnWorkItemId)
        => _ild.DeleteAsync(
            $"api/v1/agent/workitems/{Uri.EscapeDataString(workItemId)}/dependencies/{Uri.EscapeDataString(dependsOnWorkItemId)}");
}
