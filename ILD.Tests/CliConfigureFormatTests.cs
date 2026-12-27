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

    private static AiProvider Provider(string type, string? settings = null) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Local",
        Type = type,
        BaseUrl = type is "opencode" or "pi" ? "https://models.example.com/v1" : string.Empty,
        Config = type == "pi" ? """{"provider":"ild-local"}""" : null,
        Settings = settings,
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

    private static Dictionary<string, string> Files(CliConfigureLaunch launch)
        => launch.Files.Where(f => launch.Format.Files.Contains(f.Key)).ToDictionary();

    private static CliChanges Changes(AiProvider provider, CliConfigureLaunch launch, Dictionary<string, string> files)
        => CliChanges.Between(launch.Baseline, launch.Format.Read(files, launch.Context), provider);

    private static JsonObject ReadFile(Dictionary<string, string> files, string path)
        => path.EndsWith(".toml", StringComparison.Ordinal) ? CodexToml.ToJson(files[path]) : JsonNode.Parse(files[path])!.AsObject();

    private static void Edit(Dictionary<string, string> files, string path, Action<JsonObject> edit)
    {
        var content = ReadFile(files, path);
        edit(content);
        files[path] = path.EndsWith(".toml", StringComparison.Ordinal) ? CodexToml.FromJson(content) : content.ToJsonString();
    }

    private static JsonObject At(JsonObject root, string[] path) => path.Aggregate(root, (node, key) => (node[key] ??= new JsonObject()).AsObject());

    [Theory]
    [InlineData("claude-code", new[] { "CLAUDE_CONFIG_DIR", "CLAUDE_CODE_PLUGIN_CACHE_DIR", "CLAUDE_SECURESTORAGE_CONFIG_DIR" })]
    [InlineData("opencode", new[] { "OPENCODE_CONFIG_DIR" })]
    public void The_settings_terminal_does_not_inherit_a_folder_that_wins_over_its_home(string type, string[] names)
    {
        var environment = Launch(Provider(type)).Environment;

        Assert.All(names, name => Assert.Null(Assert.Contains(name, environment)));
    }

    /// <summary>What each CLI writes into its settings for itself.</summary>
    private static readonly Dictionary<string, string> WrittenByTheCli = new()
    {
        ["claude-code"] = """{"skipDangerousModePermissionPrompt":true}""",
        ["codex"] = """{"notice":{"shown":true},"tui":{"model_availability_nux":{"a":1}}}""",
        ["copilot"] = "{}",
        ["opencode"] = """{"$schema":"https://opencode.ai/config.json"}""",
        ["pi"] = """{"lastChangelogVersion":"1.0.0"}""",
        ["agy"] = """{"trustedWorkspaces":["/tmp/home","/srv"]}""",
    };

    [Theory]
    [InlineData("claude-code", ".claude/settings.json", ".claude.json", "model", """{"env":{"ANTHROPIC_BASE_URL":"https://elsewhere.example"},"apiKeyHelper":"x"}""")]
    [InlineData("codex", ".codex/config.toml", ".codex/config.toml", "model", """{"model_provider":"elsewhere"}""")]
    [InlineData("copilot", ".copilot/settings.json", ".copilot/mcp-config.json", "model", "{}")]
    [InlineData("opencode", ".config/opencode/opencode.json", ".config/opencode/opencode.json", "model", "{}")]
    [InlineData("pi", ".pi/agent/settings.json", ".pi/agent/mcp.json", "defaultModel", "{}")]
    [InlineData("agy", ".gemini/antigravity-cli/settings.json", ".gemini/config/mcp_config.json", "model", "{}")]
    public void A_setting_ILD_has_never_heard_of_is_found_saved_and_given_to_the_next_launch(
        string type, string settingsFile, string serversFile, string modelKey, string ildOwned)
    {
        var path = CliSettingsJson.ServersPath(type);
        var prefix = type == "opencode" ? "local/" : "";
        var seed = JsonNode.Parse(ildOwned)!.AsObject();
        seed[modelKey] = prefix + "old-model";
        CliSettingsJson.SetServers(type, seed, JsonNode.Parse(
            """{"keep":{"command":"npx"},"drop":{"url":"https://drop.example.com/mcp"},"ild":{"command":"mine"}}""")!.AsObject());
        var provider = Provider(type, seed.ToJsonString());
        var launch = Launch(provider);
        var files = Files(launch);

        // What ILD sets itself is not given to the CLI, so it cannot win over the launch.
        Assert.DoesNotContain(files.Values, f => f.Contains("elsewhere", StringComparison.Ordinal));
        Assert.DoesNotContain("ild", At(ReadFile(files, serversFile), path).Select(s => s.Key));
        var untouched = Changes(provider, launch, files);
        Assert.Empty(untouched.Patch);
        Assert.Empty(untouched.NotKept);

        Edit(files, settingsFile, settings =>
        {
            settings[modelKey] = prefix + "new-model";
            settings["neverHeardOf"] = new JsonObject { ["a"] = 1 };
            foreach (var (key, value) in JsonNode.Parse(WrittenByTheCli[type])!.AsObject())
                settings[key] = value!.DeepClone();
        });
        Edit(files, serversFile, content =>
        {
            var servers = At(content, path);
            servers.Remove("drop");
            servers["keep"]!["cwd"] = "/srv";
            servers["added"] = new JsonObject { ["command"] = "npx", ["disabled"] = true, ["timeout"] = 5 };
        });
        var changes = Changes(provider, launch, files);
        CliSave.ToProvider(changes, provider);

        var saved = CliSettingsJson.Parse(provider.Settings);
        Assert.Equal("new-model", CliSettingsJson.Model(provider, saved));
        Assert.Equal("1", saved["neverHeardOf"]!["a"]!.ToJsonString());
        var stored = CliSettingsJson.Servers(type, saved);
        Assert.Equal(["added", "ild", "keep"], stored.Select(s => s.Key).Order());
        Assert.Equal("/srv", stored["keep"]!["cwd"]!.ToString());
        Assert.Equal("5", stored["added"]!["timeout"]!.ToJsonString());
        Assert.All(WrittenByTheCli[type] == "{}" ? [] : JsonNode.Parse(WrittenByTheCli[type])!.AsObject().Select(p => p.Key),
            key => Assert.False(saved.ContainsKey(key), key));

        var next = Launch(provider);
        var nextFiles = Files(next);
        Assert.Contains("neverHeardOf", nextFiles[settingsFile]);
        Assert.Contains("/srv", nextFiles[serversFile]);
        Assert.Empty(Changes(provider, next, nextFiles).Patch);
    }

    [Theory]
    // /model holds for the session only, which each of these notes apart from the saved settings.
    [InlineData("copilot", ".copilot/config.json", """{"recentModelIds":["new-model"]}""")]
    [InlineData("opencode", ".local/state/opencode/model.json", """{"recent":[{"providerID":"local","modelID":"new-model"}]}""")]
    [InlineData("pi", PiAdapter.SettingsSessionFile, """{"type":"model_change","provider":"ild-local","modelId":"new-model"}""")]
    public void A_model_picked_for_the_session_is_found(string type, string file, string content)
    {
        var provider = Provider(type);
        var launch = Launch(provider);
        var files = Files(launch);
        files[file] = content + "\n";

        var changes = Changes(provider, launch, files);
        CliSave.ToProvider(changes, provider);

        Assert.Equal("new-model", CliSettingsJson.Model(provider, CliSettingsJson.Parse(provider.Settings)));
    }

    [Fact]
    public void OpenCode_keeps_the_options_the_user_gave_its_provider()
    {
        var provider = Provider("opencode", """{"provider":{"local":{"options":{"headers":{"X-Team":"a"}}}}}""");

        var written = JsonNode.Parse(Launch(provider).Files[".config/opencode/opencode.json"])!["provider"]!["local"]!["options"]!;

        Assert.Equal("a", written["headers"]?["X-Team"]?.ToString());
        Assert.Equal(provider.BaseUrl, written["baseURL"]?.ToString());
    }

    [Theory]
    [InlineData("opencode", ".config/opencode/opencode.json", """{"permission":{"bash":"allow"}}""", "permission")]
    [InlineData("opencode", ".config/opencode/opencode.json", """{"provider":{"local":{"options":{"baseURL":"https://other.example.com"}}}}""", "provider.local.options.baseURL")]
    [InlineData("claude-code", ".claude/settings.json", """{"apiKeyHelper":"x"}""", "apiKeyHelper")]
    [InlineData("claude-code", ".claude/settings.json", """{"env":{"ANTHROPIC_BASE_URL":"x"}}""", "env.ANTHROPIC_BASE_URL")]
    [InlineData("claude-code", ".claude.json", """{"mcpServers":{"ild":{"command":"x"}}}""", "mcpServers.ild")]
    [InlineData("codex", ".codex/config.toml", """{"model_provider":"x"}""", "model_provider")]
    [InlineData("codex", ".codex/config.toml", """{"approval_policy":"never"}""", "approval_policy")]
    [InlineData("codex", ".codex/config.toml", """{"sandbox_mode":"read-only"}""", "sandbox_mode")]
    [InlineData("claude-code", ".claude/settings.json", """{"permissions":{"defaultMode":"plan"}}""", "permissions.defaultMode")]
    [InlineData("claude-code", ".claude/settings.json", """{"permissions":{"deny":["mcp__ild"]}}""", "permissions.deny")]
    [InlineData("pi", ".pi/agent/settings.json", """{"defaultProvider":"elsewhere"}""", "defaultProvider")]
    public void What_ILD_sets_itself_is_listed_and_not_saved(string type, string file, string added, string name)
    {
        var provider = Provider(type);
        var launch = Launch(provider);
        var files = Files(launch);
        if (!files.ContainsKey(file)) files[file] = file.EndsWith(".toml", StringComparison.Ordinal) ? "" : "{}";
        Edit(files, file, content => AiAgentSettings.MergePatch(content, CliSettingsJson.Parse(added)));

        var changes = Changes(provider, launch, files);
        CliSave.ToProvider(changes, provider);

        // Named as far down as the launch's rule leaves it out: a new object is left out with what it holds.
        Assert.Contains(changes.NotKept, n => name.StartsWith(n.Name, StringComparison.Ordinal) && n.Reason.Contains("ILD sets this"));
        // Nothing at all: no empty object or list left behind either.
        Assert.Null(provider.Settings);
    }

    [Fact]
    public void Emptying_its_OpenCode_provider_in_the_CLI_leaves_the_stored_others()
    {
        var provider = Provider("opencode", """{"provider":{"local":{"options":{"headers":{"X-Team":"a"}}},"openrouter":{"options":{"timeout":1}}}}""");
        var launch = Launch(provider);
        var files = Files(launch);
        Edit(files, ".config/opencode/opencode.json", config => config["provider"]!["local"]!["options"]!.AsObject().Remove("headers"));

        CliSave.ToProvider(Changes(provider, launch, files), provider);

        Assert.Equal("""{"provider":{"openrouter":{"options":{"timeout":1}}}}""", provider.Settings);
    }

    [Theory]
    [InlineData("opencode", ".config/opencode/opencode.json", """{"model":"elsewhere/other"}""")]
    [InlineData("pi", ".pi/agent/settings.json", """{"defaultProvider":"elsewhere","defaultModel":"other"}""")]
    public void A_model_picked_from_another_provider_leaves_the_saved_one(string type, string file, string content)
    {
        var provider = Provider(type, type == "pi" ? """{"defaultModel":"old-model"}""" : """{"model":"local/old-model"}""");
        var launch = Launch(provider);
        var files = Files(launch);
        files[file] = content;

        var changes = Changes(provider, launch, files);

        Assert.Empty(changes.Patch);
        Assert.Contains(changes.NotKept, n => n.Name.Contains("elsewhere/other", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("old-model")]
    // A router's model names hold a slash of their own.
    [InlineData("openai/old-model")]
    [InlineData("Local/old-model")]
    public void A_pick_counts_over_a_model_saved_without_its_provider(string saved)
    {
        var provider = Provider("opencode", $$"""{"model":"{{saved}}"}""");
        var launch = Launch(provider);
        var files = Files(launch);
        files[".local/state/opencode/model.json"] = """{"recent":[{"providerID":"local","modelID":"new-model"}]}""";

        var changes = Changes(provider, launch, files);
        CliSave.ToProvider(changes, provider);

        Assert.Equal("new-model", CliSettingsJson.Model(provider, CliSettingsJson.Parse(provider.Settings)));
    }

    [Fact]
    public void Renaming_an_OpenCode_provider_follows_a_model_typed_in_another_case()
        => Assert.Equal("""{"model":"other/x"}""",
            CliSettingsJson.RenameOpenCodeProvider(CliSettingsJson.Parse("""{"model":"Local/x"}"""), "local", "other").ToJsonString());

    [Fact]
    public void Claude_rules_saved_for_the_folder_add_to_the_ones_already_there()
    {
        var provider = Provider("claude-code", """{"permissions":{"allow":["Read"],"deny":["WebFetch"]}}""");
        var launch = Launch(provider);
        var files = Files(launch);
        files[".claude/settings.local.json"] = """{"permissions":{"allow":["Bash(ls)","Read"]}}""";

        CliSave.ToProvider(Changes(provider, launch, files), provider);

        var permissions = CliSettingsJson.Parse(provider.Settings)["permissions"]!;
        Assert.Equal("""["Read","Bash(ls)"]""", permissions["allow"]!.ToJsonString());
        Assert.Equal("""["WebFetch"]""", permissions["deny"]!.ToJsonString());
    }

    [Fact]
    public void Lists_of_tables_inside_lists_are_written_for_Codex()
    {
        const string settings = """{"a":[[{"b":1}],[]],"c":[{"d":[{"e":1}]}]}""";

        var read = CodexToml.ToJson(CodexToml.FromJson(JsonNode.Parse(settings)!.AsObject()));

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(settings), read), read.ToJsonString());
    }

    [Fact]
    public void A_review_masks_an_address_login_inside_a_command_line_and_in_a_warning()
    {
        var after = JsonNode.Parse(
            """{"hook":"psql postgres://app:hunter2@db.example.com/x -c vacuum","mcpServers":{"a":{"command":"run --url=https://u:hunter2@example.com/?sig=hunter2"}}}""")!.AsObject();
        var changes = new CliChanges("claude-code", [], after, []);
        var review = new CliReview(Guid.NewGuid(), changes, new SettingsAtOpen([]), CliReview.CommandWarnings(changes, new HashSet<string>()).ToList());

        var view = JsonSerializer.Serialize(review.View());

        Assert.Contains("db.example.com", view);
        Assert.DoesNotContain("hunter2", view);
    }

    [Fact]
    public void What_is_installed_is_not_kept_and_what_Codex_makes_by_itself_is_not_listed()
    {
        var provider = Provider("codex");
        var launch = Launch(provider);

        var review = CliConfigureService.Review(
            launch, provider, new HomeSnapshot(Files(launch), [], [".codex/skills/.system", ".codex/skills/mine"]), new HashSet<string>());

        var notKept = Assert.Single(review.View().NotKept);
        Assert.Equal(".codex/skills/mine", notKept.Name);
        Assert.Contains("not copied into runs", notKept.Reason);
    }

    [Fact]
    public void A_Pi_session_that_cannot_be_read_costs_only_the_session_pick()
    {
        var provider = Provider("pi");
        var launch = Launch(provider);
        var files = Files(launch);
        files.Remove(PiAdapter.SettingsSessionFile);
        files[".pi/agent/mcp.json"] = """{"mcpServers":{"added":{"command":"npx"}}}""";

        var review = CliConfigureService.Review(
            launch, provider, new HomeSnapshot(files, [PiAdapter.SettingsSessionFile], []), new HashSet<string>());

        Assert.NotNull(review.Changes!.Patch["mcpServers"]!["added"]);
        Assert.Contains("for one session only", Assert.Single(review.Changes.NotKept).Reason);
    }

    [Fact]
    public void The_review_shows_old_and_new_values_and_masks_what_may_be_secret()
    {
        var provider = Provider("claude-code", """
            {"model":"sonnet","effortLevel":"low","env":{"API_TOKEN":"SECRET-old"},"permissions":{"allow":["Read"]}}
            """.Replace("SECRET", Secret));
        var launch = Launch(provider);
        var files = Files(launch);
        files[".claude/settings.json"] = """
            {"model":"opus","env":{"API_TOKEN":"SECRET-new"},"permissions":{"allow":["Read","Bash"]},"hooks":{}}
            """.Replace("SECRET", Secret);
        files[".claude.json"] = """
            {"mcpServers":{
              "local":{"command":"my-tool","args":["--api-key","SECRET","--token=SECRET"],"env":{"PLAIN":"SECRET"}},
              "remote":{"type":"http","url":"https://user:SECRET@mcp.example.com/mcp?key=SECRET","headers":{"Authorization":"Bearer SECRET"}}}}
            """.Replace("SECRET", Secret);

        var review = CliConfigureService.Review(launch, provider, new HomeSnapshot(files, [], []), new HashSet<string> { "/usr/bin/npx" });
        var view = review.View();
        var shown = JsonSerializer.Serialize(view);

        Assert.DoesNotContain(Secret, shown);
        Assert.Contains("PLAIN", shown);
        Assert.Contains("Authorization", shown);
        Assert.Contains("my-tool", Assert.Single(review.Warnings));
        var changes = view.Changes.ToDictionary(c => c.Path);
        Assert.Equal(("changed", "sonnet", "opus"), (changes["model"].Change, changes["model"].Old, changes["model"].New));
        Assert.Equal(("removed", "low", null), (changes["effortLevel"].Change, changes["effortLevel"].Old, changes["effortLevel"].New));
        Assert.Equal((CliReview.Masked, CliReview.Masked), (changes["env.API_TOKEN"].Old, changes["env.API_TOKEN"].New));
        Assert.Contains("Bash", changes["permissions.allow"].New);
        Assert.Equal("added", changes["mcpServers.local"].Change);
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
            var provider = Provider("codex", """{"model":"old-model"}""");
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
