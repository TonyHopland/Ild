using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>A setting the API names by <paramref name="Field"/>, and what is wrong with it.</summary>
public sealed record SettingProblem(string Field, string Message);

/// <summary>
/// The one place an agent's own values are laid over its provider's defaults (ADR-0054).
/// Adapters are given the result and know nothing of the two tiers.
/// </summary>
public static class AiAgentSettings
{
    internal const string McpServersKey = "customMcpServersJson";
    internal const string OpencodeConfigKey = "opencodeConfigJson";
    private const string ExtraArgsKey = "extraArgs";

    private static readonly JsonDocumentOptions NoDuplicates = new() { AllowDuplicateProperties = false };

    /// <summary>
    /// The provider <paramref name="agent"/> launches with: a copy EF never tracks, keeping
    /// the provider's id and name and carrying the agent's settings. A setting the agent has
    /// no value for is the provider's, untouched.
    /// </summary>
    public static AiProvider Merge(AiAgent agent, ExtraCliArgsRules rules)
    {
        var provider = agent.AiProvider
            ?? throw new InvalidOperationException($"AI agent {agent.Id} was loaded without its provider");
        var defaults = AiProviderConfig.Parse(provider.Config);
        var config = provider.Config;
        var model = Own(agent.Model);
        // Pi takes a model from the config blob over the provider's.
        if (model is not null && defaults.Model is not null)
            config = AiProviderConfig.WithField(config, "model", string.Empty);
        if (Own(agent.CustomMcpServersJson) is { } servers)
            config = AiProviderConfig.WithField(config, McpServersKey, MergeJson(defaults.CustomMcpServersJson, servers));
        if (Own(agent.OpencodeConfigJson) is { } opencode)
            config = AiProviderConfig.WithField(config, OpencodeConfigKey, MergeJson(defaults.OpencodeConfigJson, opencode));
        if (Own(agent.ExtraArgs) is { } extraArgs)
            config = AiProviderConfig.WithField(config, ExtraArgsKey, ExtraCliArgs.Merge(rules, defaults.ExtraArgs, extraArgs));

        return new AiProvider
        {
            Id = provider.Id,
            Name = provider.Name,
            Type = provider.Type,
            BaseUrl = provider.BaseUrl,
            ApiKey = provider.ApiKey,
            Model = model ?? provider.Model,
            Parallelism = provider.Parallelism,
            Config = config,
            CreatedAt = provider.CreatedAt,
            UpdatedAt = provider.UpdatedAt,
        };
    }

    /// <summary>
    /// <paramref name="agent"/> as it would be under <paramref name="target"/>: the smallest own values that keep
    /// what it runs with, and a line for each thing the merge rules cannot keep.
    /// </summary>
    public static (AiAgent Moved, IReadOnlyList<string> Changes) Rebase(AiAgent agent, AiProvider target, ExtraCliArgsRules rules)
    {
        var before = AiProviderConfig.Parse(Merge(agent, rules).Config);
        var defaults = AiProviderConfig.Parse(target.Config);
        var model = EffectiveModel(agent, agent.AiProvider!);
        var inheritedModel = EffectiveModel(new AiAgent(), target);
        // An entry a launch skips is nothing the agent runs with: carried along, it could only refuse the move.
        var runs = Launched(before.CustomMcpServersJson);
        var moved = new AiAgent
        {
            Id = agent.Id,
            AiProviderId = target.Id,
            AiProvider = target,
            Name = agent.Name,
            Model = model == inheritedModel ? null : Own(model),
            CustomMcpServersJson = Diff(
                Launched(defaults.CustomMcpServersJson, keeping: runs), runs),
            OpencodeConfigJson = Diff(defaults.OpencodeConfigJson, before.OpencodeConfigJson),
            ExtraArgs = ExtraCliArgs.Rebase(rules, before.ExtraArgs, defaults.ExtraArgs),
        };

        var after = AiProviderConfig.Parse(Merge(moved, rules).Config);
        var changes = new List<string>();
        var movedModel = EffectiveModel(moved, target);
        if (movedModel != model)
            changes.Add($"Model: {ModelName(model)} → {ModelName(movedModel)}");
        changes.AddRange(EntryChanges("MCP server", runs, Launched(after.CustomMcpServersJson)));
        changes.AddRange(EntryChanges("OpenCode config entry", before.OpencodeConfigJson, after.OpencodeConfigJson));
        changes.AddRange(ExtraCliArgs.Changes(rules, before.ExtraArgs, after.ExtraArgs));
        return (moved, changes);
    }

