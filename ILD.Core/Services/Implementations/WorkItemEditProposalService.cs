using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;

namespace ILD.Core.Services.Implementations;

public sealed class WorkItemEditProposalService : IWorkItemEditProposalService
{
    private readonly IWorkItemManager _workItems;
    private readonly IAgentSessionResolver _sessions;
    private readonly IChatNotifier _chatNotifier;
    private readonly IIssueLinkService _issueLinks;

    public WorkItemEditProposalService(
        IWorkItemManager workItems, IAgentSessionResolver sessions, IChatNotifier chatNotifier, IIssueLinkService issueLinks)
    {
        _issueLinks = issueLinks;
        _workItems = workItems;
        _sessions = sessions;
        _chatNotifier = chatNotifier;
    }

    public async Task<WorkItemEditProposalResult> ProposeAsync(
        string workItemId, AgentWorkItemEditProposalRequest request, AgentCaller caller, AgentProposer proposer, CancellationToken ct)
    {
        if (request.Title is null && request.Description is null && request.Tags is null
            && request.BranchNameOverride is null && request.BaseBranchOverride is null && request.UseExistingBranch is null
            && request.AddDependencies is null && request.RemoveDependencies is null && request.IssueUrl is null)
            return Invalid("Propose at least one of title, description, tags, branchNameOverride, baseBranchOverride, useExistingBranch, addDependencies, removeDependencies or issueUrl.");
        if (request.Title is not null && string.IsNullOrWhiteSpace(request.Title))
            return Invalid("A proposed title cannot be blank.");
        if (await BranchNameRules.ValidateEditAsync(
                _workItems, workItemId, request.BranchNameOverride, request.BaseBranchOverride, request.UseExistingBranch) is { } branchError)
            return Invalid(branchError);

        var addDependencies = TrimIds(request.AddDependencies);
        var removeDependencies = TrimIds(request.RemoveDependencies);
        if (await CheckDependenciesAsync(workItemId, addDependencies, removeDependencies) is { } refused)
            return refused;

        var (issueUrl, issueError) = await CheckIssueUrlAsync(workItemId, request.IssueUrl, ct);
        if (issueError is not null)
            return issueError.Value.NotFound ? new(WorkItemEditProposalOutcome.NotFound) : Invalid(issueError.Value.Message);

        if (await _sessions.ActorAsync(caller) is not { } actor)
            return new(WorkItemEditProposalOutcome.Unauthorized);
        var proposal = new RemoteCreateEditProposalRequest
        {
            IssueUrl = issueUrl,
            Title = request.Title,
            Description = request.Description,
            Tags = request.Tags,
            BranchNameOverride = request.BranchNameOverride,
            BaseBranchOverride = request.BaseBranchOverride,
            UseExistingBranch = request.UseExistingBranch,
            AddDependencies = addDependencies,
            RemoveDependencies = removeDependencies,
            Rationale = request.Rationale,
        };
        (await _sessions.StampAsync(proposer)).ApplyTo(proposal);
        var result = await _workItems.ProposeEditAsync(actor, workItemId, proposal, ct);

        switch (result.Outcome)
        {
            case EditProposalCreateOutcome.Created:
                if (proposer.ChatSessionId is { } chat)
                    await _chatNotifier.EditProposalsChangedAsync(chat);
                return new(WorkItemEditProposalOutcome.Created, Proposal: result.Proposal);
            case EditProposalCreateOutcome.NotFound:
                return new(WorkItemEditProposalOutcome.NotFound);
            case EditProposalCreateOutcome.TooManyPending:
                return new(WorkItemEditProposalOutcome.TooManyPending, result.Error);
            default:
                return Invalid(result.Error);
        }
    }

    /// <summary>
    /// The canonical address a proposed link carries, empty for an unlink, null when the proposal leaves the link out.
    /// A link the work item's repository's provider does not serve, or one that changes nothing, is refused now rather
    /// than when a person approves it.
    /// </summary>
    private async Task<(string? Url, (bool NotFound, string Message)? Error)> CheckIssueUrlAsync(string workItemId, string? proposed, CancellationToken ct)
    {
        if (proposed is null) return (null, null);
        if (await _workItems.GetWorkItemAsync(workItemId) is not { } workItem) return (null, (true, string.Empty));
        var current = await _issueLinks.GetAsync(workItemId, ct);
        if (string.IsNullOrWhiteSpace(proposed))
            return current is null
                ? (null, (false, "This work item has no linked issue, so there is nothing to remove."))
                : (string.Empty, null);

        var check = await _issueLinks.ValidateAsync(workItem.RepositoryId, proposed, ct);
        if (check.Error is { } error) return (null, (false, error));
        return check.Url == current ? (null, (false, "This work item is already linked to that issue.")) : (check.Url, null);
    }

    private static WorkItemEditProposalResult Invalid(string? error) => new(WorkItemEditProposalOutcome.Invalid, error);

    private static List<string>? TrimIds(List<string>? ids) => ids?.Select(i => i?.Trim() ?? string.Empty).ToList();

    private async Task<WorkItemEditProposalResult?> CheckDependenciesAsync(string id, List<string>? add, List<string>? remove)
    {
        if (add is null && remove is null) return null;
        var named = (add ?? []).Concat(remove ?? []).ToList();
        if (named.Any(d => d.Length == 0))
            return Invalid("A dependency id cannot be blank.");
        if (named.Distinct().Count() != named.Count)
            return Invalid("Each dependency may appear only once across addDependencies and removeDependencies.");

        if (await _workItems.GetWorkItemAsync(id) == null) return new(WorkItemEditProposalOutcome.NotFound);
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
