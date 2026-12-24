using System.Text.Json.Nodes;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Data.Entities;

namespace ILD.Core.Services.Implementations.CliConfigure;

/// <summary>What a CLI's files hold that is not a setting ILD keeps, and why.</summary>
/// <param name="Value">What it holds, when it holds something.</param>
public sealed record CliNotKept(string Name, string Reason, JsonNode? Value = null);

/// <summary>What a CLI's files say, as the one JSON of its settings.</summary>
/// <param name="Settings">Under the CLI's own names, without what the CLI writes for itself and what ILD gave it to start.</param>
/// <param name="SessionModel">The model last picked for the session only, for a CLI that records it apart from the saved one.</param>
/// <param name="Others">What is not a setting, by name.</param>
/// <param name="ModelElsewhere">The saved model is another provider's than ILD's, so the settings say nothing of the model.</param>
public sealed record CliSettings(
    JsonObject Settings,
    string? SessionModel,
    IReadOnlyDictionary<string, CliNotKept> Others,
    bool ModelElsewhere = false);

/// <summary>What the CLI's terminal changed, against what it was given.</summary>
public sealed record CliChanges(string ProviderType, JsonObject Before, JsonObject After, IReadOnlyList<CliNotKept> NotKept)
{
    private const string SetByIld = "ILD sets this itself for every launch";

    /// <summary>The changes as a JSON Merge Patch (RFC 7396).</summary>
    public JsonObject Patch => AiAgentSettings.Patch(Before, After);

    public static CliChanges Between(CliSettings before, CliSettings after, AiProvider provider)
    {
        var settings = after.Settings.DeepClone().AsObject();
        var was = CliSettingsJson.Model(provider, before.Settings);
        if (after.ModelElsewhere)
        {
            foreach (var key in new[] { "model", "defaultModel", "defaultProvider" })
            {
                settings.Remove(key);
                if (before.Settings[key] is { } value) settings[key] = value.DeepClone();
            }
        }
        // A CLI that keeps a session's pick apart saves nothing for it, so the pick counts while the saved model is as it was.
        else if (after.SessionModel is { } picked && picked != before.SessionModel && picked != was
            && CliSettingsJson.Model(provider, settings) == was)
        {
            CliSettingsJson.SetModel(provider, settings, picked);
        }

        // What a launch would not be given is not saved, and is listed when the CLI changed it.
        var owned = CliSettingsJson.NotUsed(provider, before.Settings).ToDictionary(n => n.Name, n => n.Value);
        var notKept = before.Others.Keys.Union(after.Others.Keys)
            .Where(key => !Same(before.Others.GetValueOrDefault(key), after.Others.GetValueOrDefault(key)))
            .Select(key => after.Others.GetValueOrDefault(key) ?? before.Others[key])
            .Concat(CliSettingsJson.NotUsed(provider, settings)
                .Where(n => !owned.TryGetValue(n.Name, out var old) || !JsonNode.DeepEquals(old, n.Value))
                .Select(n => new CliNotKept(n.Name, SetByIld, n.Value)))
            .OrderBy(n => n.Name, StringComparer.Ordinal)
            .ToList();

        return new CliChanges(provider.Type, Kept(provider, before.Settings), Kept(provider, settings), notKept);
    }

    // Without ILD's entry for its provider's server, what held only that goes too, so its absence is no change.
    private static JsonObject Kept(AiProvider provider, JsonObject settings)
    {
        var kept = CliSettingsJson.WithoutIldOwned(provider, settings);
        if (CliSettingsJson.ModelProvider(provider) is { } id && kept["provider"] is JsonObject providers && providers[id] is JsonObject own)
        {
            if (own["options"] is JsonObject { Count: 0 }) own.Remove("options");
            if (own.Count == 0) providers.Remove(id);
            if (providers.Count == 0) kept.Remove("provider");
        }
        return kept;
    }

    private static bool Same(CliNotKept? a, CliNotKept? b) => a is not null && b is not null && JsonNode.DeepEquals(a.Value, b.Value);
}
