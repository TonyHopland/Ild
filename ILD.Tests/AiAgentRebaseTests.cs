using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations;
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

    private static AiAgent Under(AiProvider provider, string? model = null, string? servers = null, string? args = null, string? opencode = null)
        => new()
        {
            Id = Guid.NewGuid(), AiProvider = provider, Name = "a", Model = model,
            CustomMcpServersJson = servers, ExtraArgs = args, OpencodeConfigJson = opencode,
        };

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

    [Fact]
    public void An_agents_own_null_entry_stays_only_where_the_new_provider_has_that_entry()
    {
        var old = Provider(servers: """{"docs":{"command":"docs-mcp"},"db":{"command":"db-mcp"}}""");
        var agent = Under(old, servers: """{"db":null}""");

        var (without, withoutChanges) = Rebase(agent, Provider(servers: """{"docs":{"command":"docs-mcp"}}"""));
        var (with, withChanges) = Rebase(agent, old);

        Assert.Empty(withoutChanges);
        Assert.Null(without.CustomMcpServersJson);
        Assert.Empty(withChanges);
        SameJson("""{"db":null}""", with.CustomMcpServersJson);
    }

    [Theory]
    [InlineData("""{"web":{"type":"sse","url":"https://mcp.example.com"}}""", null)]
    [InlineData(null, """{"web":{"type":"sse","url":"https://mcp.example.com"}}""")]
    [InlineData("""{"web":{"type":"sse","url":"https://mcp.example.com"}}""", """{"web":{"command":"web-mcp"}}""")]
    [InlineData("""{"web":{"command":"web-mcp"}}""", """{"web":{"type":"sse","url":"https://mcp.example.com"}}""")]
    public void An_entry_launches_skip_never_stops_a_move(string? running, string? inherited)
    {
        var agent = Under(Provider(servers: running));
        var rules = DeclaredTraits.For("claude-code").ExtraCliArgs;

        var move = AiAgentMove.Plan(agent, Provider(servers: inherited), rules, []);

        Assert.Null(move.Problem);
        Assert.Empty(move.Changes);
        Assert.Equal(
            CustomMcpServers.Parse(Launch(agent).CustomMcpServersJson).Select(s => s.Command.Single()),
            CustomMcpServers.Parse(Launch(move.Moved).CustomMcpServersJson).Select(s => s.Command.Single()));
    }

    [Fact]
    public void OpenCode_config_is_carried_as_the_difference_from_the_new_providers()
    {
        var old = Provider("opencode", opencode: """{"theme":"dark","share":"disabled"}""");
        var agent = Under(old, opencode: """{"share":null}""");

        var (moved, changes) = Rebase(agent, Provider("opencode", opencode: """{"theme":"light","autoupdate":false}"""));

        Assert.Empty(changes);
        SameJson("""{"theme":"dark","autoupdate":null}""", moved.OpencodeConfigJson);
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
        Assert.Equal(Launch(agent).ExtraArgs, Launch(moved).ExtraArgs);
    }

    [Theory]
    [InlineData("""{"a":{"command":"x"},"a":{"command":"y"}}""", null)]
    [InlineData(null, "not json")]
    public void Settings_that_cannot_be_read_are_named_and_stop_the_move(string? running, string? inherited)
    {
        var agent = Under(Provider(servers: running));

        var move = AiAgentMove.Plan(agent, Provider(servers: inherited), DeclaredTraits.For("claude-code").ExtraCliArgs, []);

        Assert.Equal("customMcpServersJson", move.Problem!.Field);
        Assert.Contains("cannot be read", move.Problem.Message);
    }

    [Theory]
    [InlineData("""{"provider":{"work-llm":{"options":{"timeout":1}}}}""", true)]
    [InlineData("""{"agent":{"plan":{"model":"work-llm/small"}}}""", true)]
    [InlineData("""{"theme":"dark"}""", false)]
    [InlineData("""{"model":"work-llm/big","small_model":"work-llm/small"}""", false)]
    [InlineData("""{"theme":"work-llm"}""", false)]
    public void An_OpenCode_config_that_names_the_old_providers_id_is_told_it_changes(string config, bool told)
    {
        var old = Provider("opencode", opencode: config);
        old.Name = "Work LLM";
        var target = Provider("opencode", opencode: config);
        target.Name = "Other";

        var move = AiAgentMove.Plan(Under(old), target, DeclaredTraits.For("opencode").ExtraCliArgs, []);

        Assert.Equal(told, move.Changes.Any(c => c.StartsWith("OpenCode provider id: work-llm → other", StringComparison.Ordinal)));
    }
}
