using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations.Adapters;
using Tomlyn;
using Tomlyn.Model;

namespace ILD.Core.Services.Implementations.CliConfigure;

/// <summary>A file a CLI wrote that is there and cannot be read; the review then changes nothing.</summary>
public sealed class CliFileUnreadableException(string path, string reason)
    : Exception($"{path} {reason}");

/// <summary>Where the CLI runs and, for a CLI that names a model with its provider, what that provider is called.</summary>
/// <param name="Home">The CLI's home, which is also its working directory.</param>
/// <param name="ModelProvider">OpenCode's and Pi's id for the ILD provider's server; null when the model is named alone.</param>
public sealed record CliContext(string Home, string? ModelProvider = null);

/// <summary>What a CLI is given to start from: the settings ILD has for it.</summary>
/// <param name="BaseUrl">Where OpenCode and Pi call their models: the model gateway when ILD holds the key.</param>
/// <param name="ApiKey">The key, or gateway token, that <paramref name="BaseUrl"/> is called with.</param>
/// <param name="Models">The models OpenCode and Pi are told their provider has.</param>
/// <param name="Api">Pi's name for the API the server speaks.</param>
public sealed record CliSeed(
    string? Model,
    IReadOnlyList<CustomMcpServer> Servers,
    JsonObject Config,
    string? BaseUrl = null,
    string? ApiKey = null,
    IReadOnlyList<string>? Models = null,
    string Api = "openai-completions",
    string ProviderName = "");

