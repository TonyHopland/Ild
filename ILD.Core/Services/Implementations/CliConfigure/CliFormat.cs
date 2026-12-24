using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations.Adapters;
using Tomlyn;

namespace ILD.Core.Services.Implementations.CliConfigure;

/// <summary>A file a CLI wrote that is there and cannot be read; the review then changes nothing.</summary>
public sealed class CliFileUnreadableException(string path, string reason)
    : Exception($"{path} {reason}");

/// <summary>Where the CLI runs and, for a CLI that names a model with its provider, what that provider is called.</summary>
/// <param name="Home">The CLI's home, which is also its working directory.</param>
/// <param name="ModelProvider">OpenCode's and Pi's id for the ILD provider's server; null when the model is named alone.</param>
public sealed record CliContext(string Home, string? ModelProvider = null);

/// <summary>What a CLI is given to start from.</summary>
/// <param name="Settings">The settings ILD has for it, without what ILD sets itself.</param>
/// <param name="BaseUrl">Where OpenCode and Pi call their models: the model gateway when ILD holds the key.</param>
/// <param name="ApiKey">The key, or gateway token, that <paramref name="BaseUrl"/> is called with.</param>
/// <param name="Models">The models OpenCode and Pi are told their provider has.</param>
/// <param name="Api">Pi's name for the API the server speaks.</param>
public sealed record CliSeed(
    JsonObject Settings,
    string? BaseUrl = null,
    string? ApiKey = null,
    IReadOnlyList<string>? Models = null,
    string Api = "openai-completions",
    string ProviderName = "");

/// <summary>
/// The settings files of one CLI: how the one JSON of its settings is written into them, which are read back, and what
/// they say. <see cref="Read"/> of what <see cref="Write"/> made is the baseline changes are measured from, so what a
/// CLI cannot hold never shows as a change.
/// </summary>
public abstract class CliFormat
{
    /// <summary>The names, relative to the home, of every file read back. Nothing else in the home is read.</summary>
    public abstract IReadOnlyList<string> Files { get; }

    /// <summary>Folders whose new entries are listed as not kept, such as installed skills.</summary>
    public virtual IReadOnlyList<string> Folders => [];

    /// <summary>Entries of <see cref="Folders"/> the CLI makes by itself on every start.</summary>
    public virtual IReadOnlyList<string> OwnEntries => [];

    /// <summary>Those of <see cref="Files"/> that hold only a session's model pick, so one that cannot be read costs just that.</summary>
    public virtual IReadOnlyList<string> SessionFiles => [];

    public abstract IReadOnlyDictionary<string, string> Write(CliSeed seed, CliContext context);

    /// <param name="files">Those of <see cref="Files"/> that are there, by name.</param>
    public abstract CliSettings Read(IReadOnlyDictionary<string, string> files, CliContext context);

    public static CliFormat For(string providerType) => providerType.ToLowerInvariant() switch
    {
        "claude-code" => new ClaudeFormat(),
        "codex" => new CodexFormat(),
        "copilot" => new CopilotFormat(),
        "opencode" => new OpenCodeFormat(),
        "pi" => new PiFormat(),
        "agy" => new AgyFormat(),
        _ => throw new InvalidOperationException($"'{providerType}' has no CLI ILD can configure."),
    };

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonDocumentOptions Commented = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    protected static string Json(JsonNode node) => node.ToJsonString(Indented);

    protected static JsonObject ReadJson(IReadOnlyDictionary<string, string> files, string path)
    {
        if (!files.TryGetValue(path, out var text) || string.IsNullOrWhiteSpace(text)) return [];
        try
        {
            if (JsonNode.Parse(text, documentOptions: Commented) is JsonObject root)
            {
                _ = root.ToJsonString();
                return root;
            }
        }
        // ArgumentException: a property named twice, which only shows once the object is used.
        catch (Exception ex) when (ex is JsonException or ArgumentException) { }
        throw new CliFileUnreadableException(path, "is not a JSON object.");
    }

    protected static string? Text(JsonNode? node) => CliSettingsJson.Text(node);

