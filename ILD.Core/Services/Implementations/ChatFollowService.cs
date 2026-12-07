using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Core.Services.Implementations;

/// <inheritdoc />
public sealed class ChatFollowService : IChatFollowService
{
    private readonly AppDbContext _db;
    private readonly IWorkItemManager _workItems;
    private readonly IChatControlPolicy _policy;
    private readonly IChatNotifier _notifier;
    private readonly ILogger<ChatFollowService> _log;

    public ChatFollowService(
        AppDbContext db, IWorkItemManager workItems, IChatControlPolicy policy, IChatNotifier notifier,
        ILogger<ChatFollowService>? log = null)
    {
        _db = db;
        _workItems = workItems;
        _policy = policy;
        _notifier = notifier;
        _log = log ?? NullLogger<ChatFollowService>.Instance;
    }

    public async Task<IReadOnlyList<ChatControlledItemView>> ListAsync(Guid chatSessionId, CancellationToken ct = default)
    {
        var ids = await _db.ChatFollowedWorkItems.AsNoTracking()
            .Where(f => f.ChatSessionId == chatSessionId)
            .OrderBy(f => f.FollowedAt).ThenBy(f => f.WorkItemId)
            .Select(f => f.WorkItemId)
            .ToListAsync(ct);
        return await ChatItemViews.ForAsync(_workItems, ids, _log);
    }

