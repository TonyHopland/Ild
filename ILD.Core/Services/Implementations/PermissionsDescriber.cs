using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

/// <inheritdoc />
public sealed class PermissionsDescriber : IPermissionsDescriber
{
    private readonly IActorPolicy _actors;
    private readonly IAgentSessionResolver _sessions;
    private readonly ILoopRunStore _runs;
    private readonly IWorkItemManager _workItems;

    public PermissionsDescriber(IActorPolicy actors, IAgentSessionResolver sessions, ILoopRunStore runs, IWorkItemManager workItems)
    {
        _actors = actors;
        _sessions = sessions;
        _runs = runs;
        _workItems = workItems;
    }

    public async Task<PermissionsReport?> DescribeAsync(AgentCaller caller, WorkItemView? workItem, CancellationToken ct)
    {
        if (await _actors.PermissionsOfAsync(caller) is { } permissions)
        {
            var item = workItem is null ? null : await DescribeActorItemAsync(caller, permissions, workItem);
            var overrides = caller.GrantId is null ? await _actors.OverridesItemPermissionsAsync(caller) : (bool?)null;
            return new(caller.GrantId is null ? "chat" : "grant", Report(permissions, overrides), item);
        }
        if (caller.RunId is not { } runId || await _runs.GetByIdAsync(runId) is not { } run)
            return null;

        // A run has no permissions of its own: it is held to the permissions of its work item.
        var ownItem = await _workItems.GetWorkItemAsync(run.WorkItemId);
        workItem ??= ownItem;
        var createsAsk = (ownItem?.Permissions ?? RemoteWorkItemPermissions.ReadAsDefaults()).CreateWorkItems == RemoteWorkItemPermissionState.Ask;
        return new("run", null, workItem is null ? null : await DescribeRunItemAsync(caller, runId, workItem, createsAsk));
    }

    private async Task<WorkItemPermissionsReport> DescribeActorItemAsync(AgentCaller caller, ActorPermissions permissions, WorkItemView item)
    {
        var inScope = await _actors.InScopeAsync(caller, permissions, item);
        var actions = new SortedDictionary<string, ActionOutcomeReport>(StringComparer.Ordinal);
        foreach (var (name, action, state) in new[]
        {
            ("edit", ActorAction.Edit, permissions.EditWorkItems),
            ("prComment", ActorAction.PrComment, permissions.ManageRuns),
            ("issueComment", ActorAction.IssueComment, permissions.ManageRuns),
            ("merge", ActorAction.Merge, permissions.ManageRuns),
            ("controlRuns", ActorAction.ControlRuns, permissions.ManageRuns),
            ("answerRun", ActorAction.AnswerRun, permissions.ManageRuns),
        })
        {
            var decision = await _actors.DecideAsync(caller, action, item);
            actions[name] = decision.Kind switch
            {
                ActorDecisionKind.Act => new("act", "your call acts at once"),
                ActorDecisionKind.Request => new("ask", Why(state, inScope, name)),
                _ => new("refused", decision.Error ?? "refused"),
            };
        }
        var direct = await _actors.DecideDirectAsync(caller, item.Id, known: item);
        actions["branchAndPreview"] = direct.Kind == ActorDecisionKind.Act
            ? new("act", "your call is done at once; no request can stand in for it")
            : new("refused", direct.Error ?? "refused");
        var reads = new ReadAccessReport(
            await _actors.ReadRefusalAsync(caller, ActorRead.Item, item) is null,
            await _actors.ReadRefusalAsync(caller, ActorRead.Worktree, item) is null);
        return new(item.Id, item.Title, StatesOf(item.Permissions), inScope, actions, reads);
    }

    private static string Why(ActorPermissionState state, bool inScope, string action)
        => state == ActorPermissionState.Ask ? "your permission for this is ask, so your call creates a request a person decides"
            : !inScope ? "this work item is outside your scope, so your call creates a request a person decides"
            : $"the work item's own permission for {action} is ask, so your call creates a request a person decides";

    private async Task<WorkItemPermissionsReport> DescribeRunItemAsync(AgentCaller caller, Guid runId, WorkItemView item, bool createsAsk)
    {
        var own = await _sessions.RunWorksOnAsync(runId, item.Id);
        var created = _sessions.Owns(caller, item);
        var permissions = item.Permissions;
        var actions = new SortedDictionary<string, ActionOutcomeReport>(StringComparer.Ordinal)
        {
            ["createWorkItem"] = createsAsk
                ? new("ask", "your call creates a request a person decides; you do not wait for it")
                : new("act", "your call creates the work item in the Backlog at once"),
            ["edit"] = created && !createsAsk
                ? new("act", "your call acts at once")
                : new("ask", "your call creates a request a person decides"),
            ["issueComment"] = own
                ? permissions?.IssueComments == RemoteWorkItemPermissionState.Allow
                    ? new("act", "your comment is posted at once")
                    : new("ask", "your comment becomes a request a person decides")
                : new("refused", "a run comments only on the issue of its own work item"),
            ["prComment"] = own
                ? (permissions?.PrComments ?? RemoteWorkItemPermissionState.Allow) == RemoteWorkItemPermissionState.Allow
                    ? new("act", "your comment is posted at once")
                    : new("ask", "your comment becomes a request a person decides")
                : new("refused", "a run writes to the pull request of its own work item only"),
            ["answerRun"] = new("ask", "your answer becomes a request a person decides"),
        };
        return new(item.Id, item.Title, StatesOf(permissions), own, actions);
    }

    private static WorkItemPermissionStatesReport? StatesOf(RemoteWorkItemPermissions? permissions)
        => permissions is null
            ? null
            : new(Word(permissions.OpenPr), Word(permissions.Merge), Word(permissions.PrComments), Word(permissions.IssueComments), Word(permissions.CreateWorkItems));

    private static ActorPermissionStatesReport Report(ActorPermissions p, bool? overrideItemPermissions)
        => new(Word(p.CreateWorkItems), Word(p.EditWorkItems), Word(p.ManageRuns), p.Scope.ToString().ToLowerInvariant(), overrideItemPermissions);

    private static string Word(ActorPermissionState state) => state.ToString().ToLowerInvariant();

    private static string Word(RemoteWorkItemPermissionState state) => state.ToString().ToLowerInvariant();
}
