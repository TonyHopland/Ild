using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations.Adapters;

namespace ILD.Core.Services.Implementations.CliConfigure;

/// <summary>What a CLI's files say, in the terms of ILD's own settings.</summary>
/// <param name="Model">The model the CLI saved as its default; null when it names none.</param>
/// <param name="SessionModel">The model last picked for the session only, for a CLI that records it apart from the saved one.</param>
/// <param name="Servers">The MCP servers by name, each in the shape of ILD's "Custom MCP servers" field.</param>
/// <param name="Config">OpenCode's config apart from what ILD has fields for; empty for every other CLI.</param>
/// <param name="Unsupported">Settings ILD has no field for, each named by where it is, with what it holds.</param>
public sealed record CliSettings(
    string? Model,
    string? SessionModel,
    IReadOnlyDictionary<string, JsonObject> Servers,
    JsonObject Config,
    IReadOnlyDictionary<string, string> Unsupported);

/// <summary>What the CLI's terminal changed, against what it was given.</summary>
/// <param name="Model">The new model, empty when the CLI no longer names one; null when it did not change.</param>
/// <param name="ConfigPatch">A merge patch (RFC 7396) for the OpenCode config; null when it did not change.</param>
/// <param name="NotKept">What changed that ILD has no field for.</param>
public sealed record CliChanges(
    string? Model,
    IReadOnlyDictionary<string, JsonObject> Added,
    IReadOnlyDictionary<string, JsonObject> Changed,
    IReadOnlyDictionary<string, JsonObject> Removed,
    JsonObject? ConfigPatch,
    IReadOnlyList<string> NotKept)
{
    public bool IsEmpty => Model is null && Added.Count == 0 && Changed.Count == 0 && Removed.Count == 0 && ConfigPatch is null;

    public static CliChanges Between(CliSettings before, CliSettings after)
    {
        // A CLI that keeps a session's pick apart saves nothing for it, so the pick counts while the saved model is as it was.
        var model = after.Model != before.Model ? after.Model ?? string.Empty
            : after.SessionModel is { } picked && picked != before.SessionModel && picked != before.Model ? picked
            : null;

        var added = after.Servers.Where(s => !before.Servers.ContainsKey(s.Key)).ToDictionary();
        var changed = after.Servers.Where(s => before.Servers.TryGetValue(s.Key, out var old) && !JsonNode.DeepEquals(old, s.Value)).ToDictionary();
        var removed = before.Servers.Where(s => !after.Servers.ContainsKey(s.Key)).ToDictionary();

        var patch = AiAgentSettings.Patch(before.Config, after.Config);
        var notKept = before.Unsupported.Keys.Union(after.Unsupported.Keys)
            .Where(key => before.Unsupported.GetValueOrDefault(key) != after.Unsupported.GetValueOrDefault(key))
            .Order(StringComparer.Ordinal)
            .ToList();

        return new CliChanges(model, added, changed, removed, patch.Count == 0 ? null : patch, notKept);
    }

    /// <summary><paramref name="serversJson"/> with these changes to its servers; the entries they leave alone stay as they were written.</summary>
    public string ApplyServers(string? serversJson)
    {
        var servers = Parse(serversJson);
        foreach (var name in Removed.Keys)
            servers.Remove(name);
        foreach (var (name, entry) in Added.Concat(Changed))
            servers[name] = entry.DeepClone();
        return servers.Count == 0 ? string.Empty : servers.ToJsonString();
    }

    /// <summary>
    /// <paramref name="configJson"/>, an OpenCode config, with these changes. A server that config itself declares is
    /// removed there too, or it would come back with the next launch.
    /// </summary>
    public string ApplyConfig(string? configJson)
    {
        var config = Parse(configJson);
        if (ConfigPatch is not null) AiAgentSettings.MergePatch(config, ConfigPatch);
        if (config["mcp"] is JsonObject mcp)
        {
            foreach (var holder in new[] { mcp, mcp["servers"] as JsonObject })
                foreach (var name in Removed.Keys.Concat(Changed.Keys))
                    holder?.Remove(name);
            if (mcp["servers"] is JsonObject { Count: 0 }) mcp.Remove("servers");
            if (mcp.Count == 0) config.Remove("mcp");
        }
        return config.Count == 0 ? string.Empty : config.ToJsonString();
    }

    private static JsonObject Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonNode.Parse(json) as JsonObject ?? []; }
        catch (JsonException) { return []; }
    }
}
