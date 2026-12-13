using System.Reflection;
using ModelContextProtocol.Server;

namespace ILD.McpServer;

/// <summary>The tool classes an external-agent grant is served over HTTP: every one that does not need a run or a chat.</summary>
public static class ExternalAgentTools
{
    /// <summary>Parameters of served tools that name a run or a chat, which a grant has neither of.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> HiddenParameters { get; } =
        new Dictionary<string, IReadOnlyList<string>> { ["create_workitem"] = ["createdByLoopRunId"] };

    private static IEnumerable<Type> ToolClasses { get; } = typeof(ExternalAgentTools).Assembly.GetTypes()
        .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
        .OrderBy(t => t.FullName, StringComparer.Ordinal)
        .ToList();

    /// <summary>What every grant is offered.</summary>
    public static IReadOnlyList<Type> ToolTypes { get; } = ToolClasses
        .Where(t => t.GetCustomAttribute<RunOrChatScopedAttribute>() is null && t.GetCustomAttribute<GrantControlAttribute>() is null && t.GetCustomAttribute<RunOnlyAttribute>() is null)
        .ToList();

    /// <summary>What a grant with control of work is offered on top of <see cref="ToolTypes"/>.</summary>
    public static IReadOnlyList<Type> ControlToolTypes { get; } = ToolClasses
        .Where(t => t.GetCustomAttribute<GrantControlAttribute>() is not null)
        .ToList();

    /// <summary>What ILD's own run and chat agents get over stdio: everything except the control, grant-only, chat-control-only and run-only tools.</summary>
    public static IReadOnlyList<Type> RunAndChatToolTypes { get; } = ToolClasses
        .Where(t => t.GetCustomAttribute<GrantControlAttribute>() is null && t.GetCustomAttribute<GrantOnlyAttribute>() is null && t.GetCustomAttribute<ChatControlOnlyAttribute>() is null && t.GetCustomAttribute<RunOnlyAttribute>() is null)
        .ToList();

    /// <summary>What a run is served over stdio: <see cref="RunAndChatToolTypes"/> and the tools that read the run's own disk.</summary>
    public static IReadOnlyList<Type> RunToolTypes { get; } = [.. RunAndChatToolTypes, .. ToolClasses.Where(t => t.GetCustomAttribute<RunOnlyAttribute>() is not null)];

    /// <summary>What a chat is served over stdio: <see cref="RunAndChatToolTypes"/>, and the control tools when its turn was started with them (ILD_CHAT_CONTROL_TOOLS).</summary>
    public static IReadOnlyList<Type> ChatToolTypes(bool controlTools)
        => controlTools ? [.. RunAndChatToolTypes, .. ControlToolTypes, .. ChatControlOnlyToolTypes] : RunAndChatToolTypes;

    /// <summary>The classes only a chat started with the control tools is served: those that act on the chat itself (ADR-0043).</summary>
    public static IReadOnlyList<Type> ChatControlOnlyToolTypes { get; } = ToolClasses
        .Where(t => t.GetCustomAttribute<ChatControlOnlyAttribute>() is not null)
        .ToList();

    /// <summary>The names of the tools in the grant-only classes, which ILD's own run and chat agents are not served.</summary>
    public static IReadOnlySet<string> GrantOnlyToolNames { get; } = NamesOf(ToolClasses.Where(t => t.GetCustomAttribute<GrantOnlyAttribute>() is not null));

    /// <summary>The names of the tools in <see cref="ChatControlOnlyToolTypes"/>.</summary>
    public static IReadOnlySet<string> ChatControlOnlyToolNames { get; } = NamesOf(ChatControlOnlyToolTypes);

    /// <summary>The names of the tools only a run is served.</summary>
    public static IReadOnlySet<string> RunOnlyToolNames { get; } = NamesOf(ToolClasses.Where(t => t.GetCustomAttribute<RunOnlyAttribute>() is not null));

    /// <summary>The names of the tools in <see cref="ControlToolTypes"/>.</summary>
    public static IReadOnlySet<string> ControlToolNames { get; } = NamesOf(ControlToolTypes);

    public const string ControlGroup = "control";
    public const string AnswerGroup = "answer";
    public const string MergeGroup = "merge";
    public const string FollowGroup = "follow";

    /// <summary>The groups a chat may be listed control tools of, each decided by one permission or by the scope (ADR-0050).</summary>
    public static IReadOnlySet<string> AllGroups { get; } = new HashSet<string>([ControlGroup, AnswerGroup, MergeGroup, FollowGroup], StringComparer.Ordinal);

    /// <summary>The group a control or follow tool belongs to: the permission or scope that decides whether it is listed.</summary>
    public static string GroupOf(string toolName)
        => toolName == "merge_pull_request" ? MergeGroup
            : toolName.StartsWith("human_feedback_", StringComparison.Ordinal) ? AnswerGroup
            : ChatControlOnlyToolNames.Contains(toolName) ? FollowGroup
            : ControlGroup;

    private static HashSet<string> NamesOf(IEnumerable<Type> toolClasses) => toolClasses
        .SelectMany(t => t.GetMethods())
        .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name)
        .OfType<string>()
        .ToHashSet(StringComparer.Ordinal);
}
