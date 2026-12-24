using System.Text.Json.Nodes;
using Tomlyn;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Security;

namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>A setting the API names by <paramref name="Field"/>, and what is wrong with it.</summary>
public sealed record SettingProblem(string Field, string Message);

/// <summary>
/// The one place an agent's own values are laid over its provider's defaults (ADR-0054).
/// Adapters are given the result and know nothing of the two tiers.
/// </summary>
public static class AiAgentSettings
{
    public const string SettingsKey = "settings";
    private const string ExtraArgsKey = "extraArgs";

    /// <summary>
    /// The provider <paramref name="agent"/> launches with: a copy EF never tracks, keeping
    /// the provider's id and name, with the merged settings and the model they name. A setting the agent has
    /// no value for is the provider's, untouched.
    /// </summary>
    public static AiProvider Merge(AiAgent agent, ExtraCliArgsRules rules)
    {
        var provider = agent.AiProvider
            ?? throw new InvalidOperationException($"AI agent {agent.Id} was loaded without its provider");
        var config = provider.Config;
        // What cannot be decrypted is carried as it is, for the launch to be refused.
        if (Own(agent.ExtraArgs) is { } extraArgs && !SecretProtector.IsSealed(config))
            config = AiProviderConfig.WithField(config, ExtraArgsKey, ExtraCliArgs.Merge(rules, AiProviderConfig.Parse(config).ExtraArgs, extraArgs));
        var settings = MergedSettings(provider, agent);

        return new AiProvider
        {
            Id = provider.Id,
            Name = provider.Name,
            Type = provider.Type,
            BaseUrl = provider.BaseUrl,
            ApiKey = provider.ApiKey,
            Parallelism = provider.Parallelism,
            Config = config,
            Settings = SecretProtector.IsSealed(provider.Settings) ? provider.Settings
                : SecretProtector.IsSealed(agent.Settings) ? agent.Settings
                : CliSettingsJson.Serialize(settings),
            Model = CliSettingsJson.Model(provider, settings),
            CreatedAt = provider.CreatedAt,
            UpdatedAt = provider.UpdatedAt,
        };
    }

    /// <summary><paramref name="provider"/>'s settings with the agent's merged over them.</summary>
    public static JsonObject MergedSettings(AiProvider provider, AiAgent? agent = null)
    {
        var settings = CliSettingsJson.Parse(provider.Settings);
        if (CliSettingsJson.TryParse(agent?.Settings) is { } own)
            MergePatch(settings, own);
        return settings;
    }

    /// <summary>
    /// <paramref name="agent"/> as it would be under <paramref name="target"/>: the smallest own values that keep
    /// what it runs with, and a line for each thing the merge rules cannot keep.
    /// </summary>
    public static (AiAgent Moved, IReadOnlyList<string> Changes) Rebase(AiAgent agent, AiProvider target, ExtraCliArgsRules rules)
    {
        var from = agent.AiProvider!;
        var running = Merge(agent, rules);
        var before = CliSettingsJson.Parse(running.Settings);
        if (string.Equals(target.Type, "opencode", StringComparison.OrdinalIgnoreCase))
            CliSettingsJson.RenameOpenCodeProvider(before, CliSettingsJson.ModelProvider(from)!, CliSettingsJson.ModelProvider(target)!);
        var beforeArgs = AiProviderConfig.Parse(running.Config).ExtraArgs;
        var moved = new AiAgent
        {
            Id = agent.Id,
            AiProviderId = target.Id,
            AiProvider = target,
            Name = agent.Name,
            Settings = Diff(target.Settings, before.ToJsonString()),
            ExtraArgs = ExtraCliArgs.Rebase(rules, beforeArgs, AiProviderConfig.Parse(target.Config).ExtraArgs),
        };

        var after = Merge(moved, rules);
        var changes = new List<string>();
        if (after.Model != running.Model)
            changes.Add($"Model: {ModelName(running.Model)} → {ModelName(after.Model)}");
        var kept = CliSettingsJson.Parse(after.Settings);
        changes.AddRange(Changed(before, kept, "").Select(path => $"Setting '{path}' changes"));
        changes.AddRange(ExtraCliArgs.Changes(rules, beforeArgs, AiProviderConfig.Parse(after.Config).ExtraArgs));
        return (moved, changes);
    }

