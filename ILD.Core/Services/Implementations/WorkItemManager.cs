using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Remote-backed implementation of <see cref="IWorkItemManager"/>.
/// The WorkItemServer is authoritative for the work-item domain.
/// Engine-only fields (worktree, branch, PR, current loop run) live on LoopRun.
/// </summary>
public class WorkItemManager : IWorkItemManager
{
    private readonly IProviderStore _providerStore;
    private readonly ILoopRunStore _loopRunStore;
    private readonly IWorkItemNotifier _notifier;
    private readonly IWorkItemServerClient _server;
    private readonly IWorkItemServerOptionsResolver _options;
    private readonly IRunReclaimer _runReclaimer;
    private readonly IRequestStore _requests;
    private readonly IAgentAttachmentStore _agentAttachments;
    private readonly IIssueLinkService _issueLinks;
    private readonly IRequestEvents _requestEvents;
    private readonly IWorkItemChangeFeed _changeFeed;
    private readonly IRunChecks _runChecks;
    private readonly IRepositoryAddressBook _addresses;
    private readonly WorkItemPermissionDefaults _permissions;
    private readonly WorkItemReader _reader;
    private readonly WorkItemDependencies _dependencies;
    private readonly WorkItemTransitions _transitions;
    private readonly WorkItemBranches _branches;
    private readonly WorkItemAnswers _answers;
    private readonly WorkItemMerges _merges;
    private readonly WorkItemEdits _edits;

    public WorkItemManager(
        IRepositoryManager repoManager,
        IProviderStore providerStore,
        IEventLogService eventLog,
        ILoopRunStore loopRunStore,
        IWorkItemServerClient server,
        IWorkItemServerOptionsResolver options,
        BootstrapCredentials instance,
        IRunReclaim runHost,
        IIssueLinkService issueLinks,
        IWorkItemNotifier notifier,
        IWorktreePreviewService previewService,
        IWorkItemScheduler scheduler,
        ILoopEngine engine,
        IRunReclaimer runReclaimer,
        IRemoteProvider remoteProvider,
        RepositoryParallelismHolds repositoryHolds,
        IFinishedRunCleaner finishedRunCleaner,
        IRequestStore requests,
        RunPreparations runPreparations,
        IWorkItemChangeFeed changeFeed,
        IAgentAttachmentStore agentAttachments,
        IRunChecks runChecks,
        IRequestEvents requestEvents,
        IWorkItemDefaultsWriter defaultsWriter,
        WorkItemPermissionCutoff carryOverCutoff,
        ILoopTemplateResolver loopResolver,
        ILoopTemplateStore templates,
        AgentTerminalHolds terminals,
        IRepositoryAddressBook addresses,
        // Optional: diagnostics only, no rule depends on it.
        ILogger<WorkItemManager>? logger = null,
        IWorkItemClaims? claims = null,
        BranchHolds? branchHolds = null)
    {
        _addresses = addresses;
        _issueLinks = issueLinks;
        _requestEvents = requestEvents;
        _runChecks = runChecks;
        _changeFeed = changeFeed;
        _agentAttachments = agentAttachments;
        _requests = requests;
        _providerStore = providerStore;
        _loopRunStore = loopRunStore;
        _server = server;
        _options = options;
        _notifier = notifier;
        _runReclaimer = runReclaimer;
        var log = logger ?? NullLogger<WorkItemManager>.Instance;
        _permissions = new WorkItemPermissionDefaults(server, options, providerStore, carryOverCutoff, defaultsWriter, instance, notifier);
        _reader = new WorkItemReader(server, options, loopRunStore, previewService, agentAttachments, requests, templates, instance, repositoryHolds, runPreparations, _permissions, branchHolds);
        _dependencies = new WorkItemDependencies(server, options, loopRunStore, previewService, log, _reader, _permissions, notifier);
        _transitions = new WorkItemTransitions(server, options, loopRunStore, eventLog, notifier, changeFeed, scheduler, engine, previewService, finishedRunCleaner, terminals, loopResolver, log, _reader, _dependencies, claims);
        _branches = new WorkItemBranches(runHost, providerStore, repoManager, log, _reader);
        _answers = new WorkItemAnswers(loopRunStore, engine, _reader);
        _merges = new WorkItemMerges(server, options, loopRunStore, providerStore, remoteProvider, eventLog, requestEvents, terminals, log, _reader, _answers, instance);
        _edits = new WorkItemEdits(server, options, notifier, issueLinks, _reader, _dependencies);
    }

