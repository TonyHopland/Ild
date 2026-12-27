using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using Microsoft.EntityFrameworkCore;

namespace ILD.Core.Services.Implementations;

/// <inheritdoc />
public sealed class ActorPolicy : IActorPolicy
{
    private readonly AppDbContext _db;
    private readonly IAgentSessionResolver _sessions;
    private readonly IWorkItemManager _workItems;

    public ActorPolicy(AppDbContext db, IAgentSessionResolver sessions, IWorkItemManager workItems)
    {
        _db = db;
        _sessions = sessions;
        _workItems = workItems;
    }

    public async Task<ActorDecision> DecideAsync(AgentCaller caller, ActorAction action, string workItemId)
        => await _workItems.GetWorkItemAsync(workItemId) is { } item
            ? await DecideAsync(caller, action, item)
            : caller.ChatSessionId is null && caller.GrantId is null
                ? ActorDecision.NotAnActor
                : ActorDecision.Refuse(404, $"Work item not found: {workItemId}");

    public async Task<ActorDecision> DecideAsync(AgentCaller caller, ActorAction action, WorkItemView? item = null)
    {
        if (await PermissionsOfAsync(caller) is not { } permissions)
            return caller.ChatSessionId is null && caller.GrantId is null
                ? ActorDecision.NotAnActor
                : ActorDecision.Refuse(403, caller.GrantId is null ? "This chat no longer exists." : "This grant no longer exists.");

        var state = StateOf(permissions, action);
        if (state == ActorPermissionState.Off)
            return ActorDecision.Refuse(403, OffMessage(action));

        var actor = IsControl(action) ? await ControlActorAsync(caller) : null;
        if (item is null)
            return state == ActorPermissionState.Ask ? Decision(ActorDecisionKind.Request, actor) : Decision(ActorDecisionKind.Act, actor);

        if (state == ActorPermissionState.Ask || !await InScopeAsync(caller, permissions, item))
            return Decision(ActorDecisionKind.Request, actor);

        return Decision(ItemAllows(action, item) || await OverridesItemPermissionsAsync(caller) ? ActorDecisionKind.Act : ActorDecisionKind.Request, actor);
    }

    // Read afresh and never tracked, like the permissions. Only a chat has the setting; a grant never does (ADR-0052).
    public async Task<bool> OverridesItemPermissionsAsync(AgentCaller caller)
        => caller.ChatSessionId is { } chat
            && await _db.ChatSessions.AsNoTracking().Where(c => c.Id == chat).Select(c => c.OverrideWorkItemPermissions).FirstOrDefaultAsync();

    public async Task<ActorPermissions?> PermissionsOfAsync(AgentCaller caller)
    {
        // Read afresh each time and never tracked, so an operator's change is seen by the very next check.
        if (caller.ChatSessionId is { } chat)
            return await _db.ChatSessions.AsNoTracking().Where(c => c.Id == chat).Select(c => c.Permissions).FirstOrDefaultAsync();
        if (caller.GrantId is { } grant)
            return await _db.ExternalAgentGrants.AsNoTracking().Where(g => g.Id == grant).Select(g => g.Permissions).FirstOrDefaultAsync();
        return null;
    }

    public async Task<bool> InScopeAsync(AgentCaller caller, ActorPermissions permissions, WorkItemView item)
    {
        if (permissions.Scope == ActorScope.All)
            return true;
        if (_sessions.Owns(caller, item))
            return true;
        if (permissions.Scope != ActorScope.Selected)
            return false;
        var listed = await _db.ActorSelectedWorkItems.AsNoTracking().OfThisServerAsync(_db);
        if (caller.ChatSessionId is { } chat)
            return await listed.AnyAsync(i => i.ChatSessionId == chat && i.WorkItemId == item.Id);
        return caller.GrantId is { } grant
            && await listed.AnyAsync(i => i.ExternalAgentGrantId == grant && i.WorkItemId == item.Id);
    }

    public Task<string?> ReadRefusalAsync(AgentCaller caller, ActorRead read, string workItemId)
        => ReadRefusalCoreAsync(caller, read, workItemId, null);

    public Task<string?> ReadRefusalAsync(AgentCaller caller, ActorRead read, WorkItemView item)
        => ReadRefusalCoreAsync(caller, read, item.Id, item);

