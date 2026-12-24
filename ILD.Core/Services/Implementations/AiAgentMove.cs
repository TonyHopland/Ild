using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.CliConfigure;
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
        if ((CliSave.UnreadableForMove(agent.AiProvider!, agent) ?? CliSave.UnreadableForMove(target)) is { } unreadable) return new(moved, [], unreadable);
        return new(
            moved,
            [.. settings, .. ProviderChanges(agent.AiProvider!, target), .. NetworkChanges(agent.AiProviderId, target.Id, networkRules)],
            AiAgentSettings.Problem(target, moved, rules));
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
