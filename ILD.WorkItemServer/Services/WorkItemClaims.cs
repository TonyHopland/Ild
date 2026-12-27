using ILD.WorkItemServer.Domain;
using ILD.WorkItemServer.Dtos;
using Microsoft.EntityFrameworkCore;

namespace ILD.WorkItemServer.Services;

/// <summary>
/// Which ILD holds an item, and what that lets it and everyone else do. An item is held by one ILD at a time, from its
/// claim until the holder lets go or stops answering.
///
/// <para>Every write to an item is decided after its row is locked, on the values read under that lock
/// (<see cref="LockAsync"/>), or is one conditional UPDATE. PostgreSQL's READ COMMITTED would otherwise let a write land
/// on an item another ILD claimed after it was read.</para>
/// </summary>
internal sealed class WorkItemClaims(WorkItemServerDbContext db, TimeProvider clock)
{
    public const string TooOld = "This ILD is too old for this WorkItem Server. Update it.";

    private const string UnknownInstance = "another ILD";

    /// <summary>Longer than this between two sweeps means the server was away, and nobody could heartbeat meanwhile.</summary>
    private static readonly TimeSpan LongestSweepGap = TimeSpan.FromMinutes(2);

    /// <summary>Long enough for the heartbeat of every ILD that runs, which comes every minute.</summary>
    public static readonly TimeSpan ReportTime = TimeSpan.FromMinutes(2);

    public const string AnotherServer = "The run's work item is on another WorkItem Server";

    public const string ClaimsHeldBack = "The WorkItem Server was just away, and gives no item out until every ILD has had time to report its own";

    private Guid? Caller => db.CallerInstanceId;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>
    /// The item as it is now, its row locked until the transaction ends; null when it does not exist. Needs an open
    /// transaction.
    /// </summary>
    public async Task<WorkItem?> LockAsync(string id, CancellationToken ct)
    {
        if (await WorkItemRows.ResolveKeyAsync(db, id, ct) is not { } key || await WorkItemRows.LockAsync(db, key, ct) == 0) return null;
        if (db.ChangeTracker.Entries<WorkItem>().FirstOrDefault(e => e.Entity.InternalId == key) is not { } tracked)
            return await db.WorkItems.FirstAsync(w => w.InternalId == key, ct);
        // A query answers with the copy the context already tracks, which is from before the lock.
        await tracked.ReloadAsync(ct);
        return tracked.Entity;
    }