    // ──────────────────────────────────────────────────────────────────
    // Create / Read / Update
    // ──────────────────────────────────────────────────────────────────

    public Task<string> CreateWorkItemAsync(WorkItemActor actor, string title, string description, Guid? repositoryId)
        => CreateWorkItemAsync(actor, title, description, repositoryId, null, false);

    public async Task<string> CreateWorkItemAsync(
        WorkItemActor actor,
        string title,
        string description,
        Guid? repositoryId,
        Guid? createdByLoopRunId,
        bool forceBacklog,
        IEnumerable<string>? tags = null,
        Guid? createdByChatSessionId = null,
        string? branchNameOverride = null,
        string? baseBranchOverride = null,
        Guid? createdByExternalGrantId = null,
        string? issueUrl = null,
        RemoteWorkItemPermissions? permissions = null,
        string? idempotencyKey = null,
        bool issueLinkChecked = false)
    {
        var opts = await _options.ResolveForRepositoryAsync(repositoryId);
        var address = repositoryId is { } chosen ? await AddressToNameAsync(chosen) : null;
        string? issueLink;
        if (issueLinkChecked)
            issueLink = string.IsNullOrWhiteSpace(issueUrl) ? null : issueUrl.Trim();
        else
        {
            try
            {
                issueLink = await _issueLinks.ValidateNewAsync(repositoryId, issueUrl);
            }
            catch (HttpRequestException ex)
            {
                throw new WorkItemCreateNotSentException(ex);
            }
        }

        RemoteWorkItemStatus? forceStatus = forceBacklog ? RemoteWorkItemStatus.Backlog : null;
        if (!forceBacklog && repositoryId.HasValue)
        {
            var repo = await _providerStore.GetRepositoryByIdAsync(repositoryId.Value)
                ?? throw new InvalidOperationException("Repository not found");
            forceStatus = MapToRemote(repo.DefaultIntakeStatus);
            if (forceStatus == RemoteWorkItemStatus.WorkQueue && !_transitions.HasLoop(tags?.ToList() ?? []))
                forceStatus = RemoteWorkItemStatus.Backlog;
        }

        var createdBy = createdByLoopRunId.HasValue ? $"Agent-{createdByLoopRunId.Value}"
            : createdByChatSessionId.HasValue ? $"Chat-{createdByChatSessionId.Value}"
            : createdByExternalGrantId.HasValue ? $"Grant-{createdByExternalGrantId.Value}"
            : null;

        var create = new RemoteCreateWorkItemRequest
        {
            Title = title,
            Description = description,
            CreatedBy = createdBy,
            ForceStatus = forceStatus,
            Tags = tags?.ToList() ?? (IReadOnlyList<string>)Array.Empty<string>(),
            CreatedByLoopRunId = createdByLoopRunId,
            CreatedByChatSessionId = createdByChatSessionId,
            CreatedByExternalGrantId = createdByExternalGrantId,
            RepositoryId = repositoryId,
            BranchNameOverride = branchNameOverride,
            BaseBranchOverride = baseBranchOverride,
            LinkedIssueUrl = issueLink,
            Ild = new RemoteIldBlock
            {
                Version = RemoteIldBlock.CurrentVersion,
                Permissions = permissions ?? await _permissions.DefaultPermissionsAsync(repositoryId),
                RepositoryAddress = address,
            },
            IdempotencyKey = idempotencyKey,
        };
        RemoteWorkItem serverWi;
        try
        {
            serverWi = await _server.CreateAsync(opts, create, actor);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError)
        {
            throw new WorkItemCreateNotSentException(ex);
        }
        catch (HttpRequestException ex) when (idempotencyKey is not null && WorkItemCreateRefusedException.IsRefusal(ex))
        {
            throw new WorkItemCreateRefusedException(ex);
        }
        catch (Exception ex) when (idempotencyKey is not null && ex is HttpRequestException or TaskCanceledException)
        {
            throw new WorkItemCreateUnansweredException(issueLink, ex);
        }

        // Broadcast the creation so connected clients (e.g. the Taskboard) add
        // the new item live instead of only on a manual refresh. Creation has
        // no prior status, so old and new are the landing status. Covers every
        // creation path — UI and agent/MCP alike — since both flow through here.
        await _notifier.WorkItemStateChangedAsync(serverWi.Id, serverWi.Status, serverWi.Status);

        return serverWi.Id;
    }

