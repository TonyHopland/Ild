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
            return new(caller.GrantId is null ? "chat" : "grant", Report(permissions), item);
        }
        if (caller.RunId is not { } runId || await _runs.GetByIdAsync(runId) is not { } run)
            return null;

        // A run has no permissions of its own: it is held to the permissions of its work item.
        workItem ??= await _workItems.GetWorkItemAsync(run.WorkItemId);
        return new("run", null, workItem is null ? null : await DescribeRunItemAsync(caller, runId, workItem));
    }

    private async Task<WorkItemPermissionsReport> DescribeActorItemAsync(AgentCaller caller, ActorPermissions permissions, WorkItemView item)
    {
        var inScope = await _actors.InScopeAsync(caller, permissions, item);
        var actions = new SortedDictionary<string, ActionOutcomeReport>(StringComparer.Ordinal);
        foreach (var (name, action, state) in new[]
        {
            ("edit", ActorAction.Edit, permissions.ActOnWorkItems),
            ("prComment", ActorAction.PrComment, permissions.ActOnWorkItems),
            ("issueComment", ActorAction.IssueComment, permissions.ActOnWorkItems),
            ("merge", ActorAction.Merge, permissions.ActOnWorkItems),
            ("controlRuns", ActorAction.ControlRuns, permissions.ControlRuns),
            ("answerRun", ActorAction.AnswerRun, permissions.AnswerRuns),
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
        var reads = new ReadAccessReport(
            await _actors.ReadRefusalAsync(caller, ActorRead.Item, item.Id) is null,
            await _actors.ReadRefusalAsync(caller, ActorRead.Worktree, item.Id) is null);
        return new(item.Id, item.Title, StatesOf(item.Permissions), inScope, actions, reads);
    }

    private static string Why(ActorPermissionState state, bool inScope, string action)
        => state == ActorPermissionState.Ask ? "your permission for this is ask, so your call creates a request a person decides"
            : !inScope ? "this work item is outside your scope, so your call creates a request a person decides"
            : $"the work item's own permission for {action} is ask, so your call creates a request a person decides";

    private async Task<WorkItemPermissionsReport> DescribeRunItemAsync(AgentCaller caller, Guid runId, WorkItemView item)
    {
        var own = await _sessions.RunWorksOnAsync(runId, item.Id);
        var created = _sessions.Owns(caller, item);
        var permissions = item.Permissions;
        var actions = new SortedDictionary<string, ActionOutcomeReport>(StringComparer.Ordinal)
        {
            ["edit"] = created || (own && permissions?.Edit == RemoteWorkItemPermissionState.Allow)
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
            : new(Word(permissions.OpenPr), Word(permissions.Merge), Word(permissions.PrComments), Word(permissions.IssueComments), Word(permissions.Edit));

    private static ActorPermissionStatesReport Report(ActorPermissions p)
        => new(Word(p.ActOnWorkItems), Word(p.CreateWorkItems), Word(p.ControlRuns), Word(p.AnswerRuns), Word(p.ChangeGlobalVariables), Word(p.ChangeLoopTemplates), p.Scope.ToString().ToLowerInvariant());

    private static string Word(ActorPermissionState state) => state.ToString().ToLowerInvariant();

    private static string Word(RemoteWorkItemPermissionState state) => state.ToString().ToLowerInvariant();
}
