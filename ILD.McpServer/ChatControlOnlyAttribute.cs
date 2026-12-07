namespace ILD.McpServer;

/// <summary>
/// Marks a tool class only a chat started with the control tools is served (ADR-0043): it acts on the calling chat itself, so a run
/// and a grant never get it, and a chat at level 1 does not see it. The listing only; the agent API checks the chat's level when the call is made.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ChatControlOnlyAttribute : Attribute;
