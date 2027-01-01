using ILD.WorkItemServer.Domain;
using ILD.WorkItemServer.Dtos;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;

namespace ILD.WorkItemServer.Services;

public interface IWorkItemService
{
    Task<WorkItemDto> CreateAsync(CreateWorkItemRequest req, CancellationToken ct = default);

    /// <summary>
    /// Creates the item unless one was already created with <paramref name="idempotencyKey"/>, and then answers that one
    /// unchanged, with <c>Created</c> false. Two creates racing with one key make one item.
    /// </summary>
    Task<(WorkItemDto Item, bool Created)> CreateOnceAsync(CreateWorkItemRequest req, string idempotencyKey, CancellationToken ct = default);
    Task<WorkItemDto?> GetAsync(string id, CancellationToken ct = default);

    /// <summary>The title, repository and repository address of each given item that exists, in one query; an id that does not exist is left out.</summary>
    Task<IReadOnlyList<WorkItemBriefDto>> GetBriefsAsync(IReadOnlyList<string> ids, CancellationToken ct = default);
    Task<IReadOnlyList<WorkItemDependentDto>> GetDependentsAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<WorkItemDto>> ListAsync(WorkItemStatus? status, IReadOnlyList<string>? tags, CancellationToken ct = default);
    /// <summary>
    /// Updates the item; null when it does not exist. Throws <see cref="IldBlockConflictException"/>, having
    /// changed nothing, when the request expects an Ild block the item does not have.
    /// </summary>
    Task<WorkItemDto?> UpdateAsync(string id, UpdateWorkItemRequest req, CancellationToken ct = default);
    Task<bool> DeleteAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Gives each item what its Ild block lacks of the one given: the whole block, the permissions, the repository address or a
    /// name. Nothing an item has is overwritten, and an item whose block cannot be read is skipped. Each item is
    /// written on its own, atomically. Nothing changes the item's <c>UpdatedAt</c> and no history row is written: this is
    /// housekeeping, not an edit. Returns how many it wrote.
    /// </summary>
    Task<int> WriteIldDefaultsAsync(IReadOnlyList<IldDefaultDto> defaults, CancellationToken ct = default);

    Task<TransitionResponse> TransitionAsync(string id, TransitionRequest req, CancellationToken ct = default);

    /// <summary>
    /// Place an item where it was dropped on the board, and move it to a new
    /// status with it, in one transaction: see <see cref="ReorderWorkItemRequest"/>.
    /// Only the item is written, unless no number is left between its new
    /// neighbours: then one statement renumbers the whole board in the same
    /// order. The order value is not part of history.
    /// </summary>
    Task<ReorderWorkItemResponse> ReorderAsync(string id, ReorderWorkItemRequest req, CancellationToken ct = default);
    Task<bool> AddDependencyAsync(string id, string dependencyId, CancellationToken ct = default);
    Task<bool> RemoveDependencyAsync(string id, string dependencyId, CancellationToken ct = default);
    Task<IReadOnlyList<string>?> GetDependenciesAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Record a pull request against a work item, keyed by URL: a URL the item
    /// already knows is updated in place rather than duplicated, so a client may
    /// report the same PR as often as it likes (on creation, on merge, or while
    /// reconciling what its runs still hold).
    ///
    /// This is the durable home of a work item's PRs. A run's worktree, branch
    /// and PR snapshot are throwaway ILD-local state, but the PR itself touches
    /// the repository and belongs to the item — it has to outlive the run, and
    /// the ILD instance (WI-203).
    /// </summary>
    /// <returns>
    /// Which of the outcomes happened — the three ways this can fail are worth
    /// telling apart, since only one of them means the client should stop
    /// asking. See <see cref="RecordPullRequestOutcome"/>.
    /// </returns>
    Task<RecordPullRequestOutcome> RecordPullRequestAsync(string id, RecordPullRequestRequest req, CancellationToken ct = default);

    /// <summary>
    /// The items asked for and every Ready one, having heartbeated those the caller holds. An ILD without an identity
    /// heartbeats unclaimed ones; it gets an <see cref="IldTooOldException"/> once one with an identity was seen.
    /// </summary>
    Task<PollResponse> PollAsync(IReadOnlyList<string> activeIds, CancellationToken ct = default);

    /// <summary>Heartbeats the claims of the caller's live runs and says of each whether the run may go on.</summary>
    Task<HeartbeatResponse> HeartbeatAsync(HeartbeatRequest req, CancellationToken ct = default);

    /// <summary>Takes back an item the caller held; see <see cref="ResumeClaimRequest"/>. Null when it does not exist.</summary>
    Task<TransitionResponse?> ResumeClaimAsync(string id, ResumeClaimRequest req, CancellationToken ct = default);

    /// <summary>
    /// End every claim whose holder was silent for <paramref name="timeout"/>, and hand back the Running and WaitingForIld
    /// items of an ILD without an identity. The items go to Ready, or to HumanFeedback when the claim had one or the item
    /// has a pull request. After a time without sweeps every claim gets fresh time instead.
    /// </summary>
    Task<int> ReclaimStaleAsync(TimeSpan timeout, CancellationToken ct = default);

    /// <summary>Every ILD that ever called, the one seen last first.</summary>
    Task<IReadOnlyList<InstanceDto>> GetInstancesAsync(CancellationToken ct = default);

    /// <summary>
    /// The items whose history grew after <paramref name="after"/> by anyone but the caller, the server itself included; none
    /// when it is null. An item's place on the board, its attachments and default block writes are not in the history.
    /// </summary>
    Task<WorkItemChangesDto> GetChangesAsync(long? after, CancellationToken ct = default);

    /// <summary>
    /// Promote every <see cref="WorkItemStatus.WorkQueue"/> item whose
    /// dependencies are all satisfied to <see cref="WorkItemStatus.Ready"/>.
    /// A reconciliation backstop for the event-driven
    /// <c>PromoteReadyDependents</c> path: it recovers items that entered the
    /// work queue with their dependencies already complete, or whose promotion
    /// was lost to a crash, cancellation, or concurrent completion.
    /// </summary>
    Task<int> ReconcileWorkQueueAsync(CancellationToken ct = default);

    /// <summary>
    /// The item's history, newest first, each entry paired with the value it
    /// replaced. A deleted item's history stays readable; null only when there is
    /// neither history nor an item with this id.
    /// </summary>
    Task<IReadOnlyList<WorkItemHistoryEntryDto>?> GetHistoryAsync(string id, CancellationToken ct = default);
}

public sealed class WorkItemService : IWorkItemService
{
    private readonly WorkItemServerDbContext _db;
    private readonly TimeProvider _clock;
    private readonly WorkItemClaims _claims;
    private readonly TimeSpan _timeout;

