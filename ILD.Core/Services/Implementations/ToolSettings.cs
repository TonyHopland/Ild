using System.Globalization;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

/// <summary>What a person saved on Settings → Tools; null where nothing was saved, so that the environment's value holds.</summary>
public sealed record SavedToolSettings(
    bool? ToolsAutoUpdate = null, int? ToolsWaitDays = null, bool? AgentsAutoUpdate = null, int? AgentsWaitDays = null,
    int? LanguagesWaitDays = null, int? UnusedDays = null)
{
    public static async Task<SavedToolSettings> ReadAsync(IAppSettingStore store, CancellationToken ct)
    {
        var saved = (await store.GetAllAsync(ct)).ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal);
        bool? Flag(string key) => saved.TryGetValue(key, out var value) && bool.TryParse(value, out var on) ? on : null;
        int? Days(string key, int max) => saved.TryGetValue(key, out var value)
            && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var days) && days <= max ? days : null;
        return new SavedToolSettings(
            Flag(AppSettingKeys.ToolsAutoUpdate), Days(AppSettingKeys.ToolsWaitDays, AppSettingKeys.MaxToolWaitDays),
            Flag(AppSettingKeys.AgentsAutoUpdate), Days(AppSettingKeys.AgentsWaitDays, AppSettingKeys.MaxToolWaitDays),
            Days(AppSettingKeys.LanguagesWaitDays, AppSettingKeys.MaxToolWaitDays), Days(AppSettingKeys.ToolsUnusedDays, AppSettingKeys.MaxToolsUnusedDays));
    }
}

/// <summary>The settings of Settings → Tools in effect: what a person saved, else what the environment gives.</summary>
/// <param name="store">The toolchain store's settings as the environment gives them.</param>
/// <param name="environment">Says which variables are set.</param>
public sealed class ToolSettings(ToolchainStoreSettings store, AgentUpdateOptions agents, Func<string, string?> environment)
{
    private static readonly Dictionary<string, string> Variables = new(StringComparer.Ordinal)
    {
        [AppSettingKeys.ToolsAutoUpdate] = RunHostOptions.ToolchainsRefreshSetting,
        [AppSettingKeys.ToolsWaitDays] = RunHostOptions.ToolchainsMinReleaseAgeSetting,
        [AppSettingKeys.AgentsWaitDays] = AgentUpdateOptions.CooldownDaysVariable,
        [AppSettingKeys.LanguagesWaitDays] = RunHostOptions.ToolchainsMinReleaseAgeSetting,
        [AppSettingKeys.ToolsUnusedDays] = RunHostOptions.ToolchainsUnusedSetting,
    };

    public static IReadOnlyList<string> Keys { get; } =
    [
        AppSettingKeys.ToolsAutoUpdate, AppSettingKeys.ToolsWaitDays, AppSettingKeys.AgentsAutoUpdate,
        AppSettingKeys.AgentsWaitDays, AppSettingKeys.LanguagesWaitDays, AppSettingKeys.ToolsUnusedDays,
    ];

    /// <summary>Whether the languages and repository tools follow newer versions, which only the environment turns off.</summary>
    public bool FollowsNewVersions => store.Refresh is not null;

    public bool ToolsAutoUpdate(SavedToolSettings saved) => store.ListedToolsRefresh(saved) is not null;

    public bool AgentsAutoUpdate(SavedToolSettings saved) => saved.AgentsAutoUpdate ?? true;

    /// <summary>0 when nothing is removed for going unused.</summary>
    public int UnusedDays(SavedToolSettings saved) => (int)(store.UnusedWith(saved)?.TotalDays ?? 0);

    /// <summary>The value of one of <see cref="Keys"/> in effect, as a setting holds it.</summary>
    public string Value(string key, SavedToolSettings saved) => key switch
    {
        AppSettingKeys.ToolsAutoUpdate => Text(ToolsAutoUpdate(saved)),
        AppSettingKeys.ToolsWaitDays => Text(store.ListedToolsWait(saved)),
        AppSettingKeys.AgentsAutoUpdate => Text(AgentsAutoUpdate(saved)),
        AppSettingKeys.AgentsWaitDays => Text(saved.AgentsWaitDays ?? agents.CooldownDays),
        AppSettingKeys.LanguagesWaitDays => Text(store.LanguagesWait(saved)),
        AppSettingKeys.ToolsUnusedDays => Text(UnusedDays(saved)),
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, null),
    };

    /// <summary>By setting, the environment variables that are set but give another value than the saved one that holds.</summary>
    public IReadOnlyDictionary<string, string> Overridden(SavedToolSettings saved)
        => Variables.Where(v => !string.IsNullOrWhiteSpace(environment(v.Value)) && Value(v.Key, saved) != Value(v.Key, new SavedToolSettings()))
            .ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);

    private static string Text(bool on) => on ? "true" : "false";

    private static string Text(int days) => days.ToString(CultureInfo.InvariantCulture);
}