    /// <summary>
    /// The first MCP or OpenCode setting a move cannot compare: one that runs under the old provider or is set on
    /// the new one, and does not read as a JSON object. Read as empty, it would be lost with nothing listed.
    /// </summary>
    public static SettingProblem? Unreadable(AiAgent agent, AiProvider target, ExtraCliArgsRules rules)
    {
        var before = AiProviderConfig.Parse(Merge(agent, rules).Config);
        var defaults = AiProviderConfig.Parse(target.Config);
        (string Field, string Name, string? Running, string? Inherited)[] settings =
        [
            (McpServersKey, "Custom MCP servers", before.CustomMcpServersJson, defaults.CustomMcpServersJson),
            (OpencodeConfigKey, "Custom OpenCode config", before.OpencodeConfigJson, defaults.OpencodeConfigJson),
        ];
        foreach (var (field, name, running, inherited) in settings)
        {
            if (Own(running) is not null && ParseObject(running) is null)
                return new(field, $"{name} it runs with now cannot be read as a JSON object. Fix it first.");
            if (Own(inherited) is not null && ParseObject(inherited) is null)
                return new(field, $"{name} of '{target.Name}' cannot be read as a JSON object. Fix it first.");
        }
        return null;
    }

    // The servers without the entries a launch skips; one that keeping also names stays, to be patched over.
    private static string? Launched(string? servers, string? keeping = null)
    {
        if (ParseObject(servers) is not { } entries) return servers;
        var kept = ParseObject(keeping);
        foreach (var (name, entry) in entries.ToList())
            if (kept?.ContainsKey(name) != true
                && CustomMcpServers.Parse(new JsonObject { [name] = entry?.DeepClone() }.ToJsonString()).Count == 0)
                entries.Remove(name);
        return entries.ToJsonString();
    }

    private static string ModelName(string model) => Own(model) ?? "the CLI's default";

    // The merge patch that turns the defaults into the wanted value; null when there is nothing to patch.
    internal static string? Diff(string? defaults, string? wanted)
    {
        var patch = Patch(ParseObject(defaults) ?? new JsonObject(), ParseObject(wanted) ?? new JsonObject());
        return patch.Count == 0 ? null : patch.ToJsonString();
    }

    internal static JsonObject Patch(JsonObject from, JsonObject to)
    {
        var patch = new JsonObject();
        foreach (var (key, _) in from)
            if (!to.ContainsKey(key))
                patch[key] = null;
        foreach (var (key, value) in to)
        {
            var present = from.TryGetPropertyValue(key, out var old);
            if (present && JsonNode.DeepEquals(old, value)) continue;
            if (old is JsonObject oldObject && value is JsonObject newObject)
                patch[key] = Patch(oldObject, newObject);
            else
                patch[key] = value?.DeepClone();
        }
        return patch;
    }

    // Names only: an entry can hold a secret.
    private static IEnumerable<string> EntryChanges(string kind, string? before, string? after)
    {
        var old = ParseObject(before) ?? new JsonObject();
        var now = ParseObject(after) ?? new JsonObject();
        foreach (var key in old.Select(p => p.Key).Union(now.Select(p => p.Key)).Order(StringComparer.Ordinal))
        {
            if (!now.ContainsKey(key)) yield return $"{kind} '{key}' is removed";
            else if (!old.ContainsKey(key)) yield return $"{kind} '{key}' is added";
            else if (!JsonNode.DeepEquals(old[key], now[key])) yield return $"{kind} '{key}' changes";
        }
    }

