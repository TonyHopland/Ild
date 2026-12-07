using ILD.Core.Services.Remote;

namespace ILD.Core.Services.Interfaces;

/// <summary>What <see cref="IWorkControlPolicy"/> decided: an actor to act as, or a refusal with its status and reason.</summary>
public sealed record WorkControlDecision(WorkItemActor? Actor, int StatusCode, string? Error)
{
    public static WorkControlDecision Allow(WorkItemActor actor) => new(actor, 200, null);

    public static WorkControlDecision Refuse(int statusCode, string error) => new(null, statusCode, error);
}

/// <summary>
/// The one policy behind the control routes of the agent API (ADR-0037, ADR-0039, ADR-0042): who may queue, start, answer,
/// pause, stop and merge a work item. A grant with control of work may act on any item; a chat only as far as the level the
/// operator set for it covers, read at every call.
/// </summary>
public interface IWorkControlPolicy
{
    Task<WorkControlDecision> AuthorizeAsync(AgentCaller caller, string workItemId);
}
