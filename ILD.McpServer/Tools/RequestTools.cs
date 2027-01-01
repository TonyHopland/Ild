using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ILD.McpServer.Tools;

/// <summary>
/// The MCP tools that read the caller's own requests (ADR-0048). A call that comes to a request answers that it is waiting for a person,
/// with the request's id; these say what became of it. A caller reads only its own, and only a person decides one.
///
/// Drift warning: these shapes must stay in lockstep with the agent-API endpoints (<c>AgentRequestsController</c>, <c>requests</c>) they call.
/// </summary>
[McpServerToolType]
public sealed class RequestTools
{
    private readonly IldClient _ild;

    public RequestTools(IldClient ild) { _ild = ild; }

    [McpServerTool(Name = "list_requests")]
    [Description("List what this session asked a person for and how each came out: an edit, a deletion, a comment, a global variable or loop template change, an answer, a merge, a work item to create, a run to start, a pull request to open. State is pending, approved, rejected, stale (it moved on, was replaced or its action failed; failureMessage and reason say why) or withdrawn, with who decided, when, the reason a person gave and the outcome. A call that creates a request answers `request created` with its id. Only your own requests are listed. Newest first.")]
    public Task<string> ListRequests(
        [Description("Only the requests about this work item.")] string? workItemId = null,
        [Description("Only requests in this state: pending, approved, rejected, stale or withdrawn.")] string? state = null,
        [Description("Only requests of this kind: workItemEdit, workItemDelete, issueComment, globalVariable, loopTemplate, answerRun, merge, createWorkItem, controlRun, openPr or prComment.")] string? kind = null)
        => _ild.GetRawAsync("api/v1/agent/requests" + Query(("workItemId", workItemId), ("state", state), ("kind", kind)));

    [McpServerTool(Name = "get_request")]
    [Description("Read one of your own requests by the id the call answered with: its kind, what was asked for, its state (pending, approved, rejected, stale or withdrawn), who decided and when, the reason a person gave and the outcome. Not found for a request that is not yours.")]
    public Task<string> GetRequest([Description("The request's id, as the call that created it answered.")] string requestId)
        => _ild.GetRawAsync($"api/v1/agent/requests/{Uri.EscapeDataString(requestId)}");

    [McpServerTool(Name = "withdraw_request")]
    [Description("Take back one of your own requests that is still pending, by the id the call that created it answered with, so nobody decides it and nothing comes of it. Use it when what you asked for is no longer wanted (you changed your mind, or did the thing another way). A request that was already decided, went stale or is not yours is refused with the reason. A request to open a pull request cannot be taken back: a person answers it. Withdrawing a request for a queued pull-request write also takes that write out of the queue. Returns the request with its state, withdrawn.")]
    public Task<string> WithdrawRequest([Description("The request's id, as the call that created it answered.")] string requestId)
        => _ild.PostJsonAsync($"api/v1/agent/requests/{Uri.EscapeDataString(requestId)}/withdraw", new { });

    private static string Query(params (string Name, string? Value)[] parameters)
    {
        var parts = parameters.Where(p => !string.IsNullOrEmpty(p.Value)).Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value!)}").ToList();
        return parts.Count == 0 ? string.Empty : "?" + string.Join('&', parts);
    }
}
