using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ILD.McpServer.Tools;

/// <summary>
/// The tools with which a chat whose scope is not own follows work items (ADR-0043): it is woken, as a turn of its own, when a followed
/// item's run parks, completes or fails, its status changes to anything but Running or Human Feedback, or it is deleted.
///
/// Drift warning: these shapes must stay in lockstep with the agent-API endpoints (<c>AgentChatController</c>, <c>chat/follows</c>) they call.
/// </summary>
[McpServerToolType]
[RunOrChatScoped]
[ActorOnly]
public sealed class ChatFollowTools
{
    private readonly IldClient _ild;

    public ChatFollowTools(IldClient ild) { _ild = ild; }

    [McpServerTool(Name = "follow_workitem")]
    [ToolPermission(ToolPermissions.Follow)]
    [Description("Follow a work item: when its run parks for a person (a Human or PR node, with the node's name, prompt and outputs), completes or fails, its status changes to anything but Running or Human Feedback, or it is deleted, this chat gets a turn of its own telling it what happened (not for a change this chat made itself), and you can review and answer with the human_feedback_* tools. The turn comes when the chat is idle and never interrupts one in flight; several changes while it was busy arrive together, oldest first, and a restart loses none. Only an item inside this chat's scope can be followed: scope own follows nothing, selected the items it created and its selected list, all any item. The follow ends when the item is done, the chat is deleted, the operator stops it or the level no longer covers the item. Following does not let you answer the 'Max AI Steps Reached' stop: only the operator can, and a run you answer without a person stops there after the AI step limit. Refused for an item that is done.")]
    public Task<string> FollowWorkItem([Description("The work item to follow (its id, a number).")] string workItemId)
        => _ild.PostJsonAsync("api/v1/agent/chat/follows", new { workItemId });

    [McpServerTool(Name = "unfollow_workitem")]
    [ToolPermission(ToolPermissions.Follow)]
    [Description("Stop following a work item. Changes not yet delivered for it are dropped.")]
    public Task<string> UnfollowWorkItem([Description("The work item to stop following (its id, a number).")] string workItemId)
        => _ild.DeleteAsync($"api/v1/agent/chat/follows/{Uri.EscapeDataString(workItemId)}");

    [McpServerTool(Name = "list_followed_workitems")]
    [ToolPermission(ToolPermissions.Follow)]
    [Description("List the work items this chat follows, with their title and status.")]
    public Task<string> ListFollowedWorkItems()
        => _ild.GetRawAsync("api/v1/agent/chat/follows");
}
