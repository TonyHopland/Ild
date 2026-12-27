using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

public sealed class WorkItemEditRequestService : IWorkItemEditRequestService
{
    private readonly IWorkItemManager _workItems;
    private readonly IProviderStore _providers;
    private readonly IRequestAsker _requests;
    private readonly IIssueLinkService _issueLinks;

    public WorkItemEditRequestService(IWorkItemManager workItems, IRequestAsker requests, IIssueLinkService issueLinks, IProviderStore providers)
    {
        _workItems = workItems;
        _requests = requests;
        _issueLinks = issueLinks;
        _providers = providers;
    }

    public async Task<WorkItemEditRequestResult> AskAsync(
        string workItemId, AgentWorkItemEditRequest edit, AgentRequester proposer, CancellationToken ct)
    {
        if (edit.Title is null && edit.Description is null && edit.Tags is null
            && edit.BranchNameOverride is null && edit.BaseBranchOverride is null
            && edit.AddDependencies is null && edit.RemoveDependencies is null && edit.IssueUrl is null)
            return Invalid("Propose at least one of title, description, tags, branchNameOverride, baseBranchOverride, addDependencies, removeDependencies or issueUrl.");
        if (edit.Title is not null && string.IsNullOrWhiteSpace(edit.Title))
            return Invalid("A proposed title cannot be blank.");
        if (await BranchNameRules.ValidateEditAsync(
                _workItems, async id => (await _providers.GetRepositoryByIdAsync(id))?.DefaultBranch,
                workItemId, edit.BranchNameOverride, edit.BaseBranchOverride) is { } branchError)
            return Invalid(branchError);

        var addDependencies = TrimIds(edit.AddDependencies);
        var removeDependencies = TrimIds(edit.RemoveDependencies);
        if (await CheckDependenciesAsync(workItemId, addDependencies, removeDependencies) is { } refused)
            return refused;

        if (await _workItems.GetWorkItemAsync(workItemId) is not { } item)
            return new(WorkItemEditRequestOutcome.NotFound);
        string? issueUrl = null;
        if (edit.IssueUrl is not null)
        {
            var check = await _issueLinks.CheckProposedAsync(item.IssueUrl, item.IssueRepositoryId, edit.IssueUrl, ct);
            if (check.Error is { } linkError)
                return Invalid(linkError);
            issueUrl = check.Url;
        }

        var rationale = edit.Rationale?.Trim();
        var payload = new RequestPayloads.WorkItemEdit(
            edit.Title, edit.Description, edit.Tags, edit.BranchNameOverride, edit.BaseBranchOverride,
            issueUrl, addDependencies, removeDependencies, rationale);
        var snapshot = new RequestPayloads.WorkItemEditSnapshot(
            item.Title, item.Description, item.Tags.ToList(), item.BranchNameOverride, item.BaseBranchOverride, item.IssueUrl,
            payload.ChangesDependencies ? (await _workItems.GetDependenciesAsync(workItemId)).Select(d => d.Id).ToList() : null);

        var created = await _requests.AskAsync(
            RequestKinds.WorkItemEdit, workItemId, RequestTargets.WorkItemEdit(workItemId), payload.ToJson(), snapshot.ToJson(), proposer, ct);
        return created.Request is { } stored
            ? new(WorkItemEditRequestOutcome.Created, Request: stored)
            : new(WorkItemEditRequestOutcome.TooManyPending,
                $"Work item {workItemId} already has {Request.MaxWorkItemRequests} requests waiting for a person; wait for them to be decided.");
    }

    private static WorkItemEditRequestResult Invalid(string? error) => new(WorkItemEditRequestOutcome.Invalid, error);

    private static List<string>? TrimIds(List<string>? ids) => ids?.Select(i => i?.Trim() ?? string.Empty).ToList();

    private async Task<WorkItemEditRequestResult?> CheckDependenciesAsync(string id, List<string>? add, List<string>? remove)
    {
        if (add is null && remove is null) return null;
        if (add is { Count: 0 } || remove is { Count: 0 })
            return Invalid("A dependency list, when given, must name at least one work item.");
        var named = (add ?? []).Concat(remove ?? []).ToList();
        if (named.Any(d => d.Length == 0))
            return Invalid("A dependency id cannot be blank.");
        if (named.Contains(id))
            return Invalid("A work item cannot depend on itself.");
        if (named.Distinct().Count() != named.Count)
            return Invalid("Each dependency may appear only once across addDependencies and removeDependencies.");

        if (await _workItems.GetWorkItemAsync(id) == null) return new(WorkItemEditRequestOutcome.NotFound);
        var current = (await _workItems.GetDependenciesAsync(id)).Select(d => d.Id).ToHashSet();
        foreach (var dep in remove ?? [])
        {
            if (!current.Contains(dep))
                return Invalid($"Work item {id} does not depend on {dep}, so there is nothing to remove.");
        }
        foreach (var dep in add ?? [])
        {
            if (current.Contains(dep))
                return Invalid($"Work item {id} already depends on {dep}.");
            if (await _workItems.CheckNewDependencyAsync(id, dep) is { } problem)
                return Invalid(problem);
        }
        return null;
    }
}
