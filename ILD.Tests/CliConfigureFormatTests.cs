using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Api.Services;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.CliConfigure;
using ILD.Core.Services.Implementations.Files;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Data.Entities;

namespace ILD.Tests;

public sealed class CliConfigureFormatTests
{
    private const string Home = "/tmp/home";
    private const string Secret = "s3cr3t-value";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AiProvider Provider(string type, string? servers = null) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Local",
        Type = type,
        BaseUrl = type is "opencode" or "pi" ? "https://models.example.com/v1" : string.Empty,
        Model = "old-model",
        Config = JsonSerializer.Serialize(new
        {
            customMcpServersJson = servers ?? """
                {"keep":{"command":"npx","args":["-y","keep"],"env":{"TOKEN":"old"}},"drop":{"url":"https://drop.example.com/mcp"}}
                """,
        }),
    };

    private static CliConfigureLaunch Launch(AiProvider provider)
        => CliConfigureLaunch.Build(new CliLaunchRequest(
            provider, Home, Gateway: null, TlsPort: null, CaPem: null, Models: [], StoredLogins: new Dictionary<string, string>(), ExtraArgs: []),
            Adapter(provider.Type));

    private static IAgentAdapter Adapter(string type) => type switch
    {
        "claude-code" => new ClaudeCodeAdapter(),
        "codex" => new CodexAdapter(),
        "copilot" => new CopilotAdapter(),
        "opencode" => new OpenCodeAdapter(),
        "pi" => new PiAdapter(),
        _ => new AgyAdapter(),
    };

    private static CliChanges Read(CliConfigureLaunch launch, Dictionary<string, string> files)
        => CliChanges.Between(launch.Baseline, launch.Format.Read(files, launch.Context));

    private static void AssertNothingChanged(CliChanges changes)
    {
        Assert.Null(changes.Model);
        Assert.Null(changes.ConfigPatch);
        Assert.Empty(changes.Added);
        Assert.Empty(changes.Changed);
        Assert.Empty(changes.Removed);
    }

    private static Dictionary<string, string> Read(CliConfigureLaunch launch)
        => launch.Files.Where(f => launch.Format.Files.Contains(f.Key)).ToDictionary();

    private const string Added = """{"command":"npx","args":["-y","added"],"env":{"API_KEY":"s3cr3t-value"}}""";
    private const string Kept = """{"command":"npx","args":["-y","keep","--verbose"],"env":{"TOKEN":"old"}}""";

    private static string Servers(string key = "mcpServers")
        => "{\"" + key + "\":{\"keep\":" + Kept + ",\"added\":" + Added + "}}";

    // config.json as Copilot 1.0.129 left it.
    private static string CopilotState(string more = "") => """
        // User settings belong in settings.json.
        // This file is managed automatically.
        {
          "trustedFolders": [
            "/tmp/home"
          ],
          "firstLaunchAt": "2026-03-11T00:00:00.000Z",
          "reasoningSummariesCleanupDone": true
        """ + more + "}";

    private static readonly Dictionary<string, Action<Dictionary<string, string>>> Edits = new()
    {
        ["claude-code"] = files =>
        {
            files[".claude/settings.json"] = """{"model":"new-model"}""";
            // `claude mcp add` without a scope keeps the server under the folder.
            files[".claude.json"] = "{\"mcpServers\":{\"keep\":" + Kept + "},\"projects\":{\"" + Home + "\":{\"mcpServers\":{\"added\":" + Added + "}}}}";
        },
        ["codex"] = files => files[".codex/config.toml"] = """
            model = "new-model"

            [mcp_servers.keep]
            command = "npx"
            args = ["-y", "keep", "--verbose"]
            env = { TOKEN = "old" }

            [mcp_servers.added]
            command = "npx"
            args = ["-y", "added"]

            [mcp_servers.added.env]
            API_KEY = "s3cr3t-value"
            """,
        // /model holds for the session only, which Copilot notes among its recent models, typed or picked from the menu.
        ["copilot"] = files =>
        {
            files[".copilot/config.json"] = CopilotState("""
                ,
                  "recentModelIds": [
                    "new-model"
                  ]
                """);
            files[".copilot/mcp-config.json"] = Servers();
        },
        ["opencode"] = files =>
        {
            files[".local/state/opencode/model.json"] = """{"recent":[{"providerID":"local","modelID":"new-model"}]}""";
            var global = JsonNode.Parse(files[".config/opencode/opencode.json"])!.AsObject();
            global.Remove("mcp");
            files[".config/opencode/opencode.json"] = global.ToJsonString();
            files["opencode.json"] = """
                {"mcp":{"servers":{
                  "keep":{"type":"local","command":["npx","-y","keep","--verbose"],"environment":{"TOKEN":"old"}},
                  "added":{"type":"local","command":["npx","-y","added"],"environment":{"API_KEY":"s3cr3t-value"}}}}}
                """;
        },
        // Enter in pi's model picker writes the session file alone.
        ["pi"] = files =>
        {
            files[PiAdapter.SettingsSessionFile] += """{"type":"model_change","provider":"ild-local","modelId":"new-model"}""" + "\n";
            files[".pi/agent/mcp.json"] = Servers();
        },
        ["agy"] = files =>
        {
            files[".gemini/antigravity-cli/settings.json"] = """{"model":"new-model"}""";
            files[".gemini/config/mcp_config.json"] = Servers();
        },
    };

    [Theory]
    [InlineData("claude-code")]
    [InlineData("codex")]
    [InlineData("copilot")]
    [InlineData("opencode")]
    [InlineData("pi")]
    [InlineData("agy")]
    public void Unchanged_files_give_no_changes_and_each_edit_is_found(string type)
    {
        var provider = Provider(type);
        if (type == "pi") provider.Config = provider.Config!.TrimEnd('}') + ",\"provider\":\"ild-local\"}";
        var launch = Launch(provider);
        var files = Read(launch);

        var untouched = CliChanges.Between(launch.Baseline, launch.Format.Read(files, launch.Context));
        AssertNothingChanged(untouched);
        Assert.Empty(untouched.NotKept);

        Edits[type](files);
        var changes = CliChanges.Between(launch.Baseline, launch.Format.Read(files, launch.Context));

        Assert.Equal("new-model", changes.Model);
        Assert.Equal(["added"], changes.Added.Keys);
        Assert.Equal(["keep"], changes.Changed.Keys);
        Assert.Equal(["drop"], changes.Removed.Keys);
        Assert.Equal(Secret, changes.Added["added"]["env"]!["API_KEY"]!.ToString());
    }

    [Fact]
    public void Settings_ILD_has_no_field_for_are_listed_as_not_kept()
    {
        var launch = Launch(Provider("claude-code"));
        var files = Read(launch);
        files[".claude/settings.json"] = """{"model":"old-model","hooks":{},"permissions":{"allow":["Bash"]}}""";

        var changes = CliChanges.Between(launch.Baseline, launch.Format.Read(files, launch.Context));

        AssertNothingChanged(changes);
        Assert.Equal([".claude/settings.json: hooks", ".claude/settings.json: permissions"], changes.NotKept);
    }

    [Fact]
    public void A_Copilot_session_without_a_pick_changes_no_model()
    {
        var launch = Launch(Provider("copilot"));
        var files = Read(launch);
        files[".copilot/config.json"] = CopilotState();

        AssertNothingChanged(Read(launch, files));
    }

    [Fact]
    public void A_change_to_the_OpenCode_config_is_found()
    {
        var launch = Launch(Provider("opencode", "{}"));
        var files = Read(launch);
        var global = JsonNode.Parse(files[".config/opencode/opencode.json"])!.AsObject();
        global["theme"] = "dark";
        files[".config/opencode/opencode.json"] = global.ToJsonString();

        var changes = Read(launch, files);

        Assert.Equal("""{"theme":"dark"}""", changes.ConfigPatch?.ToJsonString());
    }

    [Fact]
    public void OpenCode_keeps_the_options_the_user_gave_its_provider()
    {
        var provider = Provider("opencode", "{}");
        provider.Config = JsonSerializer.Serialize(new
        {
            provider = "local",
            opencodeConfigJson = """{"provider":{"local":{"options":{"headers":{"X-Team":"a"}}}}}""",
        });

        var written = JsonNode.Parse(Launch(provider).Files[".config/opencode/opencode.json"])!["provider"]!["local"]!["options"]!;

        Assert.Equal("a", written["headers"]?["X-Team"]?.ToString());
        Assert.Equal(provider.BaseUrl, written["baseURL"]?.ToString());
    }

    [Theory]
    [InlineData("opencode")]
    [InlineData("pi")]
    public void A_model_picked_from_another_provider_leaves_the_saved_one(string type)
    {
        var provider = Provider(type, "{}");
        provider.Config = """{"provider":"local"}""";
        var launch = Launch(provider);
        var files = Read(launch);
        if (type == "pi")
            files[".pi/agent/settings.json"] = """{"defaultProvider":"elsewhere","defaultModel":"other"}""";
        else
        {
            var global = JsonNode.Parse(files[".config/opencode/opencode.json"])!.AsObject();
            global["model"] = "elsewhere/other";
            files[".config/opencode/opencode.json"] = global.ToJsonString();
        }

        var changes = Read(launch, files);

        Assert.Null(changes.Model);
        Assert.Contains(changes.NotKept, line => line.Contains("elsewhere/other", StringComparison.Ordinal));
    }

    [Fact]
    public void A_server_that_is_off_or_has_settings_ILD_cannot_hold_is_said_to_be_not_kept()
    {
        var launch = Launch(Provider("agy", "{}"));
        var files = Read(launch);
        files[".gemini/config/mcp_config.json"] =
            """{"mcpServers":{"off":{"command":"npx","disabled":true},"on":{"command":"npx","cwd":"/srv"}}}""";

        var changes = Read(launch, files);

        Assert.Equal(["on"], changes.Added.Keys);
        Assert.Contains(changes.NotKept, line => line.EndsWith("MCP server 'off'", StringComparison.Ordinal));
        Assert.Contains(changes.NotKept, line => line.EndsWith("MCP server 'on': cwd", StringComparison.Ordinal));
    }

    [Fact]
    public void What_Codex_makes_by_itself_is_not_listed()
    {
        var provider = Provider("codex");
        var launch = Launch(provider);

        var review = CliConfigureService.Review(
            launch, provider, new HomeSnapshot(Read(launch), [], [".codex/skills/.system", ".codex/skills/mine"]), new HashSet<string>());

        Assert.Equal([".codex/skills/mine"], review.Changes!.NotKept);
    }

    [Fact]
    public void A_Pi_session_that_cannot_be_read_costs_only_the_session_pick()
    {
        var provider = Provider("pi");
        var launch = Launch(provider);
        var files = Read(launch);
        files.Remove(PiAdapter.SettingsSessionFile);
        files[".pi/agent/mcp.json"] = Servers();

        var review = CliConfigureService.Review(
            launch, provider, new HomeSnapshot(files, [PiAdapter.SettingsSessionFile], []), new HashSet<string>());

        Assert.Equal(["added"], review.Changes!.Added.Keys);
        Assert.Contains("for one session only", Assert.Single(review.Changes.NotKept));
    }

    // An agent saved without a model runs on its provider's.
    [Theory]
    [InlineData("sonnet", "sonnet")]
    [InlineData("opus", "sonnet")]
    public void Clearing_an_agents_model_shows_what_it_will_run_on(string opened, string inherited)
    {
        var review = new CliReview(
            Guid.NewGuid(),
            new CliChanges(string.Empty, new Dictionary<string, JsonObject>(), new Dictionary<string, JsonObject>(), new Dictionary<string, JsonObject>(), null, []),
            new SettingsAtOpen(opened, null, null), [], InheritedModel: inherited);

        var view = review.View();

        if (opened == inherited)
        {
            Assert.Null(view.Model);
            Assert.Contains("clearing the model", Assert.Single(view.NotKept));
        }
        else
        {
            Assert.Equal(new CliModelChange(opened, inherited), view.Model);
        }
    }

    [Fact]
    public void The_review_masks_what_may_be_secret()
    {
        var provider = Provider("claude-code", "{}");
        var launch = Launch(provider);
        var files = Read(launch);
        files[".claude.json"] = """
            {"mcpServers":{
              "local":{"command":"my-tool","args":["--api-key","SECRET","--token=SECRET"],"env":{"PLAIN":"SECRET"}},
              "remote":{"type":"http","url":"https://user:SECRET@mcp.example.com/mcp?key=SECRET","headers":{"Authorization":"Bearer SECRET"}}}}
            """.Replace("SECRET", Secret);

        var review = CliConfigureService.Review(launch, provider, new HomeSnapshot(files, [], []), new HashSet<string> { "/usr/bin/npx" });
        var shown = JsonSerializer.Serialize(review.View());

        Assert.DoesNotContain(Secret, shown);
        Assert.Contains("PLAIN", shown);
        Assert.Contains("Authorization", shown);
        Assert.Contains("my-tool", Assert.Single(review.Warnings));
    }

    [Theory]
    [InlineData("linked")]
    [InlineData("linked-folder")]
    [InlineData("oversized")]
    [InlineData("broken")]
    public async Task A_file_that_cannot_be_read_leaves_nothing_to_save(string kind)
    {
        var root = Directory.CreateTempSubdirectory("ild-cli-home");
        try
        {
            var provider = Provider("codex");
            var launch = Launch(provider);
            var home = Path.Combine(root.FullName, "home");
            var file = Path.Combine(home, ".codex", "config.toml");
            var elsewhere = Path.Combine(root.FullName, "elsewhere");
            Directory.CreateDirectory(elsewhere);
            await File.WriteAllTextAsync(Path.Combine(elsewhere, "config.toml"), "model = \"planted\"", Ct);
            if (kind == "linked-folder")
            {
                Directory.CreateDirectory(home);
                Directory.CreateSymbolicLink(Path.Combine(home, ".codex"), elsewhere);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                if (kind == "linked") File.CreateSymbolicLink(file, Path.Combine(elsewhere, "config.toml"));
                else await File.WriteAllTextAsync(
                    file, kind == "oversized" ? new string('#', SettingsReadLimit.MaxBytes + 1) : $"model = {Secret} [", Ct);
            }

            var snapshot = await HomeFiles.SnapshotAsync(home, launch.Format.Files, launch.Format.Folders, Ct);
            var review = CliConfigureService.Review(launch, provider, snapshot, new HashSet<string>());

            Assert.Null(review.Changes);
            Assert.Contains(".codex/config.toml", review.Error);
            Assert.DoesNotContain(Secret, review.Error);
        }
        finally { root.Delete(recursive: true); }
    }
}
