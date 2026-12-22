using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Data.Entities;

namespace ILD.Tests;

/// <summary>The own values an agent gets under another provider, so that it runs with what it did before.</summary>
public sealed class AiAgentRebaseTests
{
    private static AiProvider Provider(string type = "claude-code", string model = "", string? servers = null, string? args = null, string? opencode = null)
        => new()
        {
            Id = Guid.NewGuid(),
            Name = "p",
            Type = type,
            Model = model,
            Config = AiProviderConfig.WithField(
                AiProviderConfig.WithField(
                    AiProviderConfig.WithField(null, "customMcpServersJson", servers), "extraArgs", args),
                "opencodeConfigJson", opencode),
        };

    private static (AiAgent Moved, IReadOnlyList<string> Changes) Rebase(AiAgent agent, AiProvider target)
        => AiAgentSettings.Rebase(agent, target, DeclaredTraits.For(target.Type).ExtraCliArgs);

    private static AiAgent Under(AiProvider provider, string? model = null, string? servers = null, string? args = null)
        => new() { Id = Guid.NewGuid(), AiProvider = provider, Name = "a", Model = model, CustomMcpServersJson = servers, ExtraArgs = args };

    private static AiProviderConfig Launch(AiAgent agent)
        => AiProviderConfig.Parse(AiAgentSettings.Merge(agent, DeclaredTraits.For(agent.AiProvider!.Type).ExtraCliArgs).Config);

    private static void SameJson(string expected, string? actual)
        => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual!)), actual);

    [Fact]
    public void Differences_become_own_values_with_null_for_what_only_the_new_provider_has_and_nothing_changes()
    {
        var old = Provider(model: "opus", servers: """{"docs":{"command":"docs-mcp","env":{"A":"1"}},"db":{"command":"db-mcp"}}""", args: "--verbose --effort high");
        var target = Provider(model: "sonnet", servers: """{"docs":{"command":"docs-mcp","env":{"B":"2"}},"browser":{"command":"browser-mcp"}}""");
        var agent = Under(old);

        var (moved, changes) = Rebase(agent, target);

        Assert.Empty(changes);
        Assert.Equal("opus", moved.Model);
        SameJson("""{"docs":{"env":{"A":"1","B":null}},"db":{"command":"db-mcp"},"browser":null}""", moved.CustomMcpServersJson);
        Assert.Equal("--verbose --effort high", moved.ExtraArgs);
        SameJson(Launch(agent).CustomMcpServersJson!, Launch(moved).CustomMcpServersJson);
        Assert.Equal(Launch(agent).ExtraArgs, Launch(moved).ExtraArgs);
    }

    [Fact]
    public void Values_that_end_up_equal_to_the_new_providers_become_inherited()
    {
        const string servers = """{"docs":{"command":"docs-mcp"}}""";
        var agent = Under(Provider(), model: "opus", servers: servers, args: "--effort=high");

        var (moved, changes) = Rebase(agent, Provider(model: "opus", servers: servers, args: "--effort high"));

        Assert.Empty(changes);
        Assert.Null(moved.Model);
        Assert.Null(moved.CustomMcpServersJson);
        Assert.Null(moved.OpencodeConfigJson);
        Assert.Null(moved.ExtraArgs);
    }

    [Fact]
    public void A_flag_only_the_new_provider_has_is_listed_as_added()
    {
        var (moved, changes) = Rebase(Under(Provider()), Provider(args: "--verbose"));

        Assert.Equal(["CLI argument added: --verbose"], changes);
        Assert.Null(moved.ExtraArgs);
    }

    [Fact]
    public void The_cli_default_model_cannot_be_kept_over_a_provider_that_names_one()
    {
        var (moved, changes) = Rebase(Under(Provider()), Provider(model: "opus"));

        Assert.Null(moved.Model);
        Assert.Equal(["Model: the CLI's default → opus"], changes);
    }

    [Fact]
    public void Codex_config_overrides_count_per_key_and_short_and_long_forms_are_one_flag()
    {
        var old = Provider("codex", args: "-c model_reasoning_effort=high -c hide_agent_reasoning=true --profile work");
        var target = Provider("codex", args: "--config=hide_agent_reasoning=true -p work -c model_reasoning_effort=low");

        var (moved, changes) = Rebase(Under(old), target);

        Assert.Empty(changes);
        Assert.Equal("-c model_reasoning_effort=high", moved.ExtraArgs);
    }
}