    // Names only: a value can be a secret.
    private static IEnumerable<string> Changed(JsonObject before, JsonObject after, string prefix)
    {
        foreach (var key in before.Select(p => p.Key).Union(after.Select(p => p.Key)).Order(StringComparer.Ordinal))
        {
            if (before[key] is JsonObject old && after[key] is JsonObject now)
                foreach (var path in Changed(old, now, $"{prefix}{key}."))
                    yield return path;
            else if (!JsonNode.DeepEquals(before[key], after[key]))
                yield return prefix + key;
        }
    }

    private static string ModelName(string model) => Own(model) ?? "the CLI's default";

    // The merge patch that turns the defaults into the wanted value; null when there is nothing to patch.
    public static string? Diff(string? defaults, string? wanted)
        => CliSettingsJson.Serialize(Patch(CliSettingsJson.Parse(defaults), CliSettingsJson.Parse(wanted)));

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

    /// <summary>
    /// The first thing wrong with <paramref name="agent"/>'s own values, or with what they make of
    /// <paramref name="provider"/>'s defaults; null when both are fine.
    /// </summary>
    public static SettingProblem? Problem(AiProvider provider, AiAgent agent, ExtraCliArgsRules rules)
        => Problems(provider, agent, rules).FirstOrDefault();

    /// <summary>The first problem of each setting that has one.</summary>
    public static IEnumerable<SettingProblem> Problems(AiProvider provider, AiAgent agent, ExtraCliArgsRules rules)
    {
        if (Own(agent.Settings) is not null && !SecretProtector.IsSealed(agent.Settings) && SettingsProblem(provider, agent) is { } settingsProblem)
            yield return new(SettingsKey, settingsProblem);

        var defaults = AiProviderConfig.Parse(provider.Config);
        if (Own(agent.ExtraArgs) is { } extraArgs && ExtraArgsProblem(rules, defaults.ExtraArgs, extraArgs) is { } argsProblem)
            yield return new(ExtraArgsKey, argsProblem);
    }

    private static string? SettingsProblem(AiProvider provider, AiAgent agent)
    {
        if (CliSettingsJson.TryParse(agent.Settings) is not { } own) return "Settings must be a JSON object.";
        if (Own(provider.Settings) is not null && !SecretProtector.IsSealed(provider.Settings) && CliSettingsJson.TryParse(provider.Settings) is null)
            return "The provider's settings are not a JSON object, so nothing can be merged into them.";
        var merged = MergedSettings(provider, agent);
        var servers = CliSettingsJson.Servers(provider.Type, merged);
        // Only the servers the agent names: a broken one it leaves alone is the provider's.
        foreach (var (name, _) in CliSettingsJson.Servers(provider.Type, own))
            if (servers[name] is JsonObject server && !Startable(server))
                return $"MCP server '{name}' would have no command and no address.";
        return CliProblem(provider.Type, merged);
    }

    private static bool Startable(JsonObject server)
        => server.ContainsKey("command") || server.ContainsKey("url") || server.ContainsKey("serverUrl")
            || server.ContainsKey("enabled") || server.ContainsKey("disabled");

    /// <summary>Why <paramref name="settings"/> cannot be written into the CLI's own files; null when they can.</summary>
    public static string? CliProblem(string providerType, JsonObject settings)
    {
        if (!string.Equals(providerType, "codex", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            CodexToml.FromJson(settings);
            return null;
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
        catch (TomlException)
        {
            // Its message can quote a value, which may be a secret.
            return "Codex's settings cannot be written as TOML.";
        }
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
        => CliSettingsJson.Model(provider, MergedSettings(provider, agent));

    /// <summary>An agent's own value as stored: blank means it has none.</summary>
    public static string? Own(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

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
