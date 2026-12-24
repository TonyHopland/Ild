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
        // Named for whoever holds what is wrong, so a provider's is said once and not again for each of its agents.
        string Holder(bool providers) => providers || agent is null ? provider.Name : agent.Name;
        if (SecretProtector.IsSealed(provider.ApiKey))
            return $"The API key of '{provider.Name}' cannot be decrypted with the current ILD_SECRET_KEY, so nothing is started. Restore that key, or enter the API key again.";

        var providersSealed = SecretProtector.IsSealed(provider.Settings) || SecretProtector.IsSealed(provider.Config);
        if (providersSealed || SecretProtector.IsSealed(agent?.Settings))
            return $"The stored settings of '{Holder(providersSealed)}' cannot be decrypted with the current ILD_SECRET_KEY, so nothing is started. Restore that key, or set them again.";
        if (!string.Equals(provider.Type, "claude-code", StringComparison.OrdinalIgnoreCase)) return null;

        var providersArgument = NamesSettings(AiProviderConfig.Parse(provider.Config).ExtraArgs);
        if (providersArgument || NamesSettings(agent?.ExtraArgs))
            return $"The extra CLI arguments of '{Holder(providersArgument)}' have --settings, which would replace the settings ILD gives Claude Code, so nothing is started. Remove it, and put what it set in the settings JSON.";
        if (DeniesEverything(AiAgentSettings.MergedSettings(provider, agent)))
            return $"A permission rule '*' of '{Holder(DeniesEverything(AiAgentSettings.MergedSettings(provider)))}' would also switch off ILD's own tools, so nothing is started. Name the tools it is meant for instead.";
        return null;
    }

    private static bool NamesSettings(string? extraArgs)
        => ExtraCliArgs.Tokenize(extraArgs).Tokens.Any(t => t == "--settings" || t.StartsWith("--settings=", StringComparison.Ordinal));

    private static bool DeniesEverything(JsonObject settings)
        => settings["permissions"] is JsonObject permissions
            && new[] { "deny", "ask" }.Any(list => permissions[list] is JsonArray rules && rules.Any(r => CliSettingsJson.Text(r) == "*"));
}
