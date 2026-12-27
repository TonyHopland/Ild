using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Core.Services.Implementations;

/// <inheritdoc />
public sealed class ChatFollowService : IChatFollowService
{
    private readonly AppDbContext _db;
    private readonly IWorkItemManager _workItems;
    private readonly IActorPolicy _policy;
    private readonly IChatNotifier _notifier;
    private readonly ILogger<ChatFollowService> _log;

    public ChatFollowService(
        AppDbContext db, IWorkItemManager workItems, IActorPolicy policy, IChatNotifier notifier,
        ILogger<ChatFollowService>? log = null)
    {
        _db = db;
        _workItems = workItems;
        _policy = policy;
        _notifier = notifier;
        _log = log ?? NullLogger<ChatFollowService>.Instance;
    }

    public async Task<IReadOnlyList<ChatItemView>> ListAsync(Guid chatSessionId, CancellationToken ct = default)
    {
        var ids = await (await _db.ChatFollowedWorkItems.AsNoTracking().OfThisServerAsync(_db, ct))
            .Where(f => f.ChatSessionId == chatSessionId)
            .OrderBy(f => f.FollowedAt).ThenBy(f => f.WorkItemId)
            .Select(f => f.WorkItemId)
            .ToListAsync(ct);
        return await ChatItemViews.ForAsync(_workItems, ids, _log);
    }

