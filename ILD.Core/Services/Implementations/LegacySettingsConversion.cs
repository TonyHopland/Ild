using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Turns the model, "Custom MCP servers" and "Custom OpenCode config" that providers and agents had before into the one
/// JSON of the CLI's own settings, so each runs as it did. Run at every startup, so a restored backup is converted too;
/// a converted row has nothing left to read. A value that cannot be read is moved to <c>Unconverted</c> and shown, and
/// saving a provider's or agent's settings answers it.
/// </summary>
public static class LegacySettingsConversion
{
    private const string ModelKey = "model";
    private const string ServersKey = "customMcpServersJson";
    private const string OpencodeKey = "opencodeConfigJson";

    private const string CannotDecrypt = "A stored value cannot be decrypted with the current ILD_SECRET_KEY. It is kept until the settings are saved, which discards it.";

    private const string CannotDecryptConfig = "A stored value cannot be decrypted with the current ILD_SECRET_KEY. It is kept until the settings or extra CLI arguments are saved, which discards it.";

    // What a launch is refused for is always shown, so it can be saved over or dismissed.
    private const string NotYet = "The settings from before the update are not converted yet.";

    private sealed record Old(string? Model, string? Servers, string? Opencode);

    /// <summary>What is wrong with the provider's stored settings; null when nothing is.</summary>
    public static string? Problem(AiProvider provider)
        => IsSealed(provider) || SecretProtector.IsSealed(provider.Unconverted)
            // Extra CLI arguments are kept in the config, so saving them replaces one that cannot be read.
            ? Lines(SecretProtector.IsSealed(provider.Config) ? CannotDecryptConfig : CannotDecrypt, OldValues(provider))
            : provider.Unconverted ?? (HeldBack(provider) ? Lines(NotYet, OldValues(provider)) : null);

    /// <summary>What is wrong with the agent's stored settings; null when nothing is.</summary>
    public static string? Problem(AiAgent agent)
        => IsSealed(agent) || SecretProtector.IsSealed(agent.Unconverted)
            ? Lines(CannotDecrypt, OldValues(agent))
            : agent.Unconverted ?? (HeldBack(agent) ? Lines(NotYet, OldValues(agent)) : null);

    /// <summary>Whether values from before the update still wait to be converted, so a launch would run without them.</summary>
    public static bool HeldBack(AiProvider provider)
        => AiAgentSettings.Own(provider.LegacyModel) is not null
            || (ReadConfig(provider.Config) ?? []).Any(p => IsLegacyKey(provider, p.Key) && AiAgentSettings.Own(p.Value?.ToString()) is not null);

    /// <inheritdoc cref="HeldBack(AiProvider)"/>
    public static bool HeldBack(AiAgent agent) => HasLegacy(agent);

    private static bool IsSealed(AiProvider provider)
        => SecretProtector.IsSealed(provider.Config) || SecretProtector.IsSealed(provider.Settings);

    private static bool IsSealed(AiAgent agent)
        => SecretProtector.IsSealed(agent.Settings)
            || SecretProtector.IsSealed(agent.LegacyMcpServersJson) || SecretProtector.IsSealed(agent.LegacyOpencodeConfigJson);

    private static string Lines(string first, IEnumerable<string> rest) => string.Join("\n", rest.Prepend(first));

    // What a row still has from before the update and can be read, so it is seen before anything discards it.
    private static IEnumerable<string> OldValues(AiProvider provider)
    {
        if (AiAgentSettings.Own(provider.LegacyModel) is { } model)
            yield return $"Model: {model}";
        foreach (var (key, value) in ReadConfig(provider.Config) ?? [])
            if (IsLegacyKey(provider, key) && value is not null)
                yield return $"{(Is(key, ServersKey) ? "Custom MCP servers" : Is(key, OpencodeKey) ? "Custom OpenCode config" : "Model")}: {CliSettingsJson.Text(value) ?? value.ToJsonString()}";
    }

    private static IEnumerable<string> OldValues(AiAgent agent)
    {
        foreach (var (name, value) in new[]
        {
            ("Model", agent.LegacyModel), ("Custom MCP servers", agent.LegacyMcpServersJson), ("Custom OpenCode config", agent.LegacyOpencodeConfigJson),
        })
            if (AiAgentSettings.Own(value) is { } own && !SecretProtector.IsSealed(own))
                yield return $"{name}: {own}";
    }

