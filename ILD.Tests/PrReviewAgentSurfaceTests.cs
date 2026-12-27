using System.Reflection;
using ILD.Api.Controllers;
using ILD.Tests.Fakes;
using Microsoft.AspNetCore.Mvc.Routing;

namespace ILD.Tests;

/// <summary>
/// What an agent may do to a pull request's review: read it, answer a thread,
/// resolve that thread, say something general about the round, close an item
/// it read and chose not to answer, and see or take back what it has itself
/// queued. Approving, merging, closing the PULL REQUEST and dismissing a review
/// are decisions this surface must not be able to take,
/// so the whole surface — MCP tool names and agent routes — is pinned exactly
/// rather than the additions being checked on their own.
///
/// "Merge" is allowed exactly once, as the control call `merge_pull_request` (ADR-0050), which
/// checks the pull request is green first; every other occurrence fails here.
///
/// "Close" is the one verb that now means two things, which is why it is not
/// simply banned: an agent may close a review ITEM, and must not be able to
/// close the pull request. Every occurrence of it is therefore named.
/// </summary>
public class PrReviewAgentSurfaceTests
{
    /// <summary>Actions this surface must not offer under any name, except the one Control-grant merge named below.</summary>
    private static readonly string[] ForbiddenVerbs = { "approve", "merge", "dismiss" };

    private const string GrantMergeTool = "merge_pull_request";
    private static readonly (string Method, string Template) GrantMergeRoute = ("POST", "workitems/{id}/pr/merge");

    /// <summary>The whole PR-review tool surface. Exactly these, no more.</summary>
    private static readonly string[] ExpectedTools =
    {
        "get_pr_review",
        "reply_to_pr_review_comment",
        "resolve_pr_review_thread",
        "comment_on_pr",
        "close_pr_review_item",
        "list_queued_pr_writes",
        "withdraw_pr_write",
    };

    private static readonly (string Method, string Template)[] ExpectedRoutes =
    {
        ("GET", "workitems/{id}/pr-review"),
        ("POST", "workitems/{id}/pr-review/reply"),
        ("POST", "workitems/{id}/pr-review/resolve"),
        ("POST", "workitems/{id}/pr-review/comment"),
        ("POST", "workitems/{id}/pr-review/artifact"),
        ("POST", "workitems/{id}/pr-review/close"),
        ("GET", "workitems/{id}/pr-review/queue"),
        ("DELETE", "workitems/{id}/pr-review/queue/{writeId}"),
    };

    private static IReadOnlyList<(string Method, string Template)> AgentRoutes()
        => typeof(AgentControllerBase).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(AgentControllerBase)))
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>()
                .Select(a => (Method: a.HttpMethods.First(), Template: a.Template ?? string.Empty)))
            .ToArray();

    [Fact]
    public void The_mcp_server_offers_exactly_these_seven_things_to_do_with_a_review()
    {
        Assert.Equal(
            ExpectedTools.OrderBy(n => n, StringComparer.Ordinal),
            McpToolInvoker.Names(typeof(ILD.McpServer.Tools.PrReviewTools)).OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public void No_mcp_tool_can_approve_merge_or_dismiss_except_the_control_grant_merge()
    {
        var names = McpToolInvoker.Names();

        foreach (var verb in ForbiddenVerbs)
            Assert.DoesNotContain(names.Where(n => n != GrantMergeTool), n => n.Contains(verb, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void The_only_thing_an_agent_can_close_is_one_item_of_a_review()
    {
        // Not the pull request. The verb is allowed exactly once, on exactly the
        // tool that takes a comment id — a tool named for closing anything else
        // fails here rather than being read as this one.
        var closing = McpToolInvoker.Names()
            .Where(n => n.Contains("clos", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Equal(new[] { "close_pr_review_item" }, closing);
    }

    [Fact]
    public void The_agent_api_exposes_exactly_these_eight_routes_for_a_review()
    {
        var routes = AgentRoutes();

        foreach (var expected in ExpectedRoutes)
            Assert.Contains(expected, routes);

        var reviewRoutes = routes.Where(r => r.Template.Contains("pr-review", StringComparison.Ordinal)).ToArray();
        Assert.Equal(ExpectedRoutes.Length, reviewRoutes.Length);
        foreach (var verb in ForbiddenVerbs)
            Assert.DoesNotContain(reviewRoutes, r => r.Template.Contains(verb, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void No_agent_route_approves_merges_or_dismisses_except_the_control_grant_merge()
    {
        foreach (var verb in ForbiddenVerbs)
            Assert.DoesNotContain(AgentRoutes().Where(r => r != GrantMergeRoute), r => r.Template.Contains(verb, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void The_only_route_that_closes_anything_closes_one_review_item()
    {
        var closing = AgentRoutes()
            .Where(r => r.Template.Contains("clos", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Equal(new[] { ("POST", "workitems/{id}/pr-review/close") }, closing);
    }
}