    private async Task<string?> ReadRefusalCoreAsync(AgentCaller caller, ActorRead read, string workItemId, WorkItemView? known)
    {
        if (caller.GrantId is null)
            return caller.ChatSessionId is not null ? null : await _sessions.ReachRefusalAsync(caller, workItemId);
        if (await PermissionsOfAsync(caller) is not { } permissions)
            return "This grant no longer exists.";
        if ((known ?? await _workItems.GetWorkItemAsync(workItemId)) is not { } item)
            return null;
        if (read == ActorRead.Worktree && permissions.Scope == ActorScope.Own)
            return "A grant with scope own does not read a worktree. The operator can widen its scope.";
        return await InScopeAsync(caller, permissions, item)
            ? null
            : "This work item is outside the grant's scope for reading its conversation, preview, pull request, attachments and worktree. The operator can widen its scope.";
    }

    public async Task<ActorDecision> DecideDirectAsync(AgentCaller caller, string workItemId, bool takingBackOwnWrite = false, WorkItemView? known = null)
    {
        if (await PermissionsOfAsync(caller) is not { } permissions)
            return caller.ChatSessionId is null && caller.GrantId is null
                ? ActorDecision.NotAnActor
                : ActorDecision.Refuse(403, caller.GrantId is null ? "This chat no longer exists." : "This grant no longer exists.");
        // An actor may always take back a write it queued itself, whatever the switch and scope.
        if (takingBackOwnWrite)
            return new ActorDecision(ActorDecisionKind.Act);
        if (permissions.ManageRuns == ActorPermissionState.Off)
            return ActorDecision.Refuse(403, OffMessage(ActorAction.ControlRuns));
        if (caller.ChatSessionId is not null && permissions.ManageRuns == ActorPermissionState.Allow)
            return new ActorDecision(ActorDecisionKind.Act);
        if ((known ?? await _workItems.GetWorkItemAsync(workItemId)) is not { } item)
            return ActorDecision.Refuse(404, $"Work item not found: {workItemId}");
        return await InScopeAsync(caller, permissions, item)
            ? new ActorDecision(ActorDecisionKind.Act)
            : ActorDecision.Refuse(403, "This work item is outside the scope of this actor, and a chat on Ask or a grant acts directly only inside its scope. The operator can widen its scope or set Manage runs to Allow for a chat.");
    }

    private static ActorPermissionState StateOf(ActorPermissions permissions, ActorAction action) => action switch
    {
        ActorAction.CreateWorkItem => permissions.CreateWorkItems,
        ActorAction.Edit => permissions.EditWorkItems,
        _ => permissions.ManageRuns,
    };

    private static bool IsControl(ActorAction action) => action is ActorAction.ControlRuns or ActorAction.AnswerRun or ActorAction.Merge or ActorAction.OpenPr;

    /// <summary>
    /// Whether the item's own permission lets the actor act without asking: only merge, opening the pull request and the two comments have one, and a missing
    /// permission block reads as the defaults of ADR-0047. The other actions act.
    /// </summary>
    private static bool ItemAllows(ActorAction action, WorkItemView item)
    {
        var permissions = item.Permissions ?? RemoteWorkItemPermissions.ReadAsDefaults();
        var state = action switch
        {
            ActorAction.Merge => permissions.Merge,
            ActorAction.OpenPr => permissions.OpenPr,
            ActorAction.PrComment => permissions.PrComments,
            ActorAction.IssueComment => permissions.IssueComments,
            _ => RemoteWorkItemPermissionState.Allow,
        };
        return state == RemoteWorkItemPermissionState.Allow;
    }

    private async Task<WorkItemActor?> ControlActorAsync(AgentCaller caller)
    {
        if (caller.ChatSessionId is { } chat)
        {
            var row = await _db.ChatSessions.AsNoTracking().Where(c => c.Id == chat).Select(c => new { c.UserId, c.Name }).FirstOrDefaultAsync();
            return row is null ? null : WorkItemActor.ChatControl(row.UserId, row.Name, chat);
        }
        return await _sessions.ActorAsync(caller) is { Kind: RemoteWorkItemActorKind.ExternalAgent } grant ? grant : null;
    }

    private static ActorDecision Decision(ActorDecisionKind kind, WorkItemActor? actor) => new(kind, Actor: actor);

    private static string OffMessage(ActorAction action) => action switch
    {
        ActorAction.CreateWorkItem => "Creating work items is off for this actor. The operator can change it in its settings.",
        ActorAction.Edit => "Editing work items is off for this actor. The operator can change it in its settings.",
        _ => "Managing runs (queue, start, reorder, pause, resume, stop, answer, merge, open a pull request, comment, branch and preview) is off for this actor. The operator can change it in its settings.",
    };
}
