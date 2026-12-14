using ILD.Data.Entities;
using ILD.Data.Migrations;
using Microsoft.EntityFrameworkCore;

namespace ILD.Tests;

/// <summary>
/// The copy of issue comment proposals into requests (ADR-0048) as SQLite runs it, with the two Postgres spellings swapped for
/// SQLite's. This is not the PostgreSQL migration: how the real SQL behaves on PostgreSQL is untested.
/// </summary>
public sealed class IssueCommentProposalsToRequestsTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task ProposalAsync(
        Guid id, int status, Guid? run, Guid? chat, Guid? grant,
        string? decidedBy = null, string? rejection = null, string? posted = null, string? failure = null)
    {
        var at = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        await _db.Context.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO ""IssueCommentProposals"" (""Id"", ""WorkItemId"", ""IssueUrl"", ""Body"", ""CreatedByLoopRunId"", ""CreatedByChatSessionId"",
                ""CreatedByExternalGrantId"", ""Status"", ""RejectionReason"", ""DecidedBy"", ""PostedCommentUrl"", ""FailureMessage"", ""CreatedAt"", ""DecidedAt"")
            VALUES ({id}, 'WI-1', 'https://example.test/i/1', 'a ""quoted"" body', {run}, {chat}, {grant}, {status}, {rejection}, {decidedBy},
                {posted}, {failure}, {at}, {(status == 0 ? null : at)})", Ct);
    }

    [Fact]
    public async Task The_SQLite_copy_turns_every_proposal_into_a_request_that_keeps_who_asked_what_was_decided_and_by_whom()
    {
        await _db.Context.Database.ExecuteSqlRawAsync(@"
            ALTER TABLE ""Requests"" ADD COLUMN ""DecisionDeliveredAt"" TEXT NULL;
            CREATE TABLE ""IssueCommentProposals"" (""Id"" TEXT PRIMARY KEY, ""WorkItemId"" TEXT, ""IssueUrl"" TEXT, ""Body"" TEXT,
                ""CreatedByLoopRunId"" TEXT NULL, ""CreatedByChatSessionId"" TEXT NULL, ""CreatedByExternalGrantId"" TEXT NULL, ""Status"" INTEGER,
                ""RejectionReason"" TEXT NULL, ""DecidedBy"" TEXT NULL, ""PostedCommentUrl"" TEXT NULL, ""FailureMessage"" TEXT NULL,
                ""CreatedAt"" TEXT, ""DecidedAt"" TEXT NULL, ""DecisionDeliveredAt"" TEXT NULL)", Ct);
        Guid pending = Guid.NewGuid(), approved = Guid.NewGuid(), rejected = Guid.NewGuid(), stale = Guid.NewGuid(), superseded = Guid.NewGuid();
        Guid run = Guid.NewGuid(), chat = Guid.NewGuid(), grant = Guid.NewGuid();
        await ProposalAsync(pending, 0, run, null, null);
        await ProposalAsync(approved, 1, null, chat, null, decidedBy: "ada", posted: "https://example.test/c/1");
        await ProposalAsync(rejected, 2, null, null, grant, decidedBy: "ada", rejection: "Not now");
        await ProposalAsync(stale, 3, run, null, null, failure: "The provider refused the comment.");
        await ProposalAsync(superseded, 4, null, chat, null);

        var sql = IssueCommentProposalsToRequests.Sql.Replace("jsonb_build_object", "json_object").Replace("::text", string.Empty);
        await _db.Context.Database.ExecuteSqlRawAsync(sql, Ct);

        var requests = await _db.Context.Requests.AsNoTracking().ToDictionaryAsync(r => r.Id, Ct);
        Assert.Equal(5, requests.Count);
        Assert.All(requests.Values, r => Assert.Equal((RequestKinds.IssueComment, "WI-1", "issueComment:WI-1"), (r.Kind, r.WorkItemId, r.TargetKey)));

        Assert.Equal((RequestStates.Pending, RequesterKinds.Run, run, null), (requests[pending].State, requests[pending].RequesterKind, requests[pending].RequesterId, requests[pending].DecidedBy));
        Assert.Equal("""{"issueUrl":"https://example.test/i/1","body":"a \"quoted\" body"}""", requests[pending].Payload);

        var a = requests[approved];
        Assert.Equal((RequestStates.Approved, RequesterKinds.Chat, chat, DeciderKinds.Human, "ada", "https://example.test/c/1"),
            (a.State, a.RequesterKind, a.RequesterId, a.DecidedByKind, a.DecidedBy, a.Outcome));

        var r = requests[rejected];
        Assert.Equal((RequestStates.Rejected, RequesterKinds.Grant, grant, "ada", "Not now"), (r.State, r.RequesterKind, r.RequesterId, r.DecidedBy, r.Reason));

        var s = requests[stale];
        Assert.Equal((RequestStates.Stale, "The provider refused the comment.", null), (s.State, s.FailureMessage, s.DecidedBy));

        var sup = requests[superseded];
        Assert.Equal((RequestStates.Stale, Request.SupersededReason), (sup.State, sup.Reason));
    }
}