    public WorkItemService(WorkItemServerDbContext db, TimeProvider clock, ClaimTimeout? timeout = null)
    {
        _db = db;
        _clock = clock;
        _claims = new WorkItemClaims(db, clock);
        _timeout = (timeout ?? ClaimTimeout.Default).Value;
    }

    public Task<WorkItemDto> CreateAsync(CreateWorkItemRequest req, CancellationToken ct = default) => InsertAsync(req, null, ct);

    public async Task<(WorkItemDto Item, bool Created)> CreateOnceAsync(CreateWorkItemRequest req, string idempotencyKey, CancellationToken ct = default)
    {
        if (await CreatedWithAsync(idempotencyKey, ct) is { } earlier)
            return (earlier, false);
        try
        {
            return (await InsertAsync(req, idempotencyKey, ct), true);
        }
        catch (DbUpdateException)
        {
            // Lost a race with a create that sent the same key: the unique index refused this one.
            _db.ChangeTracker.Clear();
            if (await CreatedWithAsync(idempotencyKey, ct) is { } winner)
                return (winner, false);
            throw;
        }
    }

    private async Task<WorkItemDto?> CreatedWithAsync(string idempotencyKey, CancellationToken ct)
    {
        var w = await _db.WorkItems.AsNoTracking().FirstOrDefaultAsync(x => x.IdempotencyKey == idempotencyKey, ct);
        return w == null ? null : (await WithDetailsAsync(new[] { w }, ct))[0];
    }

    private async Task<WorkItemDto> InsertAsync(CreateWorkItemRequest req, string? idempotencyKey, CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var w = new WorkItem
        {
            Title = req.Title,
            Description = req.Description,
            CreatedBy = req.CreatedBy,
            CreatedAt = now,
            UpdatedAt = now,
            Status = req.ForceStatus ?? WorkItemStatus.Backlog,
            CreatedByLoopRunId = req.CreatedByLoopRunId,
            CreatedByChatSessionId = req.CreatedByChatSessionId,
            CreatedByExternalGrantId = req.CreatedByExternalGrantId,
            RepositoryId = req.RepositoryId,
            BranchNameOverride = WorkItemMapper.NormalizeBranchRef(req.BranchNameOverride),
            BaseBranchOverride = WorkItemMapper.NormalizeBranchRef(req.BaseBranchOverride),
            LinkedIssueUrl = WorkItemMapper.NormalizeIssueUrl(req.LinkedIssueUrl),
            IdempotencyKey = idempotencyKey,
        };
        WorkItemMapper.WriteTags(w, req.Tags ?? Array.Empty<string>());
        WorkItemMapper.WriteDependencies(w, req.Dependencies ?? Array.Empty<string>());
        WorkItemMapper.WriteIld(w, req.Ild);

        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        w.Priority = await PriorityAboveEveryItemAsync(ct);
        _db.WorkItems.Add(w);
        await _db.SaveChangesAsync(ct);
        w.Id = w.InternalId.ToString(CultureInfo.InvariantCulture);
        _db.AddHistorySave(w.Id, WorkItemHistoryKind.Created, WorkItemHistoryFields.Of(_db.Entry(w).CurrentValues), reason: null);
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return WorkItemMapper.ToDto(w, WorkItemClaimDto.None);
    }

