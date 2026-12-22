namespace ILD.WorkItemServer.Domain;

/// <summary>
/// How a work item overrides the AI agent its AI nodes run against.
/// <see cref="None"/> leaves each node's own agent choice untouched;
/// <see cref="OverrideDefault"/> only replaces nodes that fell back to the
/// configured default agent (a node pinned to a specific agent in the
/// loop is left alone); <see cref="OverrideAll"/> replaces every AI node's
/// agent regardless of what the loop pinned.
/// </summary>
public enum AiProviderOverrideMode
{
    None = 0,
    OverrideDefault = 1,
    OverrideAll = 2,
}
