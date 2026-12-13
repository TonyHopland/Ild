using ILD.Core.Services.Remote;
using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>What an actor (a chat or an external-agent grant) asks to do (ADR-0047, ADR-0050).</summary>
public enum ActorAction
{
    CreateWorkItem,
    ControlRuns,
    AnswerRun,
    ChangeGlobalVariable,
    ChangeLoopTemplate,

    /// <summary>The next four are acts on a work item: <c>actOnWorkItems</c> and the item's permission of the same name decide.</summary>
    Edit,
    PrComment,
    IssueComment,
    Merge,
}

public enum ActorDecisionKind
{
    /// <summary>The caller is not a chat or a grant, so the actor permissions do not apply to it.</summary>
    NotAnActor,

    /// <summary>Off, or no such actor or item: nothing is done and no request is made.</summary>
    Refuse,

    /// <summary>The call becomes a request a person decides.</summary>
    Request,

    Act,
}

/// <param name="Actor">Who the act is recorded under, for the acts that need one (control, answer and merge); null otherwise.</param>
public sealed record ActorDecision(ActorDecisionKind Kind, int StatusCode = 200, string? Error = null, WorkItemActor? Actor = null)
{
    public static readonly ActorDecision NotAnActor = new(ActorDecisionKind.NotAnActor);

    public static ActorDecision Refuse(int statusCode, string error) => new(ActorDecisionKind.Refuse, statusCode, error);
}

/// <summary>
/// The one place that answers whether a chat or a grant may do something (ADR-0050): Off refuses, Ask creates a request, Allow
/// acts. An act on a work item follows the item's own permission inside the actor's scope and becomes a request outside it.
/// The actor's row is read afresh at every call and nothing about it is in the agent's token, so an operator's change holds from
/// the next call, also for a turn already running.
/// </summary>
public interface IActorPolicy
{
    /// <summary><paramref name="item"/> is required for every action but the ones with no work item (create, variable, template).</summary>
    Task<ActorDecision> DecideAsync(AgentCaller caller, ActorAction action, WorkItemView? item = null);

    /// <summary>As above for the work item <paramref name="workItemId"/>, refused with 404 when it does not exist.</summary>
    Task<ActorDecision> DecideAsync(AgentCaller caller, ActorAction action, string workItemId);

    /// <summary>The caller's actor permissions, or null when it is not a chat or a grant, or no longer exists.</summary>
    Task<ActorPermissions?> PermissionsOfAsync(AgentCaller caller);

    /// <summary>Whether <paramref name="item"/> is inside the scope of the chat or grant <paramref name="permissions"/> belong to.</summary>
    Task<bool> InScopeAsync(AgentCaller caller, ActorPermissions permissions, WorkItemView item);
}
