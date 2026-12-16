using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.McpServer.Tools;
using ILD.Tests.Fakes;

namespace ILD.Tests;

/// <summary>
/// The MCP half of changing a Loop Template, addressed by tool name and
/// parameter names — the schema the agent actually sees. Agents change a whole
/// template document or an Edit List against the version they read, which the API saves or turns into a
/// request; no tool decides a request.
/// </summary>
public class LoopTemplateToolsTests
{
    [Fact]
    public async Task change_loop_template_puts_the_base_version_the_whole_document_and_the_rationale_to_the_escaped_template()
    {
        const string document = """{"$schema":"ild-loop-template/v2","name":"Release Loop","description":"","recoveryPolicy":"AutoResume","nodes":[],"edges":[]}""";
        var (result, request, body) = await McpToolInvoker.InvokeAsync("change_loop_template", new Dictionary<string, object?>
        {
            ["nameOrId"] = "Release Loop",
            ["baseVersion"] = 3,
            ["document"] = document,
            ["rationale"] = "Builds keep failing.",
        }, """{"id":"lp-1","templateId":"t-1","baseVersion":3,"status":"Pending"}""");

        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal($"{McpToolInvoker.BaseAddress}api/v1/agent/loop-templates/Release%20Loop", request.RequestUri!.AbsoluteUri);
        var json = JsonDocument.Parse(body!).RootElement;
        Assert.Equal(3, json.GetProperty("baseVersion").GetInt32());
        Assert.Equal(document, json.GetProperty("document").GetString());
        Assert.Equal("Builds keep failing.", json.GetProperty("rationale").GetString());
        Assert.Contains("lp-1", result);
    }

    [Fact]
    public async Task change_loop_template_puts_an_edit_list_as_a_json_array()
    {
        var edits = new[]
        {
            new LoopTemplateEdit { Op = "editNodeField", NodeId = "build", Field = "prompt", OldString = "strict", NewString = "lenient" },
            new LoopTemplateEdit { Op = "setNodeField", NodeId = "build", Field = "outputs", Value = "[{\"name\":\"approve\"}]" },
            new LoopTemplateEdit { Op = "editFile", OldString = "\"label\":\"Cleanup\"", NewString = "\"label\":\"Tidy up\"" },
        };
        var (result, request, body) = await McpToolInvoker.InvokeAsync("change_loop_template", new Dictionary<string, object?>
        {
            ["nameOrId"] = "Release Loop",
            ["baseVersion"] = 3,
            ["edits"] = edits,
            ["rationale"] = "Builds keep failing.",
        }, """{"id":"lp-1","templateId":"t-1","baseVersion":3,"status":"Pending"}""");

        Assert.Equal($"{McpToolInvoker.BaseAddress}api/v1/agent/loop-templates/Release%20Loop", request.RequestUri!.AbsoluteUri);
        var json = JsonNode.Parse(body!)!.AsObject();
        Assert.True(json["document"] is null, json.ToJsonString());
        var sent = Assert.IsType<JsonArray>(json["edits"]);
        Assert.Equal(new[] { "editNodeField", "setNodeField", "editFile" }, sent.Select(e => e!["op"]!.GetValue<string>()));
        Assert.Equal("lenient", sent[0]!["newString"]!.GetValue<string>());
        Assert.Equal("[{\"name\":\"approve\"}]", sent[1]!["value"]!.GetValue<string>());
        Assert.Equal("\"label\":\"Cleanup\"", sent[2]!["oldString"]!.GetValue<string>());
        Assert.Contains("lp-1", result);
    }

    [Fact]
    public void The_template_tools_are_two_to_read_and_one_to_change_and_none_saves_or_decides()
    {
        Assert.Equal(
            new[] { "change_loop_template", "get_loop_template", "list_loop_templates" },
            McpToolInvoker.Names()
                .Where(n => n.Contains("loop_template", StringComparison.Ordinal))
                .OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public void The_tool_edit_carries_the_members_the_server_reads()
    {
        static string[] Members(Type type) => type.GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(Members(typeof(ILD.Data.DTOs.LoopTemplateEdit)), Members(typeof(LoopTemplateEdit)));
    }
}