    /// <summary>The <c>mcpServers</c> of each file, a later file's server of a name over an earlier one's.</summary>
    protected static JsonObject ServersOf(params JsonNode?[] named)
    {
        var servers = new JsonObject();
        foreach (var entries in named.OfType<JsonObject>())
            foreach (var (name, entry) in entries)
                servers[name] = entry?.DeepClone();
        servers.Remove("ild");
        return servers;
    }

    protected static CliSettings Settings(
        JsonObject settings, Dictionary<string, CliNotKept>? others = null, string? sessionModel = null, bool modelElsewhere = false)
        => new(settings, sessionModel, others ?? [], modelElsewhere);

    protected static void Keep(Dictionary<string, CliNotKept> others, string name, string reason, JsonNode? value = null)
        => others[name] = new(name, reason, value?.DeepClone());

    private const string AnotherProvider = "it belongs to another provider than the one set in ILD";

    private sealed class ClaudeFormat : CliFormat
    {
        private const string SettingsFile = ".claude/settings.json";
        private const string LocalSettingsFile = ".claude/settings.local.json";
        private const string StateFile = ".claude.json";
        private const string ProjectFile = ".mcp.json";
        private const string Disabled = "disabledMcpServers";

        public override IReadOnlyList<string> Files => [SettingsFile, LocalSettingsFile, StateFile, ProjectFile];
        public override IReadOnlyList<string> Folders => [".claude/skills", ".claude/commands", ".claude/agents", ".claude/hooks"];

        // Claude Code adds up the lists of its settings files, permission rules and hooks among them.
        private static void AddScope(JsonObject settings, JsonObject scope)
        {
            foreach (var (key, value) in scope)
            {
                if (value is JsonArray added && settings[key] is JsonArray list)
                {
                    foreach (var item in added)
                        if (!list.Any(have => JsonNode.DeepEquals(have, item)))
                            list.Add(item?.DeepClone());
                }
                else if (value is JsonObject nested && settings[key] is JsonObject existing)
                    AddScope(existing, nested);
                else
                    settings[key] = value?.DeepClone();
            }
        }

        public override IReadOnlyDictionary<string, string> Write(CliSeed seed, CliContext context)
        {
            var settings = CliSettingsJson.WithoutServers("claude-code", seed.Settings);
            settings.Remove(Disabled);
            var project = new JsonObject { ["hasTrustDialogAccepted"] = true };
            if (seed.Settings[Disabled] is { } off) project[Disabled] = off.DeepClone();
            var state = new JsonObject
            {
                ["hasCompletedOnboarding"] = true,
                ["projects"] = new JsonObject { [context.Home] = project },
                ["mcpServers"] = CliSettingsJson.Servers("claude-code", seed.Settings),
            };
            return new Dictionary<string, string> { [SettingsFile] = Json(settings), [StateFile] = Json(state) };
        }

        public override CliSettings Read(IReadOnlyDictionary<string, string> files, CliContext context)
        {
            var settings = ReadJson(files, SettingsFile);
            AddScope(settings, ReadJson(files, LocalSettingsFile));
            // The CLI's record that its permission notice was read.
            settings.Remove("skipDangerousModePermissionPrompt");
            var state = ReadJson(files, StateFile);
            var project = state["projects"]?[context.Home];
            CliSettingsJson.SetServers("claude-code", settings,
                ServersOf(state["mcpServers"], ReadJson(files, ProjectFile)["mcpServers"], project?["mcpServers"]));
            if (project?[Disabled] is JsonArray { Count: > 0 } off) settings[Disabled] = off.DeepClone();
            return Settings(settings);
        }
    }

    private sealed class CodexFormat : CliFormat
    {
        private const string ConfigFile = ".codex/config.toml";

        public override IReadOnlyList<string> Files => [ConfigFile];
        public override IReadOnlyList<string> Folders => [".codex/skills", ".codex/prompts"];
        public override IReadOnlyList<string> OwnEntries => [".codex/skills/.system"];

        public override IReadOnlyDictionary<string, string> Write(CliSeed seed, CliContext context)
        {
            var config = seed.Settings.DeepClone().AsObject();
            CliSettingsJson.ObjectAt(config, "projects")[context.Home] = new JsonObject { ["trust_level"] = "trusted" };
            return new Dictionary<string, string> { [ConfigFile] = CodexToml.FromJson(config) };
        }

