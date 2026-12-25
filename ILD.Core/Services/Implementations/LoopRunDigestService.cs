using System.Data;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.EntityFrameworkCore;

namespace ILD.Core.Services.Implementations;

public sealed class LoopRunDigestService : ILoopRunDigestService
{
    private const int MaxTextLength = 2000;

    private static readonly EventType[] FeedbackEvents =
        [EventType.HumanFeedbackRequested, EventType.RunParked, EventType.HumanFeedbackReceived];

    private readonly AppDbContext _db;

    public LoopRunDigestService(AppDbContext db)
    {
        _db = db;
    }

    public async Task<LoopRunDigest?> GetAsync(Guid runId, bool fullText = false, CancellationToken cancellationToken = default)
    {
        // One snapshot: deleting a run removes its visits and events with it, so separate reads could pair its header with an empty path.
        await using var snapshot = await _db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var run = await _db.LoopRuns.AsNoTracking()
            .Where(r => r.Id == runId)
            .Select(r => new
            {
                r.Id,
                r.WorkItemId,
                r.Status,
                r.IsPaused,
                r.IsHalted,
                r.HaltReason,
                r.HumanFeedbackReason,
                TemplateId = r.LoopTemplateVersion.LoopTemplateId,
                TemplateName = r.LoopTemplateVersion.LoopTemplate.Name,
                TemplateVersion = r.LoopTemplateVersion.VersionNumber,
                r.CreatedAt,
                r.StartedAt,
                r.CompletedAt,
                r.AiTraversalCount,
                r.ThrottleAutoResumeCount,
                r.NodeExecutionCount,
                r.ThrottleResetAt,
                r.CurrentNodeId,
                r.IncomingEdgeId,
                r.PrUrl,
                r.IsPrMerged,
                r.PrSnapshot,
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (run is null) return null;

        var visits = await _db.LoopRunNodes.AsNoTracking()
            .Where(n => n.LoopRunId == runId)
            .OrderBy(n => n.CreatedAt).ThenBy(n => n.StartedAt).ThenBy(n => n.Id)
            .Select(n => new
            {
                n.Id,
                n.LoopNodeId,
                Label = n.NodeLabel ?? n.LoopNode.Label,
                n.LoopNode.NodeType,
                n.Status,
                n.StartedAt,
                n.CompletedAt,
                n.Error,
                n.InputTokens,
                n.OutputTokens,
                n.CostUsd,
                n.AiProvider,
                n.CacheReadTokens,
                n.CacheWriteTokens,
                n.Turns,
                n.Model,
                n.PreviousNodeId,
                n.IncomingEdgeId,
            })
            .ToListAsync(cancellationToken);

        var edgeIds = visits.Select(v => v.IncomingEdgeId).Append(run.IncomingEdgeId)
            .OfType<Guid>().Distinct().ToList();
        var edges = await _db.LoopNodeEdges.AsNoTracking()
            .Where(e => edgeIds.Contains(e.Id))
            .Select(e => new { e.Id, e.EdgeType, e.Name, e.SourceNodeId, e.TargetNodeId, TargetLabel = e.TargetNode.Label })
            .ToDictionaryAsync(e => e.Id, cancellationToken);

        var feedback = await _db.EventLogs.AsNoTracking()
            .Where(e => e.LoopRunId == runId && FeedbackEvents.Contains(e.EventType))
            .OrderBy(e => e.Id)
            .Select(e => new { e.Id, e.EventType, e.Data, e.RunNodeId, e.NodeId, e.EdgeName, e.Timestamp })
            .ToListAsync(cancellationToken);
        var terminalUsage = await _db.AgentTerminalUsages.AsNoTracking()
            .Where(u => u.LoopRunId == runId)
            .ToListAsync(cancellationToken);
        await snapshot.CommitAsync(cancellationToken);

        var successors = visits.Where(v => v.PreviousNodeId.HasValue).ToLookup(v => v.PreviousNodeId!.Value);
        LoopRunEdgeTaken? Leaving(Guid? edgeId, Guid nodeId)
            => edgeId is Guid id && edges.TryGetValue(id, out var edge) && edge.SourceNodeId == nodeId
                ? new LoopRunEdgeTaken(edge.Id, edge.EdgeType, edge.Name, edge.TargetNodeId, edge.TargetLabel)
                : null;

        // The engine keeps the edge it has followed but not yet entered on the run. It left the
        // visit that completed last (the one the next visit will name as its predecessor), so it
        // is credited only when that visit is also the last one.
        var lastCompleted = visits.Where(v => v.CompletedAt.HasValue).MaxBy(v => v.CompletedAt);
        var pendingEdgeFrom = lastCompleted is not null && lastCompleted.Id == visits[^1].Id ? lastCompleted.Id : (Guid?)null;
        var nodes = visits.Select(v =>
        {
            var incoming = v.IncomingEdgeId is Guid inId && edges.TryGetValue(inId, out var inEdge)
                ? new LoopRunIncomingEdge(inEdge.Id, inEdge.EdgeType, inEdge.Name, inEdge.SourceNodeId)
                : null;
            var taken = successors[v.Id].Select(next => Leaving(next.IncomingEdgeId, v.LoopNodeId)).FirstOrDefault(e => e is not null)
                ?? (v.Id == pendingEdgeFrom && Leaving(run.IncomingEdgeId, v.LoopNodeId) is { } pending
                    && pending.TargetNodeId == run.CurrentNodeId
                        ? pending
                        : null);
            var (error, errorTruncated) = Bound(v.Error);
            return new LoopRunVisitDigest(
                v.Id, v.LoopNodeId, v.Label, v.NodeType, v.Status, v.StartedAt, v.CompletedAt,
                v.StartedAt.HasValue && v.CompletedAt.HasValue ? (v.CompletedAt.Value - v.StartedAt.Value).TotalSeconds : null,
                error, errorTruncated,
                v.InputTokens, v.OutputTokens, v.CostUsd, v.AiProvider,
                v.CacheReadTokens, v.CacheWriteTokens, v.Turns, v.Model,
                incoming, taken);
        }).ToList();

        var feedbackDigest = feedback.Select(e =>
        {
            var (text, textTruncated) = fullText ? (e.Data, false) : Bound(e.Data);
            return new LoopRunFeedbackDigest(
                e.Id, FeedbackKind(e.EventType), text, textTruncated, e.RunNodeId, e.NodeId, e.EdgeName, e.Timestamp);
        }).ToList();

        var (reason, reasonTruncated) = fullText ? (run.HumanFeedbackReason, false) : Bound(run.HumanFeedbackReason);
        return new LoopRunDigest(
            run.Id, run.WorkItemId, run.Status, run.IsPaused, run.IsHalted, run.HaltReason,
            reason, reasonTruncated,
            run.TemplateId, run.TemplateName, run.TemplateVersion,
            run.CreatedAt, run.StartedAt, run.CompletedAt,
            run.AiTraversalCount, run.ThrottleAutoResumeCount, run.NodeExecutionCount, run.ThrottleResetAt,
            nodes, feedbackDigest,
            run.PrUrl is null ? null : BuildPr(run.PrUrl, run.IsPrMerged, PrSnapshotJson.TryParse(run.PrSnapshot)),
            AgentTerminalUsageTotals.PerAgent(terminalUsage));
    }

    private static LoopRunPrDigest BuildPr(string url, bool merged, RemotePrSnapshot? snapshot)
    {
        if (snapshot is null)
            return new LoopRunPrDigest(url, merged, null, null, null, null, null, [], null, []);

        var comments = (snapshot.Conversation ?? []).Select(c =>
        {
            var (body, bodyTruncated) = Bound(c.Body);
            return new LoopRunPrComment(c.Kind, c.Author, c.State, c.CreatedAt, body ?? string.Empty, bodyTruncated);
        }).ToList();
        // Null on a snapshot stored before the field existed.
        var failedChecks = (snapshot.FailedChecks ?? [])
            .Select(c => new LoopRunPrFailedCheck(c.Name, c.Conclusion, c.Url, c.Summary, c.CheckId)).ToList();
        return new LoopRunPrDigest(
            url, merged, snapshot.State, snapshot.Approved, snapshot.ChangesRequested, snapshot.Ci, snapshot.FetchedAt, comments, snapshot.HeadSha, failedChecks);
    }

    private static string FeedbackKind(EventType type) => type switch
    {
        EventType.HumanFeedbackRequested => "requested",
        EventType.RunParked => "parked",
        EventType.HumanFeedbackReceived => "received",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    /// <summary>At most <see cref="MaxTextLength"/> characters of <paramref name="text"/>, never splitting a surrogate pair, and whether it was cut.</summary>
    private static (string? Text, bool Truncated) Bound(string? text)
    {
        if (text is null || text.Length <= MaxTextLength) return (text, false);
        var length = char.IsHighSurrogate(text[MaxTextLength - 1]) ? MaxTextLength - 1 : MaxTextLength;
        return (text[..length], true);
    }
}
