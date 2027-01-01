using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

/// <summary>The read side of <see cref="IWorkItemManager"/>: work items as the server holds them, joined with their runs.</summary>
internal sealed class WorkItemReader
{
    private readonly IWorkItemServerClient _server;
    private readonly IWorkItemServerOptionsResolver _options;
    private readonly ILoopRunStore _loopRunStore;
    private readonly IWorktreePreviewService _previewService;
    private readonly IAgentAttachmentStore _agentAttachments;
    private readonly IRequestStore _requests;
    private readonly ILoopTemplateStore _templates;
    private readonly BootstrapCredentials _instance;
    private readonly RepositoryParallelismHolds _repositoryHolds;
    private readonly ConcurrencyLimitHolds _concurrencyHolds;
    private readonly BranchHolds? _branchHolds;
    private readonly ILocalNameBook _nameBook;
    private readonly RunPreparations _runPreparations;
    private readonly WorkItemPermissionDefaults _permissions;

    public WorkItemReader(
        IWorkItemServerClient server,
        IWorkItemServerOptionsResolver options,
        ILoopRunStore loopRunStore,
        IWorktreePreviewService previewService,
        IAgentAttachmentStore agentAttachments,
        IRequestStore requests,
        ILoopTemplateStore templates,
        BootstrapCredentials instance,
        RepositoryParallelismHolds repositoryHolds,
        ConcurrencyLimitHolds concurrencyHolds,
        RunPreparations runPreparations,
        WorkItemPermissionDefaults permissions,
        BranchHolds? branchHolds,
        ILocalNameBook nameBook)
    {
        _nameBook = nameBook;
        _server = server;
        _options = options;
        _loopRunStore = loopRunStore;
        _previewService = previewService;
        _agentAttachments = agentAttachments;
        _requests = requests;
        _templates = templates;
        _instance = instance;
        _repositoryHolds = repositoryHolds;
        _concurrencyHolds = concurrencyHolds;
        _runPreparations = runPreparations;
        _permissions = permissions;
        _branchHolds = branchHolds;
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
        return found.ToDictionary(b => b.Id, b => new WorkItemBrief(b.Title, b.RepositoryId, b.UnconfirmedRepositoryId, b.Status));
    }

    private async Task<WorkItemView> ViewOfAsync(WorkItemServerOptions opts, RemoteWorkItem remote)
    {
        var defaults = new WorkItemPermissionDefaults.PermissionDefaults();
        var view = await ViewOfAsync(opts, remote, await _loopRunStore.GetAllByWorkItemAsync(remote.Id),
            await _loopRunStore.GetWorkItemStatusReasonAsync(remote.Id),
            (await PendingRequestsAsync([remote.Id])).GetValueOrDefault(remote.Id), defaults, OthersLastSeen(opts), LoopNames());
        _permissions.SendDefaults(opts, defaults);
        return view;
    }

    /// <summary>This ILD's loops and agents, read once however many items ask.</summary>
    private Lazy<Task<LocalNames>> LoopNames() => new(() => _nameBook.ReadAsync());

