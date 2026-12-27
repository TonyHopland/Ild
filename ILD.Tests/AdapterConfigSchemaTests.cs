using ILD.Core.Services.Implementations.Adapters;
using ILD.Data.DTOs;

namespace ILD.Tests;

public class AdapterConfigSchemaTests
{
    [Fact]
    public void OpenCodeAdapter_schema_excludes_provider_level_fields()
    {
        var adapter = new OpenCodeAdapter();

        var names = adapter.ConfigSchema.Select(f => f.Name).ToList();
        Assert.DoesNotContain("binaryPath", names);
    }

    [Theory]
    [InlineData("claude-code")]
    [InlineData("copilot")]
    [InlineData("codex")]
    [InlineData("agy")]
    [InlineData("opencode")]
    [InlineData("pi")]
    public void Every_agent_adapter_offers_extra_cli_arguments(string type)
    {
        CliAgentAdapterBase adapter = type switch
        {
            "claude-code" => new ClaudeCodeAdapter(),
            "copilot" => new CopilotAdapter(),
            "codex" => new CodexAdapter(),
            "agy" => new AgyAdapter(),
            "opencode" => new OpenCodeAdapter(),
            _ => new PiAdapter(),
        };

        var field = Assert.Single(adapter.ConfigSchema);
        Assert.Equal("extraArgs", field.Name);
        Assert.Equal(ConfigFieldType.Textarea, field.Type);
        Assert.Equal("Extra CLI arguments", field.Label);
        Assert.False(field.Required);
        Assert.Null(field.DefaultValue);
        Assert.False(string.IsNullOrWhiteSpace(field.Description));
    }

    [Fact]
    public void PiAdapter_schema_excludes_provider_level_fields()
    {
        var adapter = new PiAdapter();

        var names = adapter.ConfigSchema.Select(f => f.Name).ToList();
        Assert.DoesNotContain("binaryPath", names);
        Assert.DoesNotContain("provider", names);
        Assert.DoesNotContain("model", names);
        Assert.DoesNotContain("apiKey", names);
    }
}
