namespace ILD.McpServer;

/// <summary>
/// Marks a tool class that only an actor is served: an external-agent grant or a chat. ILD's own run agents never get it, since
/// they do not start, queue, reorder, merge or stop other work, and no person asks them how ILD works. Which of its tools are listed is decided by each tool's
/// <see cref="ToolPermissionAttribute"/>; the agent API checks every call.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ActorOnlyAttribute : Attribute;