    public async Task<ChatFollowResult> FollowAsync(Guid chatSessionId, string workItemId, CancellationToken ct = default)
    {
        workItemId = workItemId?.Trim() ?? string.Empty;
        var owner = await _db.ChatSessions.AsNoTracking()
            .Where(c => c.Id == chatSessionId).Select(c => c.UserId).FirstOrDefaultAsync(ct);
        if (owner is null)
            return new(ChatFollowOutcome.ChatNotFound, "This chat no longer exists.");
        if (workItemId.Length is 0 or > ChatControlledWorkItem.MaxWorkItemIdLength || await _workItems.GetWorkItemAsync(workItemId) is not { } item)
            return new(ChatFollowOutcome.ItemNotFound, $"Work item not found: {workItemId}");
        if (item.Status == RemoteWorkItemStatus.Done)
            return new(ChatFollowOutcome.ItemDone, "The work item is done: nothing more will happen to it.");
        if (!await MayControlAsync(chatSessionId, item))
            return new(ChatFollowOutcome.NotCovered, "This chat's control level does not cover that work item, so it cannot follow it.");

        if (await _db.ChatFollowedWorkItems.AnyAsync(f => f.ChatSessionId == chatSessionId && f.WorkItemId == workItemId, ct))
            return new(ChatFollowOutcome.Followed);

        _db.ChatFollowedWorkItems.Add(new ChatFollowedWorkItem
        {
            Id = Guid.NewGuid(),
            ChatSessionId = chatSessionId,
            WorkItemId = workItemId,
            FollowedAt = DateTime.UtcNow,
        });
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // A second request made the same follow first: the chat follows the item either way.
            _db.ChangeTracker.Clear();
            if (await _db.ChatFollowedWorkItems.AsNoTracking().AnyAsync(f => f.ChatSessionId == chatSessionId && f.WorkItemId == workItemId, CancellationToken.None))
                return new(ChatFollowOutcome.Followed);
            throw;
        }
        await _notifier.SettingsChangedAsync(owner, chatSessionId);
        return new(ChatFollowOutcome.Followed);
    }

    public async Task<bool> UnfollowAsync(Guid chatSessionId, string workItemId, CancellationToken ct = default)
    {
        workItemId = workItemId?.Trim() ?? string.Empty;
        var removed = await _db.ChatFollowedWorkItems
            .Where(f => f.ChatSessionId == chatSessionId && f.WorkItemId == workItemId)
            .ExecuteDeleteAsync(ct) > 0;
        if (!removed) return false;
        await DropPendingAsync(chatSessionId, [workItemId], ct);
        await NotifyAsync(chatSessionId);
        return true;
    }

    public async Task<int> DropUncoveredAsync(Guid chatSessionId, CancellationToken ct = default)
    {
        var followed = await _db.ChatFollowedWorkItems.AsNoTracking()
            .Where(f => f.ChatSessionId == chatSessionId).Select(f => f.WorkItemId).ToListAsync(ct);
        var uncovered = new List<string>();
        foreach (var id in followed)
        {
            try
            {
                if (await _workItems.GetWorkItemAsync(id) is not { } item || !await MayControlAsync(chatSessionId, item))
                    uncovered.Add(id);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
            {
                // The item cannot be read, so whether the level covers it is unknown: the follow is kept.
                _log.LogWarning(ex, "Could not check whether chat {ChatSessionId} may still follow work item {WorkItemId}", chatSessionId, id);
            }
        }
        if (uncovered.Count == 0) return 0;

        await _db.ChatFollowedWorkItems
            .Where(f => f.ChatSessionId == chatSessionId && uncovered.Contains(f.WorkItemId))
            .ExecuteDeleteAsync(ct);
        await DropPendingAsync(chatSessionId, uncovered, ct);
        await NotifyAsync(chatSessionId);
        return uncovered.Count;
    }

    public async Task RecordAsync(WorkItemChange change, CancellationToken ct = default)
    {
        if (!WakesAChat(change)) return;
        var followers = await _db.ChatFollowedWorkItems.AsNoTracking()
            .Where(f => f.WorkItemId == change.WorkItemId).Select(f => f.ChatSessionId).ToListAsync(ct);
        if (followers.Count == 0) return;

        // Reading the item can fail; the wake-up is then queued anyway, so a failed read loses nothing. The chat's level is
        // read again at every call it makes.
        WorkItemView? item = null;
        var itemKnown = true;
        try { item = await _workItems.GetWorkItemAsync(change.WorkItemId); }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            itemKnown = false;
            _log.LogWarning(ex, "Could not read work item {WorkItemId} to check who may follow it; queueing its wake-up anyway", change.WorkItemId);
        }
        var payload = JsonSerializer.Serialize(change);
        var now = DateTime.UtcNow;
        var ended = new List<Guid>();
        foreach (var chat in followers)
        {
            if (itemKnown && (item is null || !await MayControlAsync(chat, item)))
            {
                // The level no longer covers the item (or the item is gone): the follow ends instead of waking the chat.
                await _db.ChatFollowedWorkItems.Where(f => f.ChatSessionId == chat && f.WorkItemId == change.WorkItemId).ExecuteDeleteAsync(ct);
                await DropPendingAsync(chat, [change.WorkItemId], ct);
                ended.Add(chat);
                continue;
            }
            _db.ChatWakeUps.Add(new ChatWakeUp
            {
                Id = Guid.NewGuid(),
                ChatSessionId = chat,
                WorkItemId = change.WorkItemId,
                RunId = change.RunId,
                Kind = change.Kind.ToString(),
                Payload = payload,
                CreatedAt = now,
            });
        }
        await _db.SaveChangesAsync(ct);

        // The item is done: the final wake-up is queued above, and the follow ends with it.
        if (change.Kind == WorkItemChangeKind.Completed || change is { Kind: WorkItemChangeKind.StatusChanged, Status: RemoteWorkItemStatus.Done })
        {
            await _db.ChatFollowedWorkItems.Where(f => f.WorkItemId == change.WorkItemId).ExecuteDeleteAsync(ct);
            ended.AddRange(followers);
        }
        foreach (var chat in ended.Distinct())
            await NotifyAsync(chat);
    }

    /// <summary>
    /// The changes a chat is told about. A move to Running or HumanFeedback is already told by the run's own park or
    /// by the chat's own answer, and a move to Done ends the follow whichever way it was made.
    /// </summary>
    private static bool WakesAChat(WorkItemChange change) => change switch
    {
        { Kind: WorkItemChangeKind.StatusChanged, Status: RemoteWorkItemStatus.Running or RemoteWorkItemStatus.HumanFeedback } => false,
        _ => true,
    };

    private Task<bool> MayControlAsync(Guid chatSessionId, WorkItemView item)
        => _policy.MayControlAsync(new AgentCaller(IsAgent: true, IsExternalAgent: false, SessionSource: "chat", SessionId: chatSessionId, GrantScope: null, UserName: null), item);

    private Task DropPendingAsync(Guid chatSessionId, IReadOnlyCollection<string> workItemIds, CancellationToken ct)
        => _db.ChatWakeUps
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