    public async Task<ChatFollowResult> FollowAsync(Guid chatSessionId, string workItemId, CancellationToken ct = default)
    {
        workItemId = workItemId.Trim();
        var owner = await _db.ChatSessions.AsNoTracking()
            .Where(c => c.Id == chatSessionId).Select(c => c.UserId).FirstOrDefaultAsync(ct);
        if (owner is null)
            return new(ChatFollowOutcome.ChatNotFound, "This chat no longer exists.");
        if (workItemId.Length is 0 or > ActorSelectedWorkItem.MaxWorkItemIdLength || await _workItems.GetWorkItemAsync(workItemId) is not { } item)
            return new(ChatFollowOutcome.ItemNotFound, $"Work item not found: {workItemId}");
        if (item.Status == RemoteWorkItemStatus.Done)
            return new(ChatFollowOutcome.ItemDone, "The work item is done: nothing more will happen to it.");
        if (!await MayControlAsync(chatSessionId, item))
            return new(ChatFollowOutcome.NotCovered, "This chat's scope does not cover that work item, so it cannot follow it.");

        var follows = await _db.ChatFollowedWorkItems.OfThisServerAsync(_db, ct);
        if (await follows.AnyAsync(f => f.ChatSessionId == chatSessionId && f.WorkItemId == workItemId, ct))
            return new(ChatFollowOutcome.Followed);

        var follow = new ChatFollowedWorkItem
        {
            Id = Guid.NewGuid(),
            ChatSessionId = chatSessionId,
            WorkItemId = workItemId,
            FollowedAt = DateTime.UtcNow,
        };
        _db.ChatFollowedWorkItems.Add(follow);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // A second request made the same follow first: the chat follows the item either way.
            _db.Entry(follow).State = EntityState.Detached;
            if (await follows.AsNoTracking().AnyAsync(f => f.ChatSessionId == chatSessionId && f.WorkItemId == workItemId, CancellationToken.None))
                return new(ChatFollowOutcome.Followed);
            throw;
        }
        // The item may have reached Done, or been deleted, between the read above and the insert; a change published in
        // between found no follow to end, so the follow is ended here.
        var current = await _workItems.GetWorkItemAsync(workItemId);
        if (current is null || current.Status == RemoteWorkItemStatus.Done)
        {
            await follows.Where(f => f.ChatSessionId == chatSessionId && f.WorkItemId == workItemId).ExecuteDeleteAsync(CancellationToken.None);
            return current is null
                ? new(ChatFollowOutcome.ItemNotFound, $"Work item not found: {workItemId}")
                : new(ChatFollowOutcome.ItemDone, "The work item is done: nothing more will happen to it.");
        }
        await _notifier.SettingsChangedAsync(owner, chatSessionId);
        return new(ChatFollowOutcome.Followed);
    }

    public async Task<bool> UnfollowAsync(Guid chatSessionId, string workItemId, CancellationToken ct = default)
    {
        workItemId = workItemId.Trim();
        var removed = await (await _db.ChatFollowedWorkItems.OfThisServerAsync(_db, ct))
            .Where(f => f.ChatSessionId == chatSessionId && f.WorkItemId == workItemId)
            .ExecuteDeleteAsync(ct) > 0;
        if (!removed) return false;
        await DropPendingAsync(chatSessionId, [workItemId], ct);
        await NotifyAsync(chatSessionId);
        return true;
    }

    public async Task<int> DropUncoveredAsync(Guid chatSessionId, CancellationToken ct = default)
    {
        var scope = await _db.ChatSessions.AsNoTracking()
            .Where(c => c.Id == chatSessionId).Select(c => (ActorScope?)c.Permissions.Scope).FirstOrDefaultAsync(ct);
        var follows = await _db.ChatFollowedWorkItems.OfThisServerAsync(_db, ct);
        var followed = await follows.AsNoTracking()
            .Where(f => f.ChatSessionId == chatSessionId).Select(f => f.WorkItemId).ToListAsync(ct);
        // Scope own covers no follow, so nothing is read: a failed read cannot keep a follow the scope no longer allows.
        var coversNothing = scope is null or ActorScope.Own;
        var uncovered = new List<string>();
        foreach (var id in coversNothing ? [] : followed)
        {
            try
            {
                if (await _workItems.GetWorkItemAsync(id) is not { } item || !await MayControlAsync(chatSessionId, item))
                    uncovered.Add(id);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                // The item cannot be read, so whether the scope covers it is unknown: the follow is kept.
                _log.LogWarning(ex, "Could not check whether chat {ChatSessionId} may still follow work item {WorkItemId}", chatSessionId, id);
            }
        }
        if (coversNothing) uncovered.AddRange(followed);
        if (uncovered.Count == 0) return 0;

        await follows
            .Where(f => f.ChatSessionId == chatSessionId && uncovered.Contains(f.WorkItemId))
            .ExecuteDeleteAsync(ct);
        await DropPendingAsync(chatSessionId, uncovered, ct);
        await NotifyAsync(chatSessionId);
        return uncovered.Count;
    }

    public async Task RecordAsync(WorkItemChange change, CancellationToken ct = default)
    {
        if (change.Kind == WorkItemChangeKind.RequestDecided)
        {
            await QueueRequestDecidedAsync(change, ct);
            return;
        }

        // A run of another server than the one in use still says what became of it: that is about its server's item.
        var inUse = await _db.WorkItemServerIdAsync(ct);
        var server = change.RunId is null ? inUse : await _db.ServerOfRunAsync(change.RunId, ct);
        var ofItemListed = _db.ActorSelectedWorkItems.OfServer(server).Where(i => i.WorkItemId == change.WorkItemId);
        var ofItemFollowed = _db.ChatFollowedWorkItems.OfServer(server).Where(f => f.WorkItemId == change.WorkItemId);

        // A deleted item leaves every selected list, a grant's as well as a chat's, so no list names what is gone.
        if (change.Kind == WorkItemChangeKind.Deleted)
            await ofItemListed.ExecuteDeleteAsync(ct);

        // The item is done: the follows end with the final wake-up, whoever made the change.
        var done = change is { Kind: WorkItemChangeKind.StatusChanged, Status: RemoteWorkItemStatus.Done };
        var endsFollows = done || change.Kind is WorkItemChangeKind.Completed or WorkItemChangeKind.Deleted;
        var wakes = WakesAChat(change);
        if (!wakes && !endsFollows) return;
        var followers = await ofItemFollowed.AsNoTracking().Select(f => f.ChatSessionId).ToListAsync(ct);
        if (followers.Count == 0 && !done) return;

        var changed = new List<Guid>();
        var wakeUps = new List<ChatWakeUp>();
        if (wakes && followers.Count > 0)
        {
            // Reading the item can fail; the wake-up is then queued anyway, so a failed read loses nothing. The chat's scope is
            // read again at every call it makes.
            WorkItemView? item = null;
            // A deleted item is not read: every follower is told and the follow ends below.
            var itemKnown = change.Kind != WorkItemChangeKind.Deleted && server == inUse;
            if (itemKnown)
            {
                try
                {
                    item = await _workItems.GetWorkItemAsync(change.WorkItemId);
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
                {
                    itemKnown = false;
                    _log.LogWarning(ex, "Could not read work item {WorkItemId} to check who may follow it; queueing its wake-up anyway", change.WorkItemId);
                }
            }
            var payload = JsonSerializer.Serialize(change);
            var now = DateTime.UtcNow;
            foreach (var chat in followers)
            {
                if (itemKnown && (item is null || !await MayControlAsync(chat, item)))
                {
                    // The scope no longer covers the item (or the item is gone): the follow ends instead of waking the chat.
                    await ofItemFollowed.Where(f => f.ChatSessionId == chat).ExecuteDeleteAsync(ct);
                    await DropPendingAsync(chat, [change.WorkItemId], ct);
                    changed.Add(chat);
                    continue;
                }
                // A chat is not told of what it did itself: that would cost it a turn to hear it.
                if (chat == change.ActorChatSessionId) continue;
                wakeUps.Add(new ChatWakeUp
                {
                    Id = Guid.NewGuid(),
                    ChatSessionId = chat,
                    WorkItemId = change.WorkItemId,
                    RunId = change.RunId,
                    ServerId = server,
                    Kind = change.Kind.ToString(),
                    Payload = payload,
                    CreatedAt = now,
                });
            }
            await SaveWakeUpsAsync(wakeUps, ct);
        }

        if (endsFollows)
        {
            await ofItemFollowed.Where(f => followers.Contains(f.ChatSessionId)).ExecuteDeleteAsync(ct);
            changed.AddRange(followers);
        }
        // Only now: a chat with scope selected may control the item, and so hear of its end, only while the item is listed.
        if (done)
        {
            changed.AddRange(await ofItemListed.Where(i => i.ChatSessionId != null).Select(i => i.ChatSessionId!.Value).ToListAsync(ct));
            await ofItemListed.ExecuteDeleteAsync(ct);
        }
        foreach (var chat in changed.Distinct())
            await NotifyAsync(chat);
    }

    public async Task DropDoneSelectedAsync(CancellationToken ct = default)
    {
        var listed = await (await _db.ActorSelectedWorkItems.AsNoTracking().OfThisServerAsync(_db, ct)).Select(i => i.WorkItemId).Distinct().ToListAsync(ct);
        foreach (var id in listed)
        {
            WorkItemView? item;
            try
            {
                item = await _workItems.GetWorkItemAsync(id);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                _log.LogWarning(ex, "Could not check whether selected work item {WorkItemId} is done", id);
                continue;
            }
            if (item?.Status == RemoteWorkItemStatus.Done)
                await RecordAsync(new WorkItemChange(id, null, WorkItemChangeKind.StatusChanged, Status: RemoteWorkItemStatus.Done), ct);
        }
    }

    /// <summary>The chat that asked is told how its request came out, whether or not it follows the item.</summary>
    private async Task QueueRequestDecidedAsync(WorkItemChange change, CancellationToken ct)
    {
        if (change.RequestChatSessionId is not { } chat || !await _db.ChatSessions.AnyAsync(c => c.Id == chat, ct)) return;
        var server = await _db.Requests.AsNoTracking().Where(r => r.Id == change.RequestId).Select(r => r.ServerId).FirstOrDefaultAsync(ct);
        await SaveWakeUpsAsync(
        [
            new ChatWakeUp
            {
                Id = Guid.NewGuid(),
                ChatSessionId = chat,
                WorkItemId = change.WorkItemId,
                ServerId = server,
                Kind = change.Kind.ToString(),
                Payload = JsonSerializer.Serialize(change),
                CreatedAt = DateTime.UtcNow,
            },
        ], ct);
    }

    /// <summary>
    /// All the wake-ups of one change in a single save, so a failure loses none of them or all of them; tried once more before it
    /// is let through, without the chats deleted in the meantime, whose wake-ups would fail the whole save again.
    /// </summary>
    private async Task SaveWakeUpsAsync(IReadOnlyList<ChatWakeUp> wakeUps, CancellationToken ct)
    {
        if (wakeUps.Count == 0) return;
        _db.ChatWakeUps.AddRange(wakeUps);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "Could not save {Count} wake-up(s) for work item {WorkItemId}; trying once more", wakeUps.Count, wakeUps[0].WorkItemId);
            _db.ChangeTracker.Clear();
            var chats = wakeUps.Select(w => w.ChatSessionId).Distinct().ToList();
            var existing = await _db.ChatSessions.AsNoTracking().Where(c => chats.Contains(c.Id)).Select(c => c.Id).ToListAsync(ct);
            var remaining = wakeUps.Where(w => existing.Contains(w.ChatSessionId)).ToList();
            if (remaining.Count == 0) return;
            _db.ChatWakeUps.AddRange(remaining);
            await _db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// The changes a chat is told about. A move to Running or HumanFeedback is already told by the run's own park or
    /// by the chat's own answer. A move to Done wakes the chat unless the run's completion already ended the follow.
    /// </summary>
    private static bool WakesAChat(WorkItemChange change) => change switch
    {
        { Kind: WorkItemChangeKind.StatusChanged, Status: RemoteWorkItemStatus.Running or RemoteWorkItemStatus.HumanFeedback } => false,
        _ => true,
    };

    private async Task<bool> MayControlAsync(Guid chatSessionId, WorkItemView item)
    {
        var caller = new AgentCaller(IsAgent: true, IsExternalAgent: false, SessionSource: "chat", SessionId: chatSessionId, UserName: null);
        return await _policy.PermissionsOfAsync(caller) is { Scope: not ActorScope.Own } permissions
            && await _policy.InScopeAsync(caller, permissions, item);
    }

    private async Task DropPendingAsync(Guid chatSessionId, IReadOnlyCollection<string> workItemIds, CancellationToken ct)
        => await (await _db.ChatWakeUps.OfThisServerAsync(_db, ct))
            .Where(w => w.ChatSessionId == chatSessionId && w.DeliveredTurnId == null && workItemIds.Contains(w.WorkItemId))
            .ExecuteDeleteAsync(ct);

    private async Task NotifyAsync(Guid chatSessionId)
    {
        var owner = await _db.ChatSessions.AsNoTracking()
            .Where(c => c.Id == chatSessionId).Select(c => c.UserId).FirstOrDefaultAsync(CancellationToken.None);
        if (owner is not null)
            await _notifier.SettingsChangedAsync(owner, chatSessionId);
    }
}