    /// <summary>The address a work item names the repository by; throws <see cref="RepositoryAddressException"/> when none is the repository's alone.</summary>
    private async Task<string> AddressToNameAsync(Guid repositoryId)
    {
        var addresses = await _addresses.ReadAsync();
        if (addresses.AddressOf(repositoryId) is not { } address)
        {
            if (await _providerStore.GetRepositoryByIdAsync(repositoryId) is null)
                throw new InvalidOperationException("Repository not found");
            throw new RepositoryAddressException(
                "The repository has no address, so a work item cannot name it. Give it a clone URL with a host and a path under Settings → Repositories.");
        }
        if (addresses.Matches(address).Count > 1)
            throw new RepositoryAddressException(
                $"Several repositories have the address {address}, so a work item cannot name one of them. Leave it on one of them under Settings → Repositories.");
        return address;
    }

    public Task<WorkItemView?> GetWorkItemAsync(string workItemId)
        => _reader.GetWorkItemAsync(workItemId);

    public Task<IReadOnlyDictionary<string, WorkItemBrief>> GetBriefsAsync(IReadOnlyCollection<string> ids)
        => _reader.GetBriefsAsync(ids);

    public Task<RemoteWorkItemPermissions?> SetPermissionsAsync(WorkItemActor actor, string workItemId, RemoteWorkItemPermissions permissions)
        => _permissions.SetPermissionsAsync(actor, workItemId, permissions);

    public Task<bool> IsMergeAllowedAsync(string workItemId)
        => _permissions.IsMergeAllowedAsync(workItemId);

    public Task<IReadOnlyList<WorkItemView>> ListAsync(
        RemoteWorkItemStatus? status,
        Guid? createdByLoopRunId,
        Guid? repositoryId,
        int skip,
        int take)
        => _reader.ListAsync(status, createdByLoopRunId, repositoryId, skip, take);

    public Task<WorkItemPage> ListPageAsync(WorkItemListQuery query)
        => _reader.ListPageAsync(query);

    public Task<IReadOnlyDictionary<RemoteWorkItemStatus, int>> CountByStatusAsync(WorkItemListQuery query)
        => _reader.CountByStatusAsync(query);

    public Task<IReadOnlyList<string>> ListTagsAsync()
        => _reader.ListTagsAsync();

    public Task<IReadOnlyList<string>> SuggestTagsAsync()
        => _reader.SuggestTagsAsync();

    public Task<IReadOnlyList<WorkItemSummary>> ListSummariesAsync(WorkItemListQuery query)
        => _reader.ListSummariesAsync(query);

    public Task<BacklogSummary> GetBacklogSummaryAsync(Guid? repositoryId)
        => _reader.GetBacklogSummaryAsync(repositoryId);