    /// <summary>A work item the server has just returned, joined with its runs and status reason.</summary>
    private async Task<WorkItemView> ViewOfAsync(
        WorkItemServerOptions opts, RemoteWorkItem remote, IReadOnlyList<LoopRun> runs, WorkItemStatusReason? statusReason, int pendingRequests,
        WorkItemPermissionDefaults.PermissionDefaults defaults, Lazy<Task<DateTime?>> othersLastSeen, Lazy<Task<LocalNames>> loopNames)
    {
        await RecordUnreportedPullRequestsAsync(opts, remote, runs);
        runs = await RunsSpeakingForAsync(remote, runs, othersLastSeen);
        statusReason = ReasonGivenHere(remote, statusReason);
        if (remote.Claim?.IsHeldElsewhere == true) pendingRequests = 0;
        var currentRun = CurrentRun(runs);
        var view = BuildView(remote, currentRun, runs, _previewService.IsPreviewRunning(currentRun?.WorktreePath ?? string.Empty), _previewService.PreviewState(currentRun?.WorktreePath ?? string.Empty), statusReason);
        if (currentRun is null && remote.StatusReason is { } reason && reason != view.StatusReason)
            (view.StatusReason, view.StatusReasonAt) = (reason, null);
        view.PendingRequestCount = pendingRequests;
        var live = runs.FirstOrDefault(r => r.Status is LoopRunStatus.Running or LoopRunStatus.WaitingHuman);
        var canQueue = view.LoopName is not null || (await loopNames.Value).LoopsTagged(view.Tags).Count > 0;
        view.Moves = WorkItemMoveRules.For(view, live?.Id, canQueue);
        view.Permissions ??= await _permissions.ReadAsDefaultsAsync(remote, defaults);
        if (view.Attachments.Count > 0)
            view.AgentUploadedAttachmentIds = (await _agentAttachments.AgentUploadedAmongAsync(remote.Id, view.Attachments.Select(a => a.Id).ToList())).ToList();
        return view;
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
        var defaults = new WorkItemPermissionDefaults.PermissionDefaults();
        var othersLastSeen = OthersLastSeen(opts);
        var loopNames = LoopNames();
        foreach (var remote in page)
            views.Add(await ViewOfAsync(opts, remote, runsByWorkItem.GetValueOrDefault(remote.Id) ?? [],
                statusReasons.GetValueOrDefault(remote.Id), pendingRequests.GetValueOrDefault(remote.Id), defaults, othersLastSeen, loopNames));
        _permissions.SendDefaults(opts, defaults);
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

    internal async Task<IReadOnlyDictionary<string, List<LoopRun>>> RunsByWorkItemAsync(IReadOnlyCollection<string> workItemIds)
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

    /// <summary>The server notes only to the minute when it saw an ILD, by a clock that may differ from this machine's.</summary>
    private static readonly TimeSpan LastSeenTolerance = TimeSpan.FromMinutes(5);

    /// <summary>
    /// <paramref name="runs"/>, or none when another ILD may have had the item since the last of them ended. The item's number
    /// went up then, but a move by hand on this ILD raises it too and the server does not tell which it was. So it counts only
    /// when another ILD was on the board since that run started: with one ILD alone a finished run goes on speaking.
    /// </summary>
    internal static async Task<IReadOnlyList<LoopRun>> RunsSpeakingForAsync(
        RemoteWorkItem item, IReadOnlyList<LoopRun> runs, Lazy<Task<DateTime?>> othersLastSeen)
    {
        if (item.Claim is not { } claim) return runs;
        if (claim.IsElsewhere) return [];
        if (LatestRun(runs) is not { } latest || !runs.All(RunCleanup.IsFinished) || claim.Number <= (latest.ClaimNumber ?? 0)) return runs;
        return await othersLastSeen.Value + LastSeenTolerance >= (latest.StartedAt ?? latest.CreatedAt) ? [] : runs;
    }

    /// <summary>When an ILD other than this one was last on the board, or null. The server is asked only if an item needs it, and once.</summary>
    internal Lazy<Task<DateTime?>> OthersLastSeen(WorkItemServerOptions opts)
        => new(async () => (await _server.ListInstancesAsync(opts)).Where(i => !i.IsYou).Max(i => (DateTime?)i.LastSeenAt));

    /// <summary>The reason this ILD gave, unless the item was moved on elsewhere: only this ILD's own moves clear it.</summary>
    internal static WorkItemStatusReason? ReasonGivenHere(RemoteWorkItem item, WorkItemStatusReason? given)
        => item.Status == RemoteWorkItemStatus.HumanFeedback && item.Claim?.IsElsewhere != true ? given : null;

    public async Task<IReadOnlySet<string>> ListHeldElsewhereAsync()
    {
        var all = await _server.ListAsync(await _options.ResolveForRepositoryAsync(null), status: null, tags: null);
        return all.Where(w => w.Claim?.IsHeldElsewhere == true).Select(w => w.Id).ToHashSet();
    }

    /// <summary>As <see cref="WorkItemView.IssueRepositoryId"/>, for an item read without its view.</summary>
    internal async Task<Guid?> IssueRepositoryIdAsync(RemoteWorkItem item)
        => item.RepositoryId ?? CurrentRun(await _loopRunStore.GetAllByWorkItemAsync(item.Id))?.RepositoryId;

    public async Task<WorkItemCounts> CountAsync(WorkItemListQuery query)
    {
        var opts = await _options.ResolveForRepositoryAsync(query.RepositoryId);
        var all = await _server.ListAsync(opts, status: null, tags: null);
        var matching = ApplyListQuery(all, query with { Statuses = null }, all.ToDictionary(w => w.Id, w => w.Status)).ToList();
        var byStatus = matching.GroupBy(w => w.Status).ToDictionary(g => g.Key, g => g.Count());
        return new WorkItemCounts(
            Enum.GetValues<RemoteWorkItemStatus>().ToDictionary(s => s, s => byStatus.GetValueOrDefault(s)),
            matching.Count(w => w.StartBlock is not null && w.Status is RemoteWorkItemStatus.WorkQueue or RemoteWorkItemStatus.Ready),
            matching.Count(w => w.Status == RemoteWorkItemStatus.HumanFeedback && w.Claim?.IsHeldElsewhere == true));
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
        var loops = await _templates.GetAllAsync(0, int.MaxValue, includeArchived: true);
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
                w.LinkedIssueUrl,
                w.Ild?.RepositoryAddress,
                w.StartBlock,
                w.Ild?.LoopName,
                w.Ild?.AgentName,
                w.StatusReason,
                WorkItemClaimView.From(w.Claim)))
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
        if (query.RepositoryId.HasValue) filtered = filtered.Where(w => IsOf(w, query.RepositoryId.Value));
        if (query.CreatedByLoopRunId.HasValue) filtered = filtered.Where(w => creatorOf(w) == query.CreatedByLoopRunId.Value);
        if (query.CreatedByChatSessionId.HasValue) filtered = filtered.Where(w => w.CreatedByChatSessionId == query.CreatedByChatSessionId.Value);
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
            ? all.Where(w => IsOf(w, repositoryId.Value)).ToList()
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

