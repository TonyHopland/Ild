using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Tests;

/// <summary>The fields providers and agents had before become the JSON of the CLI's own settings, and each runs as before.</summary>
public sealed class LegacySettingsConversionTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static void SameJson(string expected, string? actual)
        => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual!)), actual);

    private const string Servers = """{"docs":{"command":["npx","docs"],"env":{"A":"1"}},"web":{"url":"https://mcp.example.com","headers":{"H":"$x"}},"ild":{"command":"x"}}""";

    private static AiProvider Provider(string type, string model = "m", string? servers = Servers, string? opencode = null) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Work",
        Type = type,
        BaseUrl = string.Empty,
        LegacyModel = model,
        Config = new JsonObject { ["binaryPath"] = "/opt/cli", ["customMcpServersJson"] = servers, ["opencodeConfigJson"] = opencode }.ToJsonString(),
    };

    [Theory]
    [InlineData("claude-code", """{"model":"m","mcpServers":{"docs":{"command":"npx","args":["docs"],"env":{"A":"1"}},"web":{"type":"http","url":"https://mcp.example.com","headers":{"H":"$x"}}}} """)]
    [InlineData("codex", """{"model":"m","mcp_servers":{"docs":{"command":"npx","args":["docs"],"env":{"A":"1"}},"web":{"url":"https://mcp.example.com","http_headers":{"H":"$x"}}}} """)]
    [InlineData("copilot", """{"model":"m","mcpServers":{"docs":{"command":"npx","args":["docs"],"env":{"A":"1"}},"web":{"type":"http","url":"https://mcp.example.com","headers":{"H":"$x"}}}} """)]
    [InlineData("opencode", """{"model":"work/m","theme":"dark","mcp":{"servers":{"docs":{"type":"local","command":["npx","docs"],"environment":{"A":"1"}},"web":{"type":"remote","url":"https://mcp.example.com","headers":{"H":"$x"}}}}} """)]
    [InlineData("pi", """{"defaultModel":"m","mcpServers":{"docs":{"command":"npx","args":["docs"],"env":{"A":"1"},"exposure":"direct"},"web":{"url":"https://mcp.example.com","headers":{"H":"$$x"},"exposure":"direct"}}} """)]
    [InlineData("agy", """{"model":"m","mcpServers":{"docs":{"command":"npx","args":["docs"],"env":{"A":"1"}},"web":{"serverUrl":"https://mcp.example.com","headers":{"H":"$x"}}}} """)]
    public void A_provider_and_its_agent_run_with_the_settings_they_had(string type, string expected)
    {
        var provider = Provider(type, opencode: type == "opencode" ? """{"theme":"dark","permission":"ask"}""" : null);
        var agent = new AiAgent
        {
            Id = Guid.NewGuid(), AiProvider = provider, Name = "a", LegacyModel = "n",
            LegacyMcpServersJson = """{"web":null}""",
        };
        var inheriting = new AiAgent { Id = Guid.NewGuid(), AiProvider = provider, Name = "b" };

        LegacySettingsConversion.Convert(provider, [agent, inheriting]);

        SameJson(expected, provider.Settings);
        SameJson("""{"binaryPath":"/opt/cli"}""", provider.Config);
        Assert.Equal((string.Empty, null, null), (provider.LegacyModel, provider.Unconverted, inheriting.Settings));
        var effective = AiAgentSettings.MergedSettings(provider, agent);
        Assert.Equal("n", CliSettingsJson.Model(provider, effective));
        Assert.Equal(["docs"], CliSettingsJson.Servers(type, effective).Select(s => s.Key));
        // The agent holds only what differs.
        Assert.Equal(2, CliSettingsJson.Parse(agent.Settings).Count);
        Assert.Equal((null, null, null), (agent.LegacyModel, agent.LegacyMcpServersJson, agent.Unconverted));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"web":{"type":"sse","url":"https://mcp.example.com/sse"}}""")]
    public void A_value_that_cannot_be_converted_is_kept_and_shown(string servers)
    {
        var provider = Provider("claude-code", servers: servers);

        LegacySettingsConversion.Convert(provider, []);

        Assert.Equal($"Custom MCP servers: {servers}", provider.Unconverted);
        SameJson("""{"model":"m"}""", provider.Settings);
    }

    [Fact]
    public async Task Stored_rows_are_converted_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = Provider("claude-code");
        _db.Context.AiProviders.Add(provider);
        _db.Context.AiAgents.Add(new AiAgent { Id = Guid.NewGuid(), AiProviderId = provider.Id, Name = "a", LegacyModel = "n" });
        await _db.Context.SaveChangesAsync(ct);

        Assert.Equal(2, await LegacySettingsConversion.ConvertAsync(_db.Context, NullLogger.Instance, ct));
        Assert.Equal(0, await LegacySettingsConversion.ConvertAsync(_db.Context, NullLogger.Instance, ct));

        await using var db = _db.Fresh();
        SameJson("""{"model":"n"}""", (await db.AiAgents.SingleAsync(ct)).Settings);
    }

    [Fact]
    public void An_agent_that_names_part_of_a_server_is_converted_without_a_problem()
    {
        var provider = Provider("claude-code");
        var agent = new AiAgent { Id = Guid.NewGuid(), AiProvider = provider, Name = "a", LegacyMcpServersJson = """{"docs":{"env":{"A":"2"}}}""" };

        LegacySettingsConversion.Convert(provider, [agent]);

        Assert.Null(agent.Unconverted);
        SameJson("""{"mcpServers":{"docs":{"env":{"A":"2"}}}}""", agent.Settings);
    }

    [Fact]
    public void A_config_is_read_as_a_launch_read_it_and_what_was_never_read_is_kept()
    {
        var provider = Provider("claude-code");
        provider.Config = """{"binaryPath":"/a","binaryPath":"/opt/cli","customMcpServersJson":{"docs":{"command":"x"}}}""";

        LegacySettingsConversion.Convert(provider, []);

        Assert.Equal("""Custom MCP servers: {"docs":{"command":"x"}}""", provider.Unconverted);
        SameJson("""{"binaryPath":"/opt/cli"}""", provider.Config);
        SameJson("""{"model":"m"}""", provider.Settings);
    }

    [Fact]
    public async Task A_value_that_cannot_be_decrypted_is_kept_and_shown()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = Provider("claude-code");
        // Not an envelope any key opens.
        provider.Config = "enc.v1.AAAA";
        _db.Context.AiProviders.Add(provider);
        await _db.Context.SaveChangesAsync(ct);
        _db.Context.ChangeTracker.Clear();

        Assert.Equal(0, await LegacySettingsConversion.ConvertAsync(_db.Context, NullLogger.Instance, ct));

        await using var db = _db.Fresh();
        var stored = await db.AiProviders.SingleAsync(ct);
        Assert.Equal(("enc.v1.AAAA", "m"), (stored.Config, stored.LegacyModel));
        Assert.Contains("cannot be decrypted", LegacySettingsConversion.Problem(stored));
    }

    [Fact]
    public void Every_provider_and_agent_held_back_says_so_and_shows_what_it_had()
    {
        var provider = Provider("claude-code", servers: """{"docs":{"command":"npx"}}""");
        var readable = new AiAgent { Id = Guid.NewGuid(), AiProvider = provider, Name = "a", LegacyModel = "n" };
        var unreadable = new AiAgent { Id = Guid.NewGuid(), AiProvider = provider, Name = "b", LegacyModel = "o", LegacyMcpServersJson = "enc.v1.AAAA" };

        Assert.Equal(0, LegacySettingsConversion.Convert(provider, [readable, unreadable]));

        Assert.Contains("Model: m\nCustom MCP servers: {\"docs\"", LegacySettingsConversion.Problem(provider));
        Assert.Contains("Model: n", LegacySettingsConversion.Problem(readable));
        Assert.Contains("Model: o", LegacySettingsConversion.Problem(unreadable));
        Assert.Equal(("m", "n"), (provider.LegacyModel, readable.LegacyModel));
        // None of them is started without what it had, one added since with nothing of its own included.
        foreach (var agent in new[] { readable, unreadable, new AiAgent { Name = "c", AiProvider = provider } })
            Assert.Contains("not converted", AiAgentSettings.Merge(agent, ClaudeCodeAdapter.TypeTraits.ExtraCliArgs).LaunchRefused);
    }

    [Fact]
    public void What_a_launch_is_refused_for_is_shown_after_the_config_is_replaced()
    {
        var provider = Provider("claude-code");
        provider.Config = "enc.v1.AAAA";
        LegacySettingsConversion.Convert(provider, []);

        // As saving only the extra CLI arguments does.
        provider.Config = AiProviderConfig.WithField(provider.Config, "extraArgs", "--effort low");

        Assert.NotNull(LaunchRefusal.Of(provider));
        Assert.Contains("Model: m", LegacySettingsConversion.Problem(provider));
    }

    [Fact]
    public void Dismissing_a_config_that_cannot_be_decrypted_discards_it()
    {
        var provider = Provider("claude-code");
        provider.Config = "enc.v1.AAAA";
        Assert.Contains("Model: m", LegacySettingsConversion.Problem(provider));

        LegacySettingsConversion.Answered(provider);

        Assert.Null(LegacySettingsConversion.Problem(provider));
    }
}
