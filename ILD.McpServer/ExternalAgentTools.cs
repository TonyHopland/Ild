using System.Reflection;
using ModelContextProtocol.Server;

namespace ILD.McpServer;

/// <summary>The tool classes each kind of caller is served, and which of their tools are listed (ADR-0050).</summary>
public static class ExternalAgentTools
{
    /// <summary>Parameters of served tools that name a run or a chat, which a grant has neither of.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> HiddenParameters { get; } =
        new Dictionary<string, IReadOnlyList<string>> { ["create_workitem"] = ["createdByLoopRunId"] };

    private static IEnumerable<Type> ToolClasses { get; } = typeof(ExternalAgentTools).Assembly.GetTypes()
        .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
        .OrderBy(t => t.FullName, StringComparer.Ordinal)
        .ToList();

    /// <summary>What a grant is offered over HTTP: every class that does not need a run or a chat.</summary>
    public static IReadOnlyList<Type> ToolTypes { get; } = ToolClasses
        .Where(t => t.GetCustomAttribute<RunOrChatScopedAttribute>() is null && t.GetCustomAttribute<RunOnlyAttribute>() is null)
        .ToList();

    /// <summary>What both a run and a chat get over stdio: everything except the classes only an actor, only a grant or only a run is served.</summary>
    public static IReadOnlyList<Type> RunAndChatToolTypes { get; } = ToolClasses
        .Where(t => t.GetCustomAttribute<ActorOnlyAttribute>() is null && t.GetCustomAttribute<GrantOnlyAttribute>() is null && t.GetCustomAttribute<RunOnlyAttribute>() is null)
        .ToList();

    /// <summary>What a run is served over stdio: <see cref="RunAndChatToolTypes"/> and the tools that read the run's own disk.</summary>
    public static IReadOnlyList<Type> RunToolTypes { get; } = [.. RunAndChatToolTypes, .. ToolClasses.Where(t => t.GetCustomAttribute<RunOnlyAttribute>() is not null)];

    /// <summary>What a chat is served over stdio: <see cref="RunAndChatToolTypes"/> and the classes of an actor's tools. Which of their tools are listed follows the chat's permissions.</summary>
    public static IReadOnlyList<Type> ChatToolTypes { get; } = [.. RunAndChatToolTypes, .. ToolClasses.Where(t => t.GetCustomAttribute<ActorOnlyAttribute>() is not null)];

    /// <summary>The names of the tools in the grant-only classes, which ILD's own run and chat agents are not served.</summary>
    public static IReadOnlySet<string> GrantOnlyToolNames { get; } = NamesOf(ToolClasses.Where(t => t.GetCustomAttribute<GrantOnlyAttribute>() is not null));

    /// <summary>The names of the tools only a run is served.</summary>
    public static IReadOnlySet<string> RunOnlyToolNames { get; } = NamesOf(ToolClasses.Where(t => t.GetCustomAttribute<RunOnlyAttribute>() is not null));

    /// <summary>The permission that decides each tool whose calls one decides (<see cref="ToolPermissionAttribute"/>), by tool name.</summary>
    public static IReadOnlyDictionary<string, string> PermissionOf { get; } = ToolClasses
        .SelectMany(t => t.GetMethods())
        .Select(m => (Name: m.GetCustomAttribute<McpServerToolAttribute>()?.Name, Permission: m.GetCustomAttribute<ToolPermissionAttribute>()?.Permission))
        .Where(m => m.Name is not null && m.Permission is not null)
        .ToDictionary(m => m.Name!, m => m.Permission!, StringComparer.Ordinal);

    /// <summary>The permissions and scope a chat or a grant may be listed tools of.</summary>
    public static IReadOnlySet<string> AllGroups { get; } = PermissionOf.Values.ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Whether the tool is listed to an actor whose permissions that are not off are <paramref name="groups"/>: a tool no permission decides
    /// always is, one a permission decides only while that permission is not off, since every call would be refused. The API checks every call.
    /// </summary>
    public static bool IsListed(string toolName, IEnumerable<string> groups)
        => !PermissionOf.TryGetValue(toolName, out var permission) || groups.Contains(permission);

    private static HashSet<string> NamesOf(IEnumerable<Type> toolClasses) => toolClasses
        .SelectMany(t => t.GetMethods())
        .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name)
        .OfType<string>()
        .ToHashSet(StringComparer.Ordinal);
}