    /// <summary>
    /// Makes the writers that look at more than their own item take turns until the transaction ends: claims, so two of them
    /// cannot both find a branch free, and reorders, which may renumber every item and would deadlock with each other. Taken
    /// before any item's lock, because a renumbering waits for all of them. For the same reason no other writer locks more
    /// than one item in a transaction.
    /// </summary>
    public Task TakeTurnAsync(CancellationToken ct)
        => db.SweepState.ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSweepAt, x => x.LastSweepAt), ct);

    public bool IsHeldByCaller(WorkItem w) => w.ClaimInstanceId != null && w.ClaimInstanceId == Caller;

    /// <summary>
    /// Whether the caller may take the unclaimed item back where its claim left it, given that it knows the item's number:
    /// for a run it lost the item under, or to try an ended run again on an item that still waits for a person. One its
    /// user queued again or put away stays there.
    /// </summary>
    private bool CanResume(WorkItem w)
        => IsLastOfCaller(w) && (WaitsForItsRun(w)
            || w.Status is WorkItemStatus.Running or WorkItemStatus.HumanFeedback or WorkItemStatus.WaitingForIld);

    private bool IsLastOfCaller(WorkItem w)
        => w.ClaimInstanceId == null && Caller != null && (w.LastInstanceId == Caller || IsFromBeforeClaims(w));

    /// <summary>
    /// Whether a run may still be behind the unclaimed item. A claim the holder ended itself is over for the run too. Of an
    /// item from before claims only its status tells.
    /// </summary>
    private static bool WaitsForItsRun(WorkItem w)
        => w.LapsedAt != null
            || (IsFromBeforeClaims(w) && !IsPutAway(w));

    private static bool IsPutAway(WorkItem w) => w.Status is WorkItemStatus.Backlog or WorkItemStatus.WorkQueue or WorkItemStatus.Done;

    /// <summary>Not claimed or moved by any ILD with an identity, so the run behind it, if any, is of an ILD that had none then.</summary>
    private static bool IsFromBeforeClaims(WorkItem w) => w is { ClaimInstanceId: null, ClaimNumber: 0, LastInstanceId: null };

    /// <summary>The name of the other ILD that holds the item, or null when the caller may write to it.</summary>
    public async Task<string?> OtherHolderAsync(Guid? holder, CancellationToken ct)
        => holder == null || holder == Caller ? null : await NameOfAsync(holder.Value, ct);

    /// <summary>Throws <see cref="WorkItemClaimedException"/> when another ILD holds the item.</summary>
    public async Task EnsureWritableAsync(Guid? holder, CancellationToken ct)
    {
        if (await OtherHolderAsync(holder, ct) is { } name) throw new WorkItemClaimedException(name);
    }

    private async Task<string> NameOfAsync(Guid instanceId, CancellationToken ct)
        => await db.Instances.Where(i => i.Id == instanceId).Select(i => i.Name).FirstOrDefaultAsync(ct) ?? UnknownInstance;

    /// <summary>An ILD without an identity works as before until one that has an identity was seen, because neither could tell its claims from the other's.</summary>
    public async Task<bool> IsTooOldAsync(CancellationToken ct) => Caller == null && await db.Instances.AnyAsync(ct);

    /// <summary>Why the item's branch is not free for a claim, or null.</summary>
    public Task<string?> BranchInUseAsync(WorkItem w, CancellationToken ct)
        => BranchInUseAsync(w, w.BranchNameOverride, WorkItemMapper.ReadRepositoryAddress(w.IldJson), ct);

    /// <summary>Why the branch of the repository at <paramref name="address"/> is not free for this item, or null. The caller has taken its turn.</summary>
    public async Task<string?> BranchInUseAsync(WorkItem w, string? branch, string? address, CancellationToken ct)
    {
        if (branch == null || address == null) return null;
        var others = await db.WorkItems.AsNoTracking()
            .Where(x => x.InternalId != w.InternalId && x.ClaimInstanceId != null && x.ClaimedBranch == branch)
            .Select(x => new { x.Id, x.IldJson }).ToListAsync(ct);
        return others.FirstOrDefault(x => WorkItemMapper.ReadRepositoryAddress(x.IldJson) == address) is { } other
            ? $"The branch {branch} is in use by #{other.Id}"
            : null;
    }

    /// <summary>Whether a run of the holder is still behind the item after the move, so that it stays claimed.</summary>
    public static bool KeepsClaim(WorkItemStatus target, bool release)
        => target is WorkItemStatus.Running or WorkItemStatus.WaitingForIld || (target == WorkItemStatus.HumanFeedback && !release);

    /// <summary>What the locked item's move to <paramref name="target"/> does to its claim. Called before the status is set.</summary>
    public void ApplyMove(WorkItem w, WorkItemStatus target, bool release)
    {
        if (IsHeldByCaller(w))
        {
            if (KeepsClaim(target, release))
                w.LastHeartbeatAt = Now;
            else
                End(w, lapsedAt: null);
            return;
        }

        // An ILD without an identity leaves the number alone: its own runs go by 0 once it is upgraded.
        if (Caller != null && (target != w.Status || target == WorkItemStatus.Running)) w.ClaimNumber++;
        if (target == WorkItemStatus.Running)
        {
            Hold(w);
        }
        else if (target != w.Status)
        {
            w.LastInstanceId = null;
            w.LapsedAt = null;
        }
        if (target is WorkItemStatus.Done or WorkItemStatus.Ready) w.LastHeartbeatAt = null;
    }

    /// <summary>Makes the caller the holder of the locked item, whose number <see cref="MayResume"/> or <see cref="MayMoveAsRun"/> allowed.</summary>
    /// <param name="branch">The branch the run works on, as <see cref="BranchOfRun"/> answers it.</param>
    public void TakeBack(WorkItem w, string? branch) => Hold(w, branch);

    /// <summary>The custom branch of the run behind a request: null for a generated one, and the item's when the request does not say.</summary>
    public static string? BranchOfRun(WorkItem w, string? given)
        => given == null ? w.BranchNameOverride : WorkItemMapper.NormalizeBranchRef(given);

    private void Hold(WorkItem w) => Hold(w, w.BranchNameOverride);

    private void Hold(WorkItem w, string? branch)
    {
        if (!IsHeldByCaller(w)) w.ClaimedBranch = Caller == null ? null : branch;
        w.ClaimInstanceId = Caller;
        w.LastInstanceId = null;
        w.LapsedAt = null;
        w.LastHeartbeatAt = Now;
    }

    private static void End(WorkItem w, DateTime? lapsedAt)
    {
        w.LastInstanceId = w.ClaimInstanceId;
        w.ClaimInstanceId = null;
        w.ClaimedBranch = null;
        w.LapsedAt = lapsedAt;
        w.LastHeartbeatAt = null;
    }

    /// <summary>
    /// Whether the caller may have the item under this number. One it holds already counts, as the answer that gave it
    /// back may have been lost.
    /// </summary>
    public bool MayResume(WorkItem w, long number)
        => w.ClaimNumber == number && (IsHeldByCaller(w) || CanResume(w));

    /// <summary>Whether a live run of the caller with this claim may move the item.</summary>
    public bool MayMoveAsRun(WorkItem w, long number)
        => w.ClaimNumber == number && (IsHeldByCaller(w) || (IsLastOfCaller(w) && WaitsForItsRun(w)));

    /// <summary>What tells this server from another, made when it is first asked for.</summary>
    public async Task<Guid> ServerIdAsync(CancellationToken ct)
    {
        if (await db.SweepState.Select(s => s.ServerId).SingleOrDefaultAsync(ct) is { } known) return known;
        var made = Guid.NewGuid();
        await db.SweepState.Where(s => s.ServerId == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.ServerId, made), ct);
        return await db.SweepState.Select(s => s.ServerId!.Value).SingleAsync(ct);
    }

    /// <summary>Whether a request is about an item of another server: its number says nothing about the item here.</summary>
    public async Task<bool> IsOfAnotherServerAsync(Guid? serverId, CancellationToken ct)
        => serverId != null && serverId != await ServerIdAsync(ct);

    /// <summary>A gap no sweep has seen yet counts: after a restore of the database it is there before the next one.</summary>
    public async Task<bool> AreClaimsHeldBackAsync(CancellationToken ct)
    {
        var state = await db.SweepState.Select(s => new { s.LastSweepAt, s.NoNewClaimsBefore }).SingleOrDefaultAsync(ct);
        return state != null && (state.NoNewClaimsBefore > Now || (state.LastSweepAt is { } last && IsGap(Now, last)));
    }

    private static bool IsGap(DateTime now, DateTime lastSweep) => (now - lastSweep).Duration() > LongestSweepGap;

    public async Task<HeartbeatResponse> HeartbeatAsync(IReadOnlyList<HeldItemDto> held, CancellationToken ct)
    {
        var now = Now;
        var serverId = await ServerIdAsync(ct);
        bool IsElsewhere(HeldItemDto claim) => claim.ServerId != null && claim.ServerId != serverId;
        foreach (var claim in held.Where(c => !IsElsewhere(c)))
        {
            var beaten = await db.WorkItems
                .Where(w => w.Id == claim.Id && w.ClaimInstanceId == Caller && w.ClaimNumber == claim.Number)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.LastHeartbeatAt, now), ct);
            if (beaten == 0 && claim.Number == 0)
                await db.WorkItems
                    .Where(w => w.Id == claim.Id && w.ClaimInstanceId == null && w.ClaimNumber == 0 && w.LastInstanceId == null
                        && (w.Status == WorkItemStatus.Running || w.Status == WorkItemStatus.HumanFeedback || w.Status == WorkItemStatus.WaitingForIld))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(w => w.ClaimInstanceId, Caller)
                        .SetProperty(w => w.ClaimedBranch, w => w.BranchNameOverride)
                        .SetProperty(w => w.LastHeartbeatAt, now), ct);
        }

        var ids = held.Select(h => h.Id).ToList();
        var items = await db.WorkItems.AsNoTracking().Where(w => ids.Contains(w.Id)).ToDictionaryAsync(w => w.Id, ct);
        var answers = new List<HeartbeatItemDto>(held.Count);
        foreach (var claim in held)
        {
            if (IsElsewhere(claim))
            {
                answers.Add(new HeartbeatItemDto(claim.Id, HeartbeatItemDto.Elsewhere, null, null, false));
                continue;
            }
            var w = items.GetValueOrDefault(claim.Id);
            var other = await OtherHolderAsync(w?.ClaimInstanceId, ct);
            var state = StateOf(w, claim, other != null);
            var branch = WorkItemMapper.NormalizeBranchRef(claim.Branch);
            var branchInUse = state == HeartbeatItemDto.Held && claim.IsBranchGiven && branch != w!.ClaimedBranch
                && !await ChangeBranchAsync(w, branch, ct);
            answers.Add(new HeartbeatItemDto(claim.Id, state, w?.Status, other, branchInUse));
        }
        return new HeartbeatResponse(answers, serverId);
    }

    /// <summary>Whether the branch is now that of the caller's claim; false when another claimed item has it, and the old one stays.</summary>
    private async Task<bool> ChangeBranchAsync(WorkItem w, string? branch, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await TakeTurnAsync(ct);
        if (await BranchInUseAsync(w, branch, WorkItemMapper.ReadRepositoryAddress(w.IldJson), ct) != null) return false;
        await db.WorkItems.Where(x => x.InternalId == w.InternalId && x.ClaimInstanceId == Caller && x.ClaimNumber == w.ClaimNumber)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ClaimedBranch, branch), ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private string StateOf(WorkItem? w, HeldItemDto claim, bool heldByOther)
    {
        if (w == null) return HeartbeatItemDto.Gone;
        if (heldByOther) return HeartbeatItemDto.Lost;
        if (!MayMoveAsRun(w, claim.Number)) return HeartbeatItemDto.Moved;
        return IsHeldByCaller(w) ? HeartbeatItemDto.Held : HeartbeatItemDto.Lapsed;
    }

    /// <summary>The heartbeat of a poll: the caller's own items, or for an ILD without an identity the unclaimed ones.</summary>
    public async Task BeatPolledAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        var now = Now;
        foreach (var id in ids)
            await db.WorkItems.Where(w => w.Id == id && w.ClaimInstanceId == Caller)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.LastHeartbeatAt, now), ct);
    }

    /// <summary>
    /// Ends every claim whose holder was silent for <paramref name="silence"/>, and returns how many. After a gap in the
    /// sweeps every claim gets fresh time instead: the holders had no server to answer to.
    /// </summary>
    public async Task<int> EndSilentClaimsAsync(TimeSpan silence, CancellationToken ct)
    {
        var now = Now;
        var last = await db.SweepState.Select(s => s.LastSweepAt).SingleOrDefaultAsync(ct);
        var wasAway = last == null || IsGap(now, last.Value);
        if (wasAway)
        {
            var timed = db.WorkItems.Where(w => w.ClaimInstanceId != null || (w.LastHeartbeatAt != null
                && (w.Status == WorkItemStatus.Running || w.Status == WorkItemStatus.WaitingForIld)));
            foreach (var key in await timed.Select(w => w.InternalId).ToListAsync(ct))
                await timed.Where(w => w.InternalId == key).ExecuteUpdateAsync(s => s.SetProperty(w => w.LastHeartbeatAt, now), ct);
        }
        await db.SweepState.ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSweepAt, now), ct);
        // A server that has never swept had no ILD either.
        if (wasAway && last != null)
        {
            var until = now + ReportTime;
            await db.SweepState.ExecuteUpdateAsync(s => s.SetProperty(x => x.NoNewClaimsBefore, until), ct);
        }
        if (wasAway) return 0;

        var cutoff = now - silence;
        var silent = await db.WorkItems.AsNoTracking()
            .Where(w => w.ClaimInstanceId != null
                ? w.LastHeartbeatAt == null || w.LastHeartbeatAt < cutoff
                : (w.Status == WorkItemStatus.Running || w.Status == WorkItemStatus.WaitingForIld) && w.LastHeartbeatAt < cutoff)
            .OrderBy(w => w.InternalId)
            .ToListAsync(ct);
        var ended = 0;
        foreach (var w in silent)
            if (await EndSilentClaimAsync(w, now, ct)) ended++;
        return ended;
    }

    /// <summary>False when the item changed since it was judged; the next sweep judges it again.</summary>
    private async Task<bool> EndSilentClaimAsync(WorkItem w, DateTime now, CancellationToken ct)
    {
        var holder = w.ClaimInstanceId;
        var (status, statusReason) = (w.Status, w.StatusReason);
        var historyReason = $"no heartbeat since {w.LastHeartbeatAt:u}";
        if (holder != null) historyReason = $"{await NameOfAsync(holder.Value, ct)} stopped answering";
        if (status != WorkItemStatus.HumanFeedback)
        {
            var pullRequest = WorkItemMapper.ReadPullRequests(w).FirstOrDefault()?.Url;
            status = pullRequest == null ? WorkItemStatus.Ready : WorkItemStatus.HumanFeedback;
            statusReason = pullRequest == null ? null
                : WorkItemHistoryFields.NormalizeReason($"{historyReason}. This item has a pull request: {pullRequest}");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var rows = await db.WorkItems
            .Where(x => x.InternalId == w.InternalId && x.ClaimInstanceId == holder && x.ClaimNumber == w.ClaimNumber
                && x.Status == w.Status && x.LastHeartbeatAt == w.LastHeartbeatAt && x.PullRequestsJson == w.PullRequestsJson)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.ClaimInstanceId, (Guid?)null)
                .SetProperty(x => x.ClaimedBranch, (string?)null)
                .SetProperty(x => x.LastInstanceId, holder)
                .SetProperty(x => x.LapsedAt, holder == null ? null : now)
                .SetProperty(x => x.LastHeartbeatAt, (DateTime?)null)
                .SetProperty(x => x.Status, status)
                .SetProperty(x => x.StatusReason, statusReason)
                .SetProperty(x => x.UpdatedAt, now), ct);
        if (rows == 0) return false;
        db.AddHistorySave(w.Id, WorkItemHistoryKind.Changed,
            [(WorkItemHistoryFields.Status, WorkItemHistoryFields.Encode(status))], historyReason);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    /// <summary>How the caller sees the claims of these items, which time out after <paramref name="timeout"/>, with one query for the names of all of them.</summary>
    public async Task<Func<WorkItem, WorkItemClaimDto>> DescriberAsync(IReadOnlyList<WorkItem> items, TimeSpan timeout, CancellationToken ct)
    {
        var ids = items.Select(w => w.ClaimInstanceId ?? (w.LapsedAt == null ? null : w.LastInstanceId)).OfType<Guid>().Distinct().ToList();
        var instances = ids.Count == 0
            ? new Dictionary<Guid, IldInstance>()
            : await db.Instances.AsNoTracking().Where(i => ids.Contains(i.Id)).ToDictionaryAsync(i => i.Id, ct);
        return w => Describe(w, timeout, (w.ClaimInstanceId ?? w.LastInstanceId) is { } id ? instances.GetValueOrDefault(id) : null);
    }

    private WorkItemClaimDto Describe(WorkItem w, TimeSpan timeout, IldInstance? instance)
    {
        var name = instance?.Name ?? UnknownInstance;
        return new WorkItemClaimDto(
            w.ClaimNumber,
            w.ClaimInstanceId == null ? null
                : new ClaimHolderDto(name, instance?.Url, IsHeldByCaller(w), instance?.LastSeenAt, w.LastHeartbeatAt + timeout),
            w.LapsedAt is { } at ? new LapsedClaimDto(name, instance?.Url, w.LastInstanceId == Caller, at) : null,
            CanResume(w));
    }
}

/// <summary>Another claimed item of the repository works on the branch the item was to get, so nothing was written.</summary>
public sealed class BranchInUseException(string message) : Exception(message);

/// <summary>Another ILD holds the item, so nothing was written.</summary>
public sealed class WorkItemClaimedException(string claimedBy) : Exception(MessageFor(claimedBy))
{
    public string ClaimedBy { get; } = claimedBy;

    public static string MessageFor(string claimedBy) => $"Claimed by {claimedBy}";
}
