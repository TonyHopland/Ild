using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Data;
using ILD.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Turns the model, "Custom MCP servers" and "Custom OpenCode config" that providers and agents had before into the one
/// JSON of the CLI's own settings, so each runs as it did. Run at every startup, so a restored backup is converted too;
/// a converted row has nothing left to read. A value that cannot be read is moved to <c>Unconverted</c> and shown.
/// </summary>
public static class LegacySettingsConversion
{
    private const string ModelKey = "model";
    private const string ServersKey = "customMcpServersJson";
    private const string OpencodeKey = "opencodeConfigJson";

    private sealed record Old(string? Model, string? Servers, string? Opencode);

    /// <summary>Converts what is left; returns how many providers and agents were rewritten.</summary>
    public static async Task<int> ConvertAsync(AppDbContext db, ILogger logger, CancellationToken ct = default)
    {
        var converted = 0;
        foreach (var id in await db.AiProviders.Select(p => p.Id).ToListAsync(ct))
        {
            var provider = await db.AiProviders.SingleAsync(p => p.Id == id, ct);
            var agents = await db.AiAgents.Where(a => a.AiProviderId == id).ToListAsync(ct);
            try
            {
                converted += Convert(provider, agents);
                // The provider and its agents in one save: an agent is converted against what its provider was.
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not convert the settings of AI provider {ProviderName}; they are left as they were", provider.Name);
            }
            db.ChangeTracker.Clear();
        }
        return converted;
    }

    /// <summary>Converts the legacy values of <paramref name="provider"/> and its <paramref name="agents"/>.</summary>
    public static int Convert(AiProvider provider, IReadOnlyList<AiAgent> agents)
    {
        var config = CliSettingsJson.TryParse(provider.Config);
        var isPi = string.Equals(provider.Type, "pi", StringComparison.OrdinalIgnoreCase);
        var old = new Old(
            // Pi took a model from the config blob over the provider's.
            (isPi ? Value(config, ModelKey) : null) ?? AiAgentSettings.Own(provider.LegacyModel),
            Value(config, ServersKey),
            Value(config, OpencodeKey));
        var own = agents
            .Where(a => (AiAgentSettings.Own(a.LegacyModel) ?? AiAgentSettings.Own(a.LegacyMcpServersJson) ?? AiAgentSettings.Own(a.LegacyOpencodeConfigJson)) is not null)
            .ToList();
        if (old is { Model: null, Servers: null, Opencode: null } && own.Count == 0) return 0;

        var defaults = CliSettingsJson.Parse(provider.Settings);
        AiAgentSettings.MergePatch(defaults, Settings(provider, old));
        var count = 0;

        foreach (var agent in own)
        {
            var effective = new Old(
                AiAgentSettings.Own(agent.LegacyModel) ?? old.Model,
                Merged(old.Servers, agent.LegacyMcpServersJson),
                Merged(old.Opencode, agent.LegacyOpencodeConfigJson));
            agent.Settings = AiAgentSettings.Diff(defaults.ToJsonString(), Settings(provider, effective).ToJsonString());
            agent.Unconverted = Unconverted(
                provider.Type,
                AiAgentSettings.Own(agent.LegacyMcpServersJson),
                AiAgentSettings.Own(agent.LegacyOpencodeConfigJson));
            (agent.LegacyModel, agent.LegacyMcpServersJson, agent.LegacyOpencodeConfigJson) = (null, null, null);
            count++;
        }

        if (old is not { Model: null, Servers: null, Opencode: null })
        {
            provider.Settings = CliSettingsJson.Serialize(defaults);
            provider.Unconverted = Unconverted(provider.Type, old.Servers, old.Opencode);
            provider.LegacyModel = string.Empty;
            if (config is not null)
            {
                foreach (var key in config.Select(p => p.Key).ToList())
                    if (Is(key, ServersKey) || Is(key, OpencodeKey) || isPi && Is(key, ModelKey))
                        config.Remove(key);
                provider.Config = config.Count == 0 ? null : config.ToJsonString();
            }
            count++;
        }
        return count;
    }

