using ILD.Core.Services.Remote;

namespace ILD.Core.Services.Interfaces;

/// <summary>What one action comes to for the caller right now: <c>act</c>, <c>ask</c> or <c>refused</c>, in words.</summary>
public sealed record ActionOutcomeReport(string Outcome, string Meaning);

/// <summary>Whether the caller reads the work item's conversation, preview, pull request review, CI log and attachments, and its worktree.</summary>
public sealed record ReadAccessReport(bool Details, bool Worktree);

/// <summary>A work item's permissions and what each action on it means for the caller right now.</summary>
public sealed record WorkItemPermissionsReport(
    string Id,
    string Title,
    WorkItemPermissionStatesReport? Permissions,
    bool InScope,
    IReadOnlyDictionary<string, ActionOutcomeReport> Actions,
    ReadAccessReport? Reads = null);

/// <summary>The five work item permissions as <c>ask</c> or <c>allow</c>.</summary>
public sealed record WorkItemPermissionStatesReport(string OpenPr, string Merge, string PrComments, string IssueComments, string CreateWorkItems);

/// <summary>The three actor permissions as <c>off</c>, <c>ask</c> or <c>allow</c>, and the scope as <c>own</c>, <c>selected</c> or <c>all</c>; a chat also says whether its operator-set override of work item permissions is on (null for a grant).</summary>
public sealed record ActorPermissionStatesReport(
    string CreateWorkItems, string EditWorkItems, string ManageRuns, string Scope, bool? OverrideWorkItemPermissions = null);

/// <param name="Caller"><c>run</c>, <c>chat</c> or <c>grant</c>.</param>
/// <param name="Actor">A chat's or a grant's own permissions; null for a run, which has none.</param>
/// <param name="WorkItem">The work item asked about, or for a run its own: its permissions and what each means for the caller.</param>
public sealed record PermissionsReport(string Caller, ActorPermissionStatesReport? Actor, WorkItemPermissionsReport? WorkItem);

/// <summary>
/// Tells a run, a chat or a grant what it may do (ADR-0050, ADR-0051): the one reading behind the permissions route and tool. It reads the rows
/// afresh and decides each action with the same policy the calls themselves go through.
/// </summary>
public interface IPermissionsDescriber
{
    /// <summary>Null when the caller is neither a run, a chat nor a grant, or its session no longer exists.</summary>
    Task<PermissionsReport?> DescribeAsync(AgentCaller caller, WorkItemView? workItem, CancellationToken ct);
}
