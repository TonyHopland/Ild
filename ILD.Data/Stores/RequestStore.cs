using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace ILD.Data.Stores;

public sealed class RequestStore : IRequestStore
{
    /// <summary>Enough for a few requests from one requester arriving at once; each round lets one through.</summary>
    private const int MaxCreateAttempts = 3;


    private readonly AppDbContext _db;

    public RequestStore(AppDbContext db) => _db = db;

    public async Task<RequestCreation> CreateAsync(Request request, CancellationToken ct)
    {
        request.State = RequestStates.Pending;
        request.Reason = Request.Fit(request.Reason?.Trim(), Request.MaxReasonLength);
        IWorkItemRecord record = request;
        var server = record.IsAboutAnItem ? await _db.ServerOfRunAsync(record.MadeForRun, ct) : null;
        request.ServerId = server;
        for (var attempt = 1; ; attempt++)
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            var now = DateTime.UtcNow;
            request.Id = Guid.NewGuid();
            request.CreatedAt = now;

            var ofServer = _db.Requests.OfServer(server);
            var earlier = await ofServer.AsNoTracking()
                .Where(r => r.RequesterKind == request.RequesterKind && r.RequesterId == request.RequesterId
                    && r.TargetKey == request.TargetKey && r.State == RequestStates.Pending)
                .ToListAsync(ct);
            var earlierIds = earlier.Select(r => r.Id).ToList();
            // The ask to open a pull request is what a parked run waits on, so it is always made.
            if (request.WorkItemId is { } workItemId && request.Kind != RequestKinds.OpenPr)
            {
                var pending = await ofServer
                    .CountAsync(r => r.WorkItemId == workItemId && r.State == RequestStates.Pending && !earlierIds.Contains(r.Id), ct);
                if (pending >= Request.MaxWorkItemRequests)
                    return new RequestCreation(null, []);
            }
            // A create has no work item to count against, so its requester's pending creates are counted instead.
            else if (request.WorkItemId is null && request.Kind == RequestKinds.CreateWorkItem)
            {
                var pending = await ofServer
                    .CountAsync(r => r.Kind == RequestKinds.CreateWorkItem && r.WorkItemId == null && r.State == RequestStates.Pending
                        && r.RequesterKind == request.RequesterKind && r.RequesterId == request.RequesterId && !earlierIds.Contains(r.Id), ct);
                if (pending >= Request.MaxWorkItemRequests)
                    return new RequestCreation(null, []);
            }

            await _db.Requests
                .Where(r => earlierIds.Contains(r.Id) && r.State == RequestStates.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.State, RequestStates.Stale)
                    .SetProperty(r => r.Reason, Request.SupersededReason)
                    .SetProperty(r => r.DecidedAt, now), ct);

