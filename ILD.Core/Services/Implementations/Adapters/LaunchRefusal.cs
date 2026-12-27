using System.Text.Json.Nodes;
using ILD.Data.Entities;
using ILD.Data.Security;

namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>Why nothing is started for a provider or agent: it would run without what the user set, rules that hold it back among them.</summary>
public static class LaunchRefusal
{
    /// <param name="provider">The provider, or the one <see cref="AiAgentSettings.Merge"/> made for a launch.</param>
    /// <param name="agent">The agent whose own values are laid over it; null when they already are, or there is none.</param>
    public static string? Of(AiProvider provider, AiAgent? agent = null)
    {
        if (provider.LaunchRefused is { } merged) return merged;
        if (UsesApiKey(provider.Type) && SecretProtector.IsSealed(provider.ApiKey))
            return $"The API key of '{provider.Name}' cannot be decrypted with the current ILD_SECRET_KEY, so nothing is started. Restore that key, or enter the API key again.";
        if (CannotRead(provider, agent) is { } unread) return unread;

        var providersOld = LegacySettingsConversion.HeldBack(provider);
        if (providersOld || agent is not null && LegacySettingsConversion.HeldBack(agent))
            return $"Settings of '{Holder(provider, agent, providersOld)}' from before the update are not converted, so nothing is started. Save its settings, or dismiss its message to go on without them.";
        if (!string.Equals(provider.Type, "claude-code", StringComparison.OrdinalIgnoreCase)) return null;

        var providersArgument = NamesSettings(AiProviderConfig.Parse(provider.Config).ExtraArgs);
        if (providersArgument || NamesSettings(agent?.ExtraArgs))
            return $"The extra CLI arguments of '{Holder(provider, agent, providersArgument)}' have --settings, which would replace the settings ILD gives Claude Code, so nothing is started. Remove it, and put what it set in the settings JSON.";
        if (BroadRules(AiAgentSettings.MergedSettings(provider, agent)).FirstOrDefault() is { } rule)
            return $"The permission rule '{rule}' of '{Holder(provider, agent, BroadRules(AiAgentSettings.MergedSettings(provider)).Contains(rule))}' would also switch off ILD's own tools, so nothing is started. Name the tools or servers it is meant for instead.";
        return null;
    }

    /// <summary>What says a provider still carries a CLI path no page can change.</summary>
    public static string CustomCliPath(string providerName)
        => $"{providerName} still has a custom CLI path from an older version, which can't be changed here. Add a new provider of this type and delete this one.";

    /// <summary>Why the stored settings of a provider or agent cannot be read; null when they can.</summary>
    public static string? CannotRead(AiProvider provider, AiAgent? agent = null)
    {
        var providersSealed = SecretProtector.IsSealed(provider.Settings) || SecretProtector.IsSealed(provider.Config);
        return providersSealed || SecretProtector.IsSealed(agent?.Settings)
            ? $"The stored settings of '{Holder(provider, agent, providersSealed)}' cannot be decrypted with the current ILD_SECRET_KEY, so nothing is started. Restore that key, or set them again."
            : null;
    }

    // Named for whoever holds what is wrong, so a provider's is said once and not again for each of its agents.
    private static string Holder(AiProvider provider, AiAgent? agent, bool providers)
        => providers || agent is null ? provider.Name : agent.Name;

    // Codex and Copilot sign in through their CLI: a key left from an earlier type is never used.
    private static bool UsesApiKey(string type)
        => type.ToLowerInvariant() is "claude-code" or "opencode" or "pi" or "agy";

    private static bool NamesSettings(string? extraArgs)
        => ExtraCliArgs.Tokenize(extraArgs).Tokens.Any(t => t == "--settings" || t.StartsWith("--settings=", StringComparison.Ordinal));

    private static IEnumerable<string> BroadRules(JsonObject settings)
        => settings["permissions"] is not JsonObject permissions ? []
            : new[] { "deny", "ask" }
                .SelectMany(list => permissions[list] as JsonArray ?? [])
                .Select(CliSettingsJson.Text)
                .OfType<string>()
                .Where(CliSettingsJson.SwitchesOffMore);
}
