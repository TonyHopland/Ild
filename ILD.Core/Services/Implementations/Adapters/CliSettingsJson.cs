using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>
/// The one JSON that holds a CLI's own settings, under the CLI's own names (ADR-0054). What ILD knows of it is where the
/// MCP servers and the model are, and which entries it sets itself; every other key is carried as it is.
/// </summary>
public static class CliSettingsJson
{
    private static readonly JsonDocumentOptions NoDuplicates = new() { AllowDuplicateProperties = false };
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The object <paramref name="json"/> holds; null when it is not one.</summary>
    public static JsonObject? TryParse(string? json)
    {
        if (json is null) return null;
        try
        {
            return JsonNode.Parse(json, documentOptions: NoDuplicates) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static JsonObject Parse(string? json) => TryParse(json) ?? [];

    /// <summary><paramref name="settings"/> as it is stored: null when it holds nothing.</summary>
    public static string? Serialize(JsonObject settings) => settings.Count == 0 ? null : settings.ToJsonString(Readable);

    /// <summary>The object keys the MCP servers are under.</summary>
    public static string[] ServersPath(string providerType) => providerType.ToLowerInvariant() switch
    {
        "codex" => ["mcp_servers"],
        "opencode" => ["mcp", "servers"],
        _ => ["mcpServers"],
    };

    /// <summary>
    /// <paramref name="settings"/> in the one shape ILD keeps: OpenCode also takes a server named directly under
    /// <c>mcp</c>, which is moved to <c>mcp.servers</c>, where the CLI itself writes it.
    /// </summary>
    public static JsonObject Normalize(string providerType, JsonObject settings)
    {
        if (!IsType(providerType, "opencode") || settings["mcp"] is not JsonObject mcp) return settings;
        foreach (var (name, entry) in mcp.ToList())
        {
            if (name == "servers" || entry is not (null or JsonObject)) continue;
            mcp.Remove(name);
            ObjectAt(mcp, "servers")[name] = entry;
        }
        return settings;
    }

    /// <summary>The stored form of what was typed or saved; text that is not a JSON object is kept as it is, to be refused.</summary>
    public static string? Stored(string providerType, string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        return TryParse(json) is { } settings ? Serialize(Normalize(providerType, settings)) : json;
    }

    /// <summary>The MCP servers by name, as copies.</summary>
    public static JsonObject Servers(string providerType, JsonObject settings)
    {
        JsonNode? node = settings;
        foreach (var key in ServersPath(providerType))
            node = (node as JsonObject)?[key];
        return (node as JsonObject)?.DeepClone().AsObject() ?? [];
    }

    /// <summary>A copy of <paramref name="settings"/> without its MCP servers.</summary>
    public static JsonObject WithoutServers(string providerType, JsonObject settings)
    {
        var copy = settings.DeepClone().AsObject();
        var path = ServersPath(providerType);
        var holder = copy;
        foreach (var key in path[..^1])
        {
            if (holder[key] is not JsonObject next) return copy;
            holder = next;
        }
        holder.Remove(path[^1]);
        if (path.Length > 1 && holder.Count == 0) copy.Remove(path[0]);
        return copy;
    }

    public static void SetServers(string providerType, JsonObject settings, JsonObject servers)
    {
        var path = ServersPath(providerType);
        var holder = settings;
        foreach (var key in path[..^1])
            holder = ObjectAt(holder, key);
        if (servers.Count == 0) holder.Remove(path[^1]);
        else holder[path[^1]] = servers;
        if (path.Length > 1 && holder.Count == 0) settings.Remove(path[0]);
    }

    // The environment a launch sets itself: where the model is reached, the login, and the way out to the network.
    private static readonly string[] ClaudeOwnedEnvironment =
    [
        "CLAUDE_CONFIG_DIR", "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "all_proxy", "no_proxy",
        "NODE_EXTRA_CA_CERTS", "NODE_TLS_REJECT_UNAUTHORIZED",
    ];

    // Claude Code has a set of these per cloud it can call, so they are told by their shape.
    private static readonly Regex ClaudeOwnedVariable = new(
        "^ANTHROPIC_.*(BASE_URL|API_KEY|TOKEN|TOKEN_FILE|HEADERS|SOCKET|RESOURCE|WORKSPACE_ID)$"
        + "|^CLAUDE_CODE_(USE_(BEDROCK|VERTEX|FOUNDRY|ANTHROPIC_AWS|MANTLE|GATEWAY)|SKIP_\\w+_AUTH|\\w*OAUTH\\w*)$",
        RegexOptions.CultureInvariant);

    // What says where Codex reaches its model and how it signs in; a profile may set them too.
    private static readonly string[] CodexOwnedKeys =
    [
        "model_provider", "openai_base_url", "chatgpt_base_url", "experimental_realtime_ws_base_url",
        "cli_auth_credentials_store", "forced_login_method", "forced_chatgpt_workspace_id", "preferred_auth_method",
    ];

    /// <summary>A copy without what would take a launch's login, gateway, <c>ild</c> server or unattended run away from ILD.</summary>
    public static JsonObject WithoutIldOwned(string providerType, JsonObject settings)
    {
        var copy = settings.DeepClone().AsObject();
        switch (providerType.ToLowerInvariant())
        {
            case "claude-code":
                WithoutClaudeOwned(copy);
                break;
            case "codex":
                WithoutCodexOwned(copy);
                foreach (var (_, profile) in copy["profiles"] as JsonObject ?? [])
                    if (profile is JsonObject values)
                        WithoutCodexOwned(values);
                break;
        }
        var servers = Servers(providerType, copy);
        if (servers.Remove("ild"))
            SetServers(providerType, copy, servers);
        return copy;
    }

    private static void WithoutClaudeOwned(JsonObject settings)
    {
        settings.Remove("apiKeyHelper");
        settings.Remove("forceLoginMethod");
        settings.Remove("forceLoginOrgUUID");
        // An allow list would leave ILD's own server out.
        settings.Remove("allowedMcpServers");
        RemoveWhere(settings["deniedMcpServers"], entry => Text((entry as JsonObject)?["serverName"]) == "ild");
        if (settings["permissions"] is JsonObject permissions)
        {
            permissions.Remove("disableBypassPermissionsMode");
            var others = (settings["mcpServers"] as JsonObject)?.Select(p => p.Key).Where(k => k != "ild").ToList() ?? [];
            foreach (var list in new[] { "deny", "ask" })
                if (permissions[list] is JsonArray rules)
                    ExemptIld(rules, others);
        }
        if (settings["env"] is JsonObject env)
            foreach (var name in env.Select(p => p.Key).ToList())
                if (ClaudeOwnedEnvironment.Contains(name) || ClaudeOwnedVariable.IsMatch(name))
                    env.Remove(name);
    }

    // A rule that takes ILD's tools goes; where it is a pattern such as "mcp__*", the other servers it takes stay named.
    private static void ExemptIld(JsonArray rules, IReadOnlyList<string> otherServers)
    {
        foreach (var rule in rules.ToList())
        {
            if (Text(rule) is not { } text || !NamesIldTools(text)) continue;
            rules.Remove(rule);
            if (text.StartsWith("mcp__ild__", StringComparison.Ordinal)) continue;
            foreach (var server in otherServers)
            {
                // As Claude Code names a server in a tool's name.
                var tools = "mcp__" + Regex.Replace(server, "[^A-Za-z0-9_-]", "_");
                var named = Matches(text, tools) ? tools : Matches(text, tools + "__x") ? tools + "__*" : null;
                if (named is not null && !rules.Any(r => Text(r) == named))
                    rules.Add((JsonNode)named);
            }
        }
    }

    private static bool Matches(string rule, string tool)
        => Regex.IsMatch(tool, "^" + Regex.Escape(rule).Replace("\\*", ".*") + "$");

    // A rule names ILD's tools as a whole, one by one, or by a pattern such as "*" or "mcp__i*".
    private static bool NamesIldTools(string rule)
    {
        if (rule.StartsWith("mcp__ild__", StringComparison.Ordinal)) return true;
        return Matches(rule, "mcp__ild") || Matches(rule, "mcp__ild__x");
    }

    private static void RemoveWhere(JsonNode? list, Func<JsonNode?, bool> owned)
    {
        if (list is not JsonArray entries) return;
        foreach (var entry in entries.Where(owned).ToList())
            entries.Remove(entry);
    }

    private static void WithoutCodexOwned(JsonObject config)
    {
        foreach (var key in CodexOwnedKeys)
            config.Remove(key);
        (config["model_providers"] as JsonObject)?.Remove(CodexAdapter.GatewayProviderId);
    }

    /// <summary>
    /// The servers a launch is given: none named <c>ild</c>, which is ILD's own, and for the CLIs that start a server
    /// that is switched off, none of those.
    /// </summary>
    public static JsonObject LaunchServers(string providerType, JsonObject settings)
    {
        var servers = Servers(providerType, settings);
        servers.Remove("ild");
        var type = providerType.ToLowerInvariant();
        if (type is not ("claude-code" or "agy")) return servers;
        var off = type == "claude-code" && settings["disabledMcpServers"] is JsonArray named
            ? named.Select(Text).ToHashSet(StringComparer.Ordinal)
            : [];
        foreach (var (name, entry) in servers.ToList())
            if (off.Contains(name) || entry is JsonObject server && Flag(server["disabled"]) == true)
                servers.Remove(name);
        return servers;
    }

    /// <summary>OpenCode's and Pi's id for the server ILD reaches; null when a model is named alone.</summary>
    public static string? ModelProvider(AiProvider provider) => provider.Type.ToLowerInvariant() switch
    {
        "opencode" => OpenCodeAdapter.SanitizeProviderId(provider.Name),
        "pi" => AiProviderConfig.Parse(provider.Config).Provider
            ?? (Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out _) ? PiAdapter.BuildSyntheticProviderName(provider) : null),
        _ => null,
    };

    /// <summary>The model <paramref name="settings"/> names, as a launch of <paramref name="provider"/> takes it; blank leaves it to the CLI.</summary>
    public static string Model(AiProvider provider, JsonObject settings)
    {
        var id = ModelProvider(provider);
        switch (provider.Type.ToLowerInvariant())
        {
            case "opencode":
                return Unprefixed(Text(settings["model"]), id);
            case "pi":
                var model = Text(settings["defaultModel"]);
                if (model is null) return string.Empty;
                if (id is not null) return Unprefixed(model, id);
                return Text(settings["defaultProvider"]) is { } named ? $"{named}/{model}" : model;
            default:
                return Text(settings["model"]) ?? string.Empty;
        }
    }

    public static void SetModel(AiProvider provider, JsonObject settings, string? model)
    {
        var id = ModelProvider(provider);
        var key = IsType(provider.Type, "pi") ? "defaultModel" : "model";
        if (IsType(provider.Type, "pi")) settings.Remove("defaultProvider");
        if (string.IsNullOrWhiteSpace(model))
        {
            settings.Remove(key);
            return;
        }
        if (IsType(provider.Type, "opencode")) model = $"{id}/{model}";
        else if (IsType(provider.Type, "pi") && id is null && model.IndexOf('/') is var split and > 0)
        {
            settings["defaultProvider"] = model[..split];
            model = model[(split + 1)..];
        }
        settings[key] = model;
    }

    /// <summary>
    /// Rewrites what names OpenCode's provider <paramref name="from"/> to <paramref name="to"/>: the <c>id/model</c>
    /// references and the provider's own entry. The id is made from the provider's name, so a rename or move changes it.
    /// </summary>
    public static JsonObject RenameOpenCodeProvider(JsonObject settings, string from, string to)
    {
        if (from == to) return settings;
        if (settings["provider"] is JsonObject providers && providers.ContainsKey(from) && !providers.ContainsKey(to))
        {
            var entry = providers[from];
            providers.Remove(from);
            providers[to] = entry;
        }
        Rewrite(settings);
        return settings;

        void Rewrite(JsonNode? node)
        {
            if (node is JsonArray array)
            {
                foreach (var item in array) Rewrite(item);
                return;
            }
            if (node is not JsonObject obj) return;
            foreach (var (key, value) in obj.ToList())
                if (key is "model" or "small_model" && Text(value) is { } text && text.StartsWith(from + "/", StringComparison.Ordinal))
                    obj[key] = to + text[from.Length..];
                else
                    Rewrite(value);
        }
    }

    private static string Unprefixed(string? model, string? providerId)
        => model is null ? string.Empty
            : providerId is not null && model.StartsWith(providerId + "/", StringComparison.OrdinalIgnoreCase) ? model[(providerId.Length + 1)..]
            : model;

    private static bool IsType(string providerType, string type) => string.Equals(providerType, type, StringComparison.OrdinalIgnoreCase);

    internal static string? Text(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    internal static bool? Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    internal static JsonObject ObjectAt(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject child) return child;
        parent[name] = child = [];
        return child;
    }
}
