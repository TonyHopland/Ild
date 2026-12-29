namespace ILD.Core.Documentation;

/// <summary>A section of the Settings page, as the UI names it, and the <see cref="UserDocumentation"/> topic about it.</summary>
public sealed record SettingsSection(string Label, string Topic);

/// <summary>Every Settings section by its id in the URL. A repository rule holds this to the UI's own list.</summary>
public static class SettingsSections
{
    public static IReadOnlyDictionary<string, SettingsSection> All { get; } = new Dictionary<string, SettingsSection>(StringComparer.Ordinal)
    {
        ["ild"] = new("General", "settings#general"),
        ["repositories"] = new("Repositories", "settings#repositories"),
        ["ai-providers"] = new("AI Providers", "configuration#ai-provider-configuration"),
        ["user"] = new("User", "settings#user"),
        ["network"] = new("Network", "configuration#agent-network-limits"),
        ["package-feeds"] = new("Package feeds", "configuration#package-feeds"),
        ["agent-instructions"] = new("Agent instructions", "configuration#agent-instructions"),
        ["tools"] = new("Tools", "configuration#tools"),
        ["logging"] = new("Logging", "settings#logging"),
        ["global-variables"] = new("Global variables", "settings#global-variables"),
        ["work-item-server"] = new("WorkItem Server", "settings#workitem-server"),
        ["storage"] = new("Storage", "settings#storage"),
        ["ai-access"] = new("Share with an AI", "configuration#external-agents"),
    };
}
