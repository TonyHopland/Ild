using ILD.Data;
using ILD.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Services;

/// <summary>The tag and default-mark handling of the routes that save an agent.</summary>
public static class AiAgentTagSaving
{
    /// <summary>The body of the 409: <paramref name="Field"/> is null when no one input caused it.</summary>
    public sealed record Conflict(string Error, string? Field);

    /// <summary>
    /// Trims the requested tags, drops blank ones and collapses case-duplicates
    /// to their first spelling. Null stays null: the caller isn't managing tags.
    /// </summary>
    public static (List<string>? Tags, string? Error) Normalize(List<string>? requested)
    {
        if (requested is null) return (null, null);
        var tags = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tag in requested.Select(t => t?.Trim()))
        {
            if (string.IsNullOrEmpty(tag) || !seen.Add(AiAgentTag.Normalize(tag))) continue;
            if (AiAgentTag.Problem(tag) is { } problem)
                return (null, $"Tag '{tag}' {problem}.");
            tags.Add(tag);
        }
        if (tags.Count > AiAgentTag.MaxPerAgent)
            return (null, $"An agent can have at most {AiAgentTag.MaxPerAgent} tags; got {tags.Count}.");
        return (tags, null);
    }

    /// <summary>
    /// Runs <paramref name="save"/> and returns the conflict message when the
    /// database refused it because the agent was moved or deleted since it was read, or because a concurrent save gave one of
    /// <paramref name="tags"/> to another agent (the unique tag index), or made
    /// another agent the default while this one was doing so
    /// (<paramref name="setsDefault"/>, the one-default index), or
    /// null when it succeeded. Any other failure propagates. The rollback puts a
    /// tag or the mark this save was moving back on its old holder, so only a holder that
    /// changed since before the save means another save took it.
    /// </summary>
    public static async Task<Conflict?> SaveReportingConflictAsync(
        AppDbContext db, Guid agentId, bool setsDefault, IReadOnlyList<string>? tags, Func<Task> save)
    {
        var holdersBefore = tags is null ? null : await HoldersAsync(db, tags);
        var defaultBefore = setsDefault ? await DefaultAsync(db) : null;
        try
        {
            await save();
            return null;
        }
        // A tag row another save has just taken is refused the same way, and is for the tag check below.
        catch (DbUpdateConcurrencyException ex) when (ex.Entries.Any(e => e.Entity is AiAgent agent && agent.Id == agentId))
        {
            return new("The agent was moved or deleted at the same time. Reload and try again.", null);
        }
        catch (DbUpdateException)
        {
            if (setsDefault && await DefaultAsync(db) is { } marked && marked.AgentId != agentId
                && marked.AgentId != defaultBefore?.AgentId)
                return new($"'{marked.AgentName}' was made the default agent at the same time. Reload and try again.", null);
            if (tags is null) throw;
            var holdersAfter = await HoldersAsync(db, tags);
            foreach (var tag in tags)
            {
                var key = AiAgentTag.Normalize(tag);
                if (holdersAfter.GetValueOrDefault(key) is { } taken && taken.AgentId != agentId
                    && taken.AgentId != holdersBefore!.GetValueOrDefault(key)?.AgentId)
                    return new($"Tag '{tag}' was saved on agent '{taken.AgentName}' at the same time. Reload and try again.", "tags");
            }
            throw;
        }
    }

    private sealed record Holder(Guid AgentId, string AgentName);

    private static async Task<Holder?> DefaultAsync(AppDbContext db)
        => await db.AiAgents.AsNoTracking()
            .Where(a => a.IsDefault)
            .Select(a => new Holder(a.Id, a.Name))
            .FirstOrDefaultAsync();

    /// <summary>Who holds each of <paramref name="tags"/> now, keyed by normalised name.</summary>
    private static async Task<Dictionary<string, Holder>> HoldersAsync(AppDbContext db, IReadOnlyList<string> tags)
    {
        var normalized = tags.Select(AiAgentTag.Normalize).ToList();
        return await db.AiAgentTags.AsNoTracking()
            .Where(t => normalized.Contains(t.NormalizedName))
            .Select(t => new { t.NormalizedName, t.AiAgentId, t.AiAgent!.Name })
            .ToDictionaryAsync(t => t.NormalizedName, t => new Holder(t.AiAgentId, t.Name));
    }
}
