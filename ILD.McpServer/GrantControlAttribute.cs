namespace ILD.McpServer;

/// <summary>
/// Marks a tool class that only an external-agent grant or a chat with control, answering or merging on may use (ADR-0050). ILD's own run and chat
/// agents never get it, and an HTTP caller sees each tool listed only while the permission that decides it is not off.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class GrantControlAttribute : Attribute;
