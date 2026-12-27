using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>The dependency edges between work items. The server holds them; the rule against cycles is kept here.</summary>
internal sealed class WorkItemDependencies
{
    private readonly IWorkItemServerClient _server;
    private readonly IWorkItemServerOptionsResolver _options;
    private readonly ILoopRunStore _loopRunStore;
    private readonly IWorktreePreviewService _previewService;
    private readonly ILogger _logger;
    private readonly WorkItemReader _reader;
    private readonly WorkItemPermissionDefaults _permissions;
    private readonly IWorkItemNotifier _notifier;

    public WorkItemDependencies(
        IWorkItemServerClient server,
        IWorkItemServerOptionsResolver options,
        ILoopRunStore loopRunStore,
        IWorktreePreviewService previewService,
        ILogger logger,
        WorkItemReader reader,
        WorkItemPermissionDefaults permissions,
        IWorkItemNotifier notifier)
    {
        _server = server;
        _options = options;
        _loopRunStore = loopRunStore;
        _previewService = previewService;
        _logger = logger;
        _reader = reader;
        _permissions = permissions;
        _notifier = notifier;
    }

    public async Task<bool> AddDependencyAsync(WorkItemActor actor, string workItemId, string dependsOnWorkItemId)
    {
        if (workItemId == dependsOnWorkItemId)
            throw new InvalidOperationException(SelfDependencyError);

        var wi = await _reader.GetWorkItemAsync(workItemId);
        if (wi == null) return false;

        if (await CheckNewDependencyAsync(workItemId, dependsOnWorkItemId) is { } problem)
            throw new InvalidOperationException(problem);

        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        if (!await _server.AddDependencyAsync(opts, workItemId, dependsOnWorkItemId, actor))
            return false;
        await _notifier.DependentsChangedAsync(dependsOnWorkItemId);
        return true;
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
        if (!await _server.RemoveDependencyAsync(opts, workItemId, dependsOnWorkItemId, actor))
            return false;
        await _notifier.DependentsChangedAsync(dependsOnWorkItemId);
        return true;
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
        return await RelatedViewsAsync(opts, dependencies);
    }

    public async Task<IReadOnlyList<WorkItemView>> GetDependentsAsync(string workItemId)
    {
        var opts = await _options.ResolveForWorkItemAsync(workItemId);
        var all = await _server.ListAsync(opts, status: null, tags: null);
        return await RelatedViewsAsync(opts, DependentsIn(all, workItemId));
    }

    public async Task<IReadOnlyList<RemoteWorkItemDependent>> GetDependentBriefsAsync(string workItemId)
        => await _server.GetDependentsAsync(await _options.ResolveForWorkItemAsync(workItemId), workItemId);

    private static List<RemoteWorkItem> DependentsIn(IEnumerable<RemoteWorkItem> all, string workItemId)
        => all.Where(w => w.Dependencies.Contains(workItemId)).ToList();

    /// <summary>
    /// Ids of the items a delete changes the dependency lists of. Best effort: a
    /// failed lookup is logged and yields none, so it can never block the delete.
    /// </summary>
    internal async Task<IReadOnlyList<string>> TryGetNeighbourIdsAsync(WorkItemServerOptions opts, string workItemId)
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
    private async Task<IReadOnlyList<WorkItemView>> RelatedViewsAsync(WorkItemServerOptions opts, IReadOnlyList<RemoteWorkItem> remotes)
    {
        if (remotes.Count == 0) return Array.Empty<WorkItemView>();

        var ids = remotes.Select(w => w.Id).ToList();
        var runsByWorkItem = await _reader.RunsByWorkItemAsync(ids);
        var statusReasons = await _loopRunStore.GetWorkItemStatusReasonsAsync(ids);
        var defaults = new WorkItemPermissionDefaults.PermissionDefaults();
        var othersLastSeen = _reader.OthersLastSeen(opts);
        var views = new List<WorkItemView>(remotes.Count);
        foreach (var remote in remotes)
        {
            var runs = await WorkItemReader.RunsSpeakingForAsync(remote, runsByWorkItem.GetValueOrDefault(remote.Id) ?? [], othersLastSeen);
            var currentRun = runs.FirstOrDefault(r => r.Status == LoopRunStatus.Running) ?? WorkItemReader.LatestRun(runs);
            var view = _reader.BuildView(remote, currentRun, runs, _previewService.IsPreviewRunning(currentRun?.WorktreePath ?? string.Empty),
                _previewService.PreviewState(currentRun?.WorktreePath ?? string.Empty),
                WorkItemReader.ReasonGivenHere(remote, statusReasons.GetValueOrDefault(remote.Id)));
            view.Permissions ??= await _permissions.InitialPermissionsAsync(remote, defaults);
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
}