    // Nothing of these is converted yet, or ever: each says so, beside what it had.
    private static void ShowNotConverted(AiProvider provider, IReadOnlyList<AiAgent> agents, string reason)
    {
        var problem = $"The settings from before the update could not be converted: {reason}";
        if (!IsSealed(provider) && OldValues(provider).Any())
            provider.Unconverted = Lines(problem, OldValues(provider));
        foreach (var agent in agents.Where(HasLegacy))
            if (!IsSealed(agent))
                agent.Unconverted = Lines(problem, OldValues(agent));
    }

    /// <summary>The user saved the settings: nothing from before the update is converted over them later.</summary>
    public static void Answered(AiProvider provider)
    {
        provider.Unconverted = null;
        provider.LegacyModel = string.Empty;
        // Saying so discards what cannot be decrypted, which would otherwise be shown for ever.
        if (SecretProtector.IsSealed(provider.Config))
            provider.Config = null;
        else if (ReadConfig(provider.Config) is { } config && RemoveLegacy(provider, config))
            provider.Config = config.Count == 0 ? null : config.ToJsonString();
    }

    /// <inheritdoc cref="Answered(AiProvider)"/>
    public static void Answered(AiAgent agent)
        => (agent.Unconverted, agent.LegacyModel, agent.LegacyMcpServersJson, agent.LegacyOpencodeConfigJson) = (null, null, null, null);

    /// <summary>Converts what is left; returns how many providers and agents were rewritten.</summary>
    public static async Task<int> ConvertAsync(AppDbContext db, ILogger logger, CancellationToken ct = default)
    {
        var converted = 0;
        foreach (var id in await db.AiProviders.Select(p => p.Id).ToListAsync(ct))
        {
            var name = id.ToString();
            try
            {
                var provider = await db.AiProviders.SingleAsync(p => p.Id == id, ct);
                name = provider.Name;
                var agents = await db.AiAgents.Where(a => a.AiProviderId == id).ToListAsync(ct);
                converted += Convert(provider, agents);
                // The provider and its agents in one save: an agent is converted against what its provider was.
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not convert the settings of AI provider {ProviderName}; they are left as they were", name);
                await RecordFailureAsync(db, id, ex.Message, logger, ct);
            }
            db.ChangeTracker.Clear();
        }
        return converted;
    }

    // Shown where the settings are, so what was not converted, and why, is seen there.
    private static async Task RecordFailureAsync(AppDbContext db, Guid id, string reason, ILogger logger, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        try
        {
            var provider = await db.AiProviders.SingleAsync(p => p.Id == id, ct);
            ShowNotConverted(provider, await db.AiAgents.Where(a => a.AiProviderId == id).ToListAsync(ct), reason);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not record on AI provider {ProviderId} that its settings were not converted", id);
        }
    }

    private static bool HasLegacy(AiAgent agent)
        => (AiAgentSettings.Own(agent.LegacyModel) ?? AiAgentSettings.Own(agent.LegacyMcpServersJson) ?? AiAgentSettings.Own(agent.LegacyOpencodeConfigJson)) is not null;

