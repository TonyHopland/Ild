using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Documentation;
using ILD.Data.Entities;
using ILD.Tests.Fakes;
using ILD.Data.Enums;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace ILD.Tests.Integration;

/// <summary>
/// An external MCP client reaches the in-process Streamable-HTTP endpoint with a grant token, and what it does
/// there goes through the agent API under that token.
/// </summary>
public class ExternalAgentMcpTests(ExternalAgentMcpTests.Host host) : IClassFixture<ExternalAgentMcpTests.Host>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class Host : IAsyncLifetime
    {
        public ApiFactory Factory { get; } = new();
        public HttpClient Operator { get; private set; } = null!;
        public Guid RepositoryId { get; private set; }

        public async ValueTask InitializeAsync()
        {
            Operator = await Factory.CreateAuthenticatedClientAsync();
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "mcp-provider", Type = "forgejo", Url = "https://example.invalid", CreatedAt = DateTime.UtcNow };
            var repository = new Repository
            {
                Id = Guid.NewGuid(),
                Name = "repo",
                CloneUrl = "https://example.invalid/repo.git",
                RemoteProviderId = provider.Id,
                DefaultIntakeStatus = WorkItemStatus.Backlog,
                CreatedAt = DateTime.UtcNow,
            };
            db.AddRange(provider, repository);
            await db.SaveChangesAsync();
            RepositoryId = repository.Id;
        }

        public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
    }

    private async Task<(Guid Id, string Token)> CreateGrantAsync(string scope = "Full")
    {
        var response = await host.Operator.PostAsJsonAsync("/api/v1/external-grants", new { name = "mcp-client", lifetimeMinutes = 60, permissions = GrantPresets.Of(scope) }, Ct);
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        return (json.GetProperty("grant").GetProperty("id").GetGuid(), json.GetProperty("token").GetString()!);
    }

    private async Task<McpClient> ConnectAsync(string token)
    {
        var http = host.Factory.CreateClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token },
        }, http, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, cancellationToken: Ct);
    }

    private static string TextOf(CallToolResult result)
        => string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    [Fact]
    public async Task The_endpoint_refuses_a_caller_with_no_token_or_a_dead_one()
    {
        var anonymous = await host.Factory.CreateClient().PostAsync("/mcp", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var (id, token) = await CreateGrantAsync();
        await host.Operator.PostAsync($"/api/v1/external-grants/{id}/revoke", null, Ct);
        var revoked = host.Factory.CreateClient();
        revoked.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await revoked.PostAsync("/mcp", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }


    [Fact]
    public async Task A_renewed_token_works_on_the_endpoint_and_the_old_one_is_refused()
    {
        var (id, oldToken) = await CreateGrantAsync();
        var response = await host.Operator.PostAsJsonAsync($"/api/v1/external-grants/{id}/renew", new { lifetimeMinutes = 60, permissions = GrantPresets.Of("Full") }, Ct);
        var newToken = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("token").GetString()!;

        var old = host.Factory.CreateClient();
        old.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", oldToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await old.PostAsync("/mcp", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"), Ct)).StatusCode);

        await using var client = await ConnectAsync(newToken);
        Assert.NotEmpty(await client.ListToolsAsync(cancellationToken: Ct));
    }
    [Fact]
    public async Task A_get_or_delete_on_the_endpoint_is_a_405_and_not_a_403()
    {
        var (_, token) = await CreateGrantAsync();
        var client = host.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var get = await client.GetAsync("/mcp", Ct);
        var delete = await client.DeleteAsync("/mcp", Ct);
        var anonymous = await host.Factory.CreateClient().GetAsync("/mcp", Ct);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, delete.StatusCode);
        Assert.Contains("POST", get.Content.Headers.Allow);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact]
    public async Task A_refusal_reaches_the_client_with_its_reason_and_without_the_internal_address()
    {
        var (_, token) = await CreateGrantAsync();
        var created = await host.Operator.PostAsJsonAsync("/api/v1/workitems",
            new { title = "theirs", description = "", repositoryId = host.RepositoryId.ToString() }, Ct);
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("id").GetString()!;
        await using var client = await ConnectAsync(token);

        foreach (var (tool, arguments) in new (string, Dictionary<string, object?>)[]
                 {
                     ("get_preview", new() { ["workItemId"] = id }),
                     ("delete_workitem", new() { ["id"] = id }),
                 })
        {
            var result = await client.CallToolAsync(tool, arguments, cancellationToken: Ct);

            Assert.True(result.IsError, tool);
            var text = TextOf(result);
            Assert.Contains("403", text);
            Assert.DoesNotContain("localhost", text);
            Assert.DoesNotContain("127.0.0.1", text);
        }
    }

    [Fact]
    public async Task A_tool_is_listed_with_the_operators_instruction_about_its_task()
    {
        const string setting = "/api/v1/settings/agentInstructions.createWorkItem";
        var (_, token) = await CreateGrantAsync();
        (await host.Operator.PutAsJsonAsync(setting, new { value = "Name a branch." }, Ct)).EnsureSuccessStatusCode();
        try
        {
            await using var client = await ConnectAsync(token);

            var tools = await client.ListToolsAsync(cancellationToken: Ct);

            Assert.EndsWith("Name a branch.", tools.Single(t => t.Name == "create_workitem").Description);
        }
        finally
        {
            await host.Operator.PutAsJsonAsync(setting, new { value = "" }, Ct);
        }
    }

    [Fact]
    public async Task create_workitem_does_not_offer_the_run_a_grant_cannot_have()
    {
        var (_, token) = await CreateGrantAsync();
        await using var client = await ConnectAsync(token);

        var tool = (await client.ListToolsAsync(cancellationToken: Ct)).Single(t => t.Name == "create_workitem");

        var properties = tool.JsonSchema.GetProperty("properties");
        Assert.True(properties.TryGetProperty("title", out _));
        Assert.False(properties.TryGetProperty("createdByLoopRunId", out _));
    }

    [Fact]
    public async Task The_endpoint_is_not_answered_with_the_SPA_for_a_path_below_it()
    {
        var response = await host.Factory.CreateClient().GetAsync("/mcp/unknown", Ct);

        Assert.NotEqual("text/html", response.Content.Headers.ContentType?.MediaType);
    }

    private static readonly string[] ControlTools =
        ["start_workitem", "queue_workitem", "reorder_workitem", "human_feedback_input", "human_feedback_respond", "human_feedback_reject", "human_feedback_edge", "merge_pull_request", "pause_run", "resume_run", "stop_run"];

    [Theory]
    [InlineData("Full", false)]
    [InlineData("ReadOnly", false)]
    [InlineData("Control", true)]
    public async Task The_control_tools_are_listed_by_the_permission_that_decides_each(string scope, bool offered)
    {
        var (_, token) = await CreateGrantAsync(scope);
        await using var client = await ConnectAsync(token);

        var names = (await client.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).ToHashSet();

        foreach (var tool in ControlTools)
            Assert.Equal(offered, names.Contains(tool));
    }


    [Fact]
    public async Task A_grant_with_everything_off_is_listed_no_tool_that_writes_and_still_every_read_and_the_permissions_tool()
    {
        var (_, token) = await CreateGrantAsync("ReadOnly");
        await using var client = await ConnectAsync(token);

        var names = (await client.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).ToHashSet();

        Assert.Empty(names.Intersect(ILD.McpServer.ExternalAgentTools.PermissionOf.Keys));
        Assert.Contains("list_workitems", names);
        Assert.Contains("get_global_variables", names);
        Assert.Contains("get_permissions", names);
        Assert.Contains("list_requests", names);
        Assert.Contains("get_request", names);
    }

    [Theory]
    [InlineData("Full")]
    [InlineData("Control")]
    public async Task A_grant_is_listed_the_tools_of_each_permission_that_is_not_off(string scope)
    {
        var (_, token) = await CreateGrantAsync(scope);
        await using var client = await ConnectAsync(token);

        var names = (await client.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).ToHashSet();

        Assert.True(names.IsSupersetOf(["create_workitem", "update_workitem", "add_workitem_dependency"]));
        Assert.Equal(scope == "Control", names.Contains("comment_on_issue"));
        Assert.Contains("set_global_variable", names);
        Assert.Contains("change_loop_template", names);
        Assert.DoesNotContain(names, n => n.StartsWith("propose_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_grant_is_listed_a_tool_again_once_the_operator_turns_its_permission_on()
    {
        var (id, token) = await CreateGrantAsync("ReadOnly");
        await using var client = await ConnectAsync(token);
        Assert.DoesNotContain("create_workitem", (await client.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name));

        var changed = await host.Operator.PutAsJsonAsync($"/api/v1/external-grants/{id}/permissions", new { permissions = new { createWorkItems = "ask" } }, Ct);
        changed.EnsureSuccessStatusCode();

        Assert.Contains("create_workitem", (await client.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name));
    }

    [Theory]
    [InlineData("ReadOnly")]
    [InlineData("Full")]
    [InlineData("Control")]
    public async Task The_wait_tool_is_listed_to_every_grant_and_not_given_to_ILDs_own_agents(string scope)
    {
        var (_, token) = await CreateGrantAsync(scope);
        await using var client = await ConnectAsync(token);

        var tool = Assert.Single(await client.ListToolsAsync(cancellationToken: Ct), t => t.Name == "wait_for_workitem_changes");

        Assert.Contains("cursor", tool.Description);
        Assert.DoesNotContain(typeof(ILD.McpServer.Tools.WorkItemWaitTools), ILD.McpServer.ExternalAgentTools.RunAndChatToolTypes);
        Assert.Contains(typeof(ILD.McpServer.Tools.WorkItemWaitTools), ILD.McpServer.ExternalAgentTools.ToolTypes);
    }

    [Theory]
    [InlineData("ReadOnly")]
    [InlineData("Full")]
    [InlineData("Control")]
    public async Task The_attachment_write_tools_read_the_agents_disk_so_no_grant_is_listed_them_but_it_still_reads_attachments(string scope)
    {
        var (_, token) = await CreateGrantAsync(scope);
        await using var client = await ConnectAsync(token);

        var names = (await client.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).ToHashSet();

        Assert.Contains("get_workitem_attachment", names);
        Assert.DoesNotContain("upload_workitem_attachment", names);
        Assert.DoesNotContain("delete_workitem_attachment", names);
        Assert.Empty(names.Intersect(ILD.McpServer.ExternalAgentTools.RunOnlyToolNames));
    }

    [Fact]
    public async Task The_wait_tool_answers_with_the_cursor_and_the_watched_items()
    {
        var (_, token) = await CreateGrantAsync("ReadOnly");
        var created = await host.Operator.PostAsJsonAsync("/api/v1/workitems",
            new { title = "waited on", description = "", repositoryId = host.RepositoryId.ToString() }, Ct);
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("id").GetString()!;
        await using var client = await ConnectAsync(token);

        var first = await client.CallToolAsync("wait_for_workitem_changes",
            new Dictionary<string, object?> { ["ids"] = new[] { id }, ["waitSeconds"] = 0 }, cancellationToken: Ct);
        var body = JsonDocument.Parse(TextOf(first)).RootElement;
        Assert.Equal(id, Assert.Single(body.GetProperty("changed").EnumerateArray()).GetProperty("id").GetString());

        var second = await client.CallToolAsync("wait_for_workitem_changes",
            new Dictionary<string, object?> { ["ids"] = new[] { id }, ["cursor"] = body.GetProperty("cursor").GetString(), ["waitSeconds"] = 1 }, cancellationToken: Ct);
        Assert.Empty(JsonDocument.Parse(TextOf(second)).RootElement.GetProperty("changed").EnumerateArray());
    }
    [Fact]
    public void ILDs_own_agents_are_not_given_the_control_tools_but_a_run_is_given_the_answer_tools()
    {
        var control = typeof(ILD.McpServer.Tools.WorkItemControlTools);
        Assert.DoesNotContain(control, ILD.McpServer.ExternalAgentTools.RunToolTypes);
        Assert.Contains(control, ILD.McpServer.ExternalAgentTools.ChatToolTypes);
        Assert.Contains(control, ILD.McpServer.ExternalAgentTools.ToolTypes);
        Assert.Equal(
            ControlTools.Where(n => !n.StartsWith("human_feedback_", StringComparison.Ordinal)).OrderBy(n => n),
            McpToolInvoker.Names(control).OrderBy(n => n));

        var answers = typeof(ILD.McpServer.Tools.HumanFeedbackTools);
        Assert.Contains(answers, ILD.McpServer.ExternalAgentTools.RunToolTypes);
        Assert.Contains(answers, ILD.McpServer.ExternalAgentTools.ToolTypes);
        Assert.Equal(
            ControlTools.Where(n => n.StartsWith("human_feedback_", StringComparison.Ordinal)).OrderBy(n => n),
            McpToolInvoker.Names(answers).OrderBy(n => n));
    }

    [Fact]
    public async Task It_offers_the_tools_that_need_no_run_or_chat_and_none_that_do()
    {
        var (_, token) = await CreateGrantAsync();
        await using var client = await ConnectAsync(token);

        var names = (await client.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).ToHashSet();

        Assert.Contains("list_workitems", names);
        Assert.Contains("create_workitem", names);
        Assert.Contains("update_workitem", names);
        Assert.Contains("get_loop_authoring_guide", names);
        Assert.Contains("get_ild_documentation", names);
        Assert.Contains("list_repositories", names);
        Assert.DoesNotContain("get_loop_variables", names);
        Assert.DoesNotContain("set_loop_variable", names);
        Assert.DoesNotContain("append_loop_variable", names);
        Assert.DoesNotContain("get_current_loop", names);
        Assert.DoesNotContain("update_current_loop", names);
        Assert.DoesNotContain("clone_repository", names);

        var section = await client.CallToolAsync("get_ild_documentation",
            new Dictionary<string, object?> { ["topic"] = "configuration.md#tools" }, cancellationToken: Ct);
        Assert.Equal(UserDocumentation.Read("configuration#tools"), TextOf(section));
    }

    [Fact]
    public async Task A_client_lists_creates_and_edits_and_an_edit_of_an_item_it_did_not_create_waits_for_the_operator()
    {
        var (grantId, token) = await CreateGrantAsync();
        var existing = await host.Operator.PostAsJsonAsync("/api/v1/workitems",
            new { title = "existing", description = "old", repositoryId = host.RepositoryId.ToString() }, Ct);
        var existingId = JsonDocument.Parse(await existing.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("id").GetString()!;
        await using var client = await ConnectAsync(token);

        var repositories = await client.CallToolAsync("list_repositories", cancellationToken: Ct);
        Assert.Contains(host.RepositoryId.ToString(), TextOf(repositories));

        var created = await client.CallToolAsync("create_workitem", new Dictionary<string, object?>
        {
            ["title"] = "made over mcp",
            ["description"] = "from outside",
            ["repositoryId"] = host.RepositoryId.ToString(),
        }, cancellationToken: Ct);
        Assert.NotEqual(true, created.IsError);
        var createdId = JsonDocument.Parse(TextOf(created)).RootElement.GetProperty("id").GetString()!;

        var read = await client.CallToolAsync("get_workitem", new Dictionary<string, object?> { ["id"] = createdId }, cancellationToken: Ct);
        Assert.Contains("made over mcp", TextOf(read));
        var item = JsonDocument.Parse(await host.Operator.GetStringAsync($"/api/v1/workitems/{createdId}", Ct)).RootElement;
        Assert.Equal(grantId, item.GetProperty("createdByExternalGrantId").GetGuid());

        var proposed = await client.CallToolAsync("update_workitem", new Dictionary<string, object?>
        {
            ["id"] = existingId,
            ["description"] = "new",
            ["rationale"] = "clearer",
        }, cancellationToken: Ct);
        Assert.NotEqual(true, proposed.IsError);

        var detail = JsonDocument.Parse(await host.Operator.GetStringAsync($"/api/v1/external-grants/{grantId}", Ct)).RootElement;
        Assert.Equal(existingId, Assert.Single(detail.GetProperty("pendingRequests").EnumerateArray()).GetProperty("target").GetString());
        var paths = detail.GetProperty("activity").EnumerateArray().Select(a => a.GetProperty("path").GetString()).ToList();
        Assert.Contains("/mcp", paths);
        Assert.Contains("/api/v1/agent/workitems", paths);
    }

    [Fact]
    public async Task A_tool_call_under_a_read_only_grant_is_refused_by_the_api()
    {
        var (_, token) = await CreateGrantAsync("ReadOnly");
        await using var client = await ConnectAsync(token);

        var result = await client.CallToolAsync("create_workitem", new Dictionary<string, object?>
        {
            ["title"] = "nope",
            ["description"] = "",
            ["repositoryId"] = host.RepositoryId.ToString(),
        }, cancellationToken: Ct);

        Assert.True(result.IsError);
        Assert.Contains("Creating work items is off", TextOf(result));
    }
}
