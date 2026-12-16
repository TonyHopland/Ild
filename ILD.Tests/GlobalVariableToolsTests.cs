using System.Text.Json;
using ILD.Tests.Fakes;

namespace ILD.Tests;

/// <summary>
/// The MCP half of changing a Global Variable, addressed by tool name and
/// parameter names — the schema the agent actually sees. Agents read the
/// variables and set a whole new value, which the API writes or turns into a
/// request; no tool decides a request or deletes a variable.
/// </summary>
public class GlobalVariableToolsTests
{
    [Fact]
    public async Task get_global_variables_reads_them_from_the_agent_surface()
    {
        var (result, request, _) = await McpToolInvoker.InvokeAsync("get_global_variables", new Dictionary<string, object?>(),
            """[{"name":"review_rules","value":"Keep it short.","updatedAt":"2026-10-01T10:00:00Z"}]""");

        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal($"{McpToolInvoker.BaseAddress}api/v1/agent/global-variables", request.RequestUri!.ToString());
        Assert.Contains("Keep it short.", result);
    }

    [Fact]
    public async Task set_global_variable_puts_the_whole_value_and_the_rationale_to_the_named_variable()
    {
        var (result, request, body) = await McpToolInvoker.InvokeAsync("set_global_variable", new Dictionary<string, object?>
        {
            ["name"] = "review_rules",
            ["value"] = "Keep it short.\nName the file.",
            ["rationale"] = "Reviews keep missing the file.",
        }, """{"id":"gp-1","state":"pending","note":"request created: nothing changed yet, a person approves or rejects it."}""");

        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal($"{McpToolInvoker.BaseAddress}api/v1/agent/global-variables/review_rules", request.RequestUri!.ToString());
        var json = JsonDocument.Parse(body!).RootElement;
        Assert.Equal("Keep it short.\nName the file.", json.GetProperty("value").GetString());
        Assert.Equal("Reviews keep missing the file.", json.GetProperty("rationale").GetString());
        Assert.Contains("gp-1", result);
        Assert.Contains("request created", result);
    }

    [Fact]
    public void The_variable_tools_are_one_to_read_and_one_to_set_and_none_decides_or_deletes()
    {
        Assert.Equal(
            new[] { "get_global_variables", "set_global_variable" },
            McpToolInvoker.Names()
                .Where(n => n.Contains("global_variable", StringComparison.Ordinal))
                .OrderBy(n => n, StringComparer.Ordinal));
    }
}