            _db.Requests.Add(request);
            try
            {
                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                foreach (var r in earlier)
                {
                    r.State = RequestStates.Stale;
                    r.Reason = Request.SupersededReason;
                    r.DecidedAt = now;
                }
                return new RequestCreation(request, earlier);
            }
            catch (DbUpdateException ex) when (attempt < MaxCreateAttempts && DbErrors.IsUniqueViolation(ex))
            {
                // A request from the same requester racing this one past the supersede step trips the pending index; the next attempt supersedes it.
                _db.Entry(request).State = EntityState.Detached;
            }
        }
    }

    public Task<Request?> GetAsync(Guid id, CancellationToken ct)
        => _db.Requests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);

    public async Task<bool> IsOfAnotherServerAsync(Request request, CancellationToken ct)
        => request.IsOfAnotherServer(await _db.WorkItemServerIdAsync(ct));

    public async Task<IReadOnlyList<Guid>> ImportAsync(IReadOnlyList<Request> requests, CancellationToken ct)
    {
        var stored = new List<Guid>();
        foreach (var request in requests)
        {
            if (await _db.Requests.AnyAsync(r => r.Id == request.Id, ct))
            {
                stored.Add(request.Id);
                continue;
            }
            if (!await RequesterExistsAsync(request, ct))
                continue;

            _db.Requests.Add(request);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
            {
                request.State = RequestStates.Stale;
                request.Reason = Request.SupersededReason;
                request.DecidedAt ??= DateTime.UtcNow;
                await _db.SaveChangesAsync(ct);
            }
            stored.Add(request.Id);
        }
        return stored;
    }

    private Task<bool> RequesterExistsAsync(Request request, CancellationToken ct) => request.RequesterKind switch
    {
        RequesterKinds.Run => _db.LoopRuns.AnyAsync(r => r.Id == request.RequesterId, ct),
        RequesterKinds.Chat => _db.ChatSessions.AnyAsync(c => c.Id == request.RequesterId, ct),
        _ => _db.ExternalAgentGrants.AnyAsync(g => g.Id == request.RequesterId, ct),
    };

    public async Task<IReadOnlyList<Request>> ListAsync(RequestQuery query, CancellationToken ct)
    {
        var requests = _db.Requests.AsNoTracking();
        if (!query.OfEveryServer) requests = await requests.OfThisServerAsync(_db, ct);
        if (query.WorkItemId is { } workItemId) requests = requests.Where(r => r.WorkItemId == workItemId);
        if (query.RequesterKind is { } requesterKind) requests = requests.Where(r => r.RequesterKind == requesterKind);
        if (query.RequesterId is { } requesterId) requests = requests.Where(r => r.RequesterId == requesterId);
        if (query.RequesterIds is { } requesterIds) requests = requests.Where(r => requesterIds.Contains(r.RequesterId));
        if (query.State is { } state) requests = requests.Where(r => r.State == state);
        if (query.Kind is { } kind) requests = requests.Where(r => r.Kind == kind);
        return await requests.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).ToListAsync(ct);
    }

    public async Task<IReadOnlyDictionary<string, int>> PendingCountsAsync(
        IReadOnlyCollection<string> workItemIds, CancellationToken ct)
        => workItemIds.Count == 0
            ? new Dictionary<string, int>()
            : await (await _db.Requests.AsNoTracking().OfThisServerAsync(_db, ct))
                .Where(r => r.State == RequestStates.Pending && r.WorkItemId != null && workItemIds.Contains(r.WorkItemId))
                .GroupBy(r => r.WorkItemId!)
                .Select(g => new { Id = g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Id, g => g.Count, ct);

    public Task<int> ClaimApprovalAsync(Guid id, string decidedBy, string? approvedPayload, CancellationToken ct, string decidedByKind = DeciderKinds.Human)
        => _db.Requests
            .Where(r => r.Id == id && r.State == RequestStates.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.State, RequestStates.Approved)
                .SetProperty(r => r.ApprovedPayload, approvedPayload)
                .SetProperty(r => r.DecidedByKind, decidedByKind)
                .SetProperty(r => r.DecidedBy, decidedBy)
                .SetProperty(r => r.DecidedAt, DateTime.UtcNow), ct);

    public Task<int> RecordOutcomeAsync(Guid id, string? outcome, CancellationToken ct)
        => _db.Requests
            .Where(r => r.Id == id && r.State == RequestStates.Approved)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Outcome, Request.Fit(outcome, Request.MaxOutcomeLength)), ct);

    public Task<int> RevertToStaleAsync(Guid id, string? failureMessage, CancellationToken ct)
        => _db.Requests
            .Where(r => r.Id == id && r.State == RequestStates.Approved)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.State, RequestStates.Stale)
                .SetProperty(r => r.ApprovedPayload, (string?)null)
                .SetProperty(r => r.DecidedByKind, (string?)null)
                .SetProperty(r => r.DecidedBy, (string?)null)
                .SetProperty(r => r.FailureMessage, Request.Fit(failureMessage, Request.MaxFailureLength))
                .SetProperty(r => r.DecidedAt, DateTime.UtcNow), ct);

    public Task<int> MarkWriteUnansweredAsync(Guid id, DateTime at, CancellationToken ct)
        => _db.Requests
            .Where(r => r.Id == id && r.State == RequestStates.Approved)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.WriteUnansweredAt, at), ct);

    public Task<int> MarkWriteUnansweredAsync(Guid id, DateTime at, string payload, CancellationToken ct)
        => _db.Requests
            .Where(r => r.Id == id && r.State == RequestStates.Approved)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.WriteUnansweredAt, at).SetProperty(r => r.Payload, payload), ct);

    public Task<int> RevertToPendingAsync(Guid id, string? reason, CancellationToken ct)
        => ReopenAsync(id, RequestStates.Approved, reason, ct);

    public Task<int> ReopenRejectedAsync(Guid id, string? reason, CancellationToken ct)
        => ReopenAsync(id, RequestStates.Rejected, reason, ct);

    private async Task<int> ReopenAsync(Guid id, string from, string? reason, CancellationToken ct)
    {
        var fitted = Request.Fit(reason, Request.MaxReasonLength);
        var current = await _db.Requests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.State == from, ct);
        if (current is null) return 0;

        var askedAgain = await _db.Requests.OfServer(current.ServerId).AnyAsync(r => r.Id != id && r.State == RequestStates.Pending
            && r.RequesterKind == current.RequesterKind && r.RequesterId == current.RequesterId && r.TargetKey == current.TargetKey, ct);
        if (!askedAgain)
        {
            try
            {
                return await _db.Requests
                    .Where(r => r.Id == id && r.State == from)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(r => r.State, RequestStates.Pending)
                        .SetProperty(r => r.ApprovedPayload, (string?)null)
                        .SetProperty(r => r.DecidedByKind, (string?)null)
                        .SetProperty(r => r.DecidedBy, (string?)null)
                        .SetProperty(r => r.DecidedAt, (DateTime?)null)
                        .SetProperty(r => r.Reason, fitted), ct);
            }
            catch (Exception ex) when (DbErrors.IsUniqueViolation(ex))
            {
                // The requester asked again between the check and the write.
            }
        }

        return await _db.Requests
            .Where(r => r.Id == id && r.State == from)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.State, RequestStates.Stale)
                .SetProperty(r => r.ApprovedPayload, (string?)null)
                .SetProperty(r => r.Reason, Request.SupersededReason)
                .SetProperty(r => r.DecidedByKind, (string?)null)
                .SetProperty(r => r.DecidedBy, (string?)null), ct);
    }

    public Task<int> RejectAsync(Guid id, string? reason, string decidedBy, CancellationToken ct, string decidedByKind = DeciderKinds.Human)
    {
        var trimmed = reason is null ? null : AppDbContext.WithoutNul(reason).Trim();
        var kept = trimmed is "" ? null : Request.Fit(trimmed, Request.MaxReasonLength);
        return _db.Requests
            .Where(r => r.Id == id && r.State == RequestStates.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.State, RequestStates.Rejected)
                .SetProperty(r => r.Reason, kept)
                .SetProperty(r => r.DecidedByKind, decidedByKind)
                .SetProperty(r => r.DecidedBy, decidedBy)
                .SetProperty(r => r.DecidedAt, DateTime.UtcNow), ct);
    }

    public Task<int> WithdrawAsync(Guid id, string requesterKind, Guid requesterId, CancellationToken ct)
        => _db.Requests
            .Where(r => r.Id == id && r.RequesterKind == requesterKind && r.RequesterId == requesterId && r.State == RequestStates.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.State, RequestStates.Withdrawn)
                .SetProperty(r => r.DecidedAt, DateTime.UtcNow), ct);

    public async Task<IReadOnlyList<Request>> StalePendingAsync(
        string kind, string? workItemId, Func<Request, bool> movedOn, string reason, CancellationToken ct)
    {
        var pending = await (await _db.Requests.AsNoTracking().OfThisServerAsync(_db, ct))
            .Where(r => r.Kind == kind && r.State == RequestStates.Pending && (workItemId == null || r.WorkItemId == workItemId))
            .ToListAsync(ct);
        var ids = pending.Where(movedOn).Select(r => r.Id).ToList();
        if (ids.Count == 0) return [];

        var fittedReason = Request.Fit(reason, Request.MaxReasonLength);
        var now = DateTime.UtcNow;
        // One row at a time, so a request decided between the read and the write is not reported as made stale.
        var changed = new HashSet<Guid>();
        foreach (var id in ids)
            if (await _db.Requests
                    .Where(r => r.Id == id && r.State == RequestStates.Pending)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(r => r.State, RequestStates.Stale)
                        .SetProperty(r => r.Reason, fittedReason)
                        .SetProperty(r => r.DecidedAt, now), ct) > 0)
                changed.Add(id);
        var staled = pending.Where(r => changed.Contains(r.Id)).ToList();
        foreach (var r in staled)
        {
            r.State = RequestStates.Stale;
            r.Reason = fittedReason;
            r.DecidedAt = now;
        }
        return staled;
    }
}
