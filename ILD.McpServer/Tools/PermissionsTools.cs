using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ILD.McpServer.Tools;

/// <summary>
/// The MCP tool that tells the caller what it may do (ADR-0050). Served to every kind of caller; it reads the permissions afresh at each call.
///
/// Drift warning: this shape must stay in lockstep with the agent-API endpoint (<c>AgentController</c>, <c>permissions</c>) it calls.
/// </summary>
[McpServerToolType]
public sealed class PermissionsTools
{
    private readonly IldClient _ild;

    public PermissionsTools(IldClient ild) { _ild = ild; }

    [McpServerTool(Name = "get_permissions")]
    [Description("Read what you may do right now. As a chat or a grant it returns your three permissions (create new work items, edit work items, manage runs), each off, ask or allow, and your scope (own, selected or all work items). Changing a global variable or a loop template is always a request. As a loop run it returns the permissions of your own work item, which include whether you ask before creating follow-up work items. Off means the tool is refused and makes no request; ask means a call creates a request a person decides and answers that it is waiting; allow means it acts. With workItemId it also returns that work item's permissions, whether it is in your scope, and for each action on it (edit, prComment, issueComment, merge, controlRuns, answerRun, branchAndPreview) whether your call would act, ask or be refused right now, and why. Read fresh at each call, so use it when a call was refused or an operator may have changed your permissions.")]
    public Task<string> GetPermissions(
        [Description("Work item id (a number). Optional: also return what each action on this work item means for you.")] string? workItemId = null)
        => _ild.GetRawAsync("api/v1/agent/permissions" + (string.IsNullOrEmpty(workItemId) ? string.Empty : $"?workItemId={Uri.EscapeDataString(workItemId)}"));
}
