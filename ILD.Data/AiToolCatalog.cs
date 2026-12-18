using ILD.Data.DTOs;

namespace ILD.Data;

public static class AiToolCatalog
{
    public const string Read = "read";
    public const string Write = "write";
    public const string Execute = "execute";
    public const string Ild = "ild";

    /// <summary>
    /// Chat-only: lets a regular chat clone any repository (ADR-0014). Not in any
    /// adapter's supported tools, so loops never get it; <c>ChatService.StartAsync</c>
    /// adds it to a chat's allowlist beside <see cref="Ild"/>.
    /// </summary>
    public const string Repositories = "repositories";

    /// <summary>The tools every chat starts with, whatever its client sends; its provider type keeps those it supports.</summary>
    public static readonly IReadOnlyList<string> ChatTools = [Read, Write, Execute, Ild];

    private static readonly AiToolDefinition IldTool =
        new(Ild, "Ild", "Use ILD-specific tools such as work item and loop APIs.");

    /// <summary>Workspace read/write/execute plus ILD's own tools, all on by default.</summary>
    public static readonly IReadOnlyList<AiToolDefinition> DefaultTools =
    [
        new(Read, "Read", "Read files and inspect the workspace."),
        new(Write, "Write", "Edit and create files in the workspace."),
        new(Execute, "Execute", "Run shell commands in the workspace."),
        IldTool,
    ];

    /// <summary>Only ILD's own tools, for a CLI whose workspace tools ILD cannot turn on or off.</summary>
    public static readonly IReadOnlyList<AiToolDefinition> IldOnlyTools = [IldTool];

    /// <summary>The keys of a session's persisted tool allowlist (<c>ChatSession.ToolAllowlistCsv</c>).</summary>
    public static string[] ParseAllowlist(string toolAllowlistCsv)
        => toolAllowlistCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static IReadOnlyList<string> GetDefaultToolKeys(AgentAdapterTraits traits)
        => traits.SupportedTools
            .Where(tool => tool.DefaultEnabled)
            .Select(tool => tool.Key)
            .ToArray();

    /// <summary>
    /// The supported keys of <paramref name="selectedToolKeys"/>. A null selection
    /// gets the type's defaults, and so does one left empty once unsupported keys
    /// are dropped, unless <see cref="AgentAdapterTraits.EmptyToolSelectionMeansNone"/>.
    /// </summary>
    public static IReadOnlyList<string> NormalizeSelectedToolKeys(AgentAdapterTraits traits, IEnumerable<string?>? selectedToolKeys)
    {
        if (traits.SupportedTools.Count == 0)
            return Array.Empty<string>();

        if (selectedToolKeys is null)
            return GetDefaultToolKeys(traits);

        var supportedKeys = new HashSet<string>(traits.SupportedTools.Select(tool => tool.Key), StringComparer.OrdinalIgnoreCase);
        var requested = selectedToolKeys
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Select(key => key!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(supportedKeys.Contains)
            .ToArray();

        return requested.Length > 0 || traits.EmptyToolSelectionMeansNone
            ? requested
            : GetDefaultToolKeys(traits);
    }
}
