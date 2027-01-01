using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.CliConfigure;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Tests;

/// <summary>What ILD sets itself wins over the settings JSON.</summary>
public class CliSettingsOwnershipTests
{
    [Theory]
    [InlineData("claude-code", """
        {"apiKeyHelper":"x","forceLoginOrgUUID":"x","allowedMcpServers":[{"serverName":"docs"}],"deniedMcpServers":[{"serverName":"ild"}],
         "permissions":{"deny":["mcp__ild","mcp__ild__get_workitem","mcp__ild__*"],"ask":["mcp__ild__run_checks"],"disableBypassPermissionsMode":"disable"},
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
        var given = CliSettingsJson.WithoutIldOwned(new AiProvider { Name = "p", Type = type }, CliSettingsJson.Parse(settings));

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(left ?? settings), given), given.ToJsonString());
    }

    [Theory]
    [InlineData("""{"mcp":{"timeout":{"startup":30000}}}""", """{"mcp":{"timeout":{"startup":30000}}}""")]
    [InlineData("""{"mcp":{"timeout":{"type":"local"}}}""", """{"mcp":{"servers":{"timeout":{"type":"local"}}}}""")]
    public void OpenCode_s_mcp_timeout_is_a_server_only_when_it_has_a_type(string typed, string stored)
        => Assert.Equal(stored, CliSettingsJson.Stored("opencode", typed));

    [Theory]
    [InlineData("""{"extraArgs":"--settings x.json"}""", null, null, "--settings")]
    [InlineData(null, """{"permissions":{"deny":["*"]}}""", null, "rule '*'")]
    [InlineData(null, """{"permissions":{"ask":["mcp__*"]}}""", null, "rule 'mcp__*'")]
    [InlineData(null, """{"permissions":{"deny":["mcp__*__get_*"]}}""", null, "rule 'mcp__*__get_*'")]
    [InlineData(null, "enc.v1.AAAA", null, "cannot be decrypted")]
    [InlineData("enc.v1.AAAA", null, null, "cannot be decrypted")]
    [InlineData(null, null, "enc.v1.AAAA", "API key")]
    public async Task Nothing_is_started_that_would_run_without_what_was_set(string? config, string? settings, string? apiKey, string says)
    {
        var provider = new AiProvider { Name = "cc", Type = "claude-code", Config = config, Settings = settings, ApiKey = apiKey };
        var agent = new AiAgent { Name = "a", AiProvider = provider, ExtraArgs = "--effort high" };
        var launched = AiAgentSettings.Merge(agent, ClaudeCodeAdapter.TypeTraits.ExtraCliArgs);

        var result = await new ClaudeCodeAdapter().ExecuteAsync(new AgentExecutionContext(
            Provider: launched, Prompt: "p",
            RunContext: new ILD.Data.DTOs.LoopRunContext(Guid.NewGuid(), "1", "t", "", "/tmp", "b", [], null),
            ExecutionCount: 1, Cancel: TestContext.Current.CancellationToken));

        Assert.False(result.Success);
        Assert.Contains(says, result.Error);
    }

    [Fact]
    public void Only_what_a_launch_needs_holds_it_or_a_move_up()
    {
        // Codex signs in through its CLI, so a key left from an earlier type does not matter.
        Assert.Null(LaunchRefusal.Of(new AiProvider { Name = "cx", Type = "codex", ApiKey = "enc.v1.AAAA" }));
        var refused = new AiProvider { Name = "cc", Type = "claude-code", ApiKey = "enc.v1.AAAA", Settings = """{"permissions":{"deny":["*"]}}""" };
        Assert.Null(CliSave.UnreadableForMove(refused, new AiAgent { Name = "a", AiProvider = refused }));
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
