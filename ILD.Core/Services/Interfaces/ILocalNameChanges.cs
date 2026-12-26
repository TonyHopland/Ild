namespace ILD.Core.Services.Interfaces;

/// <summary>
/// Called after a change to the names of this ILD's loops or AI agents, which decide which work items it can start (ADR-0058).
/// None of these throws: the change itself is made already.
/// </summary>
public interface ILocalNameChanges
{
    /// <summary>Has the unfinished items that name the loop follow it, unless another loop here still has the old name.</summary>
    Task LoopRenamedAsync(string from, string to);

    /// <summary>As <see cref="LoopRenamedAsync"/>, for the AI agent items are pinned to.</summary>
    Task AgentRenamedAsync(string from, string to);

    /// <summary>Has the board and the scheduler look again at what can start.</summary>
    Task AnnounceAsync();
}
