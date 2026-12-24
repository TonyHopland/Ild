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

/// <summary>A work item's permissions: the defaults it starts and reads with, and the ones a human sets (ADR-0047).</summary>
internal sealed class WorkItemPermissionDefaults
{
    private readonly IWorkItemServerClient _server;
    private readonly IWorkItemServerOptionsResolver _options;
    private readonly IProviderStore _providerStore;
    private readonly WorkItemPermissionCutoff _carryOverCutoff;
    private readonly IWorkItemDefaultsWriter _defaultsWriter;
    private readonly BootstrapCredentials _instance;
    private readonly IWorkItemNotifier _notifier;

    public WorkItemPermissionDefaults(
        IWorkItemServerClient server,
        IWorkItemServerOptionsResolver options,
        IProviderStore providerStore,
        WorkItemPermissionCutoff carryOverCutoff,
        IWorkItemDefaultsWriter defaultsWriter,
        BootstrapCredentials instance,
        IWorkItemNotifier notifier)
    {
        _server = server;
        _options = options;
        _providerStore = providerStore;
        _carryOverCutoff = carryOverCutoff;
        _defaultsWriter = defaultsWriter;
        _instance = instance;
        _notifier = notifier;
    }

    /// <summary>The permissions a new item of <paramref name="repositoryId"/> starts with: the repository's defaults, or the table's when it has none (ADR-0047).</summary>
    internal async Task<RemoteWorkItemPermissions> DefaultPermissionsAsync(Guid? repositoryId, PermissionDefaults? cache = null)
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
    internal async Task<RemoteWorkItemPermissions> InitialPermissionsAsync(RemoteWorkItem remote, PermissionDefaults? cache = null)
    {
        var permissions = await DefaultPermissionsAsync(remote.RepositoryId, cache);
        if (remote.CreatedAt >= await _carryOverCutoff.GetAsync()) return permissions;
        if (remote.Tags.Contains("AutoMerge", StringComparer.OrdinalIgnoreCase)) permissions.Merge = RemoteWorkItemPermissionState.Allow;
        if (remote.Tags.Contains("HIL", StringComparer.OrdinalIgnoreCase)) permissions.OpenPr = RemoteWorkItemPermissionState.Ask;
        return permissions;
    }

    /// <summary>The permissions a view without a block shows, noted in <paramref name="defaults"/> to be written to the server afterwards.</summary>
    internal async Task<RemoteWorkItemPermissions> ReadAsDefaultsAsync(RemoteWorkItem remote, PermissionDefaults defaults)
    {
        var permissions = await InitialPermissionsAsync(remote, defaults);
        if (remote.Ild is null)
            defaults.Missing.Add(new RemoteIldDefault(remote.Id, new RemoteIldBlock { Version = RemoteIldBlock.CurrentVersion, Permissions = permissions }));
        return permissions;
    }

    /// <summary>Hands the items a read found without a block to the background writer: a read does not write (ADR-0047).</summary>
    internal void SendDefaults(WorkItemServerOptions opts, PermissionDefaults defaults)
    {
        if (defaults.Missing.Count > 0)
            _defaultsWriter.Enqueue(opts, WorkItemActor.System(_instance.Username, "default permissions"), defaults.Missing);
    }

    /// <summary>What one read learns about permissions: each repository's defaults looked up once, and the items found without a block.</summary>
    internal sealed class PermissionDefaults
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
}