    public async Task<bool> UpdateAsync(
        WorkItemActor actor,
        string workItemId,
        string title,
        string description,
        IEnumerable<string>? tags = null,
        RemoteAiProviderOverrideMode? aiProviderOverride = null,
        Guid? aiProviderOverrideId = null,
        string? branchNameOverride = null,
        string? baseBranchOverride = null,
        Guid? repositoryId = null,
        string? issueUrl = null)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        var request = new RemoteUpdateWorkItemRequest
        {
            Title = title,
            Description = description,
            Tags = tags?.ToList(),
            AiProviderOverride = aiProviderOverride,
            AiProviderOverrideId = aiProviderOverrideId,
            BranchNameOverride = branchNameOverride,
            BaseBranchOverride = baseBranchOverride,
        };
        RemoteWorkItem? updated;
        for (var attempt = 1; ; attempt++)
        {
            if (issueUrl is not null || repositoryId is not null)
            {
                if (await _server.GetAsync(opts, workItemId) is not { } current) return false;
                var issueRepositoryId = issueUrl is null ? current.RepositoryId : await _reader.IssueRepositoryIdAsync(current);
                request.LinkedIssueUrl = await _issueLinks.CheckUpdateAsync(issueRepositoryId, current.LinkedIssueUrl, repositoryId, issueUrl);
                await SetRepositoryAsync(request, current, repositoryId);
            }
            try
            {
                updated = await _server.UpdateAsync(opts, workItemId, request, actor);
                break;
            }
            catch (WorkItemIldConflictException) when (attempt < MaxRepositoryChangeAttempts) { }
        }
        if (updated == null) return false;
        if (issueUrl is not null) await _issueLinks.StaleCommentRequestsAsync(workItemId, updated.LinkedIssueUrl);

        // Broadcast the edit so connected clients (e.g. the Taskboard) refresh
        // the card live instead of only on a manual page reload. An edit doesn't
        // change status, so old and new are both the current status; the
        // Taskboard's WorkItemStateChanged handler re-fetches the item, which
        // surfaces the new title/description/tags. Covers every update path —
        // UI and agent/MCP alike — since both flow through here.
        await _notifier.WorkItemStateChangedAsync(updated.Id, updated.Status, updated.Status);

