namespace ILD.McpServer;

/// <summary>
/// Names the actor permission (or scope) that decides what a tool's call comes to (ADR-0050): the tool is listed to a chat or a grant only
/// while that permission is not off, since every call would be refused. A run has no actor permissions and lists its tools whatever the
/// operator set. The listing only: the agent API checks every call.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ToolPermissionAttribute(string permission) : Attribute
{
    public string Permission { get; } = permission;
}

/// <summary>The names of the permissions a tool can depend on; <c>ActorPermissions.ToolGroups()</c> in ILD.Data lists the ones that are on.</summary>
public static class ToolPermissions
{
    /// <summary>Act on work items: edit, comment on pull requests and issues, merge.</summary>
    public const string Act = "act";
    public const string Create = "create";
    public const string Control = "control";
    public const string Answer = "answer";
    public const string Variables = "variables";
    public const string Templates = "templates";

    /// <summary>Following work items is for a chat whose scope is not its own.</summary>
    public const string Follow = "follow";
}
