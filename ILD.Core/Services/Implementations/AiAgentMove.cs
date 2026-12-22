using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// What moving an agent to another provider of its type does: the own values it gets there, everything that
/// will be different for it, and why it cannot move when the merge there would break.
/// </summary>
public sealed record AiAgentMove(AiAgent Moved, IReadOnlyList<string> Changes, SettingProblem? Problem)
{
    public static AiAgentMove Plan(
        AiAgent agent, AiProvider target, ExtraCliArgsRules rules, IReadOnlyList<NetworkPolicyEntry> networkRules)
    {
        var (moved, settings) = AiAgentSettings.Rebase(agent, target, rules);
        if (AiAgentSettings.Unreadable(agent, target, rules) is { } unreadable) return new(moved, [], unreadable);
        return new(
            moved,
            [.. settings, .. OpenCodeIdChanges(agent, target, rules), .. ProviderChanges(agent.AiProvider!, target), .. NetworkChanges(agent.AiProviderId, target.Id, networkRules)],
            AiAgentSettings.Problem(target.Config, moved, rules));
    }

    // OpenCode knows the provider by an id made from its name, which the agent's own config may refer to.
    private static IEnumerable<string> OpenCodeIdChanges(AiAgent agent, AiProvider to, ExtraCliArgsRules rules)
    {
        if (!string.Equals(to.Type, "opencode", StringComparison.OrdinalIgnoreCase)) yield break;
        var oldId = OpenCodeAdapter.SanitizeProviderId(agent.AiProvider!.Name);
        var newId = OpenCodeAdapter.SanitizeProviderId(to.Name);
        var config = AiProviderConfig.Parse(AiAgentSettings.Merge(agent, rules).Config).OpencodeConfigJson;
        if (oldId != newId && config is not null && JsonNode.Parse(config) is JsonObject root && Refers(root, oldId))
            yield return $"OpenCode provider id: {oldId} → {newId}, so what the OpenCode config says about '{oldId}' no longer applies";

        // Its own entry under "provider", or a model named "id/model". ILD always writes the top-level models itself.
        static bool Refers(JsonObject config, string id)
            => (config["provider"] is JsonObject providers && providers.ContainsKey(id))
               || config.Any(p => p.Key is not ("model" or "small_model") && NamesModelOf(p.Key, p.Value, id));

        static bool NamesModelOf(string key, JsonNode? node, string id) => node switch
        {
            JsonObject o => o.Any(p => NamesModelOf(p.Key, p.Value, id)),
            JsonArray a => a.Any(n => NamesModelOf(key, n, id)),
            JsonValue v => key is "model" or "small_model"
                && v.TryGetValue<string>(out var text) && text.StartsWith(id + "/", StringComparison.Ordinal),
            _ => false,
        };
    }

    private static IEnumerable<string> ProviderChanges(AiProvider from, AiProvider to)
    {
        // The token is compared and never shown.
        if ((from.ApiKey ?? string.Empty) != (to.ApiKey ?? string.Empty))
            yield return string.IsNullOrEmpty(to.ApiKey)
                ? $"Sign-in: '{to.Name}' has no stored token"
                : $"Sign-in: the stored token of '{to.Name}' is used";
        if ((from.BaseUrl ?? string.Empty) != (to.BaseUrl ?? string.Empty))
            yield return $"Base URL: {Shown(from.BaseUrl)} → {Shown(to.BaseUrl)}";

        var oldConfig = AiProviderConfig.Parse(from.Config);
        var newConfig = AiProviderConfig.Parse(to.Config);
        if (oldConfig.BinaryPath != newConfig.BinaryPath)
            yield return $"Binary path: {Shown(oldConfig.BinaryPath)} → {Shown(newConfig.BinaryPath)}";
        if (oldConfig.Provider != newConfig.Provider)
            yield return $"Model provider: {Shown(oldConfig.Provider)} → {Shown(newConfig.Provider)}";
        if (oldConfig.Api != newConfig.Api)
            yield return $"API: {Shown(oldConfig.Api)} → {Shown(newConfig.Api)}";
        if (oldConfig.ApiKey != newConfig.ApiKey)
            yield return "The API key in the provider's config is different";
        if (from.Parallelism != to.Parallelism)
            yield return $"Shared parallel limit: {Limit(from.Parallelism)} → {Limit(to.Parallelism)}";

        static string Shown(string? value) => string.IsNullOrWhiteSpace(value) ? "none" : value;
        static string Limit(int limit) => limit > 0 ? limit.ToString() : "unlimited";
    }

    private static IEnumerable<string> NetworkChanges(Guid from, Guid to, IReadOnlyList<NetworkPolicyEntry> rules)
    {
        List<string> Of(Guid provider) => [.. rules
            .Where(r => r.AiProviderId == provider)
            .Select(r => $"{(r.ListKind == NetworkListKind.Whitelist ? "allow" : "block")} {r.Host}")
            .Order(StringComparer.Ordinal)];

        var old = Of(from);
        var now = Of(to);
        return old.Except(now).Select(r => $"Network rule no longer applies: {r}")
            .Concat(now.Except(old).Select(r => $"Network rule now applies: {r}"));
    }
}
