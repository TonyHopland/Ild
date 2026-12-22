using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace ILD.Core.Services.Implementations;

/// <summary>What refers to an agent, by its id or by one of its tags, as lines for the person about to delete it.</summary>
public sealed class AiAgentUses(
    AppDbContext db, ILoopTemplateStore templates, IAppSettingStore settings, IWorkItemManager workItems)
{
    private const int Named = 5;
    private const int PageSize = 500;

    public async Task<IReadOnlyList<string>> OfAsync(AiAgent agent, string userId, CancellationToken ct = default)
    {
        var uses = new List<string>();
        var tags = agent.Tags.Select(t => t.NormalizedName).ToHashSet(StringComparer.Ordinal);
        bool Tagged(string? tag) => !string.IsNullOrWhiteSpace(tag) && tags.Contains(AiAgentTag.Normalize(tag));

        var chats = await db.ChatSessions.AsNoTracking()
            .Where(c => c.AiAgentId == agent.Id)
            .Select(c => new { c.UserId, c.Name })
            .ToListAsync(ct);
        if (chats.Count > 0)
        {
            // Another user's chat is counted, never named.
            var own = chats.Where(c => c.UserId == userId && c.Name != null).Select(c => c.Name!).ToList();
            uses.Add(own.Count == 0 ? $"Chats: {chats.Count}" : $"Chats: {chats.Count}, such as {Listed(own)}");
        }

        var schedules = (await db.ChatSchedules.AsNoTracking().Select(s => new { s.Name, s.AiTag }).ToListAsync(ct))
            .Where(s => Tagged(s.AiTag)).Select(s => s.Name).ToList();
        if (schedules.Count > 0) uses.Add($"Schedules: {Listed(schedules)}");

        if (Tagged((await settings.GetByKeyAsync(AppSettingKeys.ChatTitleProviderTag, ct))?.Value))
            uses.Add("Chat titles");

        var loops = (await templates.GetLatestNodeConfigsOfLiveTemplatesAsync())
            .Where(n => Tagged(NodeConfig.Parse<NodeConfig.Ai>(n.Config).AiProviderTag))
            .Select(n => n.TemplateName).Distinct().ToList();
        if (loops.Count > 0) uses.Add($"Loops naming one of its tags: {Listed(loops)}");

        try
        {
            var overriding = await OverridingAsync(agent.Id);
            if (overriding.Count > 0) uses.Add($"Work items overriding to it: {Listed(overriding)}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            uses.Add("Work item overrides could not be checked: the WorkItem Server is unreachable");
        }

        if (agent.Tags.Count > 0)
            uses.Add($"What names its tags ({string.Join(", ", agent.Tags.Select(t => t.Name).Order())}) runs on the default agent afterwards");
        return uses;
    }

    private async Task<List<string>> OverridingAsync(Guid agentId)
    {
        var query = new WorkItemListQuery
        {
            Statuses = Enum.GetValues<RemoteWorkItemStatus>().Where(s => s != RemoteWorkItemStatus.Done).ToList(),
            Take = PageSize,
        };
        var found = new List<string>();
        while (true)
        {
            var page = await workItems.ListPageAsync(query);
            found.AddRange(page.Items
                .Where(w => w.AiProviderOverride != RemoteAiProviderOverrideMode.None && w.AiProviderOverrideId == agentId)
                .Select(w => w.Title));
            query = query with { Skip = query.Skip + page.Items.Count };
            if (page.Items.Count == 0 || query.Skip >= page.Total) return found;
        }
    }

    private static string Listed(IReadOnlyList<string> names)
        => names.Count <= Named
            ? string.Join(", ", names)
            : $"{string.Join(", ", names.Take(Named))} and {names.Count - Named} more";
}
