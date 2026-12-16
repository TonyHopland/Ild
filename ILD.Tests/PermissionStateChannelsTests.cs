using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Remote;
using ILD.Data.Enums;
using ILD.Tests.Fakes;
using ILD.Tests.Integration;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ILD.Tests;

/// <summary>
/// A permission state leaves ILD as <c>"ask"</c> or <c>"allow"</c> (<c>"off"</c> too for an actor) on every channel (ADR-0047):
/// the HTTP API and the agent API (MVC's options, and the minimal APIs'), SignalR (its hub protocol's options), the MCP
/// server (which hands the agent API's answer on as it is) and the prompts.
/// </summary>
public sealed class PermissionStateChannelsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly object States = new
    {
        item = RemoteWorkItemPermissionState.Allow,
        itemAsk = RemoteWorkItemPermissionState.Ask,
        stored = WorkItemPermissionState.Allow,
        storedAsk = WorkItemPermissionState.Ask,
        actor = ActorPermissionState.Off,
    };

    private static void AssertWords(string json)
    {
        var o = JsonDocument.Parse(json).RootElement;
        Assert.Equal("allow", o.GetProperty("item").GetString());
        Assert.Equal("ask", o.GetProperty("itemAsk").GetString());
        Assert.Equal("allow", o.GetProperty("stored").GetString());
        Assert.Equal("ask", o.GetProperty("storedAsk").GetString());
        Assert.Equal("off", o.GetProperty("actor").GetString());
    }

    [Fact]
    public async Task The_HTTP_and_agent_APIs_send_the_states_as_words()
    {
        await using var factory = new ApiFactory();
        var options = factory.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>>().Value.JsonSerializerOptions;

        AssertWords(JsonSerializer.Serialize(States, options));
    }

    [Fact]
    public async Task The_minimal_APIs_send_the_states_as_words()
    {
        await using var factory = new ApiFactory();
        var options = factory.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;

        AssertWords(JsonSerializer.Serialize(States, options));
    }

    [Fact]
    public async Task SignalR_sends_the_states_as_words()
    {
        await using var factory = new ApiFactory();
        var options = factory.Services.GetRequiredService<IOptions<JsonHubProtocolOptions>>().Value.PayloadSerializerOptions;

        AssertWords(JsonSerializer.Serialize(States, options));
    }

    [Fact]
    public async Task The_MCP_server_hands_the_agent_APIs_permission_words_on_unchanged()
    {
        const string answer = """{"workItem":{"states":{"openPr":"allow","merge":"ask"}}}""";

        var (result, _, _) = await McpToolInvoker.InvokeAsync("get_permissions", new Dictionary<string, object?>(), answer);

        Assert.Equal(answer, result);
    }

    [Fact]
    public void The_prompt_to_a_run_names_the_states_in_lower_case()
    {
        var prompt = PermissionsPrompt.ForRun(new RemoteWorkItemPermissions
        {
            OpenPr = RemoteWorkItemPermissionState.Allow, Merge = RemoteWorkItemPermissionState.Ask, PrComments = RemoteWorkItemPermissionState.Allow,
            IssueComments = RemoteWorkItemPermissionState.Ask, CreateWorkItems = RemoteWorkItemPermissionState.Allow,
        });

        Assert.Contains("Merging the pull request: ask", prompt);
        Assert.Contains("Opening the pull request: allow", prompt);
        Assert.DoesNotContain(": Ask", prompt);
        Assert.DoesNotContain(": Allow", prompt);
    }
}