    private static bool Is(string key, string name) => string.Equals(key, name, StringComparison.OrdinalIgnoreCase);

    private static string? Value(JsonObject? config, string name)
        => AiAgentSettings.Own(config?.Where(p => Is(p.Key, name)).Select(p => CliSettingsJson.Text(p.Value)).LastOrDefault());

    // The merge a launch made: a value that is no object was nothing to merge.
    private static string? Merged(string? defaults, string? own)
    {
        if (AiAgentSettings.Own(own) is null) return defaults;
        var target = CliSettingsJson.Parse(defaults);
        if (CliSettingsJson.TryParse(own) is { } patch) AiAgentSettings.MergePatch(target, patch);
        return target.ToJsonString();
    }

    /// <summary>What the launch of <paramref name="old"/> gave the CLI, in the CLI's own form.</summary>
    private static JsonObject Settings(AiProvider provider, Old old)
    {
        var type = provider.Type.ToLowerInvariant();
        var providerId = CliSettingsJson.ModelProvider(provider);
        var settings = type == "opencode"
            ? OpencodeConfig(CliSettingsJson.Parse(old.Opencode), providerId!)
            : [];

        var servers = CliSettingsJson.Servers(provider.Type, settings);
        foreach (var server in Parse(old.Servers))
            servers[server.Name] = JsonSerializer.SerializeToNode(Entry(type, server));
        CliSettingsJson.SetServers(provider.Type, settings, servers);

        if (old.Model is { } model)
        {
            if (type == "pi" && providerId is not null && model.StartsWith(providerId + "/", StringComparison.OrdinalIgnoreCase))
                model = model[(providerId.Length + 1)..];
            CliSettingsJson.SetModel(provider, settings, model);
        }
        return settings;
    }

    // The old custom config without the keys ILD ignored or wrote over.
    private static JsonObject OpencodeConfig(JsonObject config, string providerId)
    {
        Remove(config, "permission");
        Remove(config, "model");
        Remove(config, "small_model");
        foreach (var section in new[] { "agent", "mode" })
            foreach (var (_, entry) in config.Where(p => Is(p.Key, section)).ToList())
                foreach (var (_, agent) in (entry as JsonObject)?.ToList() ?? [])
                    if (agent is JsonObject values)
                    {
                        Remove(values, "permission");
                        Remove(values, "tools");
                    }
        if (config["mcp"] is JsonObject mcp)
        {
            Remove(mcp, "ild");
            (mcp["servers"] as JsonObject)?.Remove("ild");
        }
        if (config["provider"] is JsonObject providers && providers[providerId] is JsonObject declared)
        {
            declared.Remove("npm");
            declared.Remove("name");
            if (declared["options"] is JsonObject options)
            {
                options.Remove("baseURL");
                options.Remove("apiKey");
                if (options.Count == 0) declared.Remove("options");
            }
            if (declared.Count == 0) providers.Remove(providerId);
            if (providers.Count == 0) config.Remove("provider");
        }
        return CliSettingsJson.Normalize("opencode", config);
    }

    private static void Remove(JsonObject obj, string key)
    {
        foreach (var found in obj.Select(p => p.Key).Where(k => Is(k, key)).ToList())
            obj.Remove(found);
    }

    private static string? Unconverted(string providerType, string? servers, string? opencode)
    {
        var lost = new List<string>();
        if (servers is not null && !AllRead(servers))
            lost.Add($"Custom MCP servers: {servers}");
        if (opencode is not null && string.Equals(providerType, "opencode", StringComparison.OrdinalIgnoreCase)
            && CliSettingsJson.TryParse(opencode) is null)
            lost.Add($"Custom OpenCode config: {opencode}");
        return lost.Count == 0 ? null : string.Join("\n", lost);
    }

    // "ild" was never a server of the user's, and a null only ever took one of the provider's away.
    private static bool AllRead(string servers)
        => CliSettingsJson.TryParse(servers) is { } entries
            && entries.Where(e => e.Value is not null && !Is(e.Key, "ild"))
                .All(e => Parse(new JsonObject { [e.Key] = e.Value!.DeepClone() }.ToJsonString()).Count == 1);