/// <summary>
/// The settings files of one CLI: how ILD writes a provider's settings for it, which files are read back, and what they
/// say. <see cref="Read"/> of what <see cref="Write"/> made is the baseline changes are measured from, so what a CLI
/// cannot hold never shows as a change.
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

    protected static string? Text(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    /// <summary>The entry of a server as ILD stores it.</summary>
    protected static JsonObject Entry(CustomMcpServer server)
        => JsonSerializer.SerializeToNode(CustomMcpServers.BuildCustomMcpEntry(server))!.AsObject();

    // What an entry ILD parses may name; a CLI's own spellings are renamed to these first.
    private static readonly string[] ServerKeys = ["command", "args", "env", "url", "headers", "type", "enabled", "disabled"];

    /// <summary>
    /// Adds the servers of <paramref name="named"/>, once <paramref name="translate"/> has given each the
    /// <c>command</c>/<c>url</c> shape ILD parses. What ILD cannot hold of them is listed as not kept; so is a server that
    /// is switched off, which ILD would otherwise start.
    /// </summary>
    protected static void AddServers(
        IDictionary<string, JsonObject> servers, IDictionary<string, string> unsupported, string file, JsonObject? named,
        Action<JsonObject>? translate = null)
    {
        foreach (var (name, node) in named ?? [])
        {
            if (string.Equals(name, "ild", StringComparison.OrdinalIgnoreCase)) continue;
            var server = $"{file}: MCP server '{name}'";
            var entry = (node as JsonObject)?.DeepClone().AsObject();
            if (entry is not null) translate?.Invoke(entry);
            var off = entry is not null && (Flag(entry["enabled"]) == false || Flag(entry["disabled"]) == true);
            var parsed = entry is null || off ? [] : CustomMcpServers.Parse(new JsonObject { [name] = entry.DeepClone() }.ToJsonString());
            if (parsed.Count != 1)
            {
                unsupported[server] = node?.ToJsonString() ?? "null";
                continue;
            }
            servers[name] = Entry(parsed[0]);
            Others(unsupported, server, entry!, ServerKeys);
        }
    }

    private static bool? Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    protected static void Rename(JsonObject entry, string from, string to)
    {
        if (entry[from] is not { } value) return;
        entry.Remove(from);
        entry[to] = value;
    }

    /// <summary>Lists every setting of <paramref name="root"/> that ILD has no field for.</summary>
    protected static void Others(IDictionary<string, string> unsupported, string file, JsonObject root, params string[] known)
    {
        foreach (var (key, value) in root)
            if (!known.Contains(key, StringComparer.Ordinal))
                unsupported[$"{file}: {key}"] = value?.ToJsonString() ?? "null";
    }

    protected static CliSettings Settings(
        string? model, Dictionary<string, JsonObject> servers, Dictionary<string, string> unsupported,
        string? sessionModel = null, JsonObject? config = null, bool modelElsewhere = false)
        => new(model, sessionModel, servers, config ?? [], unsupported, modelElsewhere);

    protected static JsonObject ServersByName(IEnumerable<CustomMcpServer> servers, Func<CustomMcpServer, object> entry)
        => new(servers.Select(s => KeyValuePair.Create(s.Name, JsonSerializer.SerializeToNode(entry(s)))));

    private sealed class ClaudeFormat : CliFormat
    {
        private const string SettingsFile = ".claude/settings.json";
        private const string LocalSettingsFile = ".claude/settings.local.json";
        private const string StateFile = ".claude.json";
        private const string ProjectFile = ".mcp.json";

        public override IReadOnlyList<string> Files => [SettingsFile, LocalSettingsFile, StateFile, ProjectFile];
        public override IReadOnlyList<string> Folders => [".claude/skills", ".claude/commands", ".claude/agents", ".claude/hooks"];

        public override IReadOnlyDictionary<string, string> Write(CliSeed seed, CliContext context)
        {
            var settings = new JsonObject();
            if (seed.Model is not null) settings["model"] = seed.Model;
            var state = new JsonObject
            {
                ["hasCompletedOnboarding"] = true,
                ["projects"] = new JsonObject { [context.Home] = new JsonObject { ["hasTrustDialogAccepted"] = true } },
                ["mcpServers"] = ServersByName(seed.Servers, CustomMcpServers.BuildCustomMcpEntry),
            };
            return new Dictionary<string, string> { [SettingsFile] = Json(settings), [StateFile] = Json(state) };
        }

        public override CliSettings Read(IReadOnlyDictionary<string, string> files, CliContext context)
        {
            var settings = ReadJson(files, SettingsFile);
            var local = ReadJson(files, LocalSettingsFile);
            var state = ReadJson(files, StateFile);
            var servers = new Dictionary<string, JsonObject>();
            var unsupported = new Dictionary<string, string>();
            AddServers(servers, unsupported, StateFile, state["mcpServers"] as JsonObject);
            AddServers(servers, unsupported, ProjectFile, ReadJson(files, ProjectFile)["mcpServers"] as JsonObject);
            AddServers(servers, unsupported, StateFile, state["projects"]?[context.Home]?["mcpServers"] as JsonObject);
            Others(unsupported, SettingsFile, settings, "model");
            Others(unsupported, LocalSettingsFile, local, "model");
            return Settings(Text(local["model"]) ?? Text(settings["model"]), servers, unsupported);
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
            var config = new TomlTable();
            if (seed.Model is not null) config["model"] = seed.Model;
            var projects = new TomlTable { [context.Home] = new TomlTable { ["trust_level"] = "trusted" } };
            config["projects"] = projects;
            if (seed.Servers.Count > 0)
            {
                var servers = new TomlTable();
                foreach (var server in seed.Servers)
                {
                    var table = new TomlTable();
                    if (server.Url is not null)
                    {
                        table["url"] = server.Url;
                        if (server.Headers.Count > 0) table["http_headers"] = Table(server.Headers);
                    }
                    else
                    {
                        table["command"] = server.Command[0];
                        var args = new TomlArray();
                        foreach (var arg in server.Command.Skip(1).Concat(server.Args)) args.Add(arg);
                        if (args.Count > 0) table["args"] = args;
                        if (server.Env.Count > 0) table["env"] = Table(server.Env);
                    }
                    servers[server.Name] = table;
                }
                config["mcp_servers"] = servers;
            }
            return new Dictionary<string, string> { [ConfigFile] = TomlSerializer.Serialize(config) };
        }

        private static TomlTable Table(IReadOnlyDictionary<string, string> values)
        {
            var table = new TomlTable();
            foreach (var (key, value) in values) table[key] = value;
            return table;
        }

        public override CliSettings Read(IReadOnlyDictionary<string, string> files, CliContext context)
        {
            var config = new JsonObject();
            if (files.TryGetValue(ConfigFile, out var text))
            {
                // The parser's message can quote the file, which may hold a secret.
                try { config = Node(TomlSerializer.Deserialize<TomlTable>(text)) as JsonObject ?? []; }
                catch (TomlException) { throw new CliFileUnreadableException(ConfigFile, "is not valid TOML."); }
            }
            var servers = new Dictionary<string, JsonObject>();
            var unsupported = new Dictionary<string, string>();
            AddServers(servers, unsupported, ConfigFile, config["mcp_servers"] as JsonObject, entry => Rename(entry, "http_headers", "headers"));
            // Written by the CLI itself: the folders it trusts and the notices it has shown.
            Others(unsupported, ConfigFile, config, "model", "mcp_servers", "projects", "notice", "tui");
            return Settings(Text(config["model"]), servers, unsupported);
        }

        private static JsonNode? Node(object? value) => value switch
        {
            null => null,
            TomlTable table => new JsonObject(table.Select(p => KeyValuePair.Create(p.Key, Node(p.Value)))),
            TomlTableArray tables => new JsonArray(tables.Select(t => Node(t)).ToArray()),
            TomlArray array => new JsonArray(array.Select(Node).ToArray()),
            string text => JsonValue.Create(text),
            bool flag => JsonValue.Create(flag),
            long number => JsonValue.Create(number),
            double number => JsonValue.Create(number.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            _ => JsonValue.Create(value.ToString()),
        };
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
        {
            var settings = new JsonObject();
            if (seed.Model is not null) settings["model"] = seed.Model;
            var servers = ServersByName(seed.Servers, server =>
            {
                var entry = CustomMcpServers.BuildCustomMcpEntry(server);
                entry.TryAdd("type", "local");
                entry["tools"] = new[] { "*" };
                return entry;
            });
            return new Dictionary<string, string>
            {
                [SettingsFile] = Json(settings),
                // Trust is read from the state file, as a run writes it.
                [StateFile] = Json(new JsonObject { ["trustedFolders"] = new JsonArray(context.Home) }),
                [ServersFile] = Json(new JsonObject { ["mcpServers"] = servers }),
            };
        }

        public override CliSettings Read(IReadOnlyDictionary<string, string> files, CliContext context)
        {
            var settings = ReadJson(files, SettingsFile);
            var state = ReadJson(files, StateFile);
            var servers = new Dictionary<string, JsonObject>();
            var unsupported = new Dictionary<string, string>();
            foreach (var file in ProjectFiles.Prepend(ServersFile))
                AddServers(servers, unsupported, file, ReadJson(files, file)["mcpServers"] as JsonObject, entry =>
                {
                    // Every tool is what a run allows; a narrower list is not kept.
                    if (entry["tools"] is JsonArray { Count: 1 } tools && Text(tools[0]) == "*") entry.Remove("tools");
                });
            Others(unsupported, SettingsFile, settings, "model");
            if (state["installedPlugins"] is JsonArray { Count: > 0 } plugins)
                unsupported[$"{StateFile}: installedPlugins"] = plugins.ToJsonString();
            // Not the session's events.jsonl: that is only written once a message is sent.
            var picked = state["recentModelIds"] is JsonArray { Count: > 0 } recent ? Text(recent[0]) : null;
            return Settings(Text(settings["model"]), servers, unsupported, sessionModel: picked);
        }
    }

    private sealed class OpenCodeFormat : CliFormat
    {
        private const string GlobalFile = ".config/opencode/opencode.json";
        private const string StateFile = ".local/state/opencode/model.json";
        private static readonly string[] ConfigFiles =
            [".config/opencode/opencode.json", ".config/opencode/opencode.jsonc", "opencode.json", "opencode.jsonc", ".opencode/opencode.json", ".opencode/opencode.jsonc"];
        // Settings ILD has no field for, though its OpenCode config would take them.
        private static readonly string[] NotImported = ["permission", "permissions", "plugin", "plugins", "skills", "hooks"];

        public override IReadOnlyList<string> Files => [.. ConfigFiles, StateFile];
        public override IReadOnlyList<string> Folders =>
            [".config/opencode/skills", ".config/opencode/plugins", ".config/opencode/commands", ".config/opencode/agents", ".opencode/skills", ".opencode/plugins"];

        public override IReadOnlyDictionary<string, string> Write(CliSeed seed, CliContext context)
        {
            var config = seed.Config.DeepClone().AsObject();
            var mcp = config["mcp"] as JsonObject;
            var named = new JsonObject();
            foreach (var (name, entry) in Named(mcp))
                named[name] = entry?.DeepClone();
            foreach (var server in seed.Servers)
                named[server.Name] = JsonSerializer.SerializeToNode(OpenCodeAdapter.BuildCustomMcpEntry(server));
            config.Remove("mcp");
            if (named.Count > 0) config["mcp"] = new JsonObject { ["servers"] = named };

            if (context.ModelProvider is { } providerId)
            {
                var providers = config["provider"] as JsonObject;
                if (providers is null) config["provider"] = providers = [];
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
                if (seed.Model is not null)
                {
                    config["model"] = $"{providerId}/{seed.Model}";
                    config["small_model"] = $"{providerId}/{seed.Model}";
                }
            }
            return new Dictionary<string, string> { [GlobalFile] = Json(config) };
        }

        // OpenCode 2 lists servers under mcp.servers; older configs, and what ILD's own field holds, name them under mcp itself.
        private static IEnumerable<KeyValuePair<string, JsonNode?>> Named(JsonObject? mcp)
            => mcp is null ? []
                : mcp.Where(p => p.Key != "servers" && p.Value is JsonObject).Concat(mcp["servers"] as JsonObject ?? []);

        public override CliSettings Read(IReadOnlyDictionary<string, string> files, CliContext context)
        {
            var config = new JsonObject();
            var named = new Dictionary<string, JsonNode?>();
            foreach (var file in ConfigFiles)
            {
                var root = ReadJson(files, file);
                foreach (var (name, entry) in Named(root["mcp"] as JsonObject))
                    named[name] = entry;
                root.Remove("mcp");
                AiAgentSettings.MergePatch(config, root);
            }

            var servers = new Dictionary<string, JsonObject>();
            var unsupported = new Dictionary<string, string>();
            AddServers(servers, unsupported, "opencode.json", new JsonObject(named.Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))),
                entry => Rename(entry, "environment", "env"));

            var named0 = Text(config["model"]);
            var saved = Model(named0, context, unsupported);
            var recent = ReadJson(files, StateFile)["recent"] is JsonArray { Count: > 0 } list ? list[0] : null;
            var picked = Text(recent?["providerID"]) is { } provider && Text(recent?["modelID"]) is { } id
                ? Model($"{provider}/{id}", context, unsupported)
                : null;

            if (config["provider"] is JsonObject providers)
                foreach (var (id2, value) in providers)
                    if (id2 != context.ModelProvider)
                        unsupported[$"opencode.json: provider '{id2}'"] = value?.ToJsonString() ?? "null";
            foreach (var key in NotImported)
                if (config[key] is { } value)
                    unsupported[$"opencode.json: {key}"] = value.ToJsonString();
            foreach (var key in NotImported.Concat(["provider", "model", "small_model", "$schema"]))
                config.Remove(key);

            return Settings(saved, servers, unsupported, picked, config, modelElsewhere: saved is null && named0 is not null);
        }

        private static string? Model(string? reference, CliContext context, IDictionary<string, string> unsupported)
        {
            if (reference is null || context.ModelProvider is not { } providerId) return reference;
            if (reference.StartsWith(providerId + "/", StringComparison.Ordinal)) return reference[(providerId.Length + 1)..];
            unsupported[$"model '{reference}' of another provider"] = reference;
            return null;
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
            var files = new Dictionary<string, string>();
            var settings = new JsonObject();
            if (context.ModelProvider is { } provider)
            {
                settings["defaultProvider"] = provider;
                if (seed.Model is not null) settings["defaultModel"] = seed.Model;
            }
            else if (seed.Model is not null)
            {
                var split = seed.Model.IndexOf('/');
                if (split > 0) settings["defaultProvider"] = seed.Model[..split];
                settings["defaultModel"] = split > 0 ? seed.Model[(split + 1)..] : seed.Model;
            }
            files[SettingsFile] = Json(settings);
            files[ServersFile] = Json(new JsonObject { ["mcpServers"] = ServersByName(seed.Servers, PiAdapter.BuildPiServer) });
            if (seed.BaseUrl is not null)
                files[ModelsFile] = PiAdapter.BuildModelsJson(
                    seed.BaseUrl, context.ModelProvider!, seed.Models ?? [], seed.Api, PiAdapter.ProviderKeyVariable, seed.ApiKey);
            return files;
        }

        public override CliSettings Read(IReadOnlyDictionary<string, string> files, CliContext context)
        {
            var settings = ReadJson(files, SettingsFile);
            var servers = new Dictionary<string, JsonObject>();
            var unsupported = new Dictionary<string, string>();
            foreach (var file in new[] { ServersFile, ProjectServersFile })
                AddServers(servers, unsupported, file, ReadJson(files, file)["mcpServers"] as JsonObject, AsStored);
            // lastChangelogVersion: written by the CLI itself on every start.
            Others(unsupported, SettingsFile, settings, "defaultProvider", "defaultModel", "lastChangelogVersion");

            var saved = Model(Text(settings["defaultProvider"]), Text(settings["defaultModel"]), context, unsupported);
            string? picked = null;
            if (files.TryGetValue(PiAdapter.SettingsSessionFile, out var session))
                foreach (var line in session.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    // A line still being written, when the terminal was cut off, is not an entry yet.
                    JsonObject entry;
                    try { entry = ReadJson(new Dictionary<string, string> { [PiAdapter.SettingsSessionFile] = line }, PiAdapter.SettingsSessionFile); }
                    catch (CliFileUnreadableException) { continue; }
                    if (Text(entry["type"]) == "model_change")
                        picked = Model(Text(entry["provider"]), Text(entry["modelId"]), context, unsupported);
                }
            return Settings(saved, servers, unsupported, picked, modelElsewhere: saved is null && Text(settings["defaultModel"]) is not null);
        }

        private static string? Model(string? provider, string? model, CliContext context, IDictionary<string, string> unsupported)
        {
            if (model is null) return null;
            if (context.ModelProvider is null) return provider is null ? model : $"{provider}/{model}";
            if (provider is null || provider == context.ModelProvider) return model;
            unsupported[$"model '{provider}/{model}' of another provider"] = model;
            return null;
        }

        private static void AsStored(JsonObject entry)
        {
            // What every run's entry says.
            if (Text(entry["exposure"]) == "direct") entry.Remove("exposure");
            // pi reads $$ and $! in env and header values as $ and !.
            foreach (var key in new[] { "env", "headers" })
                if (entry[key] is JsonObject map)
                    foreach (var (name, value) in map.ToList())
                        if (Text(value) is { } text)
                            map[name] = text.Replace("$!", "!").Replace("$$", "$");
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
            var settings = new JsonObject { ["trustedWorkspaces"] = new JsonArray(context.Home) };
            if (seed.Model is not null) settings["model"] = seed.Model;
            var servers = ServersByName(seed.Servers, server => server.Url is null
                ? CustomMcpServers.BuildCustomMcpEntry(server)
                : AgyAdapter.BuildHttpMcpEntry(server));
            return new Dictionary<string, string>
            {
                [SettingsFile] = Json(settings),
                [ServersFile] = Json(new JsonObject { ["mcpServers"] = servers }),
            };
        }

        public override CliSettings Read(IReadOnlyDictionary<string, string> files, CliContext context)
        {
            var settings = ReadJson(files, SettingsFile);
            var servers = new Dictionary<string, JsonObject>();
            var unsupported = new Dictionary<string, string>();
            foreach (var file in new[] { ServersFile, ProjectServersFile })
                AddServers(servers, unsupported, file, ReadJson(files, file)["mcpServers"] as JsonObject, entry => Rename(entry, "serverUrl", "url"));
            Others(unsupported, SettingsFile, settings, "model", "trustedWorkspaces");
            return Settings(Text(settings["model"]), servers, unsupported);
        }
    }
}