        public override CliSettings Read(IReadOnlyDictionary<string, string> files, CliContext context)
        {
            var config = new JsonObject();
            if (files.TryGetValue(ConfigFile, out var text))
            {
                // The parser's message can quote the file, which may hold a secret.
                try { config = CodexToml.ToJson(text); }
                catch (TomlException) { throw new CliFileUnreadableException(ConfigFile, "is not valid TOML."); }
            }
            // Written by the CLI itself: the folders it trusts and the notices it has shown.
            config.Remove("projects");
            config.Remove("notice");
            if (config["tui"] is JsonObject tui && tui.Remove("model_availability_nux") && tui.Count == 0)
                config.Remove("tui");
            return Settings(config);
        }
    }

    private sealed class CopilotFormat : CliFormat
    {
        private const string SettingsFile = ".copilot/settings.json";
        private const string StateFile = ".copilot/config.json";
        private const string ServersFile = ".copilot/mcp-config.json";
        private static readonly string[] ProjectFiles = [".mcp.json", ".github/mcp.json"];

        public override IReadOnlyList<string> Files => [SettingsFile, StateFile, ServersFile, .. ProjectFiles];
        public override IReadOnlyList<string> Folders => [".copilot/skills", ".copilot/agents", ".copilot/hooks"];

        public override IReadOnlyDictionary<string, string> Write(CliSeed seed, CliContext context)
            => new Dictionary<string, string>
            {
                [SettingsFile] = Json(CliSettingsJson.WithoutServers("copilot", seed.Settings)),
                // Trust is read from the state file, as a run writes it.
                [StateFile] = Json(new JsonObject { ["trustedFolders"] = new JsonArray(context.Home) }),
                [ServersFile] = Json(new JsonObject { ["mcpServers"] = CliSettingsJson.Servers("copilot", seed.Settings) }),
            };

        public override CliSettings Read(IReadOnlyDictionary<string, string> files, CliContext context)
        {
            var settings = ReadJson(files, SettingsFile);
            var state = ReadJson(files, StateFile);
            CliSettingsJson.SetServers("copilot", settings,
                ServersOf(ProjectFiles.Prepend(ServersFile).Select(file => ReadJson(files, file)["mcpServers"]).ToArray()));
            var others = new Dictionary<string, CliNotKept>();
            if (state["installedPlugins"] is JsonArray { Count: > 0 } plugins)
                Keep(others, $"{StateFile}: installedPlugins", "installed files are not copied into runs", plugins);
            // Not the session's events.jsonl: that is only written once a message is sent.
            var picked = state["recentModelIds"] is JsonArray { Count: > 0 } recent ? Text(recent[0]) : null;
            return Settings(settings, others, sessionModel: picked);
        }
    }

    private sealed class OpenCodeFormat : CliFormat
    {
        private const string GlobalFile = ".config/opencode/opencode.json";
        private const string StateFile = ".local/state/opencode/model.json";
        private static readonly string[] ConfigFiles =
            [".config/opencode/opencode.json", ".config/opencode/opencode.jsonc", "opencode.json", "opencode.jsonc", ".opencode/opencode.json", ".opencode/opencode.jsonc"];

        public override IReadOnlyList<string> Files => [.. ConfigFiles, StateFile];
        public override IReadOnlyList<string> Folders =>
            [".config/opencode/skills", ".config/opencode/plugins", ".config/opencode/commands", ".config/opencode/agents", ".opencode/skills", ".opencode/plugins"];