    /// <summary>Converts the legacy values of <paramref name="provider"/> and its <paramref name="agents"/>.</summary>
    public static int Convert(AiProvider provider, IReadOnlyList<AiAgent> agents)
    {
        // An agent is converted against what its provider was, so all wait until every value can be read.
        if (IsSealed(provider) || agents.Any(a => HasLegacy(a) && IsSealed(a)))
        {
            ShowNotConverted(provider, agents, "a stored value of this provider or one of its agents cannot be decrypted.");
            return 0;
        }

        var config = ReadConfig(provider.Config);
        var isPi = string.Equals(provider.Type, "pi", StringComparison.OrdinalIgnoreCase);
        var old = new Old(
            // Pi took a model from the config blob over the provider's.
            (isPi ? Value(config, ModelKey) : null) ?? AiAgentSettings.Own(provider.LegacyModel),
            Value(config, ServersKey),
            Value(config, OpencodeKey));
        // Anything but text was never read: it is kept and shown.
        var unusable = (config ?? [])
            .Where(p => IsLegacyKey(provider, p.Key) && p.Value is not null && CliSettingsJson.Text(p.Value) is null)
            .Select(p => $"{(Is(p.Key, ServersKey) ? "Custom MCP servers" : Is(p.Key, OpencodeKey) ? "Custom OpenCode config" : "Model")}: {p.Value!.ToJsonString()}")
            .ToList();
        var own = agents.Where(HasLegacy).ToList();
        var providerHadOld = old is not { Model: null, Servers: null, Opencode: null };
        if (!providerHadOld && unusable.Count == 0 && own.Count == 0) return 0;

        var defaults = Settings(provider, old);
        // What was saved since stays on top.
        AiAgentSettings.MergePatch(defaults, CliSettingsJson.Parse(provider.Settings));
        var count = 0;

        foreach (var agent in own)
        {
            var effective = new Old(
                AiAgentSettings.Own(agent.LegacyModel) ?? old.Model,
                Merged(old.Servers, agent.LegacyMcpServersJson),
                Merged(old.Opencode, agent.LegacyOpencodeConfigJson));
            var settings = Settings(provider, effective).ToJsonString();
            // With nothing of the provider's to compare with, what the agent had is all its own.
            agent.Settings ??= providerHadOld
                ? AiAgentSettings.Diff(defaults.ToJsonString(), settings)
                : CliSettingsJson.Serialize(CliSettingsJson.Parse(settings));
            agent.Unconverted = Unconverted(
                provider.Type,
                AiAgentSettings.Own(agent.LegacyMcpServersJson),
                effective.Servers,
                AiAgentSettings.Own(agent.LegacyOpencodeConfigJson));
            (agent.LegacyModel, agent.LegacyMcpServersJson, agent.LegacyOpencodeConfigJson) = (null, null, null);
            count++;
        }

        if (providerHadOld || unusable.Count > 0)
        {
            provider.Settings = CliSettingsJson.Serialize(defaults);
            string?[] lost = [Unconverted(provider.Type, old.Servers, old.Servers, old.Opencode), .. unusable];
            Answered(provider);
            provider.Unconverted = AiAgentSettings.Own(string.Join("\n", lost.OfType<string>()));
            count++;
        }
        return count;
    }

    private static bool IsLegacyKey(AiProvider provider, string key)
        => Is(key, ServersKey) || Is(key, OpencodeKey) || Is(key, ModelKey) && string.Equals(provider.Type, "pi", StringComparison.OrdinalIgnoreCase);

    private static bool RemoveLegacy(AiProvider provider, JsonObject config)
    {
        var keys = config.Select(p => p.Key).Where(k => IsLegacyKey(provider, k)).ToList();
        foreach (var key in keys)
            config.Remove(key);
        return keys.Count > 0;
    }

    // Read as a launch read it: of a key written twice, the last one counts.
    private static JsonObject? ReadConfig(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            var config = new JsonObject();
            foreach (var property in document.RootElement.EnumerateObject())
                config[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            return config;
        }
        catch (JsonException)
        {
            return null;
        }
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

    private static string? Unconverted(string providerType, string? servers, string? mergedServers, string? opencode)
    {
        var lost = new List<string>();
        if (servers is not null && !AllRead(servers, mergedServers))
            lost.Add($"Custom MCP servers: {servers}");
        if (opencode is not null && string.Equals(providerType, "opencode", StringComparison.OrdinalIgnoreCase)
            && CliSettingsJson.TryParse(opencode) is null)
            lost.Add($"Custom OpenCode config: {opencode}");
        return lost.Count == 0 ? null : string.Join("\n", lost);
    }

    // What a launch made of each server named is what has to read, as an agent may name only a part of one.
    // "ild" was never a server of the user's, and a null only ever took one of the provider's away.
    private static bool AllRead(string servers, string? merged)
    {
        if (CliSettingsJson.TryParse(servers) is not { } entries) return false;
        var all = CliSettingsJson.Parse(merged);
        return entries.Where(e => e.Value is not null && !Is(e.Key, "ild"))
            .All(e => all[e.Key] is { } entry && Parse(new JsonObject { [e.Key] = entry.DeepClone() }.ToJsonString()).Count == 1);
    }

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