    private static bool IsOf(RemoteWorkItem w, Guid repositoryId) => (w.RepositoryId ?? w.UnconfirmedRepositoryId) == repositoryId;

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
    internal static LoopRun? LatestRun(IEnumerable<LoopRun> runs)
        => runs.OrderByDescending(r => r.StartedAt ?? r.CreatedAt).ThenByDescending(r => r.Id).FirstOrDefault();

    internal WorkItemView BuildView(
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
            HumanFeedbackActions = remote.Claim?.IsElsewhere == true ? null : remote.HumanFeedbackActions,
            AiProviderOverride = remote.AiProviderOverride,
            AiProviderOverrideId = remote.AiProviderOverrideId,
            AgentName = remote.Ild?.AgentName,
            AgentIsMissing = remote.AiProviderOverride != RemoteAiProviderOverrideMode.None && remote.AgentOverride.IsMissing,
            LoopName = remote.Ild?.LoopName,
            BranchNameOverride = remote.BranchNameOverride,
            BaseBranchOverride = remote.BaseBranchOverride,
            IssueUrl = remote.LinkedIssueUrl,
            Permissions = remote.Ild?.Permissions,
            RepositoryId = remote.RepositoryId,
            UnconfirmedRepositoryId = remote.UnconfirmedRepositoryId,
            RepositoryAddress = remote.Ild?.RepositoryAddress,
            StartBlock = remote.StartBlock,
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
            Claim = WorkItemClaimView.From(remote.Claim),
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
            ConcurrencyLimitHold = remote.Status == RemoteWorkItemStatus.Ready ? _concurrencyHolds.Get(remote.Id) : null,
            BranchHold = remote.Status == RemoteWorkItemStatus.Ready ? _branchHolds?.Get(remote.Id) : null,
            // Only a running item can be waiting on its container.
            PreparingContainer = remote.Status == RemoteWorkItemStatus.Running && _runPreparations.IsPreparing(remote.Id),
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
    internal static DateTime RunPrCreatedAt(LoopRun run) => run.StartedAt ?? run.CreatedAt;

    /// <summary>
    /// Tell the server about any PR a run carries that the work item does not
    /// already record — the backstop behind the write at PR creation
    /// (<see cref="IWorkItemManager.RecordPullRequestAsync"/>). It carries PRs opened before this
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

    private Task<IReadOnlyDictionary<string, int>> PendingRequestsAsync(IReadOnlyCollection<string> workItemIds)
        => _requests.PendingCountsAsync(workItemIds, CancellationToken.None);
}