    private static object Entry(string type, Server server)
    {
        if (server.Url is not null)
        {
            var headers = server.Headers.Count == 0 ? null : server.Headers;
            return type switch
            {
                "codex" => Without(("url", server.Url), ("http_headers", headers)),
                "opencode" => Without(("type", "remote"), ("url", server.Url), ("headers", headers)),
                "pi" => Without(("url", server.Url), ("headers", headers?.ToDictionary(h => h.Key, h => PiLiteral(h.Value))), ("exposure", "direct")),
                "agy" => Without(("serverUrl", server.Url), ("headers", headers)),
                _ => Without(("type", "http"), ("url", server.Url), ("headers", headers)),
            };
        }

        var args = server.Command.Skip(1).Concat(server.Args).ToArray();
        var env = server.Env.Count == 0 ? null : server.Env;
        return type switch
        {
            "opencode" => Without(("type", "local"), ("command", server.Command.Concat(server.Args).ToArray()), ("environment", env)),
            "pi" => Without(("command", server.Command[0]), ("args", args.Length == 0 ? null : args),
                ("env", env?.ToDictionary(e => e.Key, e => PiLiteral(e.Value))), ("exposure", "direct")),
            _ => Without(("command", server.Command[0]), ("args", args.Length == 0 ? null : args), ("env", env)),
        };
    }

    private static Dictionary<string, object> Without(params (string Key, object? Value)[] entries)
        => entries.Where(e => e.Value is not null).ToDictionary(e => e.Key, e => e.Value!);

    // pi resolves MCP env and header values: `$NAME`/`${NAME}` expand and a leading `!` runs a
    // shell command, while `$$` and `$!` read back as `$` and `!` (pi 1.0.4 dist/core/resolve-config-value.js).
    private static string PiLiteral(string value)
    {
        var escaped = value.Replace("$", "$$");
        return escaped.StartsWith('!') ? "$" + escaped : escaped;
    }

    private sealed record Server(
        string Name, IReadOnlyList<string> Command, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string> Env,
        string? Url, IReadOnlyDictionary<string, string> Headers);

    // The servers of the old field as ILD passed them on: what it skipped then is skipped here.
    private static List<Server> Parse(string? json)
    {
        var servers = new List<Server>();
        if (string.IsNullOrWhiteSpace(json)) return servers;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return servers; }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return servers;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                var value = property.Value;
                if (string.IsNullOrWhiteSpace(property.Name) || Is(property.Name, "ild") || value.ValueKind != JsonValueKind.Object) continue;
                var command = Strings(value, "command");
                if (command.Count > 0)
                    servers.Add(new(property.Name, command, Strings(value, "args"), Map(value, "env"), null, new Dictionary<string, string>()));
                else if (Url(value) is { } url)
                    servers.Add(new(property.Name, [], [], new Dictionary<string, string>(), url, Map(value, "headers")
                        .Where(h => h.Key.Length > 0 && h.Value.AsSpan().IndexOfAny('\r', '\n', '\0') < 0)
                        .ToDictionary(h => h.Key, h => h.Value)));
            }
        }
        return servers;
    }

    private static string? Url(JsonElement entry)
    {
        if (entry.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && Is(type.GetString()!, "sse"))
            return null;
        return entry.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String
            && Uri.TryCreate(url.GetString(), UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps)
                ? url.GetString()
                : null;
    }

    private static List<string> Strings(JsonElement entry, string name)
    {
        if (!entry.TryGetProperty(name, out var value)) return [];
        IEnumerable<JsonElement> items = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [value];
        return items.Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!).Where(s => s.Length > 0).ToList();
    }

    private static Dictionary<string, string> Map(JsonElement entry, string name)
    {
        var result = new Dictionary<string, string>();
        if (!entry.TryGetProperty(name, out var map) || map.ValueKind != JsonValueKind.Object) return result;
        foreach (var property in map.EnumerateObject())
        {
            var text = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => property.Value.GetRawText(),
                _ => null,
            };
            if (text is not null) result[property.Name] = text;
        }
        return result;
    }
}