        public override IReadOnlyDictionary<string, string> Write(CliSeed seed, CliContext context)
        {
            var config = seed.Settings.DeepClone().AsObject();
            if (context.ModelProvider is { } providerId)
            {
                // Named as a launch names it, with the provider in front, so that it is read back as this provider's.
                if (Text(config["model"]) is { } saved && !saved.StartsWith(providerId + "/", StringComparison.OrdinalIgnoreCase))
                    config["model"] = $"{providerId}/{saved}";
                var providers = CliSettingsJson.ObjectAt(config, "provider");
                var declared = providers[providerId] as JsonObject;
                providers.Remove(providerId);
                // Merged as a run's is, so the headers or model limits the user added are there.
                providers[providerId] = OpenCodeAdapter.DeepMerge(declared ?? [], new JsonObject
                {
                    ["npm"] = "@ai-sdk/openai-compatible",
                    ["name"] = seed.ProviderName,
                    ["options"] = new JsonObject { ["baseURL"] = seed.BaseUrl, ["apiKey"] = seed.ApiKey ?? string.Empty },
                    ["models"] = new JsonObject((seed.Models ?? []).Select(m => KeyValuePair.Create<string, JsonNode?>(m, new JsonObject { ["name"] = m }))),
                });
            }
            return new Dictionary<string, string> { [GlobalFile] = Json(config) };
        }

        public override CliSettings Read(IReadOnlyDictionary<string, string> files, CliContext context)
        {
            var config = new JsonObject();
            foreach (var file in ConfigFiles)
                AiAgentSettings.MergePatch(config, CliSettingsJson.Normalize("opencode", ReadJson(files, file)));
            config.Remove("$schema");

            var others = new Dictionary<string, CliNotKept>();
            if (config["provider"] is JsonObject providers)
            {
                foreach (var (id, value) in providers.ToList())
                    if (id != context.ModelProvider)
                    {
                        Keep(others, $"provider '{id}'", AnotherProvider, value);
                        providers.Remove(id);
                    }
                if (context.ModelProvider is { } own && providers[own] is JsonObject declared)
                    WithoutDeclared(declared);
                Prune(providers, context.ModelProvider);
                if (providers.Count == 0) config.Remove("provider");
            }
            (config["mcp"] as JsonObject)?["servers"]?.AsObject().Remove("ild");

            var saved = Text(config["model"]);
            var elsewhere = saved is not null && !Ours(saved, context);
            if (elsewhere)
            {
                Keep(others, $"model '{saved}'", AnotherProvider);
                config.Remove("model");
            }

            string? picked = null;
            var recent = ReadJson(files, StateFile)["recent"] is JsonArray { Count: > 0 } list ? list[0] : null;
            if (Text(recent?["providerID"]) is { } provider && Text(recent?["modelID"]) is { } model)
            {
                if (provider == context.ModelProvider) picked = model;
                else Keep(others, $"model '{provider}/{model}'", AnotherProvider);
            }
            return Settings(config, others, picked, elsewhere);
        }

        private static bool Ours(string model, CliContext context)
            => context.ModelProvider is not { } id || model.StartsWith(id + "/", StringComparison.OrdinalIgnoreCase);

        // What ILD wrote for the provider's server and its models, which is not the user's.
        private static void WithoutDeclared(JsonObject declared)
        {
            declared.Remove("npm");
            declared.Remove("name");
            if (declared["options"] is JsonObject options)
            {
                options.Remove("baseURL");
                options.Remove("apiKey");
                if (options.Count == 0) declared.Remove("options");
            }
            if (declared["models"] is not JsonObject models) return;
            foreach (var (name, model) in models.ToList())
                if (model is JsonObject { Count: 1 } entry && Text(entry["name"]) == name)
                    models.Remove(name);
            if (models.Count == 0) declared.Remove("models");
        }

        private static void Prune(JsonObject providers, string? id)
        {
            if (id is not null && providers[id] is JsonObject { Count: 0 }) providers.Remove(id);
        }
    }

    private sealed class PiFormat : CliFormat
    {
        private const string SettingsFile = ".pi/agent/settings.json";
        private const string ServersFile = ".pi/agent/mcp.json";
        private const string ProjectServersFile = ".pi/mcp.json";
        private const string ModelsFile = ".pi/agent/models.json";

        public override IReadOnlyList<string> Files => [SettingsFile, ServersFile, ProjectServersFile, PiAdapter.SettingsSessionFile];
        public override IReadOnlyList<string> Folders => [".pi/agent/extensions", ".pi/agent/skills", ".pi/agent/prompts", ".pi/extensions", ".pi/skills"];
        public override IReadOnlyList<string> SessionFiles => [PiAdapter.SettingsSessionFile];

