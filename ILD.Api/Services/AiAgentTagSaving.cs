using ILD.Data;
using ILD.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Services;

/// <summary>The tag handling of the two routes that save an agent's tags.</summary>
public static class AiAgentTagSaving
{
    /// <summary>
    /// Trims the requested tags, drops blank ones and collapses case-duplicates
    /// to their first spelling. Null stays null: the caller isn't managing tags.
    /// </summary>
    public static (List<string>? Tags, string? Error) Normalize(List<string>? requested, string holder)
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
            return (null, $"{holder} can have at most {AiAgentTag.MaxPerAgent} tags; got {tags.Count}.");
        return (tags, null);
    }

    /// <summary>
    /// Runs <paramref name="save"/> and returns the conflict message when the
    /// database refused it because a concurrent save gave one of
    /// <paramref name="tags"/> to another agent (the unique tag index), or
    /// null when it succeeded. Any other failure propagates. The rollback puts a
    /// tag this save was moving back on its old holder, so only a holder that
    /// changed since before the save means another save took it.
    /// </summary>
    public static async Task<string?> SaveReportingTagConflictAsync(
        AppDbContext db, Guid agentId, IReadOnlyList<string>? tags, string holder, Func<Task> save)
    {
        if (tags is null)
        {
            await save();
            return null;
        }
        var holdersBefore = await HoldersAsync(db, tags);
        try
        {
            await save();
            return null;
        }
        catch (DbUpdateException)
        {
            var holdersAfter = await HoldersAsync(db, tags);
            foreach (var tag in tags)
            {
                var key = AiAgentTag.Normalize(tag);
                if (holdersAfter.GetValueOrDefault(key) is { } taken && taken.AgentId != agentId
                    && taken.AgentId != holdersBefore.GetValueOrDefault(key)?.AgentId)
                    return $"Tag '{tag}' was saved on {holder} '{taken.AgentName}' at the same time. Reload and try again.";
            }
            throw;
        }
    }

    private sealed record Holder(Guid AgentId, string AgentName);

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
