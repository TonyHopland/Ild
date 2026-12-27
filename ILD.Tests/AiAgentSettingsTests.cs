using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Tests;

/// <summary>An agent's own value changes only what it names; the rest stays as on the provider.</summary>
public class AiAgentSettingsTests
{
    private static readonly ExtraCliArgsRules Claude = DeclaredTraits.For("claude-code").ExtraCliArgs;
    private static readonly ExtraCliArgsRules Codex = DeclaredTraits.For("codex").ExtraCliArgs;

    private static AiAgent Agent(string? settings = null, string? config = null, Action<AiAgent>? own = null)
    {
        var agent = new AiProvider
        {
            Id = Guid.NewGuid(),
            Name = "Claude",
            Type = "claude-code",
            BaseUrl = "https://llm.example.com",
            ApiKey = "sk",
            Parallelism = 3,
            Config = config,
            Settings = settings,
        }.Agent();
        agent.Id = Guid.NewGuid();
        agent.Name = "Opus";
        own?.Invoke(agent);
        return agent;
    }

    private static string Config(string key, string value) => new JsonObject { [key] = value, ["apiKey"] = "kept" }.ToJsonString();

    private static void AssertJson(string expected, string? actual)
        => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual!)), $"expected {expected}, got {actual}");

    [Fact]
    public void An_agent_without_values_of_its_own_runs_with_the_providers_as_they_are()
    {
        const string config = """{ "extraArgs": "--effort  high", "apiKey": "kept" }""";
        var agent = Agent("""{"model":"base","hooks":{}}""", config, a => { a.Settings = " "; a.ExtraArgs = ""; });

        var merged = AiAgentSettings.Merge(agent, Claude);

        Assert.NotSame(agent.AiProvider, merged);
        Assert.Same(config, merged.Config);
        AssertJson("""{"model":"base","hooks":{}}""", merged.Settings);
        Assert.Equal((agent.AiProviderId, "Claude", "claude-code", "https://llm.example.com", "sk", "base", 3),
            (merged.Id, merged.Name, merged.Type, merged.BaseUrl, merged.ApiKey, merged.Model, merged.Parallelism));
    }

    public static TheoryData<string, string, string> MergePatches => new()
    {
        // Add a server, keeping the others.
        { """{"a":{"command":"a"}}""", """{"b":{"command":"b"}}""", """{"a":{"command":"a"},"b":{"command":"b"}}""" },
        // Change one server's env.
        { """{"a":{"command":"a","env":{"X":"1","Y":"2"}}}""", """{"a":{"env":{"X":"9","Z":"3"}}}""", """{"a":{"command":"a","env":{"X":"9","Y":"2","Z":"3"}}}""" },
        // null removes a server, or one of its keys.
        { """{"a":{"command":"a"},"b":{"command":"b","env":{"X":"1"}}}""", """{"a":null,"b":{"env":null}}""", """{"b":{"command":"b"}}""" },
        // Arrays are replaced, not merged.
        { """{"a":{"command":["npx","a","--x"]}}""", """{"a":{"command":["b"]}}""", """{"a":{"command":["b"]}}""" },
        // An object replaces a scalar, a scalar replaces an object, and a null inside a new object is dropped.
        { """{"a":1,"b":{"c":2}}""", """{"a":{"d":3,"e":null},"b":false}""", """{"a":{"d":3},"b":false}""" },
        // Removing what the provider does not have changes nothing.
        { """{"a":1}""", """{"z":null}""", """{"a":1}""" },
    };

    [Theory]
    [MemberData(nameof(MergePatches))]
    public void Settings_merge_as_a_json_merge_patch_and_the_difference_gives_them_back(string provider, string own, string expected)
    {
        var merged = AiAgentSettings.Merge(Agent(provider, own: a => a.Settings = own), Claude);

        AssertJson(expected, merged.Settings);
        // What an agent saves is only what differs from its provider.
        AssertJson(expected, AiAgentSettings.Merge(Agent(provider, own: a => a.Settings = AiAgentSettings.Diff(provider, expected)), Claude).Settings);
    }

    [Fact]
    public void An_agent_saves_only_its_difference()
    {
        AssertJson("""{"model":"opus","a":null}""", AiAgentSettings.Diff("""{"model":"base","a":1,"b":[1]}""", """{"model":"opus","b":[1]}"""));
        Assert.Null(AiAgentSettings.Diff("""{"model":"base"}""", """{"model":"base"}"""));
    }

    [Theory]
    // The agent's flags come after the provider's other arguments.
    [InlineData("--effort high --verbose", "--debug", "--effort high --verbose --debug")]
    // A flag the agent sets replaces the provider's, with every value after it.
    [InlineData("--add-dir /a /b --verbose", "--add-dir /c", "--verbose --add-dir /c")]
    // Every use of a repeated flag goes, and every use of the agent's stays.
    [InlineData("--add-dir /a --verbose --add-dir /b", "--add-dir /c --add-dir /d", "--verbose --add-dir /c --add-dir /d")]
    // Both forms of a flag are the same flag.
    [InlineData("--effort=high --verbose", "--effort low", "--verbose --effort low")]
    [InlineData("--effort high --verbose", "--effort=low", "--verbose --effort=low")]
    // Values that only look like flags stay with their flag.
    [InlineData("--temp -1 --say \"- be brief\"", "--temp 2", "--say \"- be brief\" --temp 2")]
    // A leading value without a flag is the provider's and stays.
    [InlineData("first --effort high", "--effort low", "first --effort low")]
    // Without Codex's rules -c is a flag like any other.
    [InlineData("-c a=1", "-c b=2", "-c b=2")]
    public void Extra_cli_arguments_merge_per_flag(string provider, string own, string expected)
        => Assert.Equal(expected, ExtraCliArgs.Merge(Claude, provider, own));

    [Theory]
    [InlineData("-c a=1 -c b=2", "-c a=3", "-c b=2 -c a=3")]
    [InlineData("--config a=1 --search", "-c b=2", "--config a=1 --search -c b=2")]
    [InlineData("-c a=1 -c a=2 -cb=1", "--config=a=3", "-cb=1 --config=a=3")]
    [InlineData("--config=a.x=1 -c=a.y=2", "-ca.x=3", "-c=a.y=2 -ca.x=3")]
    // A short flag's attached value is the same flag as a separate one.
    [InlineData("-sread-only --search", "-s workspace-write", "--search -s workspace-write")]
    public void Codex_config_overrides_count_per_key(string provider, string own, string expected)
        => Assert.Equal(expected, ExtraCliArgs.Merge(Codex, provider, own));

    [Theory]
    [InlineData("codex", "-p fast --search", "--profile deep", "--search --profile deep")]
    [InlineData("codex", "--profile=fast --search", "-p deep", "--search -p deep")]
    [InlineData("codex", "-pfast --search", "--profile deep", "--search --profile deep")]
    [InlineData("claude-code", "-n a --debug", "--name b", "--debug --name b")]
    [InlineData("claude-code", "--allowedTools Read --debug", "--allowed-tools Edit", "--debug --allowed-tools Edit")]
    [InlineData("claude-code", "--disallowed-tools=Read", "--disallowedTools Edit", "--disallowedTools Edit")]
    [InlineData("claude-code", "--background", "--bg", "--bg")]
    [InlineData("copilot", "-s --yolo", "--silent", "--yolo --silent")]
    [InlineData("opencode", "-f a.txt", "--file b.txt", "--file b.txt")]
    [InlineData("pi", "-nc --verbose", "--no-context-files", "--verbose --no-context-files")]
    [InlineData("agy", "--prompt-interactive a", "-i b", "-i b")]
    public void The_spellings_of_one_flag_merge_as_one_flag(string type, string provider, string own, string expected)
        => Assert.Equal(expected, ExtraCliArgs.Merge(DeclaredTraits.For(type).ExtraCliArgs, provider, own));

    [Fact]
    public void Merged_arguments_reach_the_launch_as_the_tokens_they_were()
    {
        var agent = Agent(config: Config("extraArgs", "--say 'two words' --effort high"), own: a => a.ExtraArgs = "--effort low");

        var merged = AiAgentSettings.Merge(agent, Claude);

        Assert.Equal(["--say", "two words", "--effort", "low"], ExtraCliArgs.Tokenize(AiProviderConfig.Parse(merged.Config).ExtraArgs).Tokens);
    }

    public static TheoryData<string?, string?, string?, string?, string> Problems => new()
    {
        { null, null, "not json", null, "must be a JSON object" },
        { null, null, """{"a":1,"a":2}""", null, "must be a JSON object" },
        { "[]", null, "{}", null, "provider's settings are not a JSON object" },
        // The agent only changes a server's env, and the provider has no such server.
        { null, null, """{"mcpServers":{"a":{"env":{"X":"1"}}}}""", null, "'a' would have no command and no address" },
        { """{"mcpServers":{"a":{"command":"a"}}}""", null, """{"mcpServers":{"a":{"command":null}}}""", null, "'a' would have no command and no address" },
        { null, null, null, "--model opus", "--model is not allowed" },
        { null, Config("extraArgs", "--say 'open"), null, "--debug", "of the provider" },
        // The agent's value is fine by itself; what it is merged into is not.
        { null, Config("extraArgs", "--model x"), null, "--debug", "--model is not allowed" },
    };

    [Theory]
    [MemberData(nameof(Problems))]
    public void A_bad_own_or_merged_value_is_named(string? defaults, string? config, string? settings, string? extraArgs, string expected)
    {
        var agent = Agent(defaults, config, a => { a.Settings = settings; a.ExtraArgs = extraArgs; });

        Assert.Contains(expected, AiAgentSettings.Problem(agent.AiProvider!, agent, Claude)!.Message);
    }

    [Fact]
    public void A_server_the_agent_leaves_alone_is_not_the_agents_problem()
    {
        var agent = Agent("""{"mcpServers":{"broken":{},"web":{"command":"w"}}}""",
            own: a => a.Settings = """{"mcpServers":{"b":{"command":"b"},"web":null}}""");

        Assert.Null(AiAgentSettings.Problem(agent.AiProvider!, agent, Claude));
    }
}
