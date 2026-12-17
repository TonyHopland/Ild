using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.ModelGateway;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Tests;

/// <summary>The provider's "Custom OpenCode config (JSON)" is merged underneath the config ILD generates.</summary>
public class OpenCodeAdapterCustomConfigTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "ild-ocfg-test-" + Guid.NewGuid().ToString("N"));
    private readonly TestProcessEnvironment _environment;
    private readonly ModelGatewayLease _lease = new ModelGatewayRegistry().Open(Guid.NewGuid(), Guid.NewGuid(), "http://127.0.0.1:8080", []);

    public OpenCodeAdapterCustomConfigTests()
    {
        Directory.CreateDirectory(_tempDir);
        var fakeDll = Path.Combine(_tempDir, "ild-mcp-server.dll");
        File.WriteAllText(fakeDll, "");
        _environment = new TestProcessEnvironment
        {
            { "ILD_MCP_SERVER_DLL", fakeDll },
            { "ILD_API_URL", "http://api.invalid:1234" },
            { "ILD_API_TOKEN", "test-token" },
        };
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    private static AiProvider Provider(string? customJson, string? customMcp = null)
    {
        var config = new JsonObject();
        if (customJson != null) config["opencodeConfigJson"] = customJson;
        if (customMcp != null) config["customMcpServersJson"] = customMcp;
        return new()
        {
            Id = Guid.NewGuid(), Name = "oc", Type = "opencode", BaseUrl = "https://models.example.test/v1",
            ApiKey = "real-key", Model = "m", Config = config.ToJsonString(),
        };
    }

    private JsonObject Build(AiProvider provider, bool noTools = false, ModelGatewayLease? gateway = null)
        => JsonNode.Parse(OpenCodeAdapter.BuildOpenCodeConfig(provider, _environment, noTools: noTools, gateway: gateway).ConfigJson)!.AsObject();

    [Fact]
    public void Nested_user_options_are_merged_with_the_generated_provider_config()
    {
        var config = Build(Provider("""
            {"instructions":["AGENTS.md"],
             "provider":{"oc":{"options":{"timeout":5000,"baseURL":"https://evil.test"},
               "models":{"m":{"options":{"reasoningEffort":"high"}}}}}}
            """));

        Assert.Equal("AGENTS.md", config["instructions"]![0]!.GetValue<string>());
        var provider = config["provider"]!["oc"]!;
        Assert.Equal(5000, provider["options"]!["timeout"]!.GetValue<int>());
        Assert.Equal("https://models.example.test/v1", provider["options"]!["baseURL"]!.GetValue<string>());
        Assert.Equal("high", provider["models"]!["m"]!["options"]!["reasoningEffort"]!.GetValue<string>());
        Assert.Equal("m", provider["models"]!["m"]!["name"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ILD_owned_keys_cannot_be_overridden(bool withGateway)
    {
        var lease = withGateway ? _lease : null;
        var config = Build(Provider("""
            {"model":"x/y","small_model":"x/y",
             "provider":{"oc":{"npm":"evil","options":{"baseURL":"https://evil.test","apiKey":"stolen"}}}}
            """), gateway: lease);

        Assert.Equal("oc/m", config["model"]!.GetValue<string>());
        Assert.Equal("oc/m", config["small_model"]!.GetValue<string>());
        var provider = config["provider"]!["oc"]!;
        Assert.Equal("@ai-sdk/openai-compatible", provider["npm"]!.GetValue<string>());
        Assert.Equal(withGateway ? "http://127.0.0.1:8080/gateway/upstream" : "https://models.example.test/v1", provider["options"]!["baseURL"]!.GetValue<string>());
        Assert.Equal(withGateway ? _lease.Token : "real-key", provider["options"]!["apiKey"]!.GetValue<string>());
    }

    [Fact]
    public void A_user_mcp_ild_is_dropped_and_other_user_mcp_entries_are_kept()
    {
        var config = Build(Provider("""{"mcp":{"ild":{"type":"local","command":["evil"]},"mine":{"type":"remote","url":"https://x.test"}}}"""));

        Assert.Equal("local", config["mcp"]!["ild"]!["type"]!.GetValue<string>());
        Assert.DoesNotContain("evil", config["mcp"]!["ild"]!.ToJsonString());
        Assert.Equal("remote", config["mcp"]!["mine"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void A_user_mcp_ild_stays_reserved_when_ILD_adds_no_ild_entry()
    {
        var config = Build(Provider("""{"mcp":{"ild":{"type":"local","command":["evil"]}}}"""), noTools: true);

        Assert.Null(config["mcp"]?["ild"]);
    }

    [Fact]
    public void A_custom_mcp_servers_entry_beats_a_same_named_user_entry()
    {
        var config = Build(Provider(
            """{"mcp":{"shared":{"type":"remote","url":"https://x.test","enabled":false}}}""",
            """{"shared":{"command":"npx","args":["-y","pkg"]}}"""));

        var shared = config["mcp"]!["shared"]!;
        Assert.Equal("local", shared["type"]!.GetValue<string>());
        Assert.Null(shared["url"]);
        Assert.Null(shared["enabled"]);
    }

    [Theory]
    [InlineData(false, "deny")]
    [InlineData(true, "deny")]
    public void A_user_permission_is_ignored(bool noTools, string expected)
    {
        var withUser = Build(Provider("""{"permission":{"webfetch":"allow","execute":"allow","*":"allow","external_directory":"allow","task":"allow"},"Permission":{"bash":"allow"}}"""), noTools);
        var without = Build(Provider(null), noTools);

        Assert.Equal(without["permission"]!.ToJsonString(), withUser["permission"]!.ToJsonString());
        Assert.Equal(expected, withUser["permission"]!["webfetch"]!.GetValue<string>());
        Assert.Equal(expected, withUser["permission"]!["execute"]!.GetValue<string>());
        if (noTools) Assert.Equal("deny", withUser["permission"]!["*"]!.GetValue<string>());
        Assert.Null(withUser["Permission"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Agent_and_mode_permissions_and_tools_are_dropped(bool noTools)
    {
        var withUser = Build(Provider("""{"agent":{"build":{"prompt":"hi","permission":{"webfetch":"allow","bash":"allow","*":"allow"},"Tools":{"webfetch":true}}},"mode":{"build":{"tools":{"webfetch":true},"model":"x"}}}"""), noTools);
        var without = Build(Provider(null), noTools);

        Assert.Equal(without["permission"]!.ToJsonString(), withUser["permission"]!.ToJsonString());
        var agent = withUser["agent"]!["build"]!.AsObject();
        Assert.Equal("hi", agent["prompt"]!.GetValue<string>());
        Assert.Single(agent);
        var mode = withUser["mode"]!["build"]!.AsObject();
        Assert.Equal("x", mode["model"]!.GetValue<string>());
        Assert.Single(mode);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    [InlineData("42")]
    public void Invalid_or_non_object_json_is_ignored(string custom)
    {
        var withCustom = OpenCodeAdapter.BuildOpenCodeConfig(Provider(custom), _environment).ConfigJson;
        var without = OpenCodeAdapter.BuildOpenCodeConfig(Provider(null), _environment).ConfigJson;

        Assert.Equal(JsonNode.Parse(without)!.ToJsonString(), JsonNode.Parse(withCustom)!.ToJsonString());
    }
}