        return true;
    }

    private const int MaxRepositoryChangeAttempts = 5;

    /// <summary>
    /// Has the update move the item to <paramref name="repositoryId"/>: the id with the whole block carrying the new address,
    /// provided the block is still the one read. An item that is there already is sent neither, so the stored id does not
    /// flip between the ids of the ILDs that edit it.
    /// </summary>
    private async Task SetRepositoryAsync(RemoteUpdateWorkItemRequest request, RemoteWorkItem current, Guid? repositoryId)
    {
        var moves = repositoryId is not null && repositoryId != current.RepositoryId;
        request.RepositoryId = moves ? repositoryId : null;
        request.Ild = null;
        if (moves)
        {
            request.Ild = RemoteIldBlock.ToReplace(current.Ild);
            request.Ild.RepositoryAddress = await AddressToNameAsync(repositoryId!.Value);
        }
        request.ExpectedIld = moves ? current.Ild : null;
        request.ExpectNoIld = moves && current.Ild is null;
    }

    public async Task<bool> LinkIssueAsync(WorkItemActor actor, string workItemId, string issueUrl)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        if (await _server.GetAsync(opts, workItemId) is not { } current) return false;
        var linkedIssueUrl = await _issueLinks.CheckUpdateAsync(await _reader.IssueRepositoryIdAsync(current), current.LinkedIssueUrl, null, issueUrl);
        var updated = await _server.UpdateAsync(opts, workItemId, new RemoteUpdateWorkItemRequest
        {
            LinkedIssueUrl = linkedIssueUrl,
        }, actor);
        if (updated == null) return false;
        await _issueLinks.StaleCommentRequestsAsync(workItemId, updated.LinkedIssueUrl);
        await _notifier.WorkItemStateChangedAsync(updated.Id, updated.Status, updated.Status);
        return true;
    }

    public async Task<bool> SetBranchNameOverrideAsync(WorkItemActor actor, string workItemId, string branchName)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        var updated = await _server.UpdateAsync(opts, workItemId, new RemoteUpdateWorkItemRequest
        {
            BranchNameOverride = branchName,
        }, actor);
        if (updated == null) return false;
        await _notifier.WorkItemStateChangedAsync(updated.Id, updated.Status, updated.Status);
        return true;
    }

    public Task<ReorderOutcome> ReorderAsync(
        WorkItemActor actor, string workItemId, string? aboveId, string? belowId, RemoteWorkItemStatus? targetStatus = null)
        => _transitions.ReorderAsync(actor, workItemId, aboveId, belowId, targetStatus);

    // ──────────────────────────────────────────────────────────────────
    // Transitions
    // ──────────────────────────────────────────────────────────────────

    public Task<bool> TransitionToBacklogAsync(WorkItemActor actor, string workItemId)
        => _transitions.TransitionToBacklogAsync(actor, workItemId);

    public Task<bool> TransitionToWorkQueueAsync(WorkItemActor actor, string workItemId)
        => _transitions.TransitionToWorkQueueAsync(actor, workItemId);

    public Task<bool> TransitionToReadyAsync(WorkItemActor actor, string workItemId)
        => _transitions.TransitionToReadyAsync(actor, workItemId);

    public Task<bool> TransitionToRunningAsync(WorkItemActor actor, string workItemId)
        => _transitions.TransitionToRunningAsync(actor, workItemId);

    public Task<bool> TransitionToHumanFeedbackAsync(WorkItemActor actor, string workItemId, string reason)
        => _transitions.TransitionToHumanFeedbackAsync(actor, workItemId, reason);

    public Task<bool> ParkWithoutRunAsync(WorkItemActor actor, string workItemId, string reason)
        => _transitions.ParkWithoutRunAsync(actor, workItemId, reason);

    public Task<bool> TransitionToDoneAsync(WorkItemActor actor, string workItemId)
        => _transitions.TransitionToDoneAsync(actor, workItemId);

    public Task<bool> MoveAsync(WorkItemActor actor, string workItemId, RemoteWorkItemStatus targetStatus)
        => _transitions.MoveAsync(actor, workItemId, targetStatus);

    public Task<bool> TransitionAsync(
        WorkItemActor actor,
        string workItemId,
        RemoteWorkItemStatus targetStatus,
        string? reason = null,
        string? actions = null,
        Guid? currentLoopRunId = null,
        string? humanFeedbackReason = null)
        => _transitions.TransitionAsync(actor, workItemId, targetStatus, reason, actions, currentLoopRunId, humanFeedbackReason);

    public async Task<IReadOnlyList<RemoteWorkItemHistoryEntry>?> GetHistoryAsync(string workItemId, CancellationToken ct = default)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId, ct);
        var history = await _server.GetHistoryAsync(opts, workItemId, ct);
        if (history is null) return null;

        // The migration that seeded Baselines could not see this instance's runs.
        var unlinked = history.Where(e => e.Kind == RemoteWorkItemHistoryKind.Baseline && e.ActorWorkItemId is null).ToList();
        if (unlinked.Count == 0) return history;
        if ((await _server.GetAsync(opts, workItemId, ct))?.CreatedByLoopRunId is { } runId
            && await _loopRunStore.GetByIdAsync(runId) is { } run)
        {
            foreach (var entry in unlinked)
                entry.ActorWorkItemId = run.WorkItemId;
        }
        return history;
    }

    // ──────────────────────────────────────────────────────────────────
    // Dependencies (server-only)
    // ──────────────────────────────────────────────────────────────────

    public Task<bool> AddDependencyAsync(WorkItemActor actor, string workItemId, string dependsOnWorkItemId)
        => _dependencies.AddDependencyAsync(actor, workItemId, dependsOnWorkItemId);

    public Task<string?> CheckNewDependencyAsync(string workItemId, string dependsOnWorkItemId)
        => _dependencies.CheckNewDependencyAsync(workItemId, dependsOnWorkItemId);

    public Task<bool> RemoveDependencyAsync(WorkItemActor actor, string workItemId, string dependsOnWorkItemId)
        => _dependencies.RemoveDependencyAsync(actor, workItemId, dependsOnWorkItemId);

    public Task<IReadOnlyList<WorkItemView>> GetDependenciesAsync(string workItemId)
        => _dependencies.GetDependenciesAsync(workItemId);

    public Task<IReadOnlyList<WorkItemView>> GetDependentsAsync(string workItemId)
        => _dependencies.GetDependentsAsync(workItemId);

    public Task<IReadOnlyList<RemoteWorkItemDependent>> GetDependentBriefsAsync(string workItemId)
        => _dependencies.GetDependentBriefsAsync(workItemId);

    public Task<bool> IsReadyAsync(string workItemId)
        => _dependencies.IsReadyAsync(workItemId);

    // ──────────────────────────────────────────────────────────────────
    // PR / cleanup (engine-only fields on LoopRun)
    // ──────────────────────────────────────────────────────────────────

    public async Task<bool> LinkPullRequestAsync(WorkItemActor actor, string workItemId, string prUrl)
    {
        var run = await _loopRunStore.GetLatestByWorkItemAsync(workItemId);

        // The link belongs to the work item, so it is recorded even when there
        // is no run to hang it on — a finished item can still have its PR
        // linked by hand. When there is a current run, it also gets the URL:
        // that is what the PR heartbeat and the PR node's re-visit path read.
        if (run != null)
        {
            await _loopRunStore.TryChangeRunAsync(run, _ => true, r => r.PrUrl = prUrl);
        }

        return await _merges.RecordPullRequestAsync(actor, workItemId, prUrl, run?.Id, merged: false,
            createdAt: run is null ? null : WorkItemReader.RunPrCreatedAt(run));
    }

    public Task<bool> RecordPullRequestAsync(WorkItemActor actor, string workItemId, string prUrl, Guid? loopRunId, bool merged = false, DateTime? createdAt = null)
        => _merges.RecordPullRequestAsync(actor, workItemId, prUrl, loopRunId, merged, createdAt);

    public Task RecordMergeAsync(string workItemId, Guid runId, string prUrl, WorkItemActor? mergedBy = null, DateTime? createdAt = null)
        => _merges.RecordMergeAsync(workItemId, runId, prUrl, mergedBy, createdAt);

    public Task<bool> CleanupToDoneAsync(WorkItemActor actor, string workItemId)
        => _transitions.CleanupToDoneAsync(actor, workItemId);

    public Task<bool> CleanupToBacklogAsync(WorkItemActor actor, string workItemId)
        => _transitions.CleanupToBacklogAsync(actor, workItemId);

    public Task<string?> GetBranchUrlAsync(WorkItemView workItem)
        => _branches.GetBranchUrlAsync(workItem);

    public Task<(bool Success, string? Branch, string? Error)> CommitAndPushBranchAsync(string workItemId)
        => _branches.CommitAndPushBranchAsync(workItemId);

    public Task<PullBranchResult> PullBranchAsync(string workItemId, CancellationToken cancellationToken = default)
        => _branches.PullBranchAsync(workItemId, cancellationToken);

    // ──────────────────────────────────────────────────────────────────
    // Human feedback
    // ──────────────────────────────────────────────────────────────────

    public Task<bool> SubmitHumanFeedbackInputAsync(string workItemId, Guid runId, string input, WorkItemActor? answeredBy = null, Guid? expectedRunNodeId = null)
        => _answers.SubmitHumanFeedbackInputAsync(workItemId, runId, input, answeredBy, expectedRunNodeId);

    public Task<bool> RejectHumanFeedbackAsync(string workItemId, Guid runId, string? input = null, WorkItemActor? answeredBy = null, Guid? expectedRunNodeId = null)
        => _answers.RejectHumanFeedbackAsync(workItemId, runId, input, answeredBy, expectedRunNodeId);

    public Task<bool> SubmitHumanFeedbackRespondAsync(string workItemId, Guid runId, string input, WorkItemActor? answeredBy = null, Guid? expectedRunNodeId = null)
        => _answers.SubmitHumanFeedbackRespondAsync(workItemId, runId, input, answeredBy, expectedRunNodeId);

    public Task<bool> SubmitHumanFeedbackEdgeAsync(string workItemId, Guid runId, string edgeName, string input, WorkItemActor? answeredBy = null, Guid? expectedRunNodeId = null)
        => _answers.SubmitHumanFeedbackEdgeAsync(workItemId, runId, edgeName, input, answeredBy, expectedRunNodeId);

    public Task<bool> SubmitHumanFeedbackAnswerAsync(string workItemId, Guid runId, Guid runNodeId, string output, string input, WorkItemActor? answeredBy = null, bool decidesOpenPrRequest = false)
        => _answers.SubmitHumanFeedbackAnswerAsync(workItemId, runId, runNodeId, output, input, answeredBy, decidesOpenPrRequest);

    /// <inheritdoc cref="WorkItemAnswers.StepLimitReason"/>
    public static string StepLimitReason(LoopRun run)
        => WorkItemAnswers.StepLimitReason(run);

    public Task<MergePullRequestResult?> MergePullRequestAsync(WorkItemActor mergedBy, string workItemId, bool deleteBranch, string? pinnedHeadSha = null)
        => _merges.MergePullRequestAsync(mergedBy, workItemId, deleteBranch, pinnedHeadSha);

    public Task<MergePullRequestResult?> MergeGreenPullRequestAsync(WorkItemActor mergedBy, string workItemId, bool deleteBranch)
        => _merges.MergeGreenPullRequestAsync(mergedBy, workItemId, deleteBranch);

    public Task<PullRequestHeadRead?> ReadPullRequestHeadAsync(string workItemId)
        => _merges.ReadPullRequestHeadAsync(workItemId);

    public async Task<bool> DeleteAsync(WorkItemActor actor, string workItemId)
    {
        var wi = await _reader.GetWorkItemAsync(workItemId);
        if (wi == null) return false;

        // Neighbours whose dependency lists change, read before the item is gone.
        IReadOnlyList<string> affectedIds = Array.Empty<string>();
        try
        {
            var opts = await _options.ResolveForWorkItemAsync(workItemId);
            affectedIds = await _dependencies.TryGetNeighbourIdsAsync(opts, workItemId);
            await _server.DeleteAsync(opts, workItemId, actor);
        }
        catch (InvalidOperationException) { /* No remote — local only. */ }
        await _notifier.WorkItemDeletedAsync(workItemId, affectedIds);
        await _changeFeed.PublishAsync(new WorkItemChange(workItemId, null, WorkItemChangeKind.Deleted, "Work item deleted", ActorChatSessionId: actor.ChatSessionId));
        await _loopRunStore.ClearWorkItemStatusReasonAsync(workItemId);
        await _agentAttachments.ForgetWorkItemAsync(workItemId);
        await _issueLinks.StaleCommentRequestsAsync(workItemId, null);
        foreach (var kind in new[] { RequestKinds.WorkItemEdit, RequestKinds.AnswerRun, RequestKinds.PrComment, RequestKinds.Merge })
            await _requestEvents.StaleAsync(kind, workItemId, _ => true, "The work item was deleted.");

        // Delete all LoopRuns for this work item. Reclaim each run's local
        // git state first — once the rows are gone the retention sweeper can
        // never find the worktrees and branches again. A run whose reclaim
        // fails keeps its row so a later sweep retries (the work item no longer exists on
        // the server, so the sweeper's current-run guard won't protect it).
        var runs = await _loopRunStore.GetAllByWorkItemAsync(workItemId);
        foreach (var run in runs)
        {
            await _transitions.StopRunIfActiveAsync(run, "Work item deleted");
            if (!await _runReclaimer.ReclaimLocalStateAsync(run))
                continue;
            await WithdrawPendingRequestsOfRunAsync(run.Id);
            await DeleteRunAsync(run.Id);
        }
        return true;
    }

    // ──────────────────────────────────────────────────────────────────
    // Attachments
    // ──────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<RemoteWorkItemAttachment>?> ListAttachmentsAsync(string workItemId, CancellationToken ct = default)
        => await _server.ListAttachmentsAsync(await _options.ResolveForWorkItemAsync(workItemId, ct), workItemId, ct);

    public async Task<AttachmentUploadResult> AddAttachmentsAsync(WorkItemActor actor, string workItemId, IReadOnlyList<RemoteAttachmentUpload> files, CancellationToken ct = default)
        => await _server.UploadAttachmentsAsync(await _options.ResolveForWorkItemAsync(workItemId, ct), workItemId, files, actor, ct);

    public async Task<(byte[] Content, string ContentType, string FileName)?> GetAttachmentAsync(string workItemId, Guid attachmentId, CancellationToken ct = default)
        => await _server.GetAttachmentAsync(await _options.ResolveForWorkItemAsync(workItemId, ct), workItemId, attachmentId, ct);

    public async Task<bool> DeleteAttachmentAsync(WorkItemActor actor, string workItemId, Guid attachmentId, CancellationToken ct = default)
    {
        var deleted = await _server.DeleteAttachmentAsync(await _options.ResolveForWorkItemAsync(workItemId, ct), workItemId, attachmentId, actor, ct);
        if (deleted)
            await _agentAttachments.ForgetAsync(workItemId, attachmentId, ct);
        return deleted;
    }

    // ──────────────────────────────────────────────────────────────────
    // Edit requests
    // ──────────────────────────────────────────────────────────────────

    public Task<WorkItemEditResult> ApplyEditAsync(
        WorkItemActor actor, string workItemId, RequestPayloads.WorkItemEdit edit, RequestPayloads.WorkItemEditSnapshot expected,
        bool earlierWriteUnanswered = false, CancellationToken ct = default)
        => _edits.ApplyEditAsync(actor, workItemId, edit, expected, earlierWriteUnanswered, ct);

    public async Task<bool> DeleteRunAsync(Guid runId)
    {
        var run = await _loopRunStore.GetByIdAsync(runId);
        var workItemId = run?.WorkItemId;
        // A check still running belongs to the run being deleted; it ends before its rows and logs go. A run that is still running is not deleted, so its checks stay.
        if (run is { Status: not LoopRunStatus.Running })
            await _runChecks.CancelRunAsync(runId);
        if (workItemId is null || !await _loopRunStore.DeleteAsync(runId)) return false;
        CheckLogFiles.DeleteForRun(runId);
        _runChecks.ReleaseRun(runId);
        await _requestEvents.StaleAsync(RequestKinds.AnswerRun, workItemId, r => RequestPayloads.AnswerRun.Read(r.Payload).RunId == runId,
            "The run was deleted.", CancellationToken.None);
        return true;
    }

    public async Task WithdrawPendingRequestsOfRunAsync(Guid runId, CancellationToken ct = default)
    {
        var pending = await _requests.ListAsync(
            new RequestQuery(null, RequesterKinds.Run, runId, RequestStates.Pending, RequestKinds.WorkItemEdit), ct);
        // A request decided in the meantime is left as it is.
        foreach (var request in pending)
        {
            if (await _requests.WithdrawAsync(request.Id, RequesterKinds.Run, runId, ct) > 0)
                await _requestEvents.DecidedAsync((await _requests.GetAsync(request.Id, ct))!);
        }
    }

    // ──────────────────────────────────────────────────────────────────
    // Mapping helpers
    // ──────────────────────────────────────────────────────────────────

    internal static RemoteWorkItemStatus MapToRemote(WorkItemStatus s) => s switch
    {
        WorkItemStatus.Backlog => RemoteWorkItemStatus.Backlog,
        WorkItemStatus.WorkQueue => RemoteWorkItemStatus.WorkQueue,
        WorkItemStatus.Ready => RemoteWorkItemStatus.Ready,
        WorkItemStatus.Running => RemoteWorkItemStatus.Running,
        WorkItemStatus.HumanFeedback => RemoteWorkItemStatus.HumanFeedback,
        WorkItemStatus.WaitingForIld => RemoteWorkItemStatus.WaitingForIld,
        WorkItemStatus.Done => RemoteWorkItemStatus.Done,
        _ => RemoteWorkItemStatus.Backlog,
    };
}
