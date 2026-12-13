using System.ComponentModel;
using System.Globalization;
using ModelContextProtocol.Server;

namespace ILD.McpServer.Tools;

/// <summary>
/// MCP tools for the issues of a work item's provider (ADR-0046). Reading and listing go through the repository's
/// remote provider with credentials the agent never holds. The only way to write is to comment on the
/// issue a work item is linked to, which a person approves in the work item's Action tab unless the item allows it.
///
/// Drift warning: this shape must stay in lockstep with the agent-API endpoints (<c>AgentController</c>) it calls.
/// </summary>
[McpServerToolType]
public sealed class IssueTools
{
    private readonly IldClient _ild;

    public IssueTools(IldClient ild) { _ild = ild; }

    [McpServerTool(Name = "get_issue")]
    [Description("Read one issue from the provider the repository lives on (GitHub, Forgejo or Azure DevOps user stories and bugs): title, description, state, labels, author, and every comment with its author and time, so replies that arrived since you last looked are there. Give EITHER workItemId (reads the issue that work item is linked to; refused with a message when it has no linked issue) OR issueUrl together with repositoryId (reads that issue through the repository's provider, for example to turn a pasted link into a work item with create_workitem's issueUrl). The issue must be on the repository's provider. Read-only; the provider's credentials stay on the server.")]
    public Task<string> GetIssue(
        [Description("A work item GUID whose linked issue to read. Leave empty when passing issueUrl.")] string? workItemId = null,
        [Description("The issue's web address. Needs repositoryId. Leave empty when passing workItemId.")] string? issueUrl = null,
        [Description("The repository GUID whose provider holds the issue (from list_repositories). Needed with issueUrl.")] string? repositoryId = null)
        => _ild.GetRawAsync(
            "api/v1/agent/issue"
            + Query(("workItemId", workItemId), ("issueUrl", issueUrl), ("repositoryId", repositoryId)));

    [McpServerTool(Name = "list_issues")]
    [Description("List issues of a repository through its provider, as lightweight rows (number, title, state, labels, author, updatedAt, url, commentCount) — no bodies; use get_issue for one. By default the repository's own issues; pass scope to list another repository on the same provider (owner/repo on GitHub and Forgejo) or another project of the same organisation on Azure DevOps. Filters: state (open by default, closed or all), labels (an issue must carry every one), and simple text search. Paginated: hasMore says whether another page exists. Read-only.")]
    public Task<string> ListIssues(
        [Description("The repository GUID (from list_repositories) whose provider and, by default, issues are listed.")] string repositoryId,
        [Description("Optional other tracker on the same provider: owner/repo on GitHub and Forgejo, a project name on Azure DevOps.")] string? scope = null,
        [Description("open (default), closed or all.")] string state = "open",
        [Description("Optional labels (Azure DevOps: tags); an issue must carry all of them.")] string[]? labels = null,
        [Description("Optional text to search for in the issues.")] string? text = null,
        [Description("Page number, starting at 1 (default 1).")] int page = 1,
        [Description("Rows per page (default 30, max 100).")] int pageSize = 30)
    {
        var qs = Query(("repositoryId", repositoryId), ("scope", scope), ("state", state), ("text", text),
            ("page", page.ToString(CultureInfo.InvariantCulture)), ("pageSize", pageSize.ToString(CultureInfo.InvariantCulture)));
        foreach (var label in labels ?? [])
            qs += $"&labels={Uri.EscapeDataString(label)}";
        return _ild.GetRawAsync($"api/v1/agent/issues{qs}");
    }

    [McpServerTool(Name = "propose_issue_comment")]
    [Description("Comment on the issue a work item is linked to. What happens depends on the work item's Issue comments permission: under Allow the comment is posted at once and the answer carries its url; under Ask the answer says `request created` with the request id and NOTHING is posted until a person approves it in the work item's Action tab, exactly as written, or rejects it. Follow a request with list_requests: it says approved, rejected or stale, and why. An approved comment appears as an ordinary comment the next time get_issue is read. Refused with a message when the work item has no linked issue; a loop run may comment only on its own work item. A new request for the same work item replaces this session's earlier pending one, and a pending request goes stale if the link is removed or changed to another issue.")]
    public Task<string> ProposeIssueComment(
        [Description("The work item whose linked issue to comment on.")] string workItemId,
        [Description("The comment text (markdown, up to 8192 chars), posted exactly as written.")] string body)
        => _ild.PostJsonAsync(
            $"api/v1/agent/workitems/{Uri.EscapeDataString(workItemId)}/issue-comment-proposals",
            new { body });

    [McpServerTool(Name = "list_requests")]
    [Description("List what this session asked a person for (a comment under Ask, a merge, a pull request to open) and how each came out: state is pending, approved, rejected, stale (it moved on, was replaced or its action failed; failureMessage and reason say why) or withdrawn, with who decided, when, the reason a person gave and the outcome. Only your own requests are listed. Newest first.")]
    public Task<string> ListRequests(
        [Description("Only the requests about this work item.")] string? workItemId = null,
        [Description("Only requests in this state: pending, approved, rejected, stale or withdrawn.")] string? state = null)
        => _ild.GetRawAsync("api/v1/agent/requests" + Query(("workItemId", workItemId), ("state", state)));

    private static string Query(params (string Name, string? Value)[] parameters)
    {
        var parts = parameters.Where(p => !string.IsNullOrEmpty(p.Value)).Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value!)}").ToList();
        return parts.Count == 0 ? string.Empty : "?" + string.Join('&', parts);
    }
}
