using System.Text.Json;
using ILD.McpServer.Tools;
using ILD.Tests.Fakes;

namespace ILD.Tests;

/// <summary>
/// The tools that tell an agent what it may do and what became of what it asked for, and the one that answers a waiting run, addressed
/// by tool name and parameter names — the schema the agent actually sees (ADR-0048, ADR-0050).
/// </summary>
public class RequestAndPermissionToolsTests
{
    [Fact]
    public async Task get_permissions_reads_the_callers_permissions_from_the_agent_surface()
    {
        var (result, request, _) = await McpToolInvoker.InvokeAsync("get_permissions", new Dictionary<string, object?>(),
            """{"caller":"chat","actor":{"manageRuns":"ask","scope":"own"}}""");

        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal($"{McpToolInvoker.BaseAddress}api/v1/agent/permissions", request.RequestUri!.ToString());
        Assert.Contains("\"manageRuns\":\"ask\"", result);
    }

    [Fact]
    public async Task get_permissions_with_a_work_item_asks_for_what_each_action_on_it_means()
    {
        var (_, request, _) = await McpToolInvoker.InvokeAsync("get_permissions",
            new Dictionary<string, object?> { ["workItemId"] = "WI 1/odd" });

        Assert.Equal($"{McpToolInvoker.BaseAddress}api/v1/agent/permissions?workItemId={Uri.EscapeDataString("WI 1/odd")}", request.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task list_requests_reads_the_callers_own_with_the_filters_it_is_given()
    {
        var (result, request, _) = await McpToolInvoker.InvokeAsync("list_requests", new Dictionary<string, object?>
        {
            ["workItemId"] = "wi-42",
            ["state"] = "pending",
            ["kind"] = "globalVariable",
        }, """[{"id":"r-1","state":"rejected","reason":"Too vague."}]""");

        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal($"{McpToolInvoker.BaseAddress}api/v1/agent/requests?workItemId=wi-42&state=pending&kind=globalVariable", request.RequestUri!.ToString());
        Assert.Contains("Too vague.", result);

        var (_, all, _) = await McpToolInvoker.InvokeAsync("list_requests", new Dictionary<string, object?>());
        Assert.Equal($"{McpToolInvoker.BaseAddress}api/v1/agent/requests", all.RequestUri!.ToString());
    }

    [Fact]
    public async Task get_request_reads_one_of_the_callers_own_by_id()
    {
        var id = Guid.NewGuid();

        var (result, request, _) = await McpToolInvoker.InvokeAsync("get_request",
            new Dictionary<string, object?> { ["requestId"] = id.ToString() }, $$"""{"id":"{{id}}","state":"approved"}""");

        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal($"{McpToolInvoker.BaseAddress}api/v1/agent/requests/{id}", request.RequestUri!.ToString());
        Assert.Contains("approved", result);
    }

    [Fact]
    public async Task withdraw_request_posts_to_the_withdraw_route_of_the_callers_own_request()
    {
        var id = Guid.NewGuid();

        var (result, request, _) = await McpToolInvoker.InvokeAsync("withdraw_request",
            new Dictionary<string, object?> { ["requestId"] = id.ToString() }, $$"""{"id":"{{id}}","state":"withdrawn"}""");

        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"{McpToolInvoker.BaseAddress}api/v1/agent/requests/{id}/withdraw", request.RequestUri!.ToString());
        Assert.Contains("withdrawn", result);
    }

    [Fact]
    public void Every_kind_of_caller_is_served_the_permission_and_request_tools()
    {
        foreach (var type in new[] { typeof(PermissionsTools), typeof(RequestTools), typeof(HumanFeedbackTools) })
        {
            Assert.Contains(type, ILD.McpServer.ExternalAgentTools.RunToolTypes);
            Assert.Contains(type, ILD.McpServer.ExternalAgentTools.ChatToolTypes);
            Assert.Contains(type, ILD.McpServer.ExternalAgentTools.ToolTypes);
        }
    }

    [Fact]
    public void Each_write_tool_names_the_permission_that_decides_it_and_the_reads_name_none()
    {
        var decided = ILD.McpServer.ExternalAgentTools.PermissionOf;

        Assert.Equal("create", decided["create_workitem"]);
        Assert.Equal("edit", decided["update_workitem"]);
        Assert.Equal("manage", decided["comment_on_issue"]);
        Assert.Equal("manage", decided["merge_pull_request"]);
        Assert.Equal("manage", decided["start_workitem"]);
        Assert.Equal("manage", decided["human_feedback_edge"]);
        Assert.DoesNotContain("set_global_variable", decided.Keys);
        Assert.DoesNotContain("change_loop_template", decided.Keys);
        Assert.DoesNotContain("follow_workitem", decided.Keys);
        Assert.DoesNotContain("get_workitem", decided.Keys);
        Assert.DoesNotContain("get_permissions", decided.Keys);
        Assert.DoesNotContain("list_requests", decided.Keys);
        Assert.DoesNotContain("withdraw_request", decided.Keys);
        Assert.DoesNotContain("withdraw_pr_write", decided.Keys);
    }

    [Fact]
    public async Task human_feedback_edge_posts_the_run_the_output_and_the_text_to_the_escaped_work_item()
    {
        var (result, request, body) = await McpToolInvoker.InvokeAsync("human_feedback_edge", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI 1/odd",
            ["runId"] = "run-1",
            ["name"] = "Rework",
            ["input"] = "Split it up.\nThen retry.",
        }, """{"id":"hp-1","state":"pending","note":"request created: nothing changed yet, a person approves or rejects it."}""");

        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.EndsWith($"{Uri.EscapeDataString("WI 1/odd")}/human-feedback/edge", request.RequestUri!.AbsoluteUri);
        var json = JsonDocument.Parse(body!).RootElement;
        Assert.Equal("Rework", json.GetProperty("name").GetString());
        Assert.Equal("Split it up.\nThen retry.", json.GetProperty("input").GetString());
        Assert.Contains("request created", result);
    }
}
