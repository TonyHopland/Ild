using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Api.Services;
using ILD.Core.Services.Implementations.CliConfigure;
using ILD.Core.Services.Implementations.Files;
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
            provider, Home, Gateway: null, TlsPort: null, CaPem: null, Models: [], StoredLogins: new Dictionary<string, string>(), ExtraArgs: []));

    private static Dictionary<string, string> Read(CliConfigureLaunch launch)
        => launch.Files.Where(f => launch.Format.Files.Contains(f.Key)).ToDictionary();

    private const string Added = """{"command":"npx","args":["-y","added"],"env":{"API_KEY":"s3cr3t-value"}}""";
    private const string Kept = """{"command":"npx","args":["-y","keep","--verbose"],"env":{"TOKEN":"old"}}""";

    private static string Servers(string key = "mcpServers")
        => "{\"" + key + "\":{\"keep\":" + Kept + ",\"added\":" + Added + "}}";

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
        // /model holds for the session only, which Copilot notes among its recent models.
        ["copilot"] = files =>
        {
            files[".copilot/config.json"] = """
                // This file is managed automatically.
                {"recentModelIds":["new-model"]}
                """;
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
            files[CliConfigureLaunch.PiSessionFile] += """{"type":"model_change","provider":"ild-local","modelId":"new-model"}""" + "\n";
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
        Assert.True(untouched.IsEmpty);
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

        Assert.True(changes.IsEmpty);
        Assert.Equal([".claude/settings.json: hooks", ".claude/settings.json: permissions"], changes.NotKept);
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
