using ILD.Core.Services.Remote;
using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>What an actor (a chat or an external-agent grant) asks to do (ADR-0047, ADR-0050).</summary>
public enum ActorAction
{
    CreateWorkItem,
    Edit,
    ControlRuns,
    AnswerRun,

    // Manage runs decides these, and then the item's own permission.
    PrComment,
    IssueComment,
    Merge,

    /// <summary>Approving the ask to open the pull request; the item's Open PR permission applies.</summary>
    OpenPr,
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

/// <summary>How deep a read of a work item goes (ADR-0050).</summary>
public enum ActorRead
{
    /// <summary>Its conversation, preview, pull request review, CI log, linked issue or attachments.</summary>
    Item,

    /// <summary>Its worktree: status, diff, files, search, log and commits.</summary>
    Worktree,
}

/// <summary>
/// The one place that answers whether a chat or a grant may do something (ADR-0050): Off refuses, Ask creates a request, Allow
/// acts. An act on a work item follows the item's own permission inside the actor's scope and becomes a request outside it.
/// The actor's row is read afresh at every call and nothing about it is in the agent's token, so an operator's change holds from
/// the next call, also for a turn already running.
/// </summary>
public interface IActorPolicy
{
    /// <summary><paramref name="item"/> is required for every action but create, which has no work item.</summary>
    Task<ActorDecision> DecideAsync(AgentCaller caller, ActorAction action, WorkItemView? item = null);

    /// <summary>As above for the work item <paramref name="workItemId"/>, refused with 404 when it does not exist.</summary>
    Task<ActorDecision> DecideAsync(AgentCaller caller, ActorAction action, string workItemId);

    /// <summary>
    /// Whether the caller may do an act on <paramref name="workItemId"/> that no request can stand in for, such as starting its preview or
    /// pulling its branch (ADR-0051): Manage runs Off refuses; a chat on Allow acts on any item; a chat on Ask or a grant acts inside its
    /// scope only. <paramref name="takingBackOwnWrite"/> is for taking back a pull request write the caller queued itself, whatever the scope. <paramref name="known"/> is the item when the caller already has it.
    /// </summary>
    Task<ActorDecision> DecideDirectAsync(AgentCaller caller, string workItemId, bool takingBackOwnWrite = false, WorkItemView? known = null);

    /// <summary>The caller's actor permissions, or null when it is not a chat or a grant, or no longer exists.</summary>
    Task<ActorPermissions?> PermissionsOfAsync(AgentCaller caller);

    /// <summary>Whether the caller is a chat whose operator-set override of work item permissions is on (ADR-0052); false for a grant.</summary>
    Task<bool> OverridesItemPermissionsAsync(AgentCaller caller);

    /// <summary>Whether <paramref name="item"/> is inside the scope of the chat or grant <paramref name="permissions"/> belong to.</summary>
    Task<bool> InScopeAsync(AgentCaller caller, ActorPermissions permissions, WorkItemView item);

    /// <summary>
    /// Null when the caller may read <paramref name="workItemId"/> as <paramref name="read"/>, else why not; the one gate every read
    /// route asks, whatever the actor permissions say, since no permission gates a read. A chat reads any item. A grant reads an item
    /// it created or one in its scope, and a worktree only inside scope selected or all, never for scope own. A run reaches its own
    /// item and the items it created. A user reads any. An unknown item passes, for the route to answer 404.
    /// </summary>
    Task<string?> ReadRefusalAsync(AgentCaller caller, ActorRead read, string workItemId);

    /// <summary>As above for an item the caller already has, which is not fetched again.</summary>
    Task<string?> ReadRefusalAsync(AgentCaller caller, ActorRead read, WorkItemView item);
}
