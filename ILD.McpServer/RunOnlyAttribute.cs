namespace ILD.McpServer;

/// <summary>
/// Marks a tool class only a run agent is served. It reads or writes the agent's own disk, which an external-agent grant
/// served over HTTP would have read from the ILD server's, and a chat has no run to act for. The listing only; the agent
/// API refuses every caller that is not a run (ADR-0044).
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class RunOnlyAttribute : Attribute;
