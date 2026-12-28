using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ILD.McpServer.Tools;

/// <summary>
/// The tools that answer a work item parked at a Human or PR node (ADR-0030, ADR-0050). Every kind of caller is served them: under the answer
/// runs permission set to allow a chat or a grant answers at once inside its scope; set to ask, outside its scope, and always for a run, the
/// answer is a request a person decides and the call says it is waiting; off, it is refused. A chat or a grant is listed them only while
/// the permission is not off.
/// </summary>
[McpServerToolType]
public sealed class HumanFeedbackTools
{
    private const string RationaleText = "Why you answer this way (up to 2000 chars), shown to the person who decides when your answer becomes a request. Optional; give it whenever the answer may be a request.";

    private readonly IldClient _ild;

    public HumanFeedbackTools(IldClient ild) { _ild = ild; }

    private static string Route(string workItemId, string action)
        => $"api/v1/agent/workitems/{Uri.EscapeDataString(workItemId)}/{action}";

    [McpServerTool(Name = "human_feedback_input")]
    [ToolPermission(ToolPermissions.Manage)]
    [Description("Answer a work item parked in Human Feedback by approving: the run continues along its success edge with your optional text as the node's input. On the ask to open a pull request, approving opens it, so it also needs the item's Open PR permission to allow or your chat's override of work item permissions; otherwise it answers 202 with the pending openPr request a person decides. Needs the manage runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused; a run's answer is always a request a person decides. The run is named by runId (get_workitem shows the current run). Refused when that run is not the item's current run or is not waiting for an answer, or when it stopped at the AI step limit (Max AI Steps Reached), which only the operator can continue. OnSuccess is valid only when the node wires it; the connected outputs, and where each leads, are in get_workitem awaitingAnswer and the wake-up text.")]
    public Task<string> HumanFeedbackInput(
        [Description("The work item waiting for an answer (its id, a number).")] string workItemId,
        [Description("The run the item is parked on.")] string runId,
        [Description("Optional text for the next step.")] string? input = null,
        [Description(RationaleText)] string? rationale = null)
        => _ild.PostJsonAsync(Route(workItemId, "human-feedback/input"), new { runId, input, rationale });

    [McpServerTool(Name = "human_feedback_respond")]
    [ToolPermission(ToolPermissions.Manage)]
    [Description("Answer a work item parked in Human Feedback with the Respond output: your text goes back to the agent that asked. Needs the manage runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused; a run's answer is always a request a person decides. The run is named by runId. Refused like human_feedback_input (including at the AI step limit), and when the node does not wire Respond.")]
    public Task<string> HumanFeedbackRespond(
        [Description("The work item waiting for an answer (its id, a number).")] string workItemId,
        [Description("The run the item is parked on.")] string runId,
        [Description("What to tell the agent.")] string input,
        [Description(RationaleText)] string? rationale = null)
        => _ild.PostJsonAsync(Route(workItemId, "human-feedback/respond"), new { runId, input, rationale });

    [McpServerTool(Name = "human_feedback_reject")]
    [ToolPermission(ToolPermissions.Manage)]
    [Description("Answer a work item parked in Human Feedback by rejecting: the run continues along its failure edge with your optional reason. On the ask to open a pull request this rejects that request and the run continues along OnFailure with your reason, needing only the manage runs permission. OnFailure is valid only when the node wires it; a named output such as send_back is usually what returns work to an agent (human_feedback_edge). Needs the manage runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused; a run's answer is always a request a person decides. The run is named by runId. Refused like human_feedback_input (including at the AI step limit).")]
    public Task<string> HumanFeedbackReject(
        [Description("The work item waiting for an answer (its id, a number).")] string workItemId,
        [Description("The run the item is parked on.")] string runId,
        [Description("Optional reason.")] string? input = null,
        [Description(RationaleText)] string? rationale = null)
        => _ild.PostJsonAsync(Route(workItemId, "human-feedback/reject"), new { runId, input, rationale });

    [McpServerTool(Name = "human_feedback_edge")]
    [ToolPermission(ToolPermissions.Manage)]
    [Description("Answer a work item parked in Human Feedback by taking one of the parked node's named outputs (its buttons). Needs the manage runs permission: allowed, it acts on a work item inside your scope; set to ask, or on a work item outside your scope, it makes a request the operator decides and answers that it did; off, it is refused; a run's answer is always a request a person decides. The run is named by runId. Refused like human_feedback_input (including at the AI step limit), and when the node has no such connected output. A named output such as send_back is usually what returns work to an agent; the connected outputs, and where each leads, are in get_workitem awaitingAnswer and the wake-up text.")]
    public Task<string> HumanFeedbackEdge(
        [Description("The work item waiting for an answer (its id, a number).")] string workItemId,
        [Description("The run the item is parked on.")] string runId,
        [Description("The name of the output to take.")] string name,
        [Description("Optional text for the output's successor.")] string? input = null,
        [Description(RationaleText)] string? rationale = null)
        => _ild.PostJsonAsync(Route(workItemId, "human-feedback/edge"), new { runId, name, input, rationale });
}
