using ILD.Core.Services.RunHosts.Local;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts.Tools;
using ILD.McpServer.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>
/// Keeps the <c>get_preview_config_schema</c> MCP tool honest: the starter it
/// ships to enrolling agents must actually parse and validate against the real
/// <see cref="PreviewConfigLoader"/> that consumes ild.config.json. If the
/// config model or <c>PreviewConfigLoader.ValidateProfile</c> rules change without the tool's schema
/// keeping up, these tests fail instead of agents silently producing a config
/// that installs or previews nothing.
/// </summary>
public class WorktreePreviewServiceConfigSchemaTests : IDisposable
{
    private readonly string _worktree;

    public WorktreePreviewServiceConfigSchemaTests()
    {
        _worktree = Path.Combine(Path.GetTempPath(), "ild-schema-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_worktree);
    }

    public void Dispose()
    {
        try { Directory.Delete(_worktree, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    private WorktreePreviewService BuildService()
    {
        var factory = new Mock<IHttpClientFactory>();
        var configuration = new ConfigurationBuilder().Build();
        return new WorktreePreviewService(factory.Object, configuration, PreviewProxyBase.Disabled,
            NullLogger<WorktreePreviewService>.Instance, new PreviewDataClaims(), LocalRunHost.Shared);
    }

    private static JsonElement ToolDocument()
        => JsonDocument.Parse(new ConfigTools().GetPreviewConfigSchema()).RootElement;

    private void WriteStarterConfig()
    {
        var starter = ToolDocument().GetProperty("starter");
        File.WriteAllText(
            Path.Combine(_worktree, "ild.config.json"),
            JsonSerializer.Serialize(starter));
    }

    [Fact]
    public void Schema_document_is_valid_json_and_advertises_the_expected_tokens()
    {
        var doc = ToolDocument();

        Assert.Equal("ild.config.json", doc.GetProperty("configFileName").GetString());

        var tokens = doc.GetProperty("templateTokens");
        // Every token the resolver in PreviewTemplates.Resolve supports
        // must be documented, or agents will avoid tokens that actually work.
        foreach (var token in new[] { "${WORKTREE}", "${STATE_DIR}", "${HOST}", "${PUBLIC_HOST}", "${PORT}", "${PORT:<alias>}" })
        {
            Assert.True(tokens.TryGetProperty(token, out _), $"templateTokens should document {token}");
        }
    }

    [Fact]
    public void Starter_conforms_to_its_own_schema_required_service_fields()
    {
        var doc = ToolDocument();
        var requiredServiceFields = doc
            .GetProperty("schema").GetProperty("definitions").GetProperty("service")
            .GetProperty("required").EnumerateArray().Select(e => e.GetString()!).ToList();

        var services = doc
            .GetProperty("starter").GetProperty("preview").GetProperty("profiles")
            .GetProperty("app").GetProperty("services").EnumerateArray().ToList();

        Assert.NotEmpty(services);
        foreach (var service in services)
        {
            foreach (var field in requiredServiceFields)
            {
                Assert.True(service.TryGetProperty(field, out _),
                    $"starter service is missing schema-required field '{field}'");
            }
        }
    }

    private async Task<PreviewProfile> LoadProfileAsync()
        => PreviewConfigLoader.Resolve(
            PreviewConfigLoader.RequireConfigured(await new PreviewConfigLoader(LocalRunHost.Shared).LoadAsync(_worktree, CancellationToken.None)),
            null);

    [Fact]
    public async Task Starter_validates_through_the_real_preview_parser_and_validator()
    {
        WriteStarterConfig();

        var profile = await LoadProfileAsync();

        Assert.Equal("app", profile.Name);
        // The starter demonstrates two wired services; loading a profile runs the same per-service checks
        // (name/command/port/healthUrl/suggestedPort) the preview-start path uses, so reaching here proves
        // every required rule passes.
        Assert.Equal(new[] { "backend", "app" }, profile.Services.Select(service => service.Name));
    }

    [Fact]
    public async Task Starter_install_steps_run_through_the_real_install_runner()
    {
        WriteStarterConfig();
        var service = BuildService();

        // The starter's install command is a harmless echo placeholder, so this both
        // proves the install shape parses and that running it is side-effect free.
        var result = await service.InstallAsync(_worktree, cancellationToken: CancellationToken.None);

        Assert.True(result.Installed);
    }

    [Fact]
    public void The_schema_has_exactly_the_top_level_sections_ILD_reads_and_requires_none()
    {
        var schema = ToolDocument().GetProperty("schema");
        var parsed = typeof(IldWorkspaceConfig).GetProperties()
            .Select(property => JsonNamingPolicy.CamelCase.ConvertName(property.Name))
            .Append(RunToolDetector.ConfigSection);

        Assert.Equal(parsed.Order(), schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order());
        Assert.False(schema.TryGetProperty("required", out _));
    }

    [Fact]
    public async Task Starter_checks_validate_through_the_real_parser()
    {
        WriteStarterConfig();

        var checks = await new PreviewConfigLoader(LocalRunHost.Shared).LoadChecksAsync(_worktree, CancellationToken.None);

        Assert.NotEmpty(checks);
    }

    [Fact]
    public async Task The_schema_describes_afterStart_and_the_loader_reads_it()
    {
        var doc = ToolDocument();
        var property = doc.GetProperty("schema").GetProperty("definitions").GetProperty("profile")
            .GetProperty("properties").GetProperty("afterStart");
        Assert.Equal("#/definitions/command", property.GetProperty("items").GetProperty("$ref").GetString());
        Assert.True(doc.GetProperty("fieldReference").TryGetProperty("afterStart[].command", out _));

        var starter = System.Text.Json.Nodes.JsonNode.Parse(doc.GetProperty("starter").GetRawText())!;
        starter["preview"]!["profiles"]!["app"]!["afterStart"] =
            System.Text.Json.Nodes.JsonNode.Parse("""[ { "command": "./seed.sh http://127.0.0.1:${PORT:backend}" } ]""");
        File.WriteAllText(Path.Combine(_worktree, "ild.config.json"), starter.ToJsonString());

        var profile = await LoadProfileAsync();

        Assert.Equal("./seed.sh http://127.0.0.1:${PORT:backend}", Assert.Single(profile.Config.AfterStart!).Command);
    }

    [Fact]
    public async Task The_schema_describes_healthTimeoutSeconds_and_the_validator_accepts_it()
    {
        var doc = ToolDocument();
        var property = doc.GetProperty("schema").GetProperty("definitions").GetProperty("service")
            .GetProperty("properties").GetProperty("healthTimeoutSeconds");
        Assert.Equal("integer", property.GetProperty("type").GetString());
        Assert.True(doc.GetProperty("fieldReference").TryGetProperty("services[].healthTimeoutSeconds", out _));

        var starter = System.Text.Json.Nodes.JsonNode.Parse(doc.GetProperty("starter").GetRawText())!;
        starter["preview"]!["profiles"]!["app"]!["services"]![0]!["healthTimeoutSeconds"] = 600;
        File.WriteAllText(Path.Combine(_worktree, "ild.config.json"), starter.ToJsonString());

        var profile = await LoadProfileAsync();

        Assert.Equal("app", profile.Name);
    }
}
