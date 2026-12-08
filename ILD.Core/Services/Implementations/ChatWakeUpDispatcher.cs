using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Delivers the queued wake-ups (ADR-0043) as chat turns. A chat with wake-ups pending gets one turn, with every pending
/// wake-up in it, oldest first, as soon as it is idle: a turn in flight is never interrupted, and a busy chat is tried again
/// on the next pass, so nothing is dropped because the chat was busy. The queue is the database, so what was pending
/// at a restart is delivered after it.
/// </summary>
public sealed class ChatWakeUpDispatcher : BackgroundService
{
    /// <summary>How often a pass runs without a change to wake it, which is also how soon a busy chat is tried again.</summary>
    public static readonly TimeSpan PassInterval = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan DeliveredRetention = TimeSpan.FromDays(7);

    private readonly IServiceScopeFactory _scopes;
    private readonly IChatTurnRunner _runner;
    private readonly IWorkItemChangeFeed _feed;
    private readonly ILogger<ChatWakeUpDispatcher> _log;

    public ChatWakeUpDispatcher(
        IServiceScopeFactory scopes, IChatTurnRunner runner, IWorkItemChangeFeed feed, ILogger<ChatWakeUpDispatcher> log)
    {
        _scopes = scopes;
        _runner = runner;
        _feed = feed;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Nothing is in flight at a start, so a wake-up stamped by a turn that died before saving its event is pending again.
        try { await RestoreUnsavedAsync(null, null); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogError(ex, "Restoring unsaved wake-ups failed"); }
        while (!stoppingToken.IsCancellationRequested)
        {
            var version = _feed.Version;
            try
            {
                await DeliverPendingAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Delivering chat wake-ups failed; it is tried again");
            }

            try { await _feed.WaitAsync(version, PassInterval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>One pass: every chat with wake-ups pending that is idle gets its turn. Returns how many turns it started.</summary>
    public async Task<int> DeliverPendingAsync(CancellationToken ct)
    {
        await PruneDeliveredAsync(ct);
        List<Guid> chats;
        using (var scope = _scopes.CreateScope())
        {
            chats = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ChatWakeUps.AsNoTracking()
                .Where(w => w.DeliveredTurnId == null)
                .GroupBy(w => w.ChatSessionId)
                .OrderBy(g => g.Min(w => w.CreatedAt))
                .Select(g => g.Key)
                .ToListAsync(ct);
        }

        var started = 0;
        foreach (var chat in chats)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await DeliverAsync(chat, ct)) started++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogError(ex, "Delivering the wake-ups of chat {ChatSessionId} failed; it is tried again", chat);
            }
        }
        return started;
    }

    /// <summary>
    /// Puts delivered wake-ups back to pending when no event message was saved in their chat since their turn started.
    /// <paramref name="ids"/> limits it to the rows of one turn; null checks every delivered row of every chat.
    /// </summary>
    private async Task RestoreUnsavedAsync(Guid? chatSessionId, IReadOnlyCollection<Guid>? ids)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var delivered = await db.ChatWakeUps.AsNoTracking()
            .Where(w => w.DeliveredTurnId != null && w.DeliveredAt != null
                && (ids == null || ids.Contains(w.Id)) && (chatSessionId == null || w.ChatSessionId == chatSessionId))
            .Select(w => new { w.Id, w.ChatSessionId, At = w.DeliveredAt!.Value })
            .ToListAsync(CancellationToken.None);
        foreach (var row in delivered)
        {
            var saved = await db.ChatMessages.AsNoTracking().AnyAsync(
                m => m.ChatSessionId == row.ChatSessionId && m.Role == ChatMessageRole.Event && m.CreatedAt >= row.At, CancellationToken.None);
            if (saved) continue;
            await db.ChatWakeUps.Where(w => w.Id == row.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.DeliveredTurnId, (Guid?)null).SetProperty(w => w.DeliveredAt, (DateTime?)null), CancellationToken.None);
        }
    }

    /// <summary>Delivered wake-ups are history, kept a while for whoever wonders why a turn started.</summary>
    private async Task PruneDeliveredAsync(CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow - DeliveredRetention;
        using var scope = _scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().ChatWakeUps
            .Where(w => w.DeliveredTurnId != null && w.CreatedAt < cutoff)
            .ExecuteDeleteAsync(ct);
    }

    private async Task<bool> DeliverAsync(Guid chatSessionId, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pending = await db.ChatWakeUps.AsNoTracking()
            .Where(w => w.ChatSessionId == chatSessionId && w.DeliveredTurnId == null)
            .OrderBy(w => w.CreatedAt).ThenBy(w => w.Id)
            .ToListAsync(ct);
        if (pending.Count == 0) return false;

        var ids = pending.Select(w => w.Id).ToList();
        // Read here: inside the update EF would turn DateTime.UtcNow into the database clock, which is compared with app-clock message times.
        var now = DateTime.UtcNow;
        Guid? turn;
        try
        {
            turn = await _runner.TrySubmitEventIfIdleAsync(chatSessionId, ChatWakeUpText.Render(pending),
                // Stamped as the turn starts, under the chat's gate, so a wake-up is in exactly one turn.
                async turnId => await db.ChatWakeUps
                    .Where(w => ids.Contains(w.Id) && w.DeliveredTurnId == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(w => w.DeliveredTurnId, turnId).SetProperty(w => w.DeliveredAt, now), CancellationToken.None),
                // A turn cut short before it saved its event (the operator spoke, the process stopped) did not tell the chat:
                // what it took goes back to pending.
                async (_, _) => await RestoreUnsavedAsync(chatSessionId, ids));
        }
        catch
        {
            // The stamp may be written and the turn never have started (announcing it failed): nothing would put the rows back until the next start.
            await RestoreUnsavedAsync(chatSessionId, ids);
            throw;
        }
        return turn is not null;
    }
}