        public override IReadOnlyDictionary<string, string> Write(CliSeed seed, CliContext context)
        {
            var settings = CliSettingsJson.WithoutServers("pi", seed.Settings);
            if (context.ModelProvider is { } provider)
                settings["defaultProvider"] = provider;
            var files = new Dictionary<string, string>
            {
                [SettingsFile] = Json(settings),
                [ServersFile] = Json(new JsonObject { ["mcpServers"] = CliSettingsJson.Servers("pi", seed.Settings) }),
            };
            if (seed.BaseUrl is not null)
                files[ModelsFile] = PiAdapter.BuildModelsJson(
                    seed.BaseUrl, context.ModelProvider!, seed.Models ?? [], seed.Api, PiAdapter.ProviderKeyVariable, seed.ApiKey);
            return files;
        }

        public override CliSettings Read(IReadOnlyDictionary<string, string> files, CliContext context)
        {
            var settings = ReadJson(files, SettingsFile);
            // Written by the CLI itself on every start.
            settings.Remove("lastChangelogVersion");
            CliSettingsJson.SetServers("pi", settings,
                ServersOf(ReadJson(files, ServersFile)["mcpServers"], ReadJson(files, ProjectServersFile)["mcpServers"]));

            var others = new Dictionary<string, CliNotKept>();
            var elsewhere = false;
            if (context.ModelProvider is { } own && Text(settings["defaultProvider"]) is { } named)
            {
                settings.Remove("defaultProvider");
                if (named != own && Text(settings["defaultModel"]) is { } other)
                {
                    Keep(others, $"model '{named}/{other}'", AnotherProvider);
                    settings.Remove("defaultModel");
                    elsewhere = true;
                }
            }

            string? picked = null;
            if (files.TryGetValue(PiAdapter.SettingsSessionFile, out var session))
                foreach (var line in session.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    // A line still being written, when the terminal was cut off, is not an entry yet.
                    JsonObject entry;
                    try { entry = ReadJson(new Dictionary<string, string> { [PiAdapter.SettingsSessionFile] = line }, PiAdapter.SettingsSessionFile); }
                    catch (CliFileUnreadableException) { continue; }
                    if (Text(entry["type"]) != "model_change" || Text(entry["modelId"]) is not { } model) continue;
                    var provider = Text(entry["provider"]);
                    if (context.ModelProvider is null) picked = provider is null ? model : $"{provider}/{model}";
                    else if (provider is null || provider == context.ModelProvider) picked = model;
                    else Keep(others, $"model '{provider}/{model}'", AnotherProvider);
                }
            return Settings(settings, others, picked, elsewhere);
        }
    }

    private sealed class AgyFormat : CliFormat
    {
        private const string SettingsFile = ".gemini/antigravity-cli/settings.json";
        private const string ServersFile = ".gemini/config/mcp_config.json";
        private const string ProjectServersFile = ".agents/mcp_config.json";

        public override IReadOnlyList<string> Files => [SettingsFile, ServersFile, ProjectServersFile];
        public override IReadOnlyList<string> Folders => [".gemini/config/skills", ".gemini/config/plugins", ".agents/skills"];

        public override IReadOnlyDictionary<string, string> Write(CliSeed seed, CliContext context)
        {
            var settings = CliSettingsJson.WithoutServers("agy", seed.Settings);
            settings["trustedWorkspaces"] = new JsonArray(context.Home);
            return new Dictionary<string, string>
            {
                [SettingsFile] = Json(settings),
                [ServersFile] = Json(new JsonObject { ["mcpServers"] = CliSettingsJson.Servers("agy", seed.Settings) }),
            };
        }

        public override CliSettings Read(IReadOnlyDictionary<string, string> files, CliContext context)
        {
            var settings = ReadJson(files, SettingsFile);
            // The folders the CLI trusts.
            settings.Remove("trustedWorkspaces");
            CliSettingsJson.SetServers("agy", settings,
                ServersOf(ReadJson(files, ServersFile)["mcpServers"], ReadJson(files, ProjectServersFile)["mcpServers"]));
            return Settings(settings);
        }
    }
}
