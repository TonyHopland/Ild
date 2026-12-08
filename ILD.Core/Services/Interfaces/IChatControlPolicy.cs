namespace ILD.Core.Services.Interfaces;

/// <summary>
/// Whether a chat may fully control a work item (ADR-0042). The one place that answers it, for
/// the tools that give a chat more than create and propose. The chat's level and controlled list
/// are read from its rows at every call: nothing about them is in the agent's token, so a change
/// the operator makes holds from the next check, also for a turn already running.
/// </summary>
public interface IChatControlPolicy
{
    /// <summary>
    /// True when the caller is a chat that controls <paramref name="workItem"/>: at level 2 one the chat created
    /// or has on its list, at level 3 any. False for level 1, for a chat that no longer exists, and for any caller
    /// that is not a chat — a run or a grant created nothing "own" to a chat, and a person needs no chat's leave.
    /// </summary>
    Task<bool> MayControlAsync(AgentCaller caller, WorkItemView workItem);

    /// <summary>
    /// True unless the caller is a chat whose operator has turned off creating work items, at whatever level.
    /// False for a chat that no longer exists; true for any caller that is not a chat, which this setting does not limit.
    /// </summary>
    Task<bool> MayCreateWorkItemsAsync(AgentCaller caller);
}
