using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Data.Entities;

namespace ILD.Tests;

/// <summary>The own values an agent gets under another provider, so that it runs with what it did before.</summary>
public sealed class AiAgentRebaseTests
{
    private static AiProvider Provider(string type = "claude-code", string? settings = null, string? args = null)
        => new()
        {
            Id = Guid.NewGuid(),
            Name = "p",
            Type = type,
            Settings = settings,
            Config = AiProviderConfig.WithField(null, "extraArgs", args),
        };

    private static (AiAgent Moved, IReadOnlyList<string> Changes) Rebase(AiAgent agent, AiProvider target)
        => AiAgentSettings.Rebase(agent, target, DeclaredTraits.For(target.Type).ExtraCliArgs);

    private static AiAgent Under(AiProvider provider, string? settings = null, string? args = null)
        => new() { Id = Guid.NewGuid(), AiProvider = provider, Name = "a", Settings = settings, ExtraArgs = args };

    private static AiProvider Launch(AiAgent agent)
        => AiAgentSettings.Merge(agent, DeclaredTraits.For(agent.AiProvider!.Type).ExtraCliArgs);

    private static string? Args(AiAgent agent) => AiProviderConfig.Parse(Launch(agent).Config).ExtraArgs;

    private static void SameJson(string expected, string? actual)
        => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual!)), actual);

    [Fact]
    public void Differences_become_own_values_with_null_for_what_only_the_new_provider_has_and_nothing_changes()
    {
        var old = Provider(settings: """{"model":"opus","mcpServers":{"docs":{"command":"docs-mcp","env":{"A":"1"}},"db":{"command":"db-mcp"}}}""", args: "--verbose --effort high");
        var target = Provider(settings: """{"model":"sonnet","mcpServers":{"docs":{"command":"docs-mcp","env":{"B":"2"}},"browser":{"command":"browser-mcp"}}}""");
        var agent = Under(old);

        var (moved, changes) = Rebase(agent, target);

        Assert.Empty(changes);
        SameJson("""{"model":"opus","mcpServers":{"docs":{"env":{"A":"1","B":null}},"db":{"command":"db-mcp"},"browser":null}}""", moved.Settings);
        Assert.Equal("--verbose --effort high", moved.ExtraArgs);
        SameJson(Launch(agent).Settings!, Launch(moved).Settings);
        Assert.Equal(Args(agent), Args(moved));
    }

    [Fact]
    public void Values_that_end_up_equal_to_the_new_providers_become_inherited()
    {
        const string settings = """{"model":"opus"}""";
        var agent = Under(Provider(), settings, "--effort=high");

        var (moved, changes) = Rebase(agent, Provider(settings: settings, args: "--effort high"));

        Assert.Empty(changes);
        Assert.Null(moved.Settings);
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
    public void The_clis_default_model_is_kept_over_a_provider_that_names_one()
    {
        var (moved, changes) = Rebase(Under(Provider()), Provider(settings: """{"model":"opus"}"""));

        Assert.Empty(changes);
        Assert.Equal(string.Empty, Launch(moved).Model);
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

    [Fact]
    public void An_agents_own_null_entry_stays_only_where_the_new_provider_has_that_entry()
    {
        var old = Provider(settings: """{"mcpServers":{"docs":{"command":"docs-mcp"},"db":{"command":"db-mcp"}}}""");
        var agent = Under(old, """{"mcpServers":{"db":null}}""");

        var (without, withoutChanges) = Rebase(agent, Provider(settings: """{"mcpServers":{"docs":{"command":"docs-mcp"}}}"""));
        var (with, withChanges) = Rebase(agent, old);

        Assert.Empty(withoutChanges);
        Assert.Null(without.Settings);
        Assert.Empty(withChanges);
        SameJson("""{"mcpServers":{"db":null}}""", with.Settings);
    }

    [Theory]
    [InlineData("claude-code", "--no-chrome", "--chrome", "--chrome")]
    [InlineData("claude-code", "--chrome --no-chrome", null, "--no-chrome --chrome")]
    [InlineData("codex", "--disable web", "--enable web", "--enable web")]
    public void Flags_that_cancel_each_other_keep_the_order_they_were_launched_in(string type, string defaults, string? own, string target)
    {
        var agent = Under(Provider(type, args: defaults), args: own);

        var (moved, changes) = Rebase(agent, Provider(type, args: target));

        Assert.Empty(changes);
        Assert.Equal(Args(agent), Args(moved));
    }

    [Fact]
    public void A_setting_that_could_not_be_converted_stops_the_move()
    {
        var target = Provider();
        target.Unconverted = "Custom MCP servers: not json";

        var move = AiAgentMove.Plan(Under(Provider()), target, DeclaredTraits.For("claude-code").ExtraCliArgs, []);

        Assert.Equal("settings", move.Problem!.Field);
        Assert.Contains("could not be converted", move.Problem.Message);
    }

    [Fact]
    public void What_names_OpenCodes_provider_id_follows_the_new_providers()
    {
        const string settings = """{"model":"work-llm/big","agent":{"plan":{"model":"work-llm/small"}},"theme":"work-llm"}""";
        var old = Provider("opencode", settings);
        old.Name = "Work LLM";
        var target = Provider("opencode");
        target.Name = "Other";

        var (moved, changes) = Rebase(Under(old), target);

        Assert.Empty(changes);
        SameJson("""{"model":"other/big","agent":{"plan":{"model":"other/small"}},"theme":"work-llm"}""", moved.Settings);
    }
}
