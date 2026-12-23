using System.Net;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Local;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Implementations.RemoteProviders;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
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
    private readonly IRunReclaim _runHost;
    private readonly IRepositoryManager _repoManager;
    private readonly IProviderStore _providerStore;
    private readonly IEventLogService _eventLog;
    private readonly ILoopRunStore _loopRunStore;
    private readonly IWorkItemNotifier _notifier;
    private readonly IWorkItemServerClient _server;
    private readonly IWorkItemServerOptionsResolver _options;
    private readonly BootstrapCredentials _instance;
    private readonly IWorktreePreviewService _previewService;
    private readonly IWorkItemScheduler? _scheduler;
    private readonly ILoopEngine? _engine;
    private readonly IRunReclaimer _runReclaimer;
    private readonly IRemoteProvider? _remoteProvider;
    private readonly ILogger<WorkItemManager> _logger;
    private readonly RepositoryParallelismHolds _repositoryHolds;
    private readonly RunPreparations? _runPreparations;
    private readonly IFinishedRunCleaner? _finishedRunCleaner;
    private readonly IRequestStore? _requests;
    private readonly IAgentAttachmentStore? _agentAttachments;
    private readonly IIssueLinkService _issueLinks;
    private readonly IRequestEvents? _requestEvents;
    private readonly IWorkItemDefaultsWriter? _defaultsWriter;
    private readonly WorkItemPermissionCutoff? _carryOverCutoff;

    private readonly IWorkItemChangeFeed? _changeFeed;
    private readonly IRunChecks? _runChecks;
    private readonly ILoopTemplateResolver? _loopResolver;
    private readonly ILoopTemplateStore? _templates;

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
        IWorkItemNotifier? notifier = null,
        IWorktreePreviewService? previewService = null,
        IWorkItemScheduler? scheduler = null,
        ILoopEngine? engine = null,
        IRunReclaimer? runReclaimer = null,
        IRemoteProvider? remoteProvider = null,
        ILogger<WorkItemManager>? logger = null,
        RepositoryParallelismHolds? repositoryHolds = null,
        IFinishedRunCleaner? finishedRunCleaner = null,
        IRequestStore? requests = null,
        RunPreparations? runPreparations = null,
        IWorkItemChangeFeed? changeFeed = null,
        IAgentAttachmentStore? agentAttachments = null,
        IRunChecks? runChecks = null,
        IRequestEvents? requestEvents = null,
        IWorkItemDefaultsWriter? defaultsWriter = null,
        WorkItemPermissionCutoff? carryOverCutoff = null,
        ILoopTemplateResolver? loopResolver = null,
        ILoopTemplateStore? templates = null)
    {
        _loopResolver = loopResolver;
        _templates = templates;
        _defaultsWriter = defaultsWriter;
        _carryOverCutoff = carryOverCutoff;
        _issueLinks = issueLinks;
        _requestEvents = requestEvents;
        _runChecks = runChecks;
        _changeFeed = changeFeed;
        _agentAttachments = agentAttachments;
        _runPreparations = runPreparations;
        _runHost = runHost;
        _requests = requests;
        _repoManager = repoManager;
        _providerStore = providerStore;
        _eventLog = eventLog;
        _loopRunStore = loopRunStore;
        _server = server;
        _options = options;
        _instance = instance;
        _notifier = notifier ?? new NoopWorkItemNotifier();
        _previewService = previewService ?? new NoopPreviewService();
        _scheduler = scheduler;
        _engine = engine;
        _runReclaimer = runReclaimer ?? new RunReclaimer(repoManager, providerStore, _runHost, _previewService, _notifier);
        _remoteProvider = remoteProvider;
        _logger = logger ?? NullLogger<WorkItemManager>.Instance;
        _repositoryHolds = repositoryHolds ?? new RepositoryParallelismHolds();
        _finishedRunCleaner = finishedRunCleaner;
    }

    /// <summary>
    /// Finish a run a human has decided is over: stop it, and leave the row
    /// terminal with a completion timestamp. That terminal status is what takes
    /// the work item out of the Active Work Item Set, so the scheduler stops
    /// heartbeating it and gives its concurrency slot back — a run left alive
    /// behind a finished item holds that slot for the lifetime of the process.
    /// The run's worktree, local branch and session snapshots then go
    /// (<see cref="IFinishedRunCleaner"/>); the row stays until retention.
    /// </summary>
    private async Task EndRunAsync(LoopRun run, string reason)
    {
        await StopRunIfActiveAsync(run, reason);

        // Belt and braces, for the no-engine wiring and for a best-effort stop
        // that failed: the row has to end terminal and timestamped, or the
        // retention sweeper never sees it and its work item keeps a slot.
        var endedHere = IsAlive(run.Status);
        await _loopRunStore.MarkEndedAsync(run.Id, endedHere ? LoopRunStatus.Cancelled : run.Status,
            run.CompletedAt ?? DateTime.UtcNow, run.HumanFeedbackReason);
        if (endedHere)
            await _eventLog.TryAppendAsync(run.Id, EventType.LoopRunCancelled, reason, _logger);
        await RemoveLocalStateAsync(run.Id);
    }

    private Task RemoveLocalStateAsync(Guid runId)
        => _finishedRunCleaner?.RemoveLocalStateAsync(runId) ?? Task.CompletedTask;

    private static bool IsAlive(LoopRunStatus status)
        => status is LoopRunStatus.Running or LoopRunStatus.WaitingHuman;

    /// <summary>
    /// Stop a still-active run, leaving its work item's status to the caller.
    ///
    /// <see cref="ILoopEngine.StopRunAsync"/> and not <c>CancelRunAsync</c>:
    /// the latter parks the work item in HumanFeedback, and every caller here
    /// is on its way to giving the item a status of its own. Inheriting that
    /// park would pop a needs-attention toast on the card the human just
    /// finished, outliving the status written over it a moment later.
    /// </summary>
    private async Task StopRunIfActiveAsync(LoopRun run, string reason, Guid? actorChatSessionId = null)
    {
        if (run.Status is not (LoopRunStatus.Running or LoopRunStatus.WaitingHuman) || _engine is null)
            return;

        try { await _engine.StopRunAsync(run.Id, reason, actorChatSessionId); } catch { /* best effort */ }
        // StopRunAsync persisted through its own scope; refresh our tracked
        // instance so we don't write stale state back over it.
        try { await _loopRunStore.ReloadAsync(run); } catch { /* row may be gone */ }
    }

    /// <summary>
    /// Best-effort stop of any worktree preview running for the given path so a
    /// finished work item stops hogging its preview ports. No-ops when the path
    /// is empty or no preview is running. Failures are swallowed — preview
    /// teardown must never block a Done transition.
    /// </summary>
    private async Task StopPreviewIfRunningAsync(string workItemId, string? worktreePath)
    {
        if (string.IsNullOrWhiteSpace(worktreePath) || !_previewService.IsPreviewRunning(worktreePath))
            return;

        try
        {
            await _previewService.StopAsync(worktreePath);
            await _notifier.PreviewStateChangedAsync(workItemId);
        }
        catch { /* best effort — never block the Done transition */ }
    }

    /// <summary>
    /// The WorkItem Server promotes a Work Queue item to Ready within the Done
    /// transition of its last open dependency, and announces nothing: say so
    /// for each Ready dependent, so a board shows it Ready without a reload.
    /// Best effort, and it never throws: the transition has already happened,
    /// and whatever fails here leaves only the cards to catch up on the
    /// board's next reload.
    /// </summary>
    private async Task AnnouncePromotedDependentsAsync(WorkItemServerOptions opts, string workItemId)
    {
        try
        {
            var ready = await _server.ListAsync(opts, RemoteWorkItemStatus.Ready, tags: null);
            foreach (var dependent in ready.Where(w => w.Dependencies.Contains(workItemId)))
                await _notifier.WorkItemStateChangedAsync(dependent.Id, RemoteWorkItemStatus.WorkQueue, RemoteWorkItemStatus.Ready);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not announce the Ready dependents of {WorkItemId}", workItemId);
        }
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
        bool useExistingBranch = false,
        string? issueUrl = null,
        RemoteWorkItemPermissions? permissions = null,
        string? idempotencyKey = null,
        bool issueLinkChecked = false)
    {
        var opts = await _options.ResolveForRepositoryAsync(repositoryId);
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
            if (forceStatus == RemoteWorkItemStatus.WorkQueue && !HasLoop(tags?.ToList() ?? []))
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
            UseExistingBranch = useExistingBranch,
            LinkedIssueUrl = issueLink,
            Ild = new RemoteIldBlock { Version = RemoteIldBlock.CurrentVersion, Permissions = permissions ?? await DefaultPermissionsAsync(repositoryId) },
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

    public async Task<WorkItemView?> GetWorkItemAsync(string workItemId)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        var remote = await _server.GetAsync(opts, workItemId);
        return remote == null ? null : await ViewOfAsync(opts, remote);
    }

    public async Task<IReadOnlyDictionary<string, WorkItemBrief>> GetBriefsAsync(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return new Dictionary<string, WorkItemBrief>();
        var found = await _server.GetBriefsAsync(await _options.ResolveForWorkItemAsync(ids.First()), ids.ToList());
        return found.ToDictionary(b => b.Id, b => new WorkItemBrief(b.Title, b.RepositoryId));
    }

    private async Task<WorkItemView> ViewOfAsync(WorkItemServerOptions opts, RemoteWorkItem remote)
    {
        var defaults = new PermissionDefaults();
        var view = await ViewOfAsync(opts, remote, await _loopRunStore.GetAllByWorkItemAsync(remote.Id),
            await _loopRunStore.GetWorkItemStatusReasonAsync(remote.Id),
            (await PendingRequestsAsync([remote.Id])).GetValueOrDefault(remote.Id), defaults);
        SendDefaults(opts, defaults);
        return view;
    }

    /// <summary>A work item the server has just returned, joined with its runs and status reason.</summary>
    private async Task<WorkItemView> ViewOfAsync(
        WorkItemServerOptions opts, RemoteWorkItem remote, IReadOnlyList<LoopRun> runs, WorkItemStatusReason? statusReason, int pendingRequests,
        PermissionDefaults defaults)
    {
        await RecordUnreportedPullRequestsAsync(opts, remote, runs);
        var currentRun = CurrentRun(runs);
        var view = BuildView(remote, currentRun, runs, _previewService.IsPreviewRunning(currentRun?.WorktreePath ?? string.Empty), _previewService.PreviewState(currentRun?.WorktreePath ?? string.Empty), statusReason);
        view.PendingRequestCount = pendingRequests;
        view.Permissions ??= await ReadAsDefaultsAsync(remote, defaults);
        if (_agentAttachments is not null && view.Attachments.Count > 0)
            view.AgentUploadedAttachmentIds = (await _agentAttachments.AgentUploadedAmongAsync(remote.Id, view.Attachments.Select(a => a.Id).ToList())).ToList();
        return view;
    }

    /// <summary>The permissions a new item of <paramref name="repositoryId"/> starts with: the repository's defaults, or the table's when it has none (ADR-0047).</summary>
    private async Task<RemoteWorkItemPermissions> DefaultPermissionsAsync(Guid? repositoryId, PermissionDefaults? cache = null)
    {
        var key = repositoryId ?? Guid.Empty;
        if (cache is null || !cache.ByRepository.TryGetValue(key, out var defaults))
        {
            var repo = repositoryId is { } id ? await _providerStore.GetRepositoryByIdAsync(id) : null;
            defaults = repo?.DefaultWorkItemPermissions ?? WorkItemPermissions.Defaults();
            if (cache is not null) cache.ByRepository[key] = defaults;
        }
        return WorkItemPermissionMapping.ToRemote(defaults);
    }

    /// <summary>
    /// What an item with no permissions reads as: its repository's defaults. An item that existed before the permissions
    /// arrived keeps its old tags as permissions (<c>AutoMerge</c> gives Merge = Allow, <c>HIL</c> gives Open PR = Ask);
    /// on any later item the tags grant nothing (ADR-0047).
    /// </summary>
    private async Task<RemoteWorkItemPermissions> InitialPermissionsAsync(RemoteWorkItem remote, PermissionDefaults? cache = null)
    {
        var permissions = await DefaultPermissionsAsync(remote.RepositoryId, cache);
        if (_carryOverCutoff is null || remote.CreatedAt >= await _carryOverCutoff.GetAsync()) return permissions;
        if (remote.Tags.Contains("AutoMerge", StringComparer.OrdinalIgnoreCase)) permissions.Merge = RemoteWorkItemPermissionState.Allow;
        if (remote.Tags.Contains("HIL", StringComparer.OrdinalIgnoreCase)) permissions.OpenPr = RemoteWorkItemPermissionState.Ask;
        return permissions;
    }

    /// <summary>The permissions a view without a block shows, noted in <paramref name="defaults"/> to be written to the server afterwards.</summary>
    private async Task<RemoteWorkItemPermissions> ReadAsDefaultsAsync(RemoteWorkItem remote, PermissionDefaults defaults)
    {
        var permissions = await InitialPermissionsAsync(remote, defaults);
        if (remote.Ild is null)
            defaults.Missing.Add(new RemoteIldDefault(remote.Id, new RemoteIldBlock { Version = RemoteIldBlock.CurrentVersion, Permissions = permissions }));
        return permissions;
    }

    /// <summary>Hands the items a read found without a block to the background writer: a read does not write (ADR-0047).</summary>
    private void SendDefaults(WorkItemServerOptions opts, PermissionDefaults defaults)
    {
        if (defaults.Missing.Count > 0)
            _defaultsWriter?.Enqueue(opts, WorkItemActor.System(_instance.Username, "default permissions"), defaults.Missing);
    }

    /// <summary>What one read learns about permissions: each repository's defaults looked up once, and the items found without a block.</summary>
    private sealed class PermissionDefaults
    {
        public Dictionary<Guid, WorkItemPermissions> ByRepository { get; } = [];
        public List<RemoteIldDefault> Missing { get; } = [];
    }

    public async Task<RemoteWorkItemPermissions?> SetPermissionsAsync(WorkItemActor actor, string workItemId, RemoteWorkItemPermissions permissions)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        var remote = await _server.GetAsync(opts, workItemId);
        if (remote == null) return null;

        var existing = remote.Ild;
        var written = await _server.UpdateAsync(opts, workItemId, new RemoteUpdateWorkItemRequest
        {
            Ild = new RemoteIldBlock
            {
                Version = Math.Max(existing?.Version ?? 0, RemoteIldBlock.CurrentVersion),
                // The keys this version does not know stay, in the permissions as in the block (ADR-0049).
                Permissions = new RemoteWorkItemPermissions
                {
                    OpenPr = permissions.OpenPr, Merge = permissions.Merge, PrComments = permissions.PrComments,
                    IssueComments = permissions.IssueComments, CreateWorkItems = permissions.CreateWorkItems,
                    Extra = existing?.Permissions?.Extra,
                },
                Extra = existing?.Extra,
            },
            ExpectedIld = existing,
            ExpectNoIld = existing == null,
        }, actor);
        if (written == null) return null;
        await _notifier.WorkItemStateChangedAsync(written.Id, written.Status, written.Status);
        return written.Ild?.Permissions;
    }

    public async Task<bool> IsMergeAllowedAsync(string workItemId)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        var remote = await _server.GetAsync(opts, workItemId);
        if (remote == null) return false;
        if (remote.Ild?.Permissions is { } stored) return stored.Merge == RemoteWorkItemPermissionState.Allow;
        var defaults = new PermissionDefaults();
        var permissions = await ReadAsDefaultsAsync(remote, defaults);
        SendDefaults(opts, defaults);
        return permissions.Merge == RemoteWorkItemPermissionState.Allow;
    }

    public async Task<IReadOnlyList<WorkItemView>> ListAsync(
        RemoteWorkItemStatus? status,
        Guid? createdByLoopRunId,
        Guid? repositoryId,
        int skip,
        int take)
    {
        var page = await ListPageAsync(new WorkItemListQuery
        {
            Statuses = status is { } s ? [s] : null,
            CreatedByLoopRunId = createdByLoopRunId,
            RepositoryId = repositoryId,
            OrderBy = WorkItemOrderBy.CreatedAt,
            Skip = skip,
            Take = take,
        });
        return page.Items;
    }

    public async Task<WorkItemPage> ListPageAsync(WorkItemListQuery query)
    {
        var opts = await _options.ResolveForRepositoryAsync(query.RepositoryId);
        var all = await ListCandidatesAsync(opts, query);
        if (all.Count == 0) return new WorkItemPage(Array.Empty<WorkItemView>(), 0);

        // A view's creator is its current run's, falling back to the item's own,
        // so filtering by creator needs every candidate's runs up front.
        IReadOnlyDictionary<string, List<LoopRun>>? candidateRuns = null;
        Func<RemoteWorkItem, Guid?>? creatorOf = null;
        if (query.CreatedByLoopRunId.HasValue)
        {
            candidateRuns = await RunsByWorkItemAsync(all.Select(w => w.Id).ToList());
            creatorOf = w => CurrentRun(candidateRuns.GetValueOrDefault(w.Id) ?? [])?.CreatedByLoopRunId ?? w.CreatedByLoopRunId;
        }

        var matching = ApplyListQuery(all, query, all.ToDictionary(w => w.Id, w => w.Status), creatorOf).ToList();
        var page = matching.Skip(ClampSkip(query.Skip)).Take(ClampTake(query.Take)).ToList();
        if (page.Count == 0) return new WorkItemPage(Array.Empty<WorkItemView>(), matching.Count);

        var pageIds = page.Select(w => w.Id).ToList();
        var runsByWorkItem = candidateRuns ?? await RunsByWorkItemAsync(pageIds);
        var statusReasons = await _loopRunStore.GetWorkItemStatusReasonsAsync(pageIds);
        var pendingRequests = await PendingRequestsAsync(pageIds);
        var views = new List<WorkItemView>(page.Count);
        var defaults = new PermissionDefaults();
        foreach (var remote in page)
            views.Add(await ViewOfAsync(opts, remote, runsByWorkItem.GetValueOrDefault(remote.Id) ?? [],
                statusReasons.GetValueOrDefault(remote.Id), pendingRequests.GetValueOrDefault(remote.Id), defaults));
        SendDefaults(opts, defaults);
        return new WorkItemPage(views, matching.Count);
    }

    /// <summary>
    /// The items a page can come from. Actionability reads the status of every
    /// dependency, so only then, or with no status asked for, is the whole list
    /// needed; otherwise the server is asked for each status on its own.
    /// </summary>
    private async Task<IReadOnlyList<RemoteWorkItem>> ListCandidatesAsync(WorkItemServerOptions opts, WorkItemListQuery query)
    {
        if (query.ActionableOnly || query.Statuses is not { Count: > 0 } statuses)
            return await _server.ListAsync(opts, status: null, tags: null);

        var items = new List<RemoteWorkItem>();
        foreach (var status in statuses.Distinct())
            items.AddRange(await _server.ListAsync(opts, status, tags: null));
        // An item that changed status between two reads can be in both.
        return items.DistinctBy(w => w.Id).ToList();
    }

    private async Task<IReadOnlyDictionary<string, List<LoopRun>>> RunsByWorkItemAsync(IReadOnlyCollection<string> workItemIds)
        => (await _loopRunStore.GetAllByWorkItemsAsync(workItemIds))
            .GroupBy(r => r.WorkItemId)
            .ToDictionary(g => g.Key, g => g.ToList());

    /// <summary>
    /// The run a work item's view reflects: the live one, else the latest run
    /// when it stopped short. None when the latest completed: an older run that
    /// stopped short is history then, and must not speak for the item.
    /// </summary>
    private static LoopRun? CurrentRun(IReadOnlyList<LoopRun> runs)
        => runs.FirstOrDefault(r => r.Status is LoopRunStatus.Running or LoopRunStatus.WaitingHuman)
           ?? (LatestRun(runs) is { Status: not LoopRunStatus.Completed } latest ? latest : null);

    public async Task<IReadOnlyDictionary<RemoteWorkItemStatus, int>> CountByStatusAsync(WorkItemListQuery query)
    {
        var opts = await _options.ResolveForRepositoryAsync(query.RepositoryId);
        var all = await _server.ListAsync(opts, status: null, tags: null);
        var byStatus = ApplyListQuery(all, query with { Statuses = null }, all.ToDictionary(w => w.Id, w => w.Status))
            .GroupBy(w => w.Status)
            .ToDictionary(g => g.Key, g => g.Count());
        return Enum.GetValues<RemoteWorkItemStatus>().ToDictionary(s => s, s => byStatus.GetValueOrDefault(s));
    }

    public async Task<IReadOnlyList<string>> ListTagsAsync()
    {
        var opts = await _options.ResolveForRepositoryAsync(null);
        var all = await _server.ListAsync(opts, status: null, tags: null);
        // Tags match case-insensitively, so spellings that differ only in case
        // are one tag, listed once under its first spelling in this order.
        return all
            .SelectMany(w => w.Tags)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t, StringComparer.Ordinal)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<string>> SuggestTagsAsync()
    {
        var opts = await _options.ResolveForRepositoryAsync(null);
        var all = await _server.ListAsync(opts, status: null, tags: null);
        var loops = _templates is null ? [] : await _templates.GetAllAsync(0, int.MaxValue, includeArchived: true);
        var loopNames = loops.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return all
            .SelectMany(w => w.Tags.Select(tag => (Tag: tag, w.CreatedAt)))
            .Where(use => !loopNames.Contains(use.Tag))
            .GroupBy(use => use.Tag, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Max(use => use.CreatedAt))
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Select(use => use.Tag).Min(StringComparer.Ordinal)!)
            .ToList();
    }

    public async Task<IReadOnlyList<WorkItemSummary>> ListSummariesAsync(WorkItemListQuery query)
    {
        var opts = await _options.ResolveForRepositoryAsync(query.RepositoryId);
        // Load the whole graph (not just the requested page/status) so reverse
        // edges and dependency status resolve across every item — the same
        // full-load pattern GetDependentsAsync uses. No LoopRun merge is needed:
        // every projected field already lives on the server entity.
        var all = await _server.ListAsync(opts, status: null, tags: null);
        if (all.Count == 0) return Array.Empty<WorkItemSummary>();

        var statusById = all.ToDictionary(w => w.Id, w => w.Status);
        var blocksCount = BuildReverseEdgeCounts(all);

        return ApplyListQuery(all, query, statusById)
            .Skip(ClampSkip(query.Skip))
            .Take(ClampTake(query.Take))
            .Select(w => new WorkItemSummary(
                w.Id,
                w.Title,
                w.Description,
                w.Status,
                w.Priority,
                w.Tags,
                w.Dependencies,
                blocksCount.GetValueOrDefault(w.Id),
                IsActionable(w, statusById),
                w.CreatedAt,
                w.UpdatedAt,
                w.RepositoryId,
                w.CreatedByLoopRunId,
                w.CreatedByChatSessionId,
                w.CreatedByExternalGrantId,
                w.LinkedIssueUrl))
            .ToList();
    }

    private static int ClampSkip(int skip) => skip < 0 ? 0 : skip;
    private static int ClampTake(int take) => take <= 0 ? 100 : take;

    /// <summary>
    /// The filtering and ordering every listing shares, skip and take aside.
    /// <paramref name="creatorOf"/> decides whose creator a run filter matches;
    /// by default the item's own.
    /// </summary>
    private static IOrderedEnumerable<RemoteWorkItem> ApplyListQuery(
        IEnumerable<RemoteWorkItem> items,
        WorkItemListQuery query,
        IReadOnlyDictionary<string, RemoteWorkItemStatus> statusById,
        Func<RemoteWorkItem, Guid?>? creatorOf = null)
    {
        creatorOf ??= w => w.CreatedByLoopRunId;
        var filtered = items;
        if (query.Statuses is { Count: > 0 } statuses) filtered = filtered.Where(w => statuses.Contains(w.Status));
        if (query.RepositoryId.HasValue) filtered = filtered.Where(w => w.RepositoryId == query.RepositoryId.Value);
        if (query.CreatedByLoopRunId.HasValue) filtered = filtered.Where(w => creatorOf(w) == query.CreatedByLoopRunId.Value);
        var wanted = (query.Tags ?? Array.Empty<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count > 0)
        {
            filtered = query.TagMatch == WorkItemTagMatch.All
                ? filtered.Where(w => wanted.IsSubsetOf(w.Tags.ToHashSet(StringComparer.OrdinalIgnoreCase)))
                : filtered.Where(w => w.Tags.Any(wanted.Contains));
        }
        var search = query.Search?.Trim();
        if (!string.IsNullOrEmpty(search))
        {
            filtered = filtered.Where(w =>
                w.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
                || (w.Description?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                || w.Id.Contains(search, StringComparison.OrdinalIgnoreCase));
        }
        if (query.ActionableOnly)
            filtered = filtered.Where(w => IsActionable(w, statusById));

        return query.OrderBy switch
        {
            WorkItemOrderBy.Priority => filtered.Order(WorkItemOrder.Board),
            WorkItemOrderBy.CreatedAt => filtered.OrderByDescending(w => w.CreatedAt).ThenByDescending(w => w.Id, StringComparer.Ordinal),
            _ => filtered.OrderByDescending(w => w.UpdatedAt).ThenByDescending(w => w.Id, StringComparer.Ordinal),
        };
    }

    public async Task<BacklogSummary> GetBacklogSummaryAsync(Guid? repositoryId)
    {
        var opts = await _options.ResolveForRepositoryAsync(repositoryId);
        var all = await _server.ListAsync(opts, status: null, tags: null);
        // Dependency status is resolved against the whole graph; the counts are
        // scoped to the requested repository (when one is supplied).
        var statusById = all.ToDictionary(w => w.Id, w => w.Status);
        var scoped = repositoryId.HasValue
            ? all.Where(w => w.RepositoryId == repositoryId.Value).ToList()
            : all.ToList();

        var byStatus = scoped
            .GroupBy(w => w.Status)
            .ToDictionary(g => g.Key.ToString(), g => g.Count());
        var actionable = scoped.Count(w => IsActionable(w, statusById));

        return new BacklogSummary(
            scoped.Count,
            byStatus,
            scoped.Count - actionable,
            actionable);
    }

    /// <summary>
    /// Count, per work item id, how many other items declare it as a
    /// dependency — the reverse "blocks" edges (what frees up if this item
    /// completes).
    /// </summary>
    private static Dictionary<string, int> BuildReverseEdgeCounts(IReadOnlyList<RemoteWorkItem> all)
    {
        var counts = new Dictionary<string, int>();
        foreach (var w in all)
            foreach (var dep in w.Dependencies)
                counts[dep] = counts.GetValueOrDefault(dep) + 1;
        return counts;
    }

    /// <summary>
    /// An item is actionable now when every dependency it lists is Done
    /// (vacuously true when it has none) — the same readiness rule the server
    /// applies in PromoteWorkQueueItemsAsync. A dependency id missing from the
    /// graph counts as not-Done, so the item stays blocked.
    /// </summary>
    private static bool IsActionable(RemoteWorkItem w, IReadOnlyDictionary<string, RemoteWorkItemStatus> statusById)
        => w.Dependencies.All(id => statusById.TryGetValue(id, out var s) && s == RemoteWorkItemStatus.Done);

    /// <summary>
    /// The run whose lifetime defines the work item's Started/Completed times:
    /// the most recently started run regardless of status. A successfully
    /// finished run is <see cref="LoopRunStatus.Completed"/> and is therefore
    /// excluded from the current-run selection above, so it must be picked up
    /// here for the work item to surface its completion time.
    /// </summary>
    private static LoopRun? LatestRun(IEnumerable<LoopRun> runs)
        => runs.OrderByDescending(r => r.StartedAt ?? r.CreatedAt).ThenByDescending(r => r.Id).FirstOrDefault();

    private WorkItemView BuildView(
        RemoteWorkItem remote,
        LoopRun? run,
        IReadOnlyList<LoopRun> runs,
        bool isPreviewRunning,
        string previewState,
        WorkItemStatusReason? statusReason)
    {
        var timingRun = LatestRun(runs);
        return new WorkItemView
        {
            Id = remote.Id,
            Title = remote.Title,
            Description = remote.Description,
            CreatedBy = remote.CreatedBy,
            CreatedAt = remote.CreatedAt,
            UpdatedAt = remote.UpdatedAt,
            Priority = remote.Priority,
            Status = remote.Status,
            Tags = remote.Tags,
            HumanFeedbackActions = remote.HumanFeedbackActions,
            AiProviderOverride = remote.AiProviderOverride,
            AiProviderOverrideId = remote.AiProviderOverrideId,
            BranchNameOverride = remote.BranchNameOverride,
            BaseBranchOverride = remote.BaseBranchOverride,
            UseExistingBranch = remote.UseExistingBranch,
            IssueUrl = remote.LinkedIssueUrl,
            Permissions = remote.Ild?.Permissions,
            RepositoryId = remote.RepositoryId,
            RunRepositoryId = run?.RepositoryId,
            CreatedByLoopRunId = run?.CreatedByLoopRunId ?? remote.CreatedByLoopRunId,
            CreatedByChatSessionId = remote.CreatedByChatSessionId,
            CreatedByExternalGrantId = remote.CreatedByExternalGrantId,
            StartedAt = timingRun?.StartedAt,
            CompletedAt = timingRun?.CompletedAt,
            WorktreePath = run?.WorktreePath,
            BranchName = run?.BranchName,
            PrUrl = run?.PrUrl,
            IsPrMerged = run?.IsPrMerged == true,
            HumanFeedbackReason = run?.HumanFeedbackReason,
            StatusReason = statusReason?.Text,
            StatusReasonAt = statusReason?.At,
            CurrentLoopRunId = run?.Id,
            LatestLoopRunId = timingRun?.Id,
            CurrentNodeLabel = ResolveCurrentNodeLabel(run),
            IsPreviewRunning = isPreviewRunning,
            PreviewState = previewState,
            PrStatus = ResolvePrStatus(run?.PrSnapshot),
            PullRequests = BuildPrHistory(remote, runs),
            Attachments = remote.Attachments,
            // The latest pass's hold is only meaningful while the item is still Ready.
            RepositoryParallelismHold = remote.Status == RemoteWorkItemStatus.Ready ? _repositoryHolds.Get(remote.Id) : null,
            // Only a running item can be waiting on its container.
            PreparingContainer = remote.Status == RemoteWorkItemStatus.Running && _runPreparations?.IsPreparing(remote.Id) == true,
        };
    }

    /// <summary>
    /// One observation of a PR on a work item: what the server holds for the
    /// item, or what a live run still carries. Both collapse into this shape so
    /// the dedup and ordering rules never have to ask where an entry came from.
    /// </summary>
    private readonly record struct PrSighting(
        string Url,
        Guid? RunId,
        bool Merged,
        string? Snapshot,
        DateTime CreatedAt);

    /// <summary>
    /// Every PR ever opened against the work item, deduplicated by URL and
    /// ordered newest run first — the order the detail dialog renders, so the PR
    /// a human most likely wants is at the top.
    ///
    /// The PRs the <b>server</b> holds are the durable record: they survive the
    /// run being reclaimed and this ILD instance being reset. The PRs on live
    /// runs are unioned in so a PR shows the moment a run has it, even before
    /// the server has been told (see
    /// <see cref="RecordUnreportedPullRequestsAsync"/>) — and because only a
    /// live run carries the throwaway state a server record has no business
    /// holding: the heartbeat's badge snapshot, and a run id that still
    /// resolves to something. ADR-0008 gives each run at most one PR, so a URL
    /// seen on several runs (a retry pointed back at its predecessor's PR)
    /// collapses to one entry attributed to the newest of them.
    /// </summary>
    private static IReadOnlyList<WorkItemPullRequest> BuildPrHistory(RemoteWorkItem remote, IReadOnlyList<LoopRun> runs)
    {
        var sightings = runs
            .Where(r => !string.IsNullOrWhiteSpace(r.PrUrl))
            .Select(r => new PrSighting(r.PrUrl!, r.Id, r.IsPrMerged, r.PrSnapshot, RunPrCreatedAt(r)))
            .Concat(remote.PullRequests.Select(p => new PrSighting(p.Url, p.LoopRunId, p.Merged, null, p.CreatedAt)))
            .OrderByDescending(s => s.CreatedAt)
            .ToList();
        if (sightings.Count == 0) return Array.Empty<WorkItemPullRequest>();

        var liveRunIds = runs.Select(r => r.Id).ToHashSet();

        // GroupBy keeps both the groups and their contents in source order, so
        // the newest sighting leads each group and the groups themselves come
        // out newest-first.
        return sightings
            .GroupBy(s => s.Url, StringComparer.Ordinal)
            .Select(g => new WorkItemPullRequest(
                g.Key,
                // Provenance is only worth reporting while the run is still
                // there to link to; a reclaimed run leaves the entry standing
                // on its own.
                g.Select(s => s.RunId).FirstOrDefault(id => id is { } runId && liveRunIds.Contains(runId)),
                // Merge is monotonic: a later sighting never un-merges a PR.
                g.Any(s => s.Merged),
                ResolvePrStatus(g.FirstOrDefault(s => !string.IsNullOrEmpty(s.Snapshot)).Snapshot),
                g.Min(s => s.CreatedAt)))
            .ToList();
    }

    /// <summary>
    /// When a run's PR entered the work item's history. The run's start, not the
    /// PR's own creation time: it is what orders history, it is stable across
    /// re-reads, and it is all the run row knows.
    /// </summary>
    private static DateTime RunPrCreatedAt(LoopRun run) => run.StartedAt ?? run.CreatedAt;

    /// <summary>
    /// Tell the server about any PR a run carries that the work item does not
    /// already record — the backstop behind the write at PR creation
    /// (<see cref="RecordPullRequestAsync"/>). It carries PRs opened before this
    /// instance knew to report them, and re-reports one whose write was lost to
    /// a restart or an unreachable server; both are one read away from being
    /// durable again. Also promotes a PR the run has since seen merged.
    ///
    /// Best-effort by construction: the view is built from the union of run and
    /// server state either way, so a failed write costs the caller nothing and
    /// the next read tries again.
    /// </summary>
    private async Task RecordUnreportedPullRequestsAsync(WorkItemServerOptions opts, RemoteWorkItem remote, IReadOnlyList<LoopRun> runs)
    {
        // Url → whether the item already records it merged, which is all this
        // needs to decide. Grouped rather than keyed directly so that an item
        // carrying the same URL twice — legacy or hand-edited data the upsert
        // would never produce — is something to shrug at, not something that
        // fails every read of that work item.
        Dictionary<string, bool>? recorded = null;

        foreach (var run in runs)
        {
            if (string.IsNullOrWhiteSpace(run.PrUrl)) continue;

            // Built on the first run that actually has a PR — most items have
            // none, and this runs per card on every taskboard poll.
            recorded ??= remote.PullRequests
                .GroupBy(p => p.Url, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Any(p => p.Merged), StringComparer.Ordinal);
            if (recorded.TryGetValue(run.PrUrl, out var knownMerged) && (knownMerged || !run.IsPrMerged))
                continue;

            bool written;
            try
            {
                written = await _server.RecordPullRequestAsync(opts, remote.Id, run.PrUrl, run.Id, run.IsPrMerged, RunPrCreatedAt(run),
                    WorkItemActor.System(_instance.Username, "pr record"));
            }
            catch (HttpRequestException) { written = false; }
            catch (InvalidOperationException) { return; /* No remote — local only. */ }

            // Whatever refused that write — an unreachable server, one too old
            // to know the endpoint, a lost compare-and-swap — will refuse the
            // rest of this item's just the same, so stop rather than retry it
            // per run. One attempt per read is the bound; the next read starts
            // over, which is what makes this self-healing.
            if (!written) return;
        }
    }

    /// <summary>
    /// Projects a persisted PR snapshot onto the badge-relevant subset the
    /// taskboard card renders. Returns null when there is no snapshot yet;
    /// a corrupt blob degrades to null rather than failing the whole view.
    /// </summary>
    private static WorkItemPrStatus? ResolvePrStatus(string? prSnapshot)
        => WorkItemPrStatus.From(PrSnapshotJson.TryParse(prSnapshot));

    /// <summary>
    /// Resolves the label of the node the run is currently on. Matches the run's
    /// CurrentNodeId against its run-node rows, preferring the most recent visit
    /// (loops can revisit a node), and falls back to the template node's label —
    /// mirroring how run nodes are surfaced elsewhere. Returns null when the run
    /// has no current node or its run nodes were not loaded.
    /// </summary>
    private static string? ResolveCurrentNodeLabel(LoopRun? run)
    {
        if (run?.CurrentNodeId is not { } currentNodeId) return null;
        var current = run.RunNodes
            .Where(rn => rn.LoopNodeId == currentNodeId)
            .OrderByDescending(rn => rn.StartedAt ?? rn.CreatedAt)
            .FirstOrDefault();
        return current?.NodeLabel ?? current?.LoopNode?.Label;
    }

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
        bool? useExistingBranch = null,
        string? issueUrl = null)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        string? linkedIssueUrl = null;
        if (issueUrl is not null || repositoryId is not null)
        {
            if (await _server.GetAsync(opts, workItemId) is not { } current) return false;
            linkedIssueUrl = await _issueLinks.CheckUpdateAsync(current.RepositoryId, current.LinkedIssueUrl, repositoryId, issueUrl);
        }
        var updated = await _server.UpdateAsync(opts, workItemId, new RemoteUpdateWorkItemRequest
        {
            Title = title,
            Description = description,
            Tags = tags?.ToList(),
            AiProviderOverride = aiProviderOverride,
            AiProviderOverrideId = aiProviderOverrideId,
            BranchNameOverride = branchNameOverride,
            BaseBranchOverride = baseBranchOverride,
            UseExistingBranch = useExistingBranch,
            RepositoryId = repositoryId,
            LinkedIssueUrl = linkedIssueUrl,
        }, actor);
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

    public async Task<bool> LinkIssueAsync(WorkItemActor actor, string workItemId, string issueUrl)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        if (await _server.GetAsync(opts, workItemId) is not { } current) return false;
        var linkedIssueUrl = await _issueLinks.CheckUpdateAsync(current.RepositoryId, current.LinkedIssueUrl, null, issueUrl);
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

    public async Task<ReorderOutcome> ReorderAsync(
        WorkItemActor actor, string workItemId, string? aboveId, string? belowId, RemoteWorkItemStatus? targetStatus = null)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        var spot = new DropSpot(aboveId, belowId);
        if (targetStatus is { } target && await _server.GetAsync(opts, workItemId) is { } current && current.Status != target)
        {
            // The move to another column runs the transition's own steps, some of
            // which (ending a run on Done) come before the server's write, so a
            // drop spot the server would refuse is refused before any of them.
            if (!await IsDropSpotAsync(opts, workItemId, spot)) return ReorderOutcome.InvalidNeighbour;
            var moved = await MoveCoreAsync(actor, workItemId, target, spot);
            if (spot.Placed is { } placed && placed.Outcome != RemoteReorderOutcome.Moved) return OutcomeOf(placed.Outcome);
            if (!moved) return ReorderOutcome.TransitionRefused;
        }
        else
        {
            spot.Placed = await _server.ReorderAsync(opts, workItemId, new RemoteReorderWorkItemRequest
            {
                AboveId = aboveId,
                BelowId = belowId,
            }, actor);
            if (spot.Placed.Item is not { } item) return OutcomeOf(spot.Placed.Outcome);
            await _notifier.WorkItemStateChangedAsync(item.Id, item.Status, item.Status);
        }

        if (spot.Placed?.Renumbered == true) await _notifier.WorkItemBoardReorderedAsync(workItemId);
        return ReorderOutcome.Moved;
    }

    /// <summary>
    /// Where a dropped card goes, and once the server has placed it, what came of
    /// that. Handed down the transition path, whose server write it replaces.
    /// </summary>
    private sealed class DropSpot(string? aboveId, string? belowId)
    {
        public string? AboveId { get; } = aboveId;
        public string? BelowId { get; } = belowId;
        public RemoteReorderWorkItemResponse? Placed { get; set; }
    }

    private async Task<bool> IsDropSpotAsync(WorkItemServerOptions opts, string workItemId, DropSpot spot)
    {
        if (spot.AboveId is null && spot.BelowId is null) return false;
        foreach (var neighbour in new[] { spot.AboveId, spot.BelowId }.OfType<string>())
        {
            if (neighbour == workItemId || await _server.GetAsync(opts, neighbour) is null) return false;
        }
        return true;
    }

    private static ReorderOutcome OutcomeOf(RemoteReorderOutcome outcome) => outcome switch
    {
        RemoteReorderOutcome.Moved => ReorderOutcome.Moved,
        RemoteReorderOutcome.NotFound => ReorderOutcome.NotFound,
        RemoteReorderOutcome.InvalidNeighbour => ReorderOutcome.InvalidNeighbour,
        _ => ReorderOutcome.TransitionRefused,
    };

    // ──────────────────────────────────────────────────────────────────
    // Transitions
    // ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// A human sending an item back to Backlog — dragging the card to the
    /// Backlog column, the keyboard move, or picking Backlog from the status
    /// menu. Backlog is the full reset for re-planning, so it is reachable from
    /// every column an item can sit in before its run starts.
    ///
    /// An item with a live run behind it is refused here rather than quietly
    /// relabelled: the Active Work Item Set is derived from live runs, so a run
    /// left alive under a Backlog card would keep being heartbeated and hold a
    /// concurrency slot — the same hazard <see cref="TransitionToDoneAsync"/>
    /// guards against. Stopping that run and resetting the item is
    /// <see cref="CleanupToBacklogAsync"/>, reached from the work-item modal.
    /// </summary>
    public Task<bool> TransitionToBacklogAsync(WorkItemActor actor, string workItemId)
        => TransitionToBacklogAsync(actor, workItemId, spot: null);

    private async Task<bool> TransitionToBacklogAsync(WorkItemActor actor, string workItemId, DropSpot? spot)
    {
        var wi = await GetWorkItemAsync(workItemId);
        if (wi == null) return false;
        if (wi.Status is not (RemoteWorkItemStatus.WorkQueue
            or RemoteWorkItemStatus.Ready
            or RemoteWorkItemStatus.HumanFeedback))
            return false;
        if (await _loopRunStore.GetActiveByWorkItemAsync(workItemId) != null) return false;
        return await TransitionAsync(actor, workItemId, RemoteWorkItemStatus.Backlog, spot: spot);
    }

    public Task<bool> TransitionToWorkQueueAsync(WorkItemActor actor, string workItemId)
        => TransitionToWorkQueueAsync(actor, workItemId, spot: null);

    private async Task<bool> TransitionToWorkQueueAsync(WorkItemActor actor, string workItemId, DropSpot? spot)
    {
        var wi = await GetWorkItemAsync(workItemId);
        if (wi == null) return false;
        if (wi.Status != RemoteWorkItemStatus.Backlog && wi.Status != RemoteWorkItemStatus.HumanFeedback)
            return false;
        RequireLoop(wi.Tags);

        var queued = await TransitionAsync(actor, workItemId, RemoteWorkItemStatus.WorkQueue, spot: spot);
        // A drop the server could not place leaves the item where it was.
        if (spot is not null && !queued) return false;

        if (await IsReadyAsync(workItemId))
            // The move was allowed above and has been made, so a loop lost since then must not refuse it now.
            await TransitionToReadyAsync(actor, workItemId, spot: null, requireLoop: false);
        return true;
    }

    public Task<bool> TransitionToReadyAsync(WorkItemActor actor, string workItemId)
        => TransitionToReadyAsync(actor, workItemId, spot: null);

    private async Task<bool> TransitionToReadyAsync(WorkItemActor actor, string workItemId, DropSpot? spot,
        bool requireLoop = true)
    {
        var wi = await GetWorkItemAsync(workItemId);
        if (wi == null) return false;
        if (!await IsReadyAsync(workItemId)) return false;
        if (wi.Status != RemoteWorkItemStatus.WorkQueue && wi.Status != RemoteWorkItemStatus.Backlog)
            return false;
        if (requireLoop) RequireLoop(wi.Tags);
        return await TransitionAsync(actor, workItemId, RemoteWorkItemStatus.Ready, spot: spot);
    }

    private void RequireLoop(IReadOnlyList<string> tags)
    {
        if (!HasLoop(tags))
            throw new LoopRequiredException();
    }

    private bool HasLoop(IReadOnlyList<string> tags)
        => _loopResolver?.Resolve(tags).Kind != LoopTemplateResolutionKind.None;

    public Task<bool> TransitionToRunningAsync(WorkItemActor actor, string workItemId)
        => TransitionToRunningAsync(actor, workItemId, spot: null);

    private async Task<bool> TransitionToRunningAsync(WorkItemActor actor, string workItemId, DropSpot? spot)
    {
        var wi = await GetWorkItemAsync(workItemId);
        if (wi == null) return false;
        if (wi.Status != RemoteWorkItemStatus.Ready && wi.Status != RemoteWorkItemStatus.HumanFeedback)
            return false;
        // Running says a run is being driven; with none alive nothing would
        // drive it, and the item would sit there until the server reclaimed it.
        if (await _loopRunStore.GetActiveByWorkItemAsync(workItemId) is null)
            return false;
        return await TransitionAsync(actor, workItemId, RemoteWorkItemStatus.Running, spot: spot);
    }

    /// <summary>
    /// A human moving the item to HumanFeedback by hand. The reason goes on the
    /// live run when there is one, and is the item's own status reason when
    /// there is not — never onto a run that has already ended.
    /// </summary>
    public Task<bool> TransitionToHumanFeedbackAsync(WorkItemActor actor, string workItemId, string reason)
        => TransitionToHumanFeedbackAsync(actor, workItemId, reason, spot: null);

    private async Task<bool> TransitionToHumanFeedbackAsync(WorkItemActor actor, string workItemId, string reason, DropSpot? spot)
    {
        if (await _loopRunStore.GetActiveByWorkItemAsync(workItemId) is not { } active)
            return await ParkWithoutRunAsync(actor, workItemId, reason, spot);

        await _eventLog.TryAppendAsync(active.Id, EventType.RunParked, reason, _logger);
        return await TransitionAsync(actor, workItemId, RemoteWorkItemStatus.HumanFeedback, spot, reason,
            currentLoopRunId: active.Id);
    }

    public Task<bool> ParkWithoutRunAsync(WorkItemActor actor, string workItemId, string reason)
        => ParkWithoutRunAsync(actor, workItemId, reason, spot: null);

    private async Task<bool> ParkWithoutRunAsync(WorkItemActor actor, string workItemId, string reason, DropSpot? spot)
    {
        if (!await TransitionAsync(actor, workItemId, RemoteWorkItemStatus.HumanFeedback, spot, reason)) return false;
        await _loopRunStore.SetWorkItemStatusReasonAsync(workItemId, reason);
        return true;
    }


    /// <summary>
    /// A human declaring the item finished — dragging it to the Done column, or
    /// picking Done from the status menu. The run behind it is finished too, not
    /// just relabelled: the Active Work Item Set is derived from live runs, so a
    /// run left parked at a human gate under a Done card would be heartbeated
    /// and hold a concurrency slot forever. Ended before the transition, as
    /// <see cref="CleanupToDoneAsync"/> does, so nothing observes the item Done
    /// while its run still claims to be alive.
    ///
    /// The engine's own completion path is unaffected — it marks its run
    /// Completed and calls <see cref="TransitionAsync"/> directly.
    /// </summary>
    public Task<bool> TransitionToDoneAsync(WorkItemActor actor, string workItemId)
        => TransitionToDoneAsync(actor, workItemId, spot: null);

    private async Task<bool> TransitionToDoneAsync(WorkItemActor actor, string workItemId, DropSpot? spot)
    {
        const string reason = "Work item marked Done";
        var currentRun = await _loopRunStore.GetLatestByWorkItemAsync(workItemId);
        if (currentRun != null) await EndRunAsync(currentRun, reason);
        return await TransitionAsync(actor, workItemId, RemoteWorkItemStatus.Done, spot, reason,
            currentLoopRunId: currentRun?.Id ?? Guid.Empty);
    }

    public Task<bool> MoveAsync(WorkItemActor actor, string workItemId, RemoteWorkItemStatus targetStatus)
        => MoveCoreAsync(actor, workItemId, targetStatus, spot: null);

    private Task<bool> MoveCoreAsync(WorkItemActor actor, string workItemId, RemoteWorkItemStatus targetStatus, DropSpot? spot)
        => targetStatus switch
        {
            RemoteWorkItemStatus.Backlog => TransitionToBacklogAsync(actor, workItemId, spot),
            RemoteWorkItemStatus.WorkQueue => TransitionToWorkQueueAsync(actor, workItemId, spot),
            RemoteWorkItemStatus.Ready => TransitionToReadyAsync(actor, workItemId, spot),
            RemoteWorkItemStatus.Running => TransitionToRunningAsync(actor, workItemId, spot),
            RemoteWorkItemStatus.HumanFeedback => TransitionToHumanFeedbackAsync(actor, workItemId, "manual", spot),
            RemoteWorkItemStatus.Done => TransitionToDoneAsync(actor, workItemId, spot),
            _ => Task.FromResult(false),
        };

    public Task<bool> TransitionAsync(
        WorkItemActor actor,
        string workItemId,
        RemoteWorkItemStatus targetStatus,
        string? reason = null,
        string? actions = null,
        Guid? currentLoopRunId = null,
        string? humanFeedbackReason = null)
        => TransitionAsync(actor, workItemId, targetStatus, spot: null, reason, actions, currentLoopRunId, humanFeedbackReason);

    /// <summary>
    /// Every status change goes through here. With a <paramref name="spot"/> the
    /// server write also places the item there, in the same server transaction.
    /// </summary>
    private async Task<bool> TransitionAsync(
        WorkItemActor actor,
        string workItemId,
        RemoteWorkItemStatus targetStatus,
        DropSpot? spot,
        string? reason = null,
        string? actions = null,
        Guid? currentLoopRunId = null,
        string? humanFeedbackReason = null)
    {
        var prevWi = await GetWorkItemAsync(workItemId);
        if (prevWi == null) return false;

        var prev = prevWi.Status;
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        RemoteWorkItemStatus actual;
        if (spot is null)
        {
            var resp = await _server.TransitionAsync(opts, workItemId, new RemoteTransitionRequest
            {
                TargetStatus = targetStatus,
                Actions = actions,
                Reason = reason,
            }, actor);
            if (!resp.Success) return false;
            actual = resp.ActualStatus;
        }
        else
        {
            spot.Placed = await _server.ReorderAsync(opts, workItemId, new RemoteReorderWorkItemRequest
            {
                AboveId = spot.AboveId,
                BelowId = spot.BelowId,
                TargetStatus = targetStatus,
                Actions = actions,
                Reason = reason,
            }, actor);
            if (spot.Placed.Item is not { } placed) return false;
            actual = placed.Status;
        }
        // The item's own reason says why it waits on a person; once it does
        // not, the reason is history.
        if (actual != RemoteWorkItemStatus.HumanFeedback)
            await _loopRunStore.ClearWorkItemStatusReasonAsync(workItemId);

        // Update engine-only fields on the current LoopRun. Only the run the
        // caller names is given a feedback label: one inferred from the work
        // item may be a finished run the reason has nothing to do with.
        var explicitRun = currentLoopRunId.HasValue && currentLoopRunId.Value != Guid.Empty;
        var effectiveRunId = explicitRun
            ? currentLoopRunId
            : (await _loopRunStore.GetLatestByWorkItemAsync(workItemId))?.Id;
        string? runWorktreePath = null;
        if (effectiveRunId.HasValue)
        {
            var run = await _loopRunStore.GetByIdAsync(effectiveRunId.Value);
            if (run != null)
            {
                runWorktreePath = run.WorktreePath;
                if (actual != RemoteWorkItemStatus.HumanFeedback || explicitRun)
                    await _loopRunStore.SetHumanFeedbackReasonAsync(run.Id,
                        actual == RemoteWorkItemStatus.HumanFeedback && reason != null
                            // Use the dedicated humanFeedbackReason for UI routing on
                            // the LoopRun. Falls back to reason when not supplied.
                            ? humanFeedbackReason ?? reason
                            : null);
            }
        }

        // A placed item moved on the board even when someone else had already
        // moved it to this status since it was read.
        if (prev != actual || spot is not null)
            await _notifier.WorkItemStateChangedAsync(workItemId, prev, actual);

        if (prev != actual && _changeFeed is not null)
            await _changeFeed.PublishAsync(new WorkItemChange(workItemId, explicitRun ? currentLoopRunId : null,
                WorkItemChangeKind.StatusChanged, reason, Status: actual, ActorChatSessionId: actor.ChatSessionId));

        if (actual == RemoteWorkItemStatus.HumanFeedback && reason != null)
            await _notifier.HumanFeedbackRequiredAsync(workItemId, reason);

        // Every path to Done funnels through here (the Cleanup node's
        // completion, a drag to the Done column, Cleanup-Done), so this is the
        // single place that releases the preview's ports — once Done the user
        // can no longer reach the stop control.
        if (actual == RemoteWorkItemStatus.Done)
        {
            await StopPreviewIfRunningAsync(workItemId, runWorktreePath);
            await AnnouncePromotedDependentsAsync(opts, workItemId);
        }

        // Wake the scheduler when a slot may have freed up (Done) or when a
        // run parked waiting for capacity might now be runnable.
        if (_scheduler != null && (actual == RemoteWorkItemStatus.Done
            || actual == RemoteWorkItemStatus.WaitingForIld
            || actual == RemoteWorkItemStatus.Ready))
            _scheduler.Pulse();

        return true;
    }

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

    public async Task<bool> AddDependencyAsync(WorkItemActor actor, string workItemId, string dependsOnWorkItemId)
    {
        if (workItemId == dependsOnWorkItemId)
            throw new InvalidOperationException(SelfDependencyError);

        var wi = await GetWorkItemAsync(workItemId);
        if (wi == null) return false;

        if (await CheckNewDependencyAsync(workItemId, dependsOnWorkItemId) is { } problem)
            throw new InvalidOperationException(problem);

        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        return await _server.AddDependencyAsync(opts, workItemId, dependsOnWorkItemId, actor);
    }

    private const string SelfDependencyError = "A work item cannot depend on itself.";

    public async Task<string?> CheckNewDependencyAsync(string workItemId, string dependsOnWorkItemId)
    {
        if (workItemId == dependsOnWorkItemId)
            return SelfDependencyError;
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        if (await _server.GetAsync(opts, dependsOnWorkItemId) == null)
            return $"Dependency not found: {dependsOnWorkItemId}";
        if (await WouldCreateCycle(opts, workItemId, dependsOnWorkItemId))
            return $"Making {workItemId} depend on {dependsOnWorkItemId} would create a cycle.";
        return null;
    }

    public async Task<bool> RemoveDependencyAsync(WorkItemActor actor, string workItemId, string dependsOnWorkItemId)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        return await _server.RemoveDependencyAsync(opts, workItemId, dependsOnWorkItemId, actor);
    }

    public async Task<IReadOnlyList<WorkItemView>> GetDependenciesAsync(string workItemId)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        var ids = await GetServerDependencyIdsAsync(opts, workItemId);
        var dependencies = new List<RemoteWorkItem>();
        foreach (var id in ids)
        {
            if (await _server.GetAsync(opts, id) is { } remote)
                dependencies.Add(remote);
        }
        return await RelatedViewsAsync(dependencies);
    }

    public async Task<IReadOnlyList<WorkItemView>> GetDependentsAsync(string workItemId)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        var all = await _server.ListAsync(opts, status: null, tags: null);
        return await RelatedViewsAsync(DependentsIn(all, workItemId));
    }

    private static List<RemoteWorkItem> DependentsIn(IEnumerable<RemoteWorkItem> all, string workItemId)
        => all.Where(w => w.Dependencies.Contains(workItemId)).ToList();

    /// <summary>
    /// Ids of the items a delete changes the dependency lists of. Best effort: a
    /// failed lookup is logged and yields none, so it can never block the delete.
    /// </summary>
    private async Task<IReadOnlyList<string>> TryGetNeighbourIdsAsync(WorkItemServerOptions opts, string workItemId)
    {
        try
        {
            var ids = (await GetServerDependencyIdsAsync(opts, workItemId)).ToList();
            var all = await _server.ListAsync(opts, status: null, tags: null);
            ids.AddRange(DependentsIn(all, workItemId).Select(w => w.Id));
            return ids.Distinct(StringComparer.Ordinal).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not look up the neighbours of work item {WorkItemId} before deleting it", workItemId);
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Views of the items a dependency list shows, their runs and status reasons
    /// read in one query each. Here the current run is the running one, else the latest.
    /// </summary>
    private async Task<IReadOnlyList<WorkItemView>> RelatedViewsAsync(IReadOnlyList<RemoteWorkItem> remotes)
    {
        if (remotes.Count == 0) return Array.Empty<WorkItemView>();

        var ids = remotes.Select(w => w.Id).ToList();
        var runsByWorkItem = await RunsByWorkItemAsync(ids);
        var statusReasons = await _loopRunStore.GetWorkItemStatusReasonsAsync(ids);
        var defaults = new PermissionDefaults();
        var views = new List<WorkItemView>(remotes.Count);
        foreach (var remote in remotes)
        {
            var runs = runsByWorkItem.GetValueOrDefault(remote.Id) ?? [];
            var currentRun = runs.FirstOrDefault(r => r.Status == LoopRunStatus.Running) ?? LatestRun(runs);
            var view = BuildView(remote, currentRun, runs, _previewService.IsPreviewRunning(currentRun?.WorktreePath ?? string.Empty),
                _previewService.PreviewState(currentRun?.WorktreePath ?? string.Empty),
                statusReasons.GetValueOrDefault(remote.Id));
            view.Permissions ??= await InitialPermissionsAsync(remote, defaults);
            views.Add(view);
        }
        return views;
    }

    public async Task<bool> IsReadyAsync(string workItemId)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        var ids = await GetServerDependencyIdsAsync(opts, workItemId);
        if (ids.Count == 0) return true;

        foreach (var depId in ids)
        {
            var dep = await _server.GetAsync(opts, depId);
            if (dep == null || dep.Status != RemoteWorkItemStatus.Done)
                return false;
        }
        return true;
    }

    private async Task<IReadOnlyList<string>> GetServerDependencyIdsAsync(WorkItemServerOptions opts, string workItemId)
    {
        var serverWi = await _server.GetAsync(opts, workItemId);
        return serverWi?.Dependencies?.ToList() ?? (IReadOnlyList<string>)Array.Empty<string>();
    }

    private async Task<bool> WouldCreateCycle(WorkItemServerOptions opts, string workItemId, string newDepId)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        stack.Push(newDepId);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (!visited.Add(cur)) continue;
            if (cur == workItemId) return true;
            var nextDeps = await GetServerDependencyIdsAsync(opts, cur);
            foreach (var n in nextDeps) stack.Push(n);
        }
        return false;
    }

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
            run.PrUrl = prUrl;
            run.UpdatedAt = DateTime.UtcNow;
            await _loopRunStore.UpdateRunAsync(run);
        }

        return await RecordPullRequestAsync(actor, workItemId, prUrl, run?.Id, merged: false,
            createdAt: run is null ? null : RunPrCreatedAt(run));
    }

    public async Task<bool> RecordPullRequestAsync(WorkItemActor actor, string workItemId, string prUrl, Guid? loopRunId, bool merged = false, DateTime? createdAt = null)
    {
        if (string.IsNullOrWhiteSpace(prUrl)) return false;

        try
        {
            var opts = await _options.ResolveForWorkItemAsync(workItemId);
            return await _server.RecordPullRequestAsync(opts, workItemId, prUrl, loopRunId, merged, createdAt, actor);
        }
        catch (InvalidOperationException) { return false; /* No remote — local only. */ }
    }

    public async Task<bool> CleanupToDoneAsync(WorkItemActor actor, string workItemId)
    {
        var currentRun = await _loopRunStore.GetLatestByWorkItemAsync(workItemId);
        var wi = await GetWorkItemAsync(workItemId);
        if (wi == null) return false;

        const string reason = "Work item cleaned up to Done";
        if (currentRun != null) await EndRunAsync(currentRun, reason);

        // Drive the Done transition through the shared path so it clears the
        // run's feedback reason, notifies clients, and stops the worktree
        // preview — a finished item can no longer be stopped from the UI.
        try
        {
            await TransitionAsync(actor, workItemId, RemoteWorkItemStatus.Done, reason, currentLoopRunId: currentRun?.Id ?? Guid.Empty);
        }
        catch (InvalidOperationException) { /* No remote — local only. */ }

        return true;
    }

    public async Task<bool> CleanupToBacklogAsync(WorkItemActor actor, string workItemId)
    {
        const string reason = "Work item sent back to Backlog";
        var currentRun = await _loopRunStore.GetLatestByWorkItemAsync(workItemId);

        if (currentRun != null)
            await StopRunIfActiveAsync(currentRun, reason, actor.ChatSessionId);

        try
        {
            var prev = (await GetWorkItemAsync(workItemId))?.Status;
            var opts = await _options.ResolveForWorkItemAsync(workItemId);
            var resp = await _server.TransitionAsync(opts, workItemId, new RemoteTransitionRequest
            {
                TargetStatus = RemoteWorkItemStatus.Backlog,
                Reason = reason,
            }, actor);
            if (resp.Success && prev != resp.ActualStatus && _changeFeed is not null)
                await _changeFeed.PublishAsync(new WorkItemChange(workItemId, currentRun?.Id, WorkItemChangeKind.StatusChanged, reason,
                    Status: resp.ActualStatus, ActorChatSessionId: actor.ChatSessionId));
        }
        catch (InvalidOperationException) { /* No remote — local only. */ }

        if (currentRun != null)
        {
            var endedHere = IsAlive(currentRun.Status);
            // Terminal timestamp keeps the row visible to the retention
            // sweeper; without it the run is never deleted.
            await _loopRunStore.MarkEndedAsync(currentRun.Id, LoopRunStatus.Completed,
                currentRun.CompletedAt ?? DateTime.UtcNow, humanFeedbackReason: null);
            if (endedHere)
                await _eventLog.TryAppendAsync(currentRun.Id, EventType.LoopRunCompleted, reason, _logger);
            await RemoveLocalStateAsync(currentRun.Id);
        }

        return true;
    }

    /// <summary>
    /// The worktree, branch and repository credentials every orchestrator-run git
    /// operation on a work item's run branch needs. Resolved together because a
    /// caller holding only some of them cannot do anything useful.
    /// </summary>
    private sealed record BranchContext(WorkItemView WorkItem, string WorktreePath, string Branch, GitAuthOptions? Auth);

    /// <summary>
    /// Resolve a work item's <see cref="BranchContext"/>, or the reason it has none.
    /// Exactly one of the two is non-null.
    /// </summary>
    private async Task<(BranchContext? Context, string? Error)> ResolveBranchContextAsync(string workItemId)
    {
        var wi = await GetWorkItemAsync(workItemId);
        if (wi is null)
            return (null, "Work item not found.");
        if (string.IsNullOrWhiteSpace(wi.WorktreePath) || !await _runHost.DirectoryExistsAsync(wi.WorktreePath))
            return (null, "Work item does not currently have an active worktree.");
        if (wi.RunRepositoryId is null)
            return (null, "Work item has no associated repository.");

        var repo = await _providerStore.GetRepositoryByIdAsync(wi.RunRepositoryId.Value);
        if (repo is null)
            return (null, "Repository not found.");

        var branch = wi.BranchName
            ?? (wi.CurrentLoopRunId is { } runId ? RunWorktreeNaming.BranchFor(wi.Id, runId) : null);
        if (string.IsNullOrEmpty(branch))
            return (null, "Could not resolve the work item's branch.");

        var remoteProvider = await _providerStore.GetRemoteProviderByIdAsync(repo.RemoteProviderId);
        var gitAuth = new GitAuthOptions(repo.CloneUrl, remoteProvider?.ApiKey, remoteProvider?.Type);

        return (new BranchContext(wi, wi.WorktreePath, branch, gitAuth), null);
    }

    public async Task<string?> GetBranchUrlAsync(WorkItemView workItem)
    {
        // No run-id fallback for the branch, unlike ResolveBranchContextAsync:
        // the link must open the branch the Overview names.
        var branch = workItem.BranchName;
        var worktreePath = workItem.WorktreePath;
        if (string.IsNullOrWhiteSpace(branch) || string.IsNullOrWhiteSpace(worktreePath) || workItem.RunRepositoryId is not { } repositoryId)
            return null;

        try
        {
            if (!await _runHost.DirectoryExistsAsync(worktreePath))
                return null;
            var repo = await _providerStore.GetRepositoryByIdAsync(repositoryId);
            if (repo is null)
                return null;
            var remoteProvider = await _providerStore.GetRemoteProviderByIdAsync(repo.RemoteProviderId);
            if (remoteProvider is null)
                return null;
            if (!await _repoManager.RemoteBranchExistsAsync(worktreePath, branch))
                return null;

            return BranchWebUrl.For(remoteProvider.Type, repo.CloneUrl, branch);
        }
        catch (Exception ex) when (RunPodLostException.In(ex) is { } lost)
        {
            workItem.WorktreeProblem = lost.Message;
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not work out the branch link for work item {WorkItemId}", workItem.Id);
            return null;
        }
    }

    public async Task<(bool Success, string? Branch, string? Error)> CommitAndPushBranchAsync(string workItemId)
    {
        var (ctx, contextError) = await ResolveBranchContextAsync(workItemId);
        if (ctx is null)
            return (false, null, contextError);

        // Mirror the PR node's prep: commit only when there is something to
        // commit, then push the branch with the repository's credentials.
        var dirty = await _repoManager.HasUncommittedChangesAsync(ctx.WorktreePath);
        if (dirty && !await _repoManager.CommitAsync(ctx.WorktreePath, ctx.WorkItem.Title))
            return (false, null, "Failed to commit uncommitted changes.");

        var pushResult = await _repoManager.PushAsync(ctx.WorktreePath, ctx.Branch, default, ctx.Auth);
        if (!pushResult.Success)
            return (false, null, $"Failed to push branch '{ctx.Branch}': {pushResult.Error ?? "unknown error"}");

        return (true, ctx.Branch, null);
    }

    public async Task<PullBranchResult> PullBranchAsync(string workItemId, CancellationToken cancellationToken = default)
    {
        var (ctx, contextError) = await ResolveBranchContextAsync(workItemId);
        if (ctx is null)
            return new PullBranchResult(PullBranchOutcome.Failed, null, contextError!, []);

        var upstream = $"origin/{ctx.Branch}";

        // Dirty check first: it is the cheapest, and refusing before the network
        // call keeps the failure fast. Deliberately no auto-stash — a stash that
        // silently swallows an agent's in-flight edits is far worse than a refusal,
        // and CommitAndPushBranchAsync is the one-click way to clear it.
        var dirty = await _repoManager.GetUncommittedFilesAsync(ctx.WorktreePath);
        if (dirty.Count > 0)
            return new PullBranchResult(
                PullBranchOutcome.DirtyWorktree,
                ctx.Branch,
                $"Cannot pull '{ctx.Branch}': the worktree has uncommitted changes to {DescribeFiles(dirty)}. "
                + "Commit or discard them first (the Push branch action commits and pushes everything).",
                dirty);

        // The rebase below only ever touches local refs, so this fetch is the one
        // step that needs the repository's credentials — which is exactly what the
        // agent cannot supply for itself.
        if (!await _repoManager.FetchAsync(ctx.WorktreePath, cancellationToken, ctx.Auth))
            return new PullBranchResult(
                PullBranchOutcome.Failed,
                ctx.Branch,
                "Failed to fetch origin — run Test on this repository in Repositories to see why.",
                []);

        if (!await _repoManager.RemoteBranchExistsAsync(ctx.WorktreePath, ctx.Branch))
            return new PullBranchResult(
                PullBranchOutcome.NoRemoteBranch,
                ctx.Branch,
                $"Nothing to pull: '{ctx.Branch}' has not been pushed to origin yet.",
                []);

        var behind = await _repoManager.GetCommitsBehindCountAsync(ctx.WorktreePath, upstream);
        if (behind == 0)
            return new PullBranchResult(
                PullBranchOutcome.AlreadyUpToDate,
                ctx.Branch,
                $"Already up to date with {upstream}.",
                []);

        // Rebase rather than merge, matching what the Start node does with the
        // default branch: the run branch stays a linear series of the run's own
        // commits on top of whatever origin holds.
        var rebase = await _repoManager.RebaseAsync(ctx.WorktreePath, upstream, cancellationToken);
        if (!rebase.Success)
        {
            // Both outcomes leave the branch untouched, but they ask different
            // things of the caller: conflicts are resolved file by file, whereas a
            // refusal (untracked files in the way, a hook, an unusable upstream) has
            // no files to resolve and only the message to act on.
            return rebase.ConflictedFiles.Count > 0
                ? new PullBranchResult(
                    PullBranchOutcome.Conflict,
                    ctx.Branch,
                    $"Rebase onto {upstream} hit conflicts in {DescribeFiles(rebase.ConflictedFiles)} and was aborted; "
                    + "the branch is unchanged. Resolve them by hand, or push this branch and reconcile on the remote.",
                    rebase.ConflictedFiles)
                : new PullBranchResult(
                    PullBranchOutcome.RebaseRefused,
                    ctx.Branch,
                    $"Git refused to rebase onto {upstream} — no conflicts to resolve, and the branch is unchanged: "
                    + (rebase.Error ?? "unknown error"),
                    []);
        }

        return new PullBranchResult(
            PullBranchOutcome.Updated,
            ctx.Branch,
            $"Rebased '{ctx.Branch}' onto {upstream}, picking up {behind} new commit{(behind == 1 ? "" : "s")}.",
            []);
    }

    // Names the files inline up to a point, then counts the rest: the message is
    // read by a human in a dialog and by an agent deciding what to do next, and a
    // rebase can conflict in hundreds of files.
    private static string DescribeFiles(IReadOnlyList<string> files)
    {
        const int shown = 10;
        return files.Count <= shown
            ? string.Join(", ", files)
            : string.Join(", ", files.Take(shown)) + $" (+{files.Count - shown} more)";
    }

    // ──────────────────────────────────────────────────────────────────
    // Human feedback
    // ──────────────────────────────────────────────────────────────────

    public Task<bool> SubmitHumanFeedbackInputAsync(string workItemId, Guid runId, string input, WorkItemActor? answeredBy = null, Guid? expectedRunNodeId = null)
        => DeliverHumanFeedbackAsync(workItemId, runId, HumanAnswer.Approval(input), expectedRunNodeId, answeredBy);

    public Task<bool> RejectHumanFeedbackAsync(string workItemId, Guid runId, string? input = null, WorkItemActor? answeredBy = null, Guid? expectedRunNodeId = null)
        => DeliverHumanFeedbackAsync(workItemId, runId, HumanAnswer.Rejection(input), expectedRunNodeId, answeredBy);

    public Task<bool> SubmitHumanFeedbackRespondAsync(string workItemId, Guid runId, string input, WorkItemActor? answeredBy = null, Guid? expectedRunNodeId = null)
        => SubmitHumanFeedbackEdgeAsync(workItemId, runId, "Respond", input, answeredBy, expectedRunNodeId);

    public Task<bool> SubmitHumanFeedbackEdgeAsync(string workItemId, Guid runId, string edgeName, string input, WorkItemActor? answeredBy = null, Guid? expectedRunNodeId = null)
        => DeliverHumanFeedbackAsync(workItemId, runId, HumanAnswer.Edge(edgeName, input), expectedRunNodeId, answeredBy);

    public Task<bool> SubmitHumanFeedbackAnswerAsync(string workItemId, Guid runId, Guid runNodeId, string output, string input, WorkItemActor? answeredBy = null, bool decidesOpenPrRequest = false)
        => DeliverHumanFeedbackAsync(workItemId, runId, output switch
        {
            nameof(EdgeType.OnSuccess) => HumanAnswer.Approval(input),
            nameof(EdgeType.OnFailure) => HumanAnswer.Rejection(input),
            _ => HumanAnswer.Edge(output, input),
        }, runNodeId, answeredBy, decidesOpenPrRequest);

    /// <summary>Why a chat or a grant is told no at the AI step limit: the stop is the operator's to answer (ADR-0018).</summary>
    public static string StepLimitReason(LoopRun run)
        => $"The run reached the AI step limit ({run.AiTraversalCount} steps without a person answering); only the operator can continue it.";

    /// <summary>What each answer button hands the engine: the node's signal, the feedback logged and the edge named.</summary>
    private readonly record struct HumanAnswer(NodeSignal Signal, string Feedback, string? EdgeName)
    {
        /// <summary>The output of the node this answer takes: its role name, or the edge it names.</summary>
        public string Output => EdgeName ?? (Signal.Type == ExternalActionResultType.Success ? nameof(EdgeType.OnSuccess) : nameof(EdgeType.OnFailure));

        public static HumanAnswer Approval(string input) => new(NodeSignal.Success(input), input, null);

        public static HumanAnswer Rejection(string? input) => new(
            NodeSignal.Reject(NodeSignal.RejectedByUser, input),
            string.IsNullOrEmpty(input) ? "rejected by user" : $"rejected by user: {input}",
            null);

        public static HumanAnswer Edge(string edgeName, string input) => new(NodeSignal.Custom(edgeName, input), input, edgeName);
    }

    /// <summary>
    /// Hand an answer to the node it answers, which only the work item's active
    /// run can have, and only while that run waits on a person. The answer names
    /// the run the person was looking at, so one sent to a run that has since
    /// ended or been replaced is refused rather than landing on another. When
    /// <paramref name="expectedRunNodeId"/> is given, only that execution of the
    /// node may be the one waiting: an answer to one visit never lands on a later one.
    /// </summary>
    private async Task<bool> DeliverHumanFeedbackAsync(
        string workItemId, Guid runId, HumanAnswer answer, Guid? expectedRunNodeId = null, WorkItemActor? answeredBy = null, bool decidesOpenPrRequest = false)
    {
        if (await GetWorkItemAsync(workItemId) is null) return false;

        var active = await _loopRunStore.GetActiveByWorkItemAsync(workItemId)
            ?? throw new HumanFeedbackRefusedException("This work item has no run waiting for an answer.");
        if (active.Id != runId)
            throw new HumanFeedbackRefusedException("The run this answer is for is no longer the work item's current run.");
        if (active.Status != LoopRunStatus.WaitingHuman)
            throw new HumanFeedbackRefusedException("The run is busy, not waiting for an answer.");
        if (active.IsHalted)
            throw new HumanFeedbackRefusedException(active.HaltReason == HaltReason.MaxAiTraversals && answeredBy is { Kind: RemoteWorkItemActorKind.Chat or RemoteWorkItemActorKind.ExternalAgent }
                ? StepLimitReason(active)
                : "The run is halted, not waiting for an answer; resume it instead.");
        if (active.HumanFeedbackReason == HumanFeedbackReasons.OpenPrAwaitingApproval)
        {
            // Only a person answers the run directly (ADR-0048): a chat or a grant decides the open-PR request, which then delivers the answer.
            if (!decidesOpenPrRequest && answeredBy is { Kind: not RemoteWorkItemActorKind.Human })
                throw new HumanFeedbackRefusedException("Only a person can decide whether the pull request is opened.");
            if (answer.EdgeName is not null)
                throw new HumanFeedbackRefusedException("The pull request can only be approved or rejected.");
        }
        var waiting = ParkedNode.WaitingVisit(await _loopRunStore.GetRunNodesAsync(runId), active.CurrentNodeId)
            ?? throw new HumanFeedbackRefusedException("The run has no question waiting for an answer.");
        if (expectedRunNodeId is { } expected && waiting.Id != expected)
            throw new HumanFeedbackRefusedException("The question this answer is for is no longer open.");
        // A chat or a grant is held to the outputs the node answers with (at the ask to open the pull request: a yes, and a no only when on_rejected is wired);
        // a person's own answer in the UI is not checked here.
        if (answeredBy is { Kind: not RemoteWorkItemActorKind.Human }
            && await ParkedNode.NotConnectedReasonAsync(_loopRunStore, active, answer.Output) is { } notConnected)
            throw new HumanFeedbackRefusedException(notConnected);
        if (_engine is null)
            throw new HumanFeedbackRefusedException("No loop engine is running to deliver this answer.");

        await _engine.DeliverHumanFeedbackAsync(runId, waiting.Id, answer.Signal, answer.Feedback, answer.EdgeName, answeredBy);
        return true;
    }

    public Task<MergePullRequestResult?> MergePullRequestAsync(WorkItemActor mergedBy, string workItemId, bool deleteBranch, string? pinnedHeadSha = null)
        => MergeAsync(mergedBy, workItemId, deleteBranch, requireParked: false, pinnedHeadSha);

    public Task<MergePullRequestResult?> MergeGreenPullRequestAsync(WorkItemActor mergedBy, string workItemId, bool deleteBranch)
        => MergeAsync(mergedBy, workItemId, deleteBranch, requireParked: true);

    public async Task<PullRequestHeadRead?> ReadPullRequestHeadAsync(string workItemId)
    {
        if (await GetWorkItemAsync(workItemId) is not { } wi) return null;
        if (string.IsNullOrEmpty(wi.PrUrl))
            return new PullRequestHeadRead(null, null, "Work item has no linked pull request.");
        if (_remoteProvider == null || wi.RunRepositoryId == null)
            return new PullRequestHeadRead(null, null, "The work item's pull request cannot be read: no remote provider or repository.");
        var repo = await _providerStore.GetRepositoryByIdAsync(wi.RunRepositoryId.Value);
        var prNumber = RemotePrUrl.ExtractPrNumber(wi.PrUrl);
        if (repo is null || prNumber is null)
            return new PullRequestHeadRead(null, null, $"Could not find the pull request '{wi.PrUrl}'.");
        var snapshot = await _remoteProvider.GetPullRequestSnapshotAsync(repo.CloneUrl, prNumber);
        return snapshot is null
            ? new PullRequestHeadRead(null, null, "The pull request's state could not be read. Try again.")
            : new PullRequestHeadRead(wi.PrUrl, snapshot.HeadSha, null);
    }

    private async Task<MergePullRequestResult?> MergeAsync(WorkItemActor mergedBy, string workItemId, bool deleteBranch, bool requireParked, string? pinnedHeadSha = null)
    {
        var wi = await GetWorkItemAsync(workItemId);
        if (wi == null) return null;
        // The operator's merge has nothing to say about an item with no run; a grant is told why nothing was merged.
        if (wi.CurrentLoopRunId == null)
            return !requireParked ? null : new MergePullRequestResult(false, "The run is not parked on its pull request node (the work item has no run), so there is nothing to merge.", false, null);

        if (string.IsNullOrEmpty(wi.PrUrl))
            return new MergePullRequestResult(false, "Work item has no linked pull request.", false, null);
        if (_remoteProvider == null)
            return new MergePullRequestResult(false, "No remote provider configured.", false, null);
        if (wi.RunRepositoryId == null)
            return new MergePullRequestResult(false, "Work item has no repository.", false, null);

        var repo = await _providerStore.GetRepositoryByIdAsync(wi.RunRepositoryId.Value);
        if (repo == null)
            return new MergePullRequestResult(false, "Repository not found.", false, null);

        var prNumber = RemotePrUrl.ExtractPrNumber(wi.PrUrl);
        if (prNumber == null)
            return new MergePullRequestResult(false, $"Could not derive a PR number from '{wi.PrUrl}'.", false, null);

        var runId = wi.CurrentLoopRunId.Value;
        // Every merge, the operator's and a grant's, goes through the one gate on a fresh read of the pull request,
        // and names the commit that was read. A grant must also find the run parked on its pull request node.
        if (requireParked)
        {
            var run = await _loopRunStore.GetByIdAsync(runId);
            if (run is not { Status: LoopRunStatus.WaitingHuman, IsHalted: false }
                || !string.Equals(run.HumanFeedbackReason, HumanFeedbackReasons.PrAwaitingMerge, StringComparison.Ordinal))
                return new MergePullRequestResult(false, "The run is not parked on its pull request node, so there is nothing to merge.", false, null);
        }

        var current = await _remoteProvider.GetPullRequestSnapshotAsync(repo.CloneUrl, prNumber);
        var headMoved = pinnedHeadSha is not null && current is not null && current.HeadSha != pinnedHeadSha;
        var refusal = current is null ? "The pull request's state could not be read. Try again."
            : headMoved ? "The pull request's head moved past the commit that was asked to be merged."
            : PrMergeGate.Refusal(current);
        if (refusal is not null)
        {
            // What the gate refused on may still be a state the template has an edge for, which the person is offered.
            var suggested = current is null ? null : SuggestedEdge(PrNodeEdges.ActiveStates(current), await LoadWiredPrEdgesAsync(runId));
            var gone = headMoved || current is { Merged: true } || current is not null && !string.Equals(current.State, "open", StringComparison.OrdinalIgnoreCase);
            return new MergePullRequestResult(false, refusal, false, null) { SuggestedEdge = suggested, NoLongerHolds = gone };
        }
        var expectedHeadSha = current!.HeadSha;

        bool merged;
        string? providerRefusal = null;
        try { merged = await _remoteProvider.MergePullRequestAsync(repo.CloneUrl, prNumber, expectedHeadSha); }
        catch (RemoteMergeRefusedException refused)
        {
            merged = false;
            providerRefusal = refused.Reason;
        }
        catch (RemoteHeadMovedException)
        {
            return new MergePullRequestResult(false, "The pull request's head moved on before the merge, so CI must pass again on the new head.", false, null);
        }
        catch (RemoteMergeQueueRequiredException)
        {
            await _eventLog.TryAppendAsync(runId, EventType.PrMergeFailed, $"Merge of {wi.PrUrl} refused: {RemoteMergeQueueRequiredException.ForPerson}", _logger);
            return new MergePullRequestResult(false, RemoteMergeQueueRequiredException.ForPerson, false, null);
        }

        // The history entry goes in first, ahead of the snapshot read, the branch and the edge: the WorkItem Server keeps
        // whoever reports a merge first, and the forge's merge webhook (recorded as "pr webhook") races this call. What is
        // left is the instant between the forge's answer and this write, which is accepted: it is a single call, where the
        // work after it takes seconds. Best effort, as a merge already made is never reported as a failure.
        if (merged)
        {
            try
            {
                if (!await RecordPullRequestAsync(mergedBy, wi.Id, wi.PrUrl, runId, merged: true))
                    _logger.LogWarning("The WorkItem Server did not take the merge of {PrUrl} under {Actor} on work item {WorkItemId}; the history may name the webhook instead", wi.PrUrl, mergedBy.Username, wi.Id);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                _logger.LogWarning(ex, "Could not record the merge of {PrUrl} under {Actor} on work item {WorkItemId}", wi.PrUrl, mergedBy.Username, wi.Id);
            }
        }

        // Never the run's stored snapshot: it is as old as the last poll, and the
        // answer to "what happened to the pull request" is whatever it is now.
        var fresh = await _remoteProvider.GetPullRequestSnapshotAsync(repo.CloneUrl, prNumber);

        var wired = await LoadWiredPrEdgesAsync(runId);
        if (!merged)
        {
            // A pull request merged elsewhere is not a failed merge.
            if (fresh is null || !PrNodeEdges.ActiveStates(fresh).Contains(LoopOutputs.OnMerged))
                await _eventLog.TryAppendAsync(runId, EventType.PrMergeFailed,
                    providerRefusal is null ? $"Merge of {wi.PrUrl} failed" : $"Merge of {wi.PrUrl} refused: {providerRefusal}", _logger);
            return await HandleRefusedMergeAsync(wi.Id, runId, fresh, wired, mergedBy, providerRefusal);
        }

        if (_requestEvents is not null)
            await _requestEvents.StaleAsync(RequestKinds.Merge, wi.Id, _ => true, "The pull request was merged.");

        await _eventLog.TryAppendAsync(runId, EventType.PrMerged,
            $"PR {wi.PrUrl} merged by {mergedBy.Detail ?? mergedBy.Username}", _logger);

        // Branch deletion is best effort: a failure after a successful merge is
        // reported but never blocks loop continuation.
        var branchDeleted = false;
        string? branchWarning = null;
        if (deleteBranch)
        {
            var branch = wi.BranchName ?? RunWorktreeNaming.BranchFor(wi.Id, runId);
            branchWarning = await MergedBranch.TryDeleteAsync(_remoteProvider, _eventLog, _logger, runId, repo.CloneUrl, branch);
            branchDeleted = branchWarning is null;
        }

        await FireMergeEdgeAsync(wi.Id, runId, LoopOutputs.OnMerged, fresh, wired, mergedBy);

        return new MergePullRequestResult(true, null, branchDeleted, branchWarning);
    }

    /// <summary>
    /// A merge the forge refused. The fresh snapshot says why: a pull request merged
    /// elsewhere, a conflict or failed checks continue the run along the edge for that
    /// (or the node's standard output when the template does not wire it); anything else
    /// leaves the node waiting with an error, and <c>on_rejected</c> / <c>on_abandoned</c>
    /// are only proposed, because they send the run somewhere the person did not ask to go.
    /// </summary>
    private async Task<MergePullRequestResult> HandleRefusedMergeAsync(
        string workItemId, Guid runId, RemotePrSnapshot? fresh, PrNodeWiring wired, WorkItemActor? mergedBy, string? providerRefusal)
    {
        var refusedWith = providerRefusal is null ? null : $"The provider refused the merge: {providerRefusal}";
        if (fresh is null)
            return new MergePullRequestResult(false,
                refusedWith ?? "The pull request was not merged and its state could not be read. Try again.", false, null);

        var states = PrNodeEdges.ActiveStates(fresh);
        var edge = states.Contains(LoopOutputs.OnMerged) ? LoopOutputs.OnMerged
            : PrNodeEdges.HighestPriority(states.Where(x => x is LoopOutputs.OnMergeConflict or LoopOutputs.OnCiFailed));
        if (edge is not null)
        {
            var output = await FireMergeEdgeAsync(workItemId, runId, edge, fresh, wired, mergedBy);
            return new MergePullRequestResult(false, null, false, null) { FiredEdge = edge, FiredOutput = output };
        }

        var reason = states.Contains(LoopOutputs.OnAbandoned) ? "The pull request is closed without being merged."
            : refusedWith is not null ? refusedWith
            : fresh.ChangesRequested ? "A reviewer requested changes, so the pull request cannot be merged yet."
            : fresh.Ci == RemotePrCiStatus.Pending ? "Required checks are still running, so the pull request cannot be merged yet."
            : !fresh.Approved ? "The pull request is not approved, or branch protection blocks the merge."
            : "The forge refused the merge (branch protection or permissions).";
        return new MergePullRequestResult(false, reason, false, null) { SuggestedEdge = SuggestedEdge(states, wired) };
    }

    /// <summary>The edge a refused merge proposes, never fires: <c>on_rejected</c> or <c>on_abandoned</c>, when the template wires it.</summary>
    private static string? SuggestedEdge(IReadOnlyCollection<string> states, PrNodeWiring wired)
    {
        var suggested = states.Contains(LoopOutputs.OnRejected) ? LoopOutputs.OnRejected
            : states.Contains(LoopOutputs.OnAbandoned) ? LoopOutputs.OnAbandoned
            : null;
        return suggested is not null && wired.Names.Contains(suggested) ? suggested : null;
    }

    /// <summary>The run's PR node and the custom edges wired from it, read once per click.</summary>
    private readonly record struct PrNodeWiring(Guid? NodeId, HashSet<string> Names);

    private async Task<PrNodeWiring> LoadWiredPrEdgesAsync(Guid runId)
    {
        var run = await _loopRunStore.GetByIdAsync(runId);
        if (run?.CurrentNodeId is not { } nodeId) return new PrNodeWiring(null, new HashSet<string>(StringComparer.Ordinal));
        var edges = await _loopRunStore.GetEdgesForNodeIdsAsync(new[] { nodeId });
        var names = edges
            .Where(e => e.SourceNodeId == nodeId && e.EdgeType == EdgeType.Custom && !string.IsNullOrEmpty(e.Name))
            .Select(e => e.Name!)
            .ToHashSet(StringComparer.Ordinal);
        return new PrNodeWiring(nodeId, names);
    }

    /// <summary>
    /// Continue the run along <paramref name="edge"/>, once, and return the output that
    /// carried it. An edge the template does not wire would park the run as a failed
    /// node, so the node's standard output stands in: OnSuccess for a merge, OnFailure
    /// for a conflict or failed checks, with the edge's own description as the input.
    /// The event records both, so the run shows what the state chose and what fired.
    /// The state is first written into the poller's baseline, so a later poll that
    /// reads the same state sees nothing newly true; the engine's WaitingHuman check
    /// lets only one of this and a concurrent poll complete the node. A run that has
    /// ended, or is not waiting at its PR node, has nothing to continue.
    /// </summary>
    private async Task<string> FireMergeEdgeAsync(
        string workItemId, Guid runId, string edge, RemotePrSnapshot? fresh, PrNodeWiring wired, WorkItemActor? mergedBy)
    {
        if (wired.NodeId is { } prNodeId && fresh is not null)
        {
            var states = PrNodeEdges.ActiveStates(fresh);
            states.Add(edge);
            await _loopRunStore.TryRecordPrPollAsync(runId, prNodeId, PrSnapshotJson.Serialize(fresh), string.Join(",", states));
        }

        var reason = PrNodeEdges.Describe(edge, fresh, null, workItemId);
        string output;
        HumanAnswer answer;
        if (wired.Names.Contains(edge))
        {
            output = edge;
            answer = HumanAnswer.Edge(edge, reason);
        }
        else
        {
            var success = edge == LoopOutputs.OnMerged;
            output = success ? nameof(EdgeType.OnSuccess) : nameof(EdgeType.OnFailure);
            answer = (success ? HumanAnswer.Approval(reason) : HumanAnswer.Rejection(reason))
                with { EdgeName = $"{edge} (not wired) → {output}" };
        }

        try { await DeliverHumanFeedbackAsync(workItemId, runId, answer, answeredBy: mergedBy); }
        catch (RunClosedException) { }
        catch (HumanFeedbackRefusedException) { }
        return output;
    }

    public async Task<bool> DeleteAsync(WorkItemActor actor, string workItemId)
    {
        var wi = await GetWorkItemAsync(workItemId);
        if (wi == null) return false;

        // Neighbours whose dependency lists change, read before the item is gone.
        IReadOnlyList<string> affectedIds = Array.Empty<string>();
        try
        {
            var opts = await _options.ResolveForWorkItemAsync(workItemId);
            affectedIds = await TryGetNeighbourIdsAsync(opts, workItemId);
            await _server.DeleteAsync(opts, workItemId, actor);
        }
        catch (InvalidOperationException) { /* No remote — local only. */ }
        await _notifier.WorkItemDeletedAsync(workItemId, affectedIds);
        if (_changeFeed is not null)
            await _changeFeed.PublishAsync(new WorkItemChange(workItemId, null, WorkItemChangeKind.Deleted, "Work item deleted", ActorChatSessionId: actor.ChatSessionId));
        await _loopRunStore.ClearWorkItemStatusReasonAsync(workItemId);
        if (_agentAttachments is not null)
            await _agentAttachments.ForgetWorkItemAsync(workItemId);
        await _issueLinks.StaleCommentRequestsAsync(workItemId, null);
        if (_requestEvents is not null)
        {
            foreach (var kind in new[] { RequestKinds.WorkItemEdit, RequestKinds.AnswerRun, RequestKinds.PrComment, RequestKinds.Merge })
                await _requestEvents.StaleAsync(kind, workItemId, _ => true, "The work item was deleted.");
        }

        // Delete all LoopRuns for this work item. Reclaim each run's local
        // git state first — once the rows are gone the retention sweeper can
        // never find the worktrees and branches again. A run whose reclaim
        // fails keeps its row so a later sweep retries (the work item no longer exists on
        // the server, so the sweeper's current-run guard won't protect it).
        var runs = await _loopRunStore.GetAllByWorkItemAsync(workItemId);
        foreach (var run in runs)
        {
            await StopRunIfActiveAsync(run, "Work item deleted");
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
        if (deleted && _agentAttachments is not null)
            await _agentAttachments.ForgetAsync(workItemId, attachmentId, ct);
        return deleted;
    }

    // ──────────────────────────────────────────────────────────────────
    // Edit requests
    // ──────────────────────────────────────────────────────────────────

    private Task<IReadOnlyDictionary<string, int>> PendingRequestsAsync(IReadOnlyCollection<string> workItemIds)
        => _requests is null
            ? Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>())
            : _requests.PendingCountsAsync(workItemIds, CancellationToken.None);

    public async Task<WorkItemEditResult> ApplyEditAsync(
        WorkItemActor actor, string workItemId, RequestPayloads.WorkItemEdit edit, RequestPayloads.WorkItemEditSnapshot expected,
        bool earlierWriteUnanswered = false, CancellationToken ct = default)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId, ct);
        if (await _server.GetAsync(opts, workItemId, ct) is not { } current)
            return new(WorkItemEditOutcome.Conflict, "The work item no longer exists.");
        // Checked first so a changed item is the answer that wins over a refusal; the write below checks again, atomically.
        if (!StillMatches(current, expected))
        {
            // The attempt that got no answer was applied after all: the item holds what the edit asks for, written by this request.
            if (earlierWriteUnanswered && AlreadyApplied(current, edit) && await WrittenAsAsync(opts, workItemId, actor, ct))
                return await AppliedAsync(current, edit);
            return new(WorkItemEditOutcome.Conflict, "The work item changed after this edit was asked for.");
        }
        if (await RefuseUnacceptableChangesAsync(current, edit, ct) is { } refused)
            return new(WorkItemEditOutcome.Refused, refused);

        RemoteWorkItem? updated;
        try
        {
            updated = await _server.UpdateAsync(opts, workItemId, new RemoteUpdateWorkItemRequest
            {
                Title = edit.Title,
                Description = edit.Description,
                Tags = edit.Tags,
                BranchNameOverride = edit.BranchNameOverride,
                BaseBranchOverride = edit.BaseBranchOverride,
                UseExistingBranch = edit.UseExistingBranch,
                LinkedIssueUrl = edit.LinkedIssueUrl,
                AddDependencies = edit.AddDependencies,
                RemoveDependencies = edit.RemoveDependencies,
                Reason = edit.Rationale,
                Expected = new RemoteExpectedWorkItem
                {
                    Title = expected.Title,
                    Description = expected.Description,
                    Tags = expected.Tags,
                    BranchNameOverride = expected.BranchNameOverride,
                    BaseBranchOverride = expected.BaseBranchOverride,
                    UseExistingBranch = expected.UseExistingBranch,
                    LinkedIssueUrl = expected.LinkedIssueUrl,
                    Dependencies = expected.Dependencies,
                },
            }, actor, ct);
        }
        catch (WorkItemEditConflictException)
        {
            return new(WorkItemEditOutcome.Conflict, "The work item changed after this edit was asked for.");
        }
        catch (Exception ex) when (SentWithoutAnswer(ex, ct))
        {
            return new(WorkItemEditOutcome.Unanswered, "The WorkItem server did not answer, so the edit may have been made. Approve again to finish.");
        }
        if (updated is null)
            return new(WorkItemEditOutcome.Conflict, "The work item no longer exists.");
        return await AppliedAsync(updated, edit);
    }

    /// <summary>An applied edit is an edit like any other, so the board hears of it the way UpdateAsync announces one.</summary>
    private async Task<WorkItemEditResult> AppliedAsync(RemoteWorkItem updated, RequestPayloads.WorkItemEdit edit)
    {
        await _notifier.WorkItemStateChangedAsync(updated.Id, updated.Status, updated.Status);
        if (edit.LinkedIssueUrl is not null)
            await _issueLinks.StaleCommentRequestsAsync(updated.Id, updated.LinkedIssueUrl, CancellationToken.None);
        return new(WorkItemEditOutcome.Applied);
    }

    /// <summary>
    /// Whether the item's history holds a change made as <paramref name="actor"/>, whose detail names the request: the write
    /// that got no answer landed, rather than someone else making the same change. A history without attribution proves nothing.
    /// </summary>
    private async Task<bool> WrittenAsAsync(WorkItemServerOptions opts, string workItemId, WorkItemActor actor, CancellationToken ct)
        => actor.Detail is { Length: > 0 } detail
            && (await _server.GetHistoryAsync(opts, workItemId, ct))?.Any(e => e.ActorDetail == detail) == true;

    /// <summary>
    /// The WorkItem server knows nothing of cycles or of issue providers, so ILD checks an edit's dependency additions and
    /// its linked issue before sending it. The check is not atomic with the write, the same as a human adding an edge.
    /// </summary>
    private async Task<string?> RefuseUnacceptableChangesAsync(RemoteWorkItem item, RequestPayloads.WorkItemEdit edit, CancellationToken ct)
    {
        var link = edit.LinkedIssueUrl ?? string.Empty;
        if (link.Length > 0 && await _issueLinks.CheckApprovalAsync(item.RepositoryId, link, ct) is { } linkProblem)
            return linkProblem;
        foreach (var addition in edit.AddDependencies ?? [])
        {
            if (await CheckNewDependencyAsync(item.Id, addition) is { } problem)
                return problem;
        }
        return null;
    }

    /// <summary>
    /// Whether a request failed after it may have reached the server: it timed out, its answer broke off, or a proxy answered
    /// 502 or 504 in its place. A refused connection or another error status is an answer, or nothing sent.
    /// </summary>
    private static bool SentWithoutAnswer(Exception ex, CancellationToken ct) => ex switch
    {
        TaskCanceledException => !ct.IsCancellationRequested,
        HttpRequestException { StatusCode: HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout } => true,
        HttpRequestException http => http.StatusCode is null
            && http.HttpRequestError is not (HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError),
        _ => false,
    };

    /// <summary>
    /// Whether the item holds what the edit asks for, compared as the WorkItem server stores each value: text and tags as
    /// sent, a branch or issue address trimmed with blank as none. An edit that asks for nothing is never "already applied".
    /// </summary>
    private static bool AlreadyApplied(RemoteWorkItem item, RequestPayloads.WorkItemEdit edit)
    {
        static bool Same(string? held, string asked) => string.IsNullOrWhiteSpace(asked) ? string.IsNullOrWhiteSpace(held) : held?.Trim() == asked.Trim();
        var asksSomething = edit.Title is not null || edit.Description is not null || edit.Tags is not null
            || edit.BranchNameOverride is not null || edit.BaseBranchOverride is not null || edit.UseExistingBranch is not null
            || edit.LinkedIssueUrl is not null || edit.ChangesDependencies;
        return asksSomething
            && (edit.Title is null || item.Title == edit.Title)
            && (edit.Description is null || item.Description == edit.Description)
            && (edit.Tags is null || item.Tags.SequenceEqual(edit.Tags))
            && (edit.BranchNameOverride is null || Same(item.BranchNameOverride, edit.BranchNameOverride))
            && (edit.BaseBranchOverride is null || Same(item.BaseBranchOverride, edit.BaseBranchOverride))
            && (edit.UseExistingBranch is null || item.UseExistingBranch == edit.UseExistingBranch)
            && (edit.LinkedIssueUrl is null || Same(item.LinkedIssueUrl, edit.LinkedIssueUrl))
            && (edit.AddDependencies ?? []).All(item.Dependencies.Contains)
            && !(edit.RemoveDependencies ?? []).Any(item.Dependencies.Contains);
    }

    private static bool StillMatches(RemoteWorkItem item, RequestPayloads.WorkItemEditSnapshot snapshot)
        => item.Title == snapshot.Title
        && item.Description == snapshot.Description
        && item.Tags.SequenceEqual(snapshot.Tags)
        && item.BranchNameOverride == snapshot.BranchNameOverride
        && item.BaseBranchOverride == snapshot.BaseBranchOverride
        && item.UseExistingBranch == snapshot.UseExistingBranch
        && item.LinkedIssueUrl == snapshot.LinkedIssueUrl
        && (snapshot.Dependencies is null || item.Dependencies.ToHashSet().SetEquals(snapshot.Dependencies));

    public async Task<bool> DeleteRunAsync(Guid runId)
    {
        var run = await _loopRunStore.GetByIdAsync(runId);
        var workItemId = run?.WorkItemId;
        // A check still running belongs to the run being deleted; it ends before its rows and logs go. A run that is still running is not deleted, so its checks stay.
        if (run is { Status: not LoopRunStatus.Running } && _runChecks is not null)
            await _runChecks.CancelRunAsync(runId);
        if (workItemId is null || !await _loopRunStore.DeleteAsync(runId)) return false;
        CheckLogFiles.DeleteForRun(runId);
        _runChecks?.ReleaseRun(runId);
        if (_requestEvents is not null)
            await _requestEvents.StaleAsync(RequestKinds.AnswerRun, workItemId, r => RequestPayloads.AnswerRun.Read(r.Payload).RunId == runId,
                "The run was deleted.", CancellationToken.None);
        return true;
    }

    public async Task WithdrawPendingRequestsOfRunAsync(Guid runId, CancellationToken ct = default)
    {
        if (_requests is null) return;
        var pending = await _requests.ListAsync(
            new RequestQuery(null, RequesterKinds.Run, runId, RequestStates.Pending, RequestKinds.WorkItemEdit), ct);
        // A request decided in the meantime is left as it is.
        foreach (var request in pending)
        {
            if (await _requests.WithdrawAsync(request.Id, RequesterKinds.Run, runId, ct) > 0 && _requestEvents is not null)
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