    public async Task<IReadOnlyList<WorkItemBriefDto>> GetBriefsAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return [];
        var found = await _db.WorkItems.AsNoTracking().Where(w => ids.Contains(w.Id))
            .Select(w => new { w.Id, w.Title, w.RepositoryId, w.IldJson, w.Status }).ToListAsync(ct);
        return found.Select(w => new WorkItemBriefDto(w.Id, w.Title, w.RepositoryId, WorkItemMapper.ReadRepositoryAddress(w.IldJson), w.Status)).ToList();
    }

    public async Task<IReadOnlyList<WorkItemDependentDto>> GetDependentsAsync(string id, CancellationToken ct = default)
    {
        // The SQL match only narrows the rows; the list itself decides.
        var quoted = WorkItemMapper.SerializeDependencies([id])[1..^1];
        var candidates = await InBoardOrder(_db.WorkItems.AsNoTracking().Where(w => w.DependenciesJson.Contains(quoted)))
            .Select(w => new { w.Id, w.Title, w.DependenciesJson }).ToListAsync(ct);
        return candidates.Where(w => WorkItemMapper.DeserializeDependencies(w.DependenciesJson).Contains(id))
            .Select(w => new WorkItemDependentDto(w.Id, w.Title)).ToList();
    }

    public async Task<WorkItemDto?> GetAsync(string id, CancellationToken ct = default)
    {
        var w = await _db.WorkItems.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return w == null ? null : (await WithDetailsAsync(new[] { w }, ct))[0];
    }

    /// <summary>
    /// The items as a read answers them: two extra projected queries for any
    /// number of items, for the attachment metadata (never the bytes) and the claims' ILDs. Deliberately not used by
    /// <see cref="PollAsync"/>, whose heartbeat carries every active and ready
    /// item and must stay bodiless.
    /// </summary>
    private async Task<IReadOnlyList<WorkItemDto>> WithDetailsAsync(IReadOnlyList<WorkItem> items, CancellationToken ct)
    {
        var keys = items.Select(w => w.InternalId).ToList();
        var attachments = await AttachmentMetadata.ReadAsync(_db, keys, ct);
        var claimOf = await _claims.DescriberAsync(items, _timeout, ct);
        return items.Select(w => WorkItemMapper.ToDto(w, claimOf(w), attachments[w.InternalId].ToList())).ToList();
    }

    public async Task<IReadOnlyList<WorkItemDto>> ListAsync(WorkItemStatus? status, IReadOnlyList<string>? tags, CancellationToken ct = default)
    {
        IQueryable<WorkItem> q = _db.WorkItems.AsNoTracking();
        if (status.HasValue) q = q.Where(w => w.Status == status.Value);
        var items = await InBoardOrder(q).ToListAsync(ct);

        if (tags is { Count: > 0 })
        {
            var wanted = tags.ToHashSet(StringComparer.OrdinalIgnoreCase);
            items = items.Where(w =>
            {
                var t = WorkItemMapper.ReadTags(w);
                return t.Any(x => wanted.Contains(x));
            }).ToList();
        }

        return await WithDetailsAsync(items, ct);
    }

    /// <summary>
    /// Lowest priority first, equal priorities in id order: an item's id is its
    /// InternalId as text, so InternalId orders ids numerically. Every reader
    /// sharing the board sees the same order. This is the board order's source of
    /// truth: the renumber below, ILD's WorkItemOrder and the taskboard's
    /// compareServerOrder follow it.
    /// </summary>
    private static IQueryable<WorkItem> InBoardOrder(IQueryable<WorkItem> items)
        => items.OrderBy(w => w.Priority).ThenBy(w => w.InternalId);

    private async Task<double> PriorityAboveEveryItemAsync(CancellationToken ct)
        => (await _db.WorkItems.MinAsync(x => (double?)x.Priority, ct) ?? 1) - 1;

    private static IQueryable<WorkItem> InReverseBoardOrder(IQueryable<WorkItem> items)
        => items.OrderByDescending(w => w.Priority).ThenByDescending(w => w.InternalId);

    public async Task<int> WriteIldDefaultsAsync(IReadOnlyList<IldDefaultDto> defaults, CancellationToken ct = default)
    {
        var ids = defaults.Select(d => d.Id).Distinct().ToList();
        var stored = await _db.WorkItems.AsNoTracking().Where(x => ids.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => new StoredFacts(x.IldJson, x.RepositoryId, x.TagsJson, x.AiProviderOverrideId), ct);
        var written = 0;
        foreach (var item in defaults)
        {
            if (item.Ild == null || !stored.TryGetValue(item.Id, out var seen)) continue;
            var changed = item.ReplacedRepositoryAddress is { } replaced
                ? item.Ild.RepositoryAddress is { } address && await ReplaceAddressAsync(item, replaced, address, ct)
                : await FillIldAsync(seen, item, item.Ild, ct);
            if (changed) written++;
        }
        return written;
    }

    /// <summary>
    /// Whether the item got <paramref name="address"/> in the place of <paramref name="replaced"/>. Unlike filling in, this goes into the
    /// history, which keeps the address that is gone.
    /// </summary>
    private async Task<bool> ReplaceAddressAsync(IldDefaultDto item, string replaced, string address, CancellationToken ct)
    {
        while (true)
        {
            var seen = await _db.WorkItems.AsNoTracking().Where(x => x.Id == item.Id)
                .Select(x => new { x.IldJson, x.RepositoryId, x.ClaimInstanceId }).FirstOrDefaultAsync(ct);
            if (seen == null || await _claims.OtherHolderAsync(seen.ClaimInstanceId, ct) != null) return false;
            IldBlockDto? block;
            try
            {
                block = WorkItemMapper.ReadIld(seen.IldJson);
            }
            catch (JsonException)
            {
                return false;
            }
            if (block?.RepositoryAddress != replaced || replaced == address) return false;
            block.RepositoryAddress = address;
            var json = WorkItemMapper.SerializeIld(block);
            var repositoryId = item.RepositoryId ?? seen.RepositoryId;

            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            var rows = await _db.WorkItems
                .Where(x => x.Id == item.Id && x.IldJson == seen.IldJson && x.RepositoryId == seen.RepositoryId
                    && x.ClaimInstanceId == seen.ClaimInstanceId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.IldJson, json).SetProperty(x => x.RepositoryId, repositoryId), ct);
            if (rows == 0) continue;
            List<(string, string?)> changes = [(WorkItemHistoryFields.Ild, json)];
            if (repositoryId != seen.RepositoryId)
                changes.Add((WorkItemHistoryFields.Repository, WorkItemHistoryFields.Encode(repositoryId)));
            _db.AddHistorySave(item.Id, WorkItemHistoryKind.Changed, changes, reason: null);
            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return true;
        }
    }

    /// <summary>The block and what its address and names were worked out from.</summary>
    private sealed record StoredFacts(string? IldJson, Guid? RepositoryId, string TagsJson, Guid? AiProviderOverrideId);

    /// <summary>
    /// Whether the item lacked something and got it. The write is conditional on the facts it was worked out from, and
    /// worked out again when another writer was first.
    /// </summary>
    private async Task<bool> FillIldAsync(StoredFacts seen, IldDefaultDto item, IldBlockDto defaults, CancellationToken ct)
    {
        while (true)
        {
            string? json;
            var stillTrue = StillTrueOf(seen, item, defaults);
            try
            {
                json = WorkItemMapper.FillIld(seen.IldJson, stillTrue);
            }
            catch (JsonException)
            {
                return false;
            }
            if (json == null) return false;
            var (seenJson, seenRepositoryId, seenTags, seenOverrideId) = seen;
            var repositoryId = stillTrue.RepositoryAddress == null ? seenRepositoryId : item.RepositoryId ?? seenRepositoryId;
            var rows = await _db.WorkItems
                .Where(x => x.Id == item.Id && x.IldJson == seenJson && x.RepositoryId == seenRepositoryId
                    && x.TagsJson == seenTags && x.AiProviderOverrideId == seenOverrideId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.IldJson, json).SetProperty(x => x.RepositoryId, repositoryId), ct);
            if (rows > 0) return true;
            if (await _db.WorkItems.AsNoTracking().Where(x => x.Id == item.Id)
                    .Select(x => new StoredFacts(x.IldJson, x.RepositoryId, x.TagsJson, x.AiProviderOverrideId))
                    .FirstOrDefaultAsync(ct) is not { } now) return false;
            seen = now;
        }
    }

    /// <summary>The defaults without the parts whose expectation the item no longer meets.</summary>
    private static IldBlockDto StillTrueOf(StoredFacts seen, IldDefaultDto item, IldBlockDto defaults) => new()
    {
        Version = defaults.Version,
        Permissions = defaults.Permissions,
        RepositoryAddress = item.ExpectedRepositoryId is { } repository && repository != seen.RepositoryId ? null : defaults.RepositoryAddress,
        LoopName = item.ExpectedTags is { } tags && !SameTags(tags, WorkItemMapper.DeserializeTags(seen.TagsJson)) ? null : defaults.LoopName,
        AgentName = item.ExpectedAiProviderOverrideId is { } agent && agent != seen.AiProviderOverrideId ? null : defaults.AgentName,
        Extra = defaults.Extra,
    };

    private static bool SameTags(IReadOnlyList<string> a, IReadOnlyList<string> b) => a.ToHashSet().SetEquals(b);

    public async Task<WorkItemDto?> UpdateAsync(string id, UpdateWorkItemRequest req, CancellationToken ct = default)
    {
        // Everything the update expects (the holder, the Ild block of a compare-and-set (ADR-0049), the editable fields) is
        // compared under the row lock, which is held until the commit, so nothing can change in between. Nothing is
        // written, nor any history, when it does not match.
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        if (req.BranchNameOverride != null) await _claims.TakeTurnAsync(ct);
        if (await _claims.LockAsync(id, ct) is not { } w) return null;
        await _claims.EnsureWritableAsync(w.ClaimInstanceId, ct);
        if (req.ExpectedIld != null || req.ExpectNoIld)
        {
            var expected = req.ExpectNoIld ? null : WorkItemMapper.ReadingDefaults(req.ExpectedIld);
            // Compared by what it means: a block stored in another shape (an old block, other key order or spacing) never
            // equals re-serialized text.
            if (!WorkItemMapper.SameIld(WorkItemMapper.ReadIld(w), expected)) throw new IldBlockConflictException(id);
        }
        var changesRepository = req.RepositoryId != null && req.RepositoryId != w.RepositoryId;
        // An ILD from before the names sends no block, and the loop its new tags choose or its new agent is another one.
        var changesLoop = req.Ild == null && req.Tags != null && !SameTags(req.Tags, WorkItemMapper.ReadTags(w));
        var changesAgent = req.Ild == null && req.AiProviderOverride is { } mode
            && (mode != w.AiProviderOverride || req.AiProviderOverrideId != w.AiProviderOverrideId);
        var storedIld = req.Ild != null || changesRepository || changesLoop || changesAgent ? WorkItemMapper.ReadIld(w) : null;
        // The stored address names the repository the item leaves, and an ILD from before addresses does not send the new one.
        var clearsAddress = changesRepository && storedIld?.RepositoryAddress != null;
        var clearsLoop = changesLoop && storedIld?.LoopName != null;
        var clearsAgent = changesAgent && storedIld?.AgentName != null;
        if (clearsAddress) storedIld!.RepositoryAddress = null;
        if (clearsLoop) storedIld!.LoopName = null;
        if (clearsAgent) storedIld!.AgentName = null;
        if (req.Ild != null && WorkItemMapper.ValidateIldReplacement(storedIld, req.Ild) is { } replaceError)
            throw new InvalidIldBlockException(replaceError);
        if (req.Expected != null && !Holds(w, req.Expected))
            throw new WorkItemFieldsConflictException(id);
        if (w.ClaimInstanceId != null && WorkItemMapper.NormalizeBranchRef(req.BranchNameOverride) is { } newBranch && newBranch != w.BranchNameOverride)
        {
            var address = req.Ild != null ? req.Ild.RepositoryAddress : clearsAddress ? null : WorkItemMapper.ReadRepositoryAddress(w.IldJson);
            if (await _claims.BranchInUseAsync(w, newBranch, address, ct) is { } inUse) throw new BranchInUseException(inUse);
        }

        if (req.Title != null) w.Title = req.Title;
        if (req.Description != null) w.Description = req.Description;
        if (req.Tags != null) WorkItemMapper.WriteTags(w, req.Tags);
        if (req.Priority != null) w.Priority = req.Priority.Value;
        // Mode and target travel as a unit: setting the mode also sets the
        // target (null clears it). None is a real, settable value — clearing an
        // override back to "no override" must persist, so this cannot key off a
        // truthy mode.
        if (req.AiProviderOverride != null)
        {
            w.AiProviderOverride = req.AiProviderOverride.Value;
            w.AiProviderOverrideId = req.AiProviderOverrideId;
        }
        // Null leaves the custom branch name alone; a blank string clears it.
        // Editing it is how a human resolves a branch conflict, and it only ever
        // affects the item's next run — no run's branch is retroactively renamed.
        if (req.BranchNameOverride != null)
            w.BranchNameOverride = WorkItemMapper.NormalizeBranchRef(req.BranchNameOverride);
        // Same convention for the base ref, and the same reason it is not
        // retroactive: a run pins the base it started from, so an edit only
        // redirects the item's next run.
        if (req.BaseBranchOverride != null)
            w.BaseBranchOverride = WorkItemMapper.NormalizeBranchRef(req.BaseBranchOverride);
        if (req.LinkedIssueUrl != null)
            w.LinkedIssueUrl = WorkItemMapper.NormalizeIssueUrl(req.LinkedIssueUrl);
        if (req.Ild != null)
            WorkItemMapper.WriteIld(w, req.Ild);
        else if (clearsAddress || clearsLoop || clearsAgent)
            WorkItemMapper.WriteIld(w, storedIld);
        // Not retroactive either: a run pins the repository it was created on.
        if (req.RepositoryId != null) w.RepositoryId = req.RepositoryId;
        if (req.AddDependencies != null || req.RemoveDependencies != null)
        {
            var dependencies = WorkItemMapper.ReadDependencies(w).Where(d => req.RemoveDependencies?.Contains(d) != true).ToList();
            dependencies.AddRange((req.AddDependencies ?? []).Where(d => !dependencies.Contains(d)).Distinct());
            WorkItemMapper.WriteDependencies(w, dependencies);
        }
        if (req.Reason != null) _db.SetHistoryReason(w, req.Reason);
        w.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (await WithDetailsAsync(new[] { w }, ct))[0];
    }

    /// <summary>Whether the item still has what an update expects it to: strings as a read shows them (blank is none), the dependencies as a set.</summary>
    private static bool Holds(WorkItem w, ExpectedWorkItemDto expected)
    {
        static bool Same(string? a, string? b) => string.IsNullOrEmpty(a) ? string.IsNullOrEmpty(b) : a == b;
        return Same(w.Title, expected.Title) && Same(w.Description, expected.Description)
            && WorkItemMapper.ReadTags(w).SequenceEqual(expected.Tags ?? [])
            && Same(w.BranchNameOverride, expected.BranchNameOverride) && Same(w.BaseBranchOverride, expected.BaseBranchOverride)
            && Same(w.LinkedIssueUrl, expected.LinkedIssueUrl)
            && (expected.Dependencies == null || WorkItemMapper.ReadDependencies(w).ToHashSet().SetEquals(expected.Dependencies));
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        await using (var transaction = await _db.Database.BeginTransactionAsync(ct))
        {
            if (await _claims.LockAsync(id, ct) is not { } w) return false;
            await _claims.EnsureWritableAsync(w.ClaimInstanceId, ct);
            _db.WorkItems.Remove(w);
            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        // Scrub the deleted id from every other item's dependency list. A
        // dangling reference would otherwise wedge a dependent forever: a
        // Running claim requires every dependency row to exist and be Done, so a
        // pointer to a now-missing item is permanently unsatisfiable and never
        // gets cleaned up. The server does this for items other ILDs hold too.
        var reason = $"dependency {id} deleted";
        var dependents = (await _db.WorkItems.AsNoTracking().OrderBy(x => x.InternalId).ToListAsync(ct))
            .Where(x => WorkItemMapper.ReadDependencies(x).Contains(id))
            .ToList();
        foreach (var dependent in dependents)
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            if (await _claims.LockAsync(dependent.Id, ct) is not { } d) continue;
            WorkItemMapper.WriteDependencies(d, WorkItemMapper.ReadDependencies(d).Where(depId => depId != id).ToList());
            d.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
            _db.SetHistoryReason(d, reason);
            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        // Dropping the dependency may have satisfied a WorkQueue dependent's
        // last outstanding requirement; promote any that are now ready.
        if (dependents.Count > 0)
        {
            var ids = dependents.Select(d => d.Id).ToList();
            await PromoteWorkQueueItemsAsync(await QueuedAsync(w => ids.Contains(w.Id), ct), reason, ct);
        }
        return true;
    }

    public async Task<TransitionResponse> TransitionAsync(string id, TransitionRequest req, CancellationToken ct = default)
    {
        TransitionResponse moved;
        await using (var transaction = await _db.Database.BeginTransactionAsync(ct))
        {
            // Running, or a run's number, may end with the caller holding an item it did not hold.
            if (req.TargetStatus == WorkItemStatus.Running || req.ClaimNumber != null) await _claims.TakeTurnAsync(ct);
            if (await _claims.LockAsync(id, ct) is not { } w)
                return new TransitionResponse { Success = false, ActualStatus = WorkItemStatus.Backlog, Reason = "Not found" };
            moved = await ApplyTransitionAsync(w, req, ct);
            if (!moved.Success) return moved;
            await transaction.CommitAsync(ct);
        }
        if (req.TargetStatus == WorkItemStatus.Done)
            await PromoteReadyDependentsAsync(id, ct);
        return moved;
    }

    public async Task<TransitionResponse?> ResumeClaimAsync(string id, ResumeClaimRequest req, CancellationToken ct = default)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        await _claims.TakeTurnAsync(ct);
        if (await _claims.LockAsync(id, ct) is not { } w) return null;
        if (_db.CallerInstanceId == null) return Refused(w, WorkItemClaims.TooOld);
        if (await _claims.OtherHolderAsync(w.ClaimInstanceId, ct) is { } other) return RefusedAsClaimed(w, other);

        if (await _claims.IsOfAnotherServerAsync(req.ServerId, ct)) return Refused(w, WorkItemClaims.AnotherServer);
        if (!_claims.MayResume(w, req.Number)) return Refused(w, MovedSinceClaimed);

        var wasHeld = _claims.IsHeldByCaller(w);
        var branch = WorkItemClaims.BranchOfRun(w, req.Branch);
        if (!wasHeld && await BranchInUseAsync(w, branch, ct) is { } inUse) return RefusedForBranch(w, inUse);

        // The dependencies are not looked at: the run had started already.
        _claims.TakeBack(w, branch);
        await WriteStatusAsync(w, req.Status, req.Actions, req.Reason, claimChanged: !wasHeld, ct);
        await transaction.CommitAsync(ct);
        return Moved(w);
    }

    private Task<string?> BranchInUseAsync(WorkItem w, string? branch, CancellationToken ct)
        => _claims.BranchInUseAsync(w, branch, WorkItemMapper.ReadRepositoryAddress(w.IldJson), ct);

    private const string DependenciesNotSatisfied = "Dependencies not satisfied";

    private const string MovedSinceClaimed = "The work item was moved since this ILD claimed it";

    private static TransitionResponse Refused(WorkItem w, string reason) => new() { Success = false, ActualStatus = w.Status, Reason = reason };

    private static TransitionResponse RefusedForBranch(WorkItem w, string reason)
        => new() { Success = false, ActualStatus = w.Status, Reason = reason, Refusal = TransitionResponse.BranchInUse };

    private static TransitionResponse RefusedAsClaimed(WorkItem w, string claimedBy)
        => new() { Success = false, ActualStatus = w.Status, Reason = WorkItemClaimedException.MessageFor(claimedBy), ClaimedBy = claimedBy };

    private TransitionResponse Moved(WorkItem w)
        => new() { Success = true, ActualStatus = w.Status, ClaimNumber = _claims.IsHeldByCaller(w) ? w.ClaimNumber : null };

    /// <summary>
    /// Moves the item, whose row the caller has locked, or refuses to and changes nothing. A move to Done leaves the
    /// promotion of its dependents to the caller, for after the commit: two dependencies finishing at once would each
    /// miss the other while neither is committed.
    /// </summary>
    private async Task<TransitionResponse> ApplyTransitionAsync(WorkItem w, TransitionRequest req, CancellationToken ct)
    {
        if (await _claims.OtherHolderAsync(w.ClaimInstanceId, ct) is { } other) return RefusedAsClaimed(w, other);
        if (await _claims.IsTooOldAsync(ct)) return Refused(w, WorkItemClaims.TooOld);
        if (await _claims.IsOfAnotherServerAsync(req.ServerId, ct)) return Refused(w, WorkItemClaims.AnotherServer);
        if (req.ClaimNumber is { } number && !_claims.MayMoveAsRun(w, number)) return Refused(w, MovedSinceClaimed);

        var wasHeld = _claims.IsHeldByCaller(w);
        var takesBack = req.ClaimNumber != null && !wasHeld;
        // Running is the only validated target: it needs the dependencies done, and from an unclaimed item it is a claim.
        // A run that takes its item back had started already.
        if (req.TargetStatus == WorkItemStatus.Running && !takesBack && await WhyNotToRunningAsync(w, ct) is { } refused) return refused;
        var branch = WorkItemClaims.BranchOfRun(w, req.Branch);
        if (takesBack && WorkItemClaims.KeepsClaim(req.TargetStatus, req.Release) && await BranchInUseAsync(w, branch, ct) is { } inUse)
            return RefusedForBranch(w, inUse);

        if (req.ClaimNumber != null) _claims.TakeBack(w, branch);
        _claims.ApplyMove(w, req.TargetStatus, req.Release);
        await WriteStatusAsync(w, req.TargetStatus, req.Actions, req.Reason, claimChanged: takesBack || wasHeld != _claims.IsHeldByCaller(w), ct);
        return Moved(w);
    }

    private async Task<TransitionResponse?> WhyNotToRunningAsync(WorkItem w, CancellationToken ct)
    {
        if (w.Status == WorkItemStatus.Running) return Refused(w, "Already claimed");
        if (_db.CallerInstanceId != null && !_claims.IsHeldByCaller(w))
        {
            if (w.Status != WorkItemStatus.Ready) return Refused(w, "Only a Ready item can be claimed");
            if (await _claims.AreClaimsHeldBackAsync(ct)) return Refused(w, WorkItemClaims.ClaimsHeldBack);
            if (await _claims.BranchInUseAsync(w, ct) is { } inUse) return RefusedForBranch(w, inUse);
        }
        // A dependency reopened since the run started is no reason to keep the holder from its own item.
        return _claims.IsHeldByCaller(w) || await DependenciesDoneAsync(w, ct) ? null : Refused(w, DependenciesNotSatisfied);
    }

    private async Task<bool> DependenciesDoneAsync(WorkItem w, CancellationToken ct)
    {
        var depIds = WorkItemMapper.ReadDependencies(w);
        return depIds.Count == 0
            || await _db.WorkItems.CountAsync(x => depIds.Contains(x.Id) && x.Status == WorkItemStatus.Done, ct) == depIds.Count;
    }

    private async Task WriteStatusAsync(
        WorkItem w, WorkItemStatus target, string? actions, string? reason, bool claimChanged, CancellationToken ct)
    {
        var sameStatus = w.Status == target;
        if (target == WorkItemStatus.Done && !sameStatus) w.Priority = await PriorityAboveEveryItemAsync(ct);
        w.Status = target;
        w.UpdatedAt = _clock.GetUtcNow().UtcDateTime;

        if (target != WorkItemStatus.HumanFeedback)
        {
            w.HumanFeedbackActions = null;
            w.StatusReason = null;
        }
        else
        {
            if (actions != null) w.HumanFeedbackActions = actions;
            var given = WorkItemHistoryFields.NormalizeReason(reason);
            if (given != null || !sameStatus) w.StatusReason = given;
        }

        // History tracks no claims, so one that begins or ends in place leaves a row with the status it stays in.
        if (sameStatus && claimChanged)
            _db.AddHistorySave(w.Id, WorkItemHistoryKind.Changed, [(WorkItemHistoryFields.Status, WorkItemHistoryFields.Encode(target))], reason);
        _db.SetHistoryReason(w, reason);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Promote every <see cref="WorkItemStatus.WorkQueue"/> item whose
    /// dependencies are now all <see cref="WorkItemStatus.Done"/> to
    /// <see cref="WorkItemStatus.Ready"/>. Called after a work item reaches Done
    /// so its dependents auto-flow into the run queue. Backlog dependents are
    /// deliberately left untouched: they still require human approval to enter
    /// the work queue.
    /// </summary>
    private async Task PromoteReadyDependentsAsync(string completedId, CancellationToken ct)
    {
        var dependents = (await QueuedAsync(null, ct)).Where(w => WorkItemMapper.ReadDependencies(w).Contains(completedId)).ToList();
        await PromoteWorkQueueItemsAsync(dependents, $"dependency {completedId} done", ct);
    }

    /// <inheritdoc />
    public async Task<int> ReconcileWorkQueueAsync(CancellationToken ct = default)
        => await PromoteWorkQueueItemsAsync(await QueuedAsync(null, ct), "dependencies done", ct);

    private Task<List<WorkItem>> QueuedAsync(Expression<Func<WorkItem, bool>>? which, CancellationToken ct)
    {
        var queued = _db.WorkItems.AsNoTracking().Where(w => w.Status == WorkItemStatus.WorkQueue);
        if (which != null) queued = queued.Where(which);
        return queued.OrderBy(w => w.InternalId).ToListAsync(ct);
    }

    /// <summary>
    /// Promote each supplied <see cref="WorkItemStatus.WorkQueue"/> candidate
    /// whose dependencies are all <see cref="WorkItemStatus.Done"/> (an item
    /// with no dependencies is trivially satisfied) to
    /// <see cref="WorkItemStatus.Ready"/>. Returns the number promoted: one that
    /// left the queue or got other dependencies since it was read is not.
    /// Backlog dependents are never passed in by callers: they still require
    /// human approval to enter the work queue. <paramref name="reason"/> goes on
    /// each promotion's history.
    /// </summary>
    private async Task<int> PromoteWorkQueueItemsAsync(IReadOnlyList<WorkItem> candidates, string reason, CancellationToken ct)
    {
        if (candidates.Count == 0) return 0;

        var depIds = candidates
            .SelectMany(WorkItemMapper.ReadDependencies)
            .Distinct()
            .ToList();
        var statusById = await _db.WorkItems
            .Where(w => depIds.Contains(w.Id))
            .Select(w => new { w.Id, w.Status })
            .ToDictionaryAsync(x => x.Id, x => x.Status, ct);

        var promoted = 0;
        foreach (var w in candidates)
        {
            var allDone = WorkItemMapper.ReadDependencies(w)
                .All(id => statusById.TryGetValue(id, out var s) && s == WorkItemStatus.Done);
            if (!allDone) continue;
            var now = _clock.GetUtcNow().UtcDateTime;
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            var rows = await _db.WorkItems
                .Where(x => x.InternalId == w.InternalId && x.Status == WorkItemStatus.WorkQueue && x.DependenciesJson == w.DependenciesJson)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, WorkItemStatus.Ready)
                    .SetProperty(x => x.UpdatedAt, now)
                    .SetProperty(x => x.LastHeartbeatAt, (DateTime?)null), ct);
            if (rows == 0) continue;
            _db.AddHistorySave(w.Id, WorkItemHistoryKind.Changed,
                [(WorkItemHistoryFields.Status, WorkItemHistoryFields.Encode(WorkItemStatus.Ready))], reason);
            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            promoted++;
        }
        return promoted;
    }

    public async Task<ReorderWorkItemResponse> ReorderAsync(string id, ReorderWorkItemRequest req, CancellationToken ct = default)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        await _claims.TakeTurnAsync(ct);
        if (await _claims.LockAsync(id, ct) is not { } w) return new ReorderWorkItemResponse { Outcome = ReorderWorkItemOutcome.NotFound };
        if (await _claims.OtherHolderAsync(w.ClaimInstanceId, ct) is { } other)
            return new ReorderWorkItemResponse
            {
                Outcome = ReorderWorkItemOutcome.TransitionRefused,
                Reason = WorkItemClaimedException.MessageFor(other),
                ClaimedBy = other,
            };
        if (await _claims.IsOfAnotherServerAsync(req.ServerId, ct))
            return new ReorderWorkItemResponse { Outcome = ReorderWorkItemOutcome.TransitionRefused, Reason = WorkItemClaims.AnotherServer };
        if (req.ClaimNumber is { } number && !_claims.MayMoveAsRun(w, number))
            return new ReorderWorkItemResponse { Outcome = ReorderWorkItemOutcome.TransitionRefused, Reason = MovedSinceClaimed };

        var above = req.AboveId is null ? null : await BoardKeyOfAsync(req.AboveId, ct);
        var below = req.BelowId is null ? null : await BoardKeyOfAsync(req.BelowId, ct);
        if ((req.AboveId is null && req.BelowId is null)
            || req.AboveId == id || req.BelowId == id
            || (req.AboveId is not null && above is null)
            || (req.BelowId is not null && below is null))
            return new ReorderWorkItemResponse { Outcome = ReorderWorkItemOutcome.InvalidNeighbour };

        if (req.TargetStatus is { } target && target != w.Status)
        {
            var entersDone = target == WorkItemStatus.Done;
            var moved = await ApplyTransitionAsync(w, new TransitionRequest
            {
                TargetStatus = target,
                Actions = req.Actions,
                Reason = req.Reason,
                Release = req.Release,
                ClaimNumber = req.ClaimNumber,
                ServerId = req.ServerId,
                Branch = req.Branch,
            }, ct);
            if (!moved.Success)
                return new ReorderWorkItemResponse { Outcome = ReorderWorkItemOutcome.TransitionRefused, Reason = moved.Reason };
            if (entersDone)
            {
                await transaction.CommitAsync(ct);
                await PromoteReadyDependentsAsync(id, ct);
                return new ReorderWorkItemResponse
                {
                    Outcome = ReorderWorkItemOutcome.Moved,
                    Item = (await WithDetailsAsync(new[] { w }, ct))[0],
                    Renumbered = false,
                };
            }
        }

        var others = _db.WorkItems.Where(x => x.InternalId != w.InternalId);
        BoardKey? prev, next;
        if (above is not null)
        {
            prev = above;
            next = await InBoardOrder(others.Where(x => x.Priority > above.Priority
                    || (x.Priority == above.Priority && x.InternalId > above.InternalId)))
                .Select(x => new BoardKey(x.InternalId, x.Priority))
                .FirstOrDefaultAsync(ct);
        }
        else
        {
            next = below!;
            prev = await InReverseBoardOrder(others.Where(x => x.Priority < next.Priority
                    || (x.Priority == next.Priority && x.InternalId < next.InternalId)))
                .Select(x => new BoardKey(x.InternalId, x.Priority))
                .FirstOrDefaultAsync(ct);
        }
        var priority = (prev, next) switch
        {
            (not null, not null) => prev.Priority + (next.Priority - prev.Priority) / 2,
            (not null, null) => prev.Priority + 1,
            _ => next!.Priority - 1,
        };
        var fits = (prev is null || prev.Priority < priority) && (next is null || priority < next.Priority);

        if (fits) w.Priority = priority;
        w.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await _db.SaveChangesAsync(ct);
        if (!fits)
        {
            await RenumberAsync(w.InternalId, (above ?? below)!.InternalId, above is not null ? 1 : -1, ct);
            await _db.Entry(w).ReloadAsync(ct);
        }
        await transaction.CommitAsync(ct);

        return new ReorderWorkItemResponse
        {
            Outcome = ReorderWorkItemOutcome.Moved,
            Item = (await WithDetailsAsync(new[] { w }, ct))[0],
            Renumbered = !fits,
        };
    }

    /// <summary>An item's place in <see cref="InBoardOrder"/>.</summary>
    private sealed record BoardKey(int InternalId, double Priority);

    private Task<BoardKey?> BoardKeyOfAsync(string id, CancellationToken ct)
        => _db.WorkItems.Where(x => x.Id == id)
            .Select(x => new BoardKey(x.InternalId, x.Priority))
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// Every item but the moved one gets twice its rank in <see cref="InBoardOrder"/>,
    /// and the moved one the odd number directly after (<paramref name="side"/> 1)
    /// or before (-1) its neighbour's: the same order with room between every
    /// two items, written in one statement.
    /// </summary>
    private Task RenumberAsync(int moved, int neighbour, int side, CancellationToken ct)
        => _db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH others AS (
                SELECT "InternalId", 2 * (ROW_NUMBER() OVER (ORDER BY "Priority", "InternalId") - 1) AS "Value"
                FROM "WorkItems"
                WHERE "InternalId" <> {moved}),
            placed AS (
                SELECT "InternalId", "Value" FROM others
                UNION ALL
                SELECT {moved}, "Value" + {side} FROM others WHERE "InternalId" = {neighbour})
            UPDATE "WorkItems" SET "Priority" = placed."Value"
            FROM placed
            WHERE "WorkItems"."InternalId" = placed."InternalId"
            """, ct);

    public async Task<bool> AddDependencyAsync(string id, string dependencyId, CancellationToken ct = default)
    {
        if (id == dependencyId) return false;
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        if (await _claims.LockAsync(id, ct) is not { } w) return false;
        await _claims.EnsureWritableAsync(w.ClaimInstanceId, ct);
        var depExists = await _db.WorkItems.AnyAsync(x => x.Id == dependencyId, ct);
        if (!depExists) return false;

        var deps = WorkItemMapper.ReadDependencies(w).ToList();
        if (deps.Contains(dependencyId)) return true;
        deps.Add(dependencyId);
        WorkItemMapper.WriteDependencies(w, deps);
        w.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<bool> RemoveDependencyAsync(string id, string dependencyId, CancellationToken ct = default)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        if (await _claims.LockAsync(id, ct) is not { } w) return false;
        await _claims.EnsureWritableAsync(w.ClaimInstanceId, ct);
        var deps = WorkItemMapper.ReadDependencies(w).ToList();
        if (!deps.Remove(dependencyId)) return false;
        WorkItemMapper.WriteDependencies(w, deps);
        w.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<string>?> GetDependenciesAsync(string id, CancellationToken ct = default)
    {
        var w = await _db.WorkItems.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return w == null ? null : WorkItemMapper.ReadDependencies(w);
    }

    /// <summary>
    /// How many times a losing writer re-reads and re-applies its report before
    /// giving up. Contention is between a handful of reporters at most, so a
    /// couple of retries covers it; a caller that still loses reports the same
    /// PR again on its next pass.
    /// </summary>
    private const int RecordPullRequestAttempts = 3;

    public async Task<RecordPullRequestOutcome> RecordPullRequestAsync(string id, RecordPullRequestRequest req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.Url)) return RecordPullRequestOutcome.InvalidRequest;

        // Recording a PR is a read-modify-write of the whole list, so it is done
        // as a compare-and-swap against the column it read: two reporters
        // arriving together (a PR node opening one while ILD's PR heartbeat marks another
        // merged, or two ILD instances reconciling the same item) would
        // otherwise silently drop one of the two updates — and losing a PR link
        // is the entire failure this record exists to prevent. The loser re-runs
        // its own decision against the winner's list, which is why a retry is
        // always safe here: every field is add-only.
        for (var attempt = 0; attempt < RecordPullRequestAttempts; attempt++)
        {
            var w = await _db.WorkItems.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (w == null) return RecordPullRequestOutcome.NotFound;

            var seen = w.PullRequestsJson;
            var now = _clock.GetUtcNow().UtcDateTime;
            var prs = WorkItemMapper.ReadPullRequests(w);
            var existing = prs.FindIndex(p => string.Equals(p.Url, req.Url, StringComparison.Ordinal));
            string? historyEvent;

            if (existing >= 0)
            {
                var was = prs[existing];
                // Merge is one-way and the created time is the earliest
                // sighting: re-reporting a PR can add to what the item knows,
                // never subtract.
                var updated = was with
                {
                    LoopRunId = req.LoopRunId ?? was.LoopRunId,
                    Merged = was.Merged || req.Merged,
                    CreatedAt = req.CreatedAt is { } at && at < was.CreatedAt ? at : was.CreatedAt,
                };
                // Already known, exactly as reported — the common case on the
                // read path, and no reason to touch the row.
                if (updated == was) return RecordPullRequestOutcome.Recorded;
                prs[existing] = updated;
                historyEvent = updated.Merged && !was.Merged ? WorkItemHistoryFields.PullRequestMerged : null;
            }
            else
            {
                prs.Add(new WorkItemPullRequest(req.Url, req.LoopRunId, req.Merged, req.CreatedAt ?? now));
                historyEvent = req.Merged ? WorkItemHistoryFields.PullRequestMerged : WorkItemHistoryFields.PullRequestLinked;
            }

            var json = WorkItemMapper.SerializePullRequests(prs);
            // Status is deliberately untouched — linking a PR is a record of
            // what the item produced, not a lifecycle transition. UpdatedAt
            // moves so clients ordering by it still see the change.
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            var rows = await _db.WorkItems
                .Where(x => x.Id == id && x.PullRequestsJson == seen)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.PullRequestsJson, json)
                    .SetProperty(x => x.UpdatedAt, now), ct);
            if (rows == 0) continue;

            if (historyEvent is not null)
            {
                _db.AddHistorySave(id, WorkItemHistoryKind.Changed, [(historyEvent, req.Url)], reason: null);
                await _db.SaveChangesAsync(ct);
            }
            await transaction.CommitAsync(ct);

            // The write went straight to the column, so a copy this scope was
            // already tracking still holds the old list — refresh it, or a
            // later read in the same request would answer from it.
            var tracked = _db.ChangeTracker.Entries<WorkItem>().FirstOrDefault(e => e.Entity.Id == id);
            if (tracked is not null) await tracked.ReloadAsync(ct);
            return RecordPullRequestOutcome.Recorded;
        }

        return RecordPullRequestOutcome.Conflict;
    }

    public async Task<PollResponse> PollAsync(IReadOnlyList<string> activeIds, CancellationToken ct = default)
    {
        var active = new List<WorkItem>();
        if (activeIds.Count > 0)
        {
            if (await _claims.IsTooOldAsync(ct)) throw new IldTooOldException();
            await _claims.BeatPolledAsync(activeIds, ct);
            active = await _db.WorkItems.AsNoTracking().Where(w => activeIds.Contains(w.Id)).ToListAsync(ct);
        }
        var ready = await InBoardOrder(_db.WorkItems.AsNoTracking().Where(w => w.Status == WorkItemStatus.Ready))
            .ToListAsync(ct);
        var claimOf = await _claims.DescriberAsync([.. active, .. ready], _timeout, ct);

        return new PollResponse
        {
            ActiveItems = active.Select(w => WorkItemMapper.ToDto(w, claimOf(w))).ToList(),
            ReadyItems = ready.Select(w => WorkItemMapper.ToDto(w, claimOf(w))).ToList(),
        };
    }

    public Task<int> ReclaimStaleAsync(TimeSpan timeout, CancellationToken ct = default) => _claims.EndSilentClaimsAsync(timeout, ct);

    public async Task<HeartbeatResponse> HeartbeatAsync(HeartbeatRequest req, CancellationToken ct = default)
    {
        if (_db.CallerInstanceId == null) throw new IldTooOldException();
        return await _claims.HeartbeatAsync(req.Held, ct);
    }

    public async Task<IReadOnlyList<InstanceDto>> GetInstancesAsync(CancellationToken ct = default)
        => (await _db.Instances.AsNoTracking().OrderByDescending(i => i.LastSeenAt).ToListAsync(ct))
            .Select(i => new InstanceDto(i.Name, i.Url, i.LastSeenAt, i.Id == _db.CallerInstanceId)).ToList();

    /// <summary>
    /// How old a history row must be to be answered as a change. Rows get their ids before they are committed, so a
    /// younger row may still have a lower id missing in front of it, which a caller told to go on from it never sees.
    /// </summary>
    private static readonly TimeSpan ChangesSettleAfter = TimeSpan.FromSeconds(3);

    public async Task<WorkItemChangesDto> GetChangesAsync(long? after, CancellationToken ct = default)
    {
        var settled = _clock.GetUtcNow().UtcDateTime - ChangesSettleAfter;
        var latest = await _db.WorkItemHistoryEntries.Where(e => e.Timestamp <= settled)
            .OrderByDescending(e => e.Id).Select(e => e.Id).FirstOrDefaultAsync(ct);
        if (after == null || after >= latest) return new WorkItemChangesDto(latest, []);
        var caller = _db.CallerInstanceId;
        var ids = await _db.WorkItemHistoryEntries
            .Where(e => e.Id > after && e.Id <= latest && (caller == null || e.InstanceId != caller))
            .Select(e => e.WorkItemId).Distinct().ToListAsync(ct);
        return new WorkItemChangesDto(latest, ids);
    }

    public async Task<IReadOnlyList<WorkItemHistoryEntryDto>?> GetHistoryAsync(string id, CancellationToken ct = default)
    {
        // Ordered by Id, the order the rows were written in: a timestamp is taken
        // before its write lands, so two writers can stamp out of order.
        var rows = await _db.WorkItemHistoryEntries.AsNoTracking()
            .Where(e => e.WorkItemId == id)
            .OrderBy(e => e.Id)
            .ToListAsync(ct);
        if (rows.Count == 0 && !await _db.WorkItems.AnyAsync(w => w.Id == id, ct)) return null;

        var latest = new Dictionary<string, string?>(StringComparer.Ordinal);
        var history = new List<WorkItemHistoryEntryDto>(rows.Count);
        foreach (var row in rows)
        {
            string? old = null;
            if (!WorkItemHistoryFields.IsEvent(row.Field))
            {
                latest.TryGetValue(row.Field, out old);
                latest[row.Field] = row.Value;
            }
            history.Add(new WorkItemHistoryEntryDto
            {
                SaveId = row.SaveId,
                Timestamp = row.Timestamp,
                Kind = row.Kind,
                Username = row.Username,
                ActorKind = row.ActorKind,
                ActorDetail = row.ActorDetail,
                ActorWorkItemId = row.ActorWorkItemId,
                Field = row.Field,
                OldValue = old,
                NewValue = row.Value,
                Reason = row.Reason,
            });
        }
        history.Reverse();
        return history;
    }
}

/// <summary>An ILD without an identity asked for what only one with an identity may still do.</summary>
public sealed class IldTooOldException() : Exception(WorkItemClaims.TooOld);

/// <summary>An update expected the item's editable fields to be what they were and one was not, so nothing was written.</summary>
public sealed class WorkItemFieldsConflictException(string workItemId)
    : Exception($"Work item {workItemId} no longer has the values the update expected.");

/// <summary>An update expected the item's Ild block to be one thing and it was another, so nothing was written.</summary>
public sealed class IldBlockConflictException(string workItemId)
    : Exception($"Work item {workItemId} no longer has the ILD block the update expected.");

/// <summary>An update would have replaced the item's Ild block with one that loses what it holds, so nothing was written.</summary>
public sealed class InvalidIldBlockException(string message) : Exception(message);
