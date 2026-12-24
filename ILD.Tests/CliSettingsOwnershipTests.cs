using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Data.Entities;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Tests;

/// <summary>What ILD sets itself wins over the settings JSON.</summary>
public class CliSettingsOwnershipTests
{
    [Theory]
    [InlineData("claude-code", """
        {"apiKeyHelper":"x","forceLoginOrgUUID":"x","allowedMcpServers":[{"serverName":"docs"}],"deniedMcpServers":[{"serverName":"ild"}],
         "permissions":{"deny":["mcp__ild","mcp__ild__get_workitem","mcp__*","mcp__i*","*"],"ask":["mcp__ild__run_checks"],"disableBypassPermissionsMode":"disable"},
         "env":{"CLAUDE_CODE_USE_ANTHROPIC_AWS":"1","ANTHROPIC_AWS_BASE_URL":"x","CLAUDE_CODE_USE_MANTLE":"1","ANTHROPIC_BEDROCK_MANTLE_BASE_URL":"x",
                "ANTHROPIC_UNIX_SOCKET":"x","CLAUDE_CODE_OAUTH_REFRESH_TOKEN":"x","CLAUDE_CODE_SKIP_BEDROCK_AUTH":"1","https_proxy":"x"}}
        """, """{"deniedMcpServers":[],"permissions":{"deny":[],"ask":[]},"env":{}}""")]
    [InlineData("claude-code", """
        {"permissions":{"deny":["Bash(rm:*)","mcp__docs"]},"env":{"ANTHROPIC_MODEL":"x","CLAUDE_CODE_USE_POWERSHELL_TOOL":"1","MAX_THINKING_TOKENS":"1"}}
        """, null)]
    [InlineData("codex", """
        {"openai_base_url":"x","forced_chatgpt_workspace_id":"x","profile":"p",
         "profiles":{"p":{"model_provider":"x","chatgpt_base_url":"x","model_providers":{"ild":{}},"model":"m"}},
         "mcp_servers":{"ild":{"command":"x"}}}
        """, """{"profile":"p","profiles":{"p":{"model_providers":{},"model":"m"}}}""")]
    public void A_launch_is_not_given_what_would_take_it_away_from_ILD(string type, string settings, string? left)
    {
        var given = CliSettingsJson.WithoutIldOwned(type, CliSettingsJson.Parse(settings));

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(left ?? settings), given), given.ToJsonString());
    }

    [Fact]
    public void Claude_is_not_started_without_settings_that_could_not_be_written()
    {
        var file = Path.GetTempFileName();
        try
        {
            var environment = new TestProcessEnvironment { { "ILD_AGENT_READ_ROOT", file } };
            var provider = new AiProvider { Name = "cc", Type = "claude-code", Settings = """{"permissions":{"deny":["Bash"]}}""" };

            Assert.Throws<AgentTurnFailedException>(() => ClaudeCodeAdapter.TryWriteSettings(
                provider, new ILD.Data.DTOs.LoopRunContext(Guid.NewGuid(), "1", "t", "", "/tmp", "b", [], null), NullLogger.Instance, environment));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
