using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.EntityFrameworkCore;

namespace ILD.Tests;

/// <summary>
/// The database itself holds at most one pending issue comment proposal per source per work item, so two
/// proposals racing past the supersede step cannot both stay pending. Decided ones, other sources' and other
/// items' are not limited.
/// </summary>
public sealed class IssueCommentProposalPendingIndexTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public enum Source { LoopRun, ChatSession, Grant }

    private static IssueCommentProposal Proposal(Source source, Guid sourceId, string workItemId, IssueCommentProposalStatus status)
        => new()
        {
            Id = Guid.NewGuid(),
            WorkItemId = workItemId,
            IssueUrl = "https://github.example.test/o/r/issues/1",
            Body = "A comment.",
            CreatedByLoopRunId = source == Source.LoopRun ? sourceId : null,
            CreatedByChatSessionId = source == Source.ChatSession ? sourceId : null,
            CreatedByExternalGrantId = source == Source.Grant ? sourceId : null,
            Status = status,
            CreatedAt = DateTime.UtcNow,
        };

    private async Task AddAsync(IssueCommentProposal proposal)
    {
        await using var db = _db.Fresh();
        db.Set<IssueCommentProposal>().Add(proposal);
        await db.SaveChangesAsync(Ct);
    }

    [Theory]
    [InlineData(Source.LoopRun)]
    [InlineData(Source.ChatSession)]
    [InlineData(Source.Grant)]
    public async Task A_second_pending_proposal_from_one_source_for_one_work_item_is_refused(Source source)
    {
        var sourceId = Guid.NewGuid();
        await AddAsync(Proposal(source, sourceId, "WI-1", IssueCommentProposalStatus.Pending));
        await AddAsync(Proposal(source, sourceId, "WI-1", IssueCommentProposalStatus.Superseded));
        await AddAsync(Proposal(source, sourceId, "WI-1", IssueCommentProposalStatus.Approved));
        await AddAsync(Proposal(source, sourceId, "WI-2", IssueCommentProposalStatus.Pending));
        await AddAsync(Proposal(source, Guid.NewGuid(), "WI-1", IssueCommentProposalStatus.Pending));

        await Assert.ThrowsAsync<DbUpdateException>(
            () => AddAsync(Proposal(source, sourceId, "WI-1", IssueCommentProposalStatus.Pending)));

        await using var db = _db.Fresh();
        Assert.Equal(3, await db.Set<IssueCommentProposal>().CountAsync(p => p.Status == IssueCommentProposalStatus.Pending, Ct));
    }
}