    /// <summary>
    /// The first thing wrong with <paramref name="agent"/>'s own values, or with what they make of
    /// the provider defaults in <paramref name="providerConfig"/>; null when both are fine.
    /// </summary>
    public static SettingProblem? Problem(string? providerConfig, AiAgent agent, ExtraCliArgsRules rules)
        => Problems(providerConfig, agent, rules).FirstOrDefault();

    /// <summary>The first problem of each setting that has one.</summary>
    public static IEnumerable<SettingProblem> Problems(string? providerConfig, AiAgent agent, ExtraCliArgsRules rules)
    {
        var defaults = AiProviderConfig.Parse(providerConfig);

        if (Own(agent.CustomMcpServersJson) is { } servers && McpServersProblem(defaults.CustomMcpServersJson, servers) is { } serversProblem)
            yield return new(McpServersKey, serversProblem);

        if (Own(agent.OpencodeConfigJson) is { } opencode
            && JsonProblem("Custom OpenCode config", defaults.OpencodeConfigJson, opencode) is { } opencodeProblem)
            yield return new(OpencodeConfigKey, opencodeProblem);

        if (Own(agent.ExtraArgs) is { } extraArgs && ExtraArgsProblem(rules, defaults.ExtraArgs, extraArgs) is { } argsProblem)
            yield return new(ExtraArgsKey, argsProblem);
    }

    private static string? McpServersProblem(string? defaults, string own)
    {
        if (JsonProblem("Custom MCP servers", defaults, own) is { } problem) return problem;
        var merged = ParseObject(MergeJson(defaults, own))!;
        // Only the servers the agent names: a broken one it leaves alone is the provider's.
        foreach (var (name, _) in ParseObject(own)!)
        {
            if (!merged.ContainsKey(name) || string.Equals(name, "ild", StringComparison.OrdinalIgnoreCase)) continue;
            if (CustomMcpServers.Parse(new JsonObject { [name] = merged[name]?.DeepClone() }.ToJsonString()).Count == 0)
                return $"Custom MCP servers: '{name}' would have no command or supported http(s) address (SSE is not supported).";
        }
        return null;
    }

    private static string? ExtraArgsProblem(ExtraCliArgsRules rules, string? defaults, string own)
    {
        if (ExtraCliArgs.Validate(rules, own) is { } problem) return problem;
        if (ExtraCliArgs.Tokenize(defaults).Error is { } unreadable)
            return "Extra CLI arguments of the provider: " + unreadable;
        return ExtraCliArgs.Validate(rules, ExtraCliArgs.Merge(rules, defaults, own));
    }

    /// <summary>The model a launch of <paramref name="agent"/> ends up with; blank leaves it to the CLI.</summary>
    public static string EffectiveModel(AiAgent agent, AiProvider provider)
        => Own(agent.Model)
            // Pi takes a model from the config blob over the provider's.
            ?? (string.Equals(provider.Type, "pi", StringComparison.OrdinalIgnoreCase) ? AiProviderConfig.Parse(provider.Config).Model : null)
            ?? provider.Model;

    /// <summary>An agent's own value as stored: blank means it has none.</summary>
    public static string? Own(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string? JsonProblem(string field, string? defaults, string own)
    {
        if (ParseObject(own) is null) return $"{field} must be a JSON object.";
        return defaults is not null && ParseObject(defaults) is null
            ? $"{field} of the provider is not a JSON object, so nothing can be merged into it."
            : null;
    }

    internal static JsonObject? ParseObject(string? json)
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

    private static string MergeJson(string? defaults, string own)
    {
        var target = ParseObject(defaults) ?? new JsonObject();
        if (ParseObject(own) is { } patch) MergePatch(target, patch);
        return target.ToJsonString();
    }

    // JSON Merge Patch (RFC 7396).
    internal static void MergePatch(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            if (value is null)
                target.Remove(key);
            else if (value is JsonObject nested)
            {
                if (target[key] is not JsonObject existing)
                    target[key] = existing = new JsonObject();
                MergePatch(existing, nested);
            }
            else
                target[key] = value.DeepClone();
        }
    }
}
