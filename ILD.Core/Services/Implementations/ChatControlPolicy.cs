using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.EntityFrameworkCore;

namespace ILD.Core.Services.Implementations;

/// <inheritdoc />
public sealed class ChatControlPolicy : IChatControlPolicy
{
    private readonly AppDbContext _db;

    public ChatControlPolicy(AppDbContext db) => _db = db;

    public async Task<bool> MayControlAsync(AgentCaller caller, WorkItemView workItem)
    {
        if (caller.ChatSessionId is not { } chat) return false;

        // Read afresh each time and never tracked, so an operator's change is seen by the very next check.
        var level = await _db.ChatSessions.AsNoTracking()
            .Where(c => c.Id == chat)
            .Select(c => (ChatControlLevel?)c.ControlLevel)
            .FirstOrDefaultAsync();

        return level switch
        {
            ChatControlLevel.All => true,
            ChatControlLevel.OwnAndSelected => workItem.CreatedByChatSessionId == chat
                || await _db.ChatControlledWorkItems.AsNoTracking()
                    .AnyAsync(i => i.ChatSessionId == chat && i.WorkItemId == workItem.Id),
            _ => false,
        };
    }

    public async Task<bool> MayCreateWorkItemsAsync(AgentCaller caller)
    {
        if (caller.ChatSessionId is not { } chat) return true;

        // Read afresh each time like the level, so turning it off holds for a turn already running.
        return await _db.ChatSessions.AsNoTracking()
            .Where(c => c.Id == chat)
            .Select(c => c.AllowCreateWorkItems)
            .FirstOrDefaultAsync();
    }
}
