using System.Text.Json;
using ILD.Tests.Fakes;

namespace ILD.Tests;

/// <summary>
/// The MCP half of changing a work item, addressed by tool name and parameter names — the schema the agent actually sees. An omitted
/// field must stay omitted on the wire: the server reads a present-but-empty value as "clear it", so a tool that filled in defaults would
/// change what the agent never asked to change, or ask for it.
/// </summary>
public class WorkItemEditToolsTests
{
    [Fact]
    public async Task update_workitem_puts_only_the_fields_given_plus_the_rationale()
    {
        var (result, request, body) = await McpToolInvoker.InvokeAsync("update_workitem", new Dictionary<string, object?>
        {
            ["id"] = "wi-42",
            ["description"] = "A sharper description.",
            ["baseBranchOverride"] = "",
            ["rationale"] = "The old description no longer matches the code.",
        }, """{"id":"p-1","state":"pending","note":"request created: nothing changed yet, a person approves or rejects it."}""");

        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal($"{McpToolInvoker.BaseAddress}api/v1/agent/workitems/wi-42", request.RequestUri!.ToString());
        var json = JsonDocument.Parse(body!).RootElement;
        Assert.Equal("A sharper description.", json.GetProperty("description").GetString());
        Assert.Equal("", json.GetProperty("baseBranchOverride").GetString());
        Assert.Equal("The old description no longer matches the code.", json.GetProperty("rationale").GetString());
        foreach (var omitted in new[] { "title", "tags", "branchNameOverride", "useExistingBranch", "issueUrl" })
            Assert.True(!json.TryGetProperty(omitted, out var v) || v.ValueKind == JsonValueKind.Null, $"{omitted} was sent");
        Assert.Contains("request created", result);
    }

    [Fact]
    public void update_workitem_needs_only_the_id()
    {
        var required = McpToolInvoker.Tool("update_workitem").GetParameters().Where(p => !p.HasDefaultValue).Select(p => p.Name);

        Assert.Equal(new[] { "id" }, required);
    }

    [Fact]
    public async Task update_workitem_carries_tags_as_given()
    {
        var (_, _, body) = await McpToolInvoker.InvokeAsync("update_workitem", new Dictionary<string, object?>
        {
            ["id"] = "wi-42",
            ["tags"] = new[] { "HIL", "bugfix" },
        }, "{}");

        var tags = JsonDocument.Parse(body!).RootElement.GetProperty("tags");
        Assert.Equal(new[] { "HIL", "bugfix" }, tags.EnumerateArray().Select(t => t.GetString()).ToArray());
    }

    [Fact]
    public async Task add_workitem_dependency_posts_the_other_item_to_the_dependent_items_dependencies()
    {
        var (result, request, body) = await McpToolInvoker.InvokeAsync("add_workitem_dependency", new Dictionary<string, object?>
        {
            ["workItemId"] = "wi-273",
            ["dependsOnWorkItemId"] = "wi-277",
        }, """{"changed":true,"dependencies":[{"id":"wi-277","title":"Chat tab","status":"Backlog"}]}""");

        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"{McpToolInvoker.BaseAddress}api/v1/agent/workitems/wi-273/dependencies", request.RequestUri!.ToString());
        Assert.Equal("wi-277", JsonDocument.Parse(body!).RootElement.GetProperty("dependsOnWorkItemId").GetString());
        Assert.Contains("Chat tab", result);
    }

    [Fact]
    public async Task remove_workitem_dependency_deletes_the_edge_from_the_dependent_item()
    {
        var (_, request, _) = await McpToolInvoker.InvokeAsync("remove_workitem_dependency", new Dictionary<string, object?>
        {
            ["workItemId"] = "wi-273",
            ["dependsOnWorkItemId"] = "wi-277",
        }, """{"changed":true,"dependencies":[]}""");

        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal($"{McpToolInvoker.BaseAddress}api/v1/agent/workitems/wi-273/dependencies/wi-277", request.RequestUri!.ToString());
    }

    [Fact]
    public async Task comment_on_issue_posts_the_body_to_the_work_items_issue_comments()
    {
        var (result, request, body) = await McpToolInvoker.InvokeAsync("comment_on_issue", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI 1/odd",
            ["body"] = "Fixed in the next release.",
        }, """{"id":"c-1","state":"pending","note":"request created: nothing was posted, a person approves or rejects this comment."}""");

        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"{McpToolInvoker.BaseAddress}api/v1/agent/workitems/{Uri.EscapeDataString("WI 1/odd")}/issue-comments", request.RequestUri!.AbsoluteUri);
        Assert.Equal("Fixed in the next release.", JsonDocument.Parse(body!).RootElement.GetProperty("body").GetString());
        Assert.Contains("request created", result);
    }

    [Fact]
    public void No_tool_whose_name_says_propose_or_lists_proposals_is_left()
    {
        Assert.DoesNotContain(McpToolInvoker.Names(), n => n.Contains("propos", StringComparison.OrdinalIgnoreCase));
    }
}
