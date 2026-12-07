namespace ILD.McpServer;

/// <summary>
/// Marks a tool class only an external-agent grant is served, at any level. ILD's own run and chat agents
/// are not: they are told what happens by the run itself, not by waiting on it.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class GrantOnlyAttribute : Attribute;
