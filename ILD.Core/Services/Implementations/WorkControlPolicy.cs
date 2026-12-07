using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.EntityFrameworkCore;

namespace ILD.Core.Services.Implementations;

/// <inheritdoc />
public sealed class WorkControlPolicy : IWorkControlPolicy
{
    private readonly AppDbContext _db;
    private readonly IAgentSessionResolver _sessions;
    private readonly IWorkItemManager _workItems;
    private readonly IChatControlPolicy _chatControl;

    public WorkControlPolicy(AppDbContext db, IAgentSessionResolver sessions, IWorkItemManager workItems, IChatControlPolicy chatControl)
    {
        _db = db;
        _sessions = sessions;
        _workItems = workItems;
        _chatControl = chatControl;
    }

    public async Task<WorkControlDecision> AuthorizeAsync(AgentCaller caller, string workItemId)
    {
        if (caller.HasControlGrant)
            return await _sessions.ActorAsync(caller) is { Kind: RemoteWorkItemActorKind.ExternalAgent } grant
                ? WorkControlDecision.Allow(grant)
                : WorkControlDecision.Refuse(403, "This grant no longer exists.");

        if (caller.ChatSessionId is { } chatId)
            return await AuthorizeChatAsync(caller, chatId, workItemId);

        return WorkControlDecision.Refuse(403, "Only an external-agent grant with control of work, or a chat with control of work, can start work items, queue them, reorder them, answer human feedback, merge a pull request, or pause, resume and stop a run.");
    }

    private async Task<WorkControlDecision> AuthorizeChatAsync(AgentCaller caller, Guid chatId, string workItemId)
    {
        var chat = await _db.ChatSessions.AsNoTracking()
            .Where(c => c.Id == chatId)
            .Select(c => new { c.UserId, c.Name, c.ControlLevel })
            .FirstOrDefaultAsync();
        if (chat is null)
            return WorkControlDecision.Refuse(403, "This chat no longer exists.");
        if (chat.ControlLevel == ChatControlLevel.CreateAndPropose)
            return WorkControlDecision.Refuse(403, "This chat is at level 1: it cannot control work. The operator can raise its control level.");

        if (await _workItems.GetWorkItemAsync(workItemId) is not { } workItem)
            return WorkControlDecision.Refuse(404, $"Work item not found: {workItemId}");
        if (!await _chatControl.MayControlAsync(caller, workItem))
            return WorkControlDecision.Refuse(403, "This chat is at level 2: it controls only the work items it created and the ones on its list.");

        return WorkControlDecision.Allow(WorkItemActor.ChatControl(chat.UserId, chat.Name, chatId));
    }
}
