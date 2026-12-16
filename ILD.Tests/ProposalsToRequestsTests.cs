using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Migrations;
using Microsoft.EntityFrameworkCore;

namespace ILD.Tests;

/// <summary>
/// The copy of human input, global variable and loop template proposals into requests (ADR-0048) as SQLite runs it, with the
/// Postgres spellings swapped for SQLite's. This is not the PostgreSQL migration: how the real SQL behaves on PostgreSQL is untested.
/// </summary>
public sealed class ProposalsToRequestsTests : IDisposable
{
    private static readonly DateTime At = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string ForSqlite(string sql)
        => sql.Replace(ProposalsToRequests.Utc("p.\"SnapshotUpdatedAt\""), "p.\"SnapshotUpdatedAt\"").Replace("jsonb_strip_nulls(", "(").Replace("jsonb_build_object", "json_object").Replace("::text", string.Empty).Replace("::jsonb", string.Empty);

    private async Task CreateTablesAsync()
    {
        await _db.Context.Database.ExecuteSqlRawAsync(@"
            ALTER TABLE ""Requests"" ADD COLUMN ""DecisionDeliveredAt"" TEXT NULL;
            CREATE TABLE ""HumanInputProposals"" (""Id"" TEXT PRIMARY KEY, ""WorkItemId"" TEXT, ""RunId"" TEXT, ""RunNodeId"" TEXT, ""Output"" TEXT, ""Text"" TEXT,
                ""Rationale"" TEXT, ""CreatedByLoopRunId"" TEXT NULL, ""CreatedByChatSessionId"" TEXT NULL, ""CreatedByExternalGrantId"" TEXT NULL, ""Status"" INTEGER,
                ""RejectionReason"" TEXT NULL, ""DecidedBy"" TEXT NULL, ""CreatedAt"" TEXT, ""DecidedAt"" TEXT NULL, ""DecisionDeliveredAt"" TEXT NULL);
            CREATE TABLE ""GlobalVariableProposals"" (""Id"" TEXT PRIMARY KEY, ""Name"" TEXT, ""NormalizedName"" TEXT, ""Value"" TEXT, ""Rationale"" TEXT,
                ""SnapshotUpdatedAt"" TEXT NULL, ""CreatedByLoopRunId"" TEXT NULL, ""CreatedByRunNodeId"" TEXT NULL, ""CreatedByChatSessionId"" TEXT NULL,
                ""CreatedByExternalGrantId"" TEXT NULL, ""ChatReplySequence"" INTEGER NULL, ""Status"" INTEGER, ""RejectionReason"" TEXT NULL,
                ""CreatedAt"" TEXT, ""DecidedAt"" TEXT NULL, ""DecisionDeliveredAt"" TEXT NULL);
            CREATE TABLE ""LoopTemplateProposals"" (""Id"" TEXT PRIMARY KEY, ""LoopTemplateId"" TEXT, ""BaseVersion"" INTEGER, ""Document"" TEXT, ""Edits"" TEXT NULL,
                ""Rationale"" TEXT, ""CreatedByLoopRunId"" TEXT NULL, ""CreatedByRunNodeId"" TEXT NULL, ""CreatedByChatSessionId"" TEXT NULL,
                ""CreatedByExternalGrantId"" TEXT NULL, ""ChatReplySequence"" INTEGER NULL, ""Status"" INTEGER, ""EditedBeforeSave"" INTEGER, ""AppliedVersion"" INTEGER NULL,
                ""RejectionReason"" TEXT NULL, ""CreatedAt"" TEXT, ""DecidedAt"" TEXT NULL, ""DecisionDeliveredAt"" TEXT NULL)", Ct);
    }

    private Task HumanInputAsync(Guid id, int status, Guid? run, Guid? chat, string? decidedBy = null, string? rejection = null)
        => _db.Context.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO ""HumanInputProposals"" (""Id"", ""WorkItemId"", ""RunId"", ""RunNodeId"", ""Output"", ""Text"", ""Rationale"", ""CreatedByLoopRunId"",
                ""CreatedByChatSessionId"", ""Status"", ""RejectionReason"", ""DecidedBy"", ""CreatedAt"", ""DecidedAt"")
            VALUES ({id}, 'WI-1', {Guid.Parse("11111111-1111-1111-1111-111111111111")}, {Guid.Parse("22222222-2222-2222-2222-222222222222")}, 'OnSuccess', 'go', 'why',
                {run}, {chat}, {status}, {rejection}, {decidedBy}, {At}, {(status == 0 ? null : At)})", Ct);

    private Task VariableAsync(Guid id, int status, Guid? run, Guid? grant, DateTime? snapshot, string? rejection = null)
        => _db.Context.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO ""GlobalVariableProposals"" (""Id"", ""Name"", ""NormalizedName"", ""Value"", ""Rationale"", ""SnapshotUpdatedAt"", ""CreatedByLoopRunId"",
                ""CreatedByExternalGrantId"", ""Status"", ""RejectionReason"", ""CreatedAt"", ""DecidedAt"")
            VALUES ({id}, 'Tone', 'TONE', 'kind', 'why', {snapshot}, {run}, {grant}, {status}, {rejection}, {At}, {(status == 0 ? null : At)})", Ct);

    private Task TemplateAsync(Guid id, int status, Guid? chat, int? applied = null, bool edited = false, string? edits = null)
        => _db.Context.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO ""LoopTemplateProposals"" (""Id"", ""LoopTemplateId"", ""BaseVersion"", ""Document"", ""Edits"", ""Rationale"", ""CreatedByChatSessionId"",
                ""Status"", ""EditedBeforeSave"", ""AppliedVersion"", ""CreatedAt"", ""DecidedAt"")
            VALUES ({id}, {Guid.Parse("33333333-3333-3333-3333-333333333333")}, 2, '{{}}', {edits}, 'why', {chat}, {status}, {edited}, {applied}, {At}, {(status == 0 ? null : At)})", Ct);

    [Fact]
    public async Task The_SQLite_copy_turns_every_proposal_into_a_request_of_its_kind_that_keeps_who_asked_what_was_decided_and_what_came_of_it()
    {
        await CreateTablesAsync();
        Guid run = Guid.NewGuid(), chat = Guid.NewGuid(), grant = Guid.NewGuid();
        Guid answerPending = Guid.NewGuid(), answerApproved = Guid.NewGuid(), answerSuperseded = Guid.NewGuid();
        Guid variablePending = Guid.NewGuid(), variableRejected = Guid.NewGuid(), variableStale = Guid.NewGuid();
        Guid templateApplied = Guid.NewGuid(), templateEdited = Guid.NewGuid(), templateStale = Guid.NewGuid();
        _db.Context.GlobalVariables.Add(new GlobalVariable { Name = "Tone", NormalizedName = "TONE", Value = "kind", UpdatedAt = At });
        await _db.Context.SaveChangesAsync(Ct);
        await HumanInputAsync(answerPending, 0, run, null);
        await HumanInputAsync(answerApproved, 1, null, chat, decidedBy: "ada");
        await HumanInputAsync(answerSuperseded, 4, run, null);
        await VariableAsync(variablePending, 0, null, grant, At);
        await VariableAsync(variableRejected, 2, null, grant, null, rejection: "Too vague.");
        await VariableAsync(variableStale, 3, null, grant, At);
        await TemplateAsync(templateApplied, 1, chat, applied: 5);
        await TemplateAsync(templateEdited, 1, chat, applied: 6, edited: true, edits: """[{"op":"setNodeField"}]""");
        await TemplateAsync(templateStale, 3, chat);

        await _db.Context.Database.ExecuteSqlRawAsync(ForSqlite(ProposalsToRequests.Sql), Ct);

        var requests = await _db.Context.Requests.AsNoTracking().ToDictionaryAsync(r => r.Id, Ct);
        Assert.Equal(9, requests.Count);

        var answer = requests[answerPending];
        Assert.Equal((RequestKinds.AnswerRun, "WI-1", "answerRun:WI-1", RequestStates.Pending, RequesterKinds.Run, run),
            (answer.Kind, answer.WorkItemId, answer.TargetKey, answer.State, answer.RequesterKind, answer.RequesterId));
        Assert.Equal(Guid.Parse("22222222-2222-2222-2222-222222222222"), answer.RunNodeId);
        var payload = RequestPayloads.AnswerRun.Read(answer.Payload);
        Assert.Equal((Guid.Parse("11111111-1111-1111-1111-111111111111"), "OnSuccess", "go", "why"), (payload.RunId, payload.Output, payload.Text, payload.Rationale));
        Assert.Equal((RequestStates.Approved, RequesterKinds.Chat, DeciderKinds.Human, "ada"),
            (requests[answerApproved].State, requests[answerApproved].RequesterKind, requests[answerApproved].DecidedByKind, requests[answerApproved].DecidedBy));
        Assert.Equal((RequestStates.Stale, Request.SupersededReason), (requests[answerSuperseded].State, requests[answerSuperseded].Reason));

        var variable = requests[variablePending];
        Assert.Equal((RequestKinds.GlobalVariable, "globalVariable:TONE", RequestStates.Pending, RequesterKinds.Grant, grant),
            (variable.Kind, variable.TargetKey, variable.State, variable.RequesterKind, variable.RequesterId));
        Assert.Contains("\"name\":\"Tone\"", variable.Payload.Replace(" ", string.Empty));
        Assert.Contains("\"value\":\"kind\"", variable.Snapshot!.Replace(" ", string.Empty));
        Assert.Equal((RequestStates.Rejected, "Too vague."), (requests[variableRejected].State, requests[variableRejected].Reason));
        Assert.Equal(RequestStates.Stale, requests[variableStale].State);

        var template = requests[templateApplied];
        Assert.Equal((RequestKinds.LoopTemplate, "loopTemplate:33333333-3333-3333-3333-333333333333", RequestStates.Approved, "version 5"),
            (template.Kind, template.TargetKey, template.State, template.Outcome));
        Assert.Equal("version 6, edited in the Loop Editor", requests[templateEdited].Outcome);
        Assert.Equal((5, false), (LoopTemplateOutcome.Parse(template.Outcome).Version, LoopTemplateOutcome.Parse(template.Outcome).EditedBeforeSave));
        Assert.Equal((6, true), (LoopTemplateOutcome.Parse(requests[templateEdited].Outcome).Version, LoopTemplateOutcome.Parse(requests[templateEdited].Outcome).EditedBeforeSave));
        Assert.Equal((RequestStates.Stale, null), (requests[templateStale].State, requests[templateStale].Outcome));
    }

    [Fact]
    public async Task The_SQLite_copy_gives_a_run_proposals_request_the_runs_work_item()
    {
        await CreateTablesAsync();
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = "WI-77", LoopTemplateVersionId = version.Id, Status = ILD.Data.Enums.LoopRunStatus.Running,
            RecoveryPolicy = ILD.Data.Enums.RecoveryPolicy.AutoResume,
        };
        _db.Context.AddRange(template, version, run);
        await _db.Context.SaveChangesAsync(Ct);
        var fromRun = Guid.NewGuid();
        var fromGrant = Guid.NewGuid();
        await VariableAsync(fromRun, 0, run.Id, null, null);
        await VariableAsync(fromGrant, 0, null, Guid.NewGuid(), null);

        await _db.Context.Database.ExecuteSqlRawAsync(ForSqlite(ProposalsToRequests.Sql), Ct);

        var requests = await _db.Context.Requests.AsNoTracking().ToDictionaryAsync(r => r.Id, Ct);
        Assert.Equal(("WI-77", null), (requests[fromRun].WorkItemId, requests[fromGrant].WorkItemId));
    }

    [Fact]
    public async Task The_SQLite_copy_leaves_a_proposal_with_no_creator_behind()
    {
        await CreateTablesAsync();
        await HumanInputAsync(Guid.NewGuid(), 0, null, null);
        var kept = Guid.NewGuid();
        await HumanInputAsync(kept, 0, Guid.NewGuid(), null);

        await _db.Context.Database.ExecuteSqlRawAsync(ForSqlite(ProposalsToRequests.Sql), Ct);

        Assert.Equal(kept, (await _db.Context.Requests.AsNoTracking().SingleAsync(Ct)).Id);
    }

    [Fact]
    public void A_snapshot_time_written_as_UTC_text_reads_back_as_UTC_so_approving_can_compare_it()
    {
        var snapshot = RequestPayloads.GlobalVariableSnapshot.Read("""{"exists":true,"updatedAt":"2026-12-01T10:00:00.000000Z"}""");

        Assert.Equal((At, DateTimeKind.Utc), (snapshot.UpdatedAt, snapshot.UpdatedAt!.Value.Kind));
    }
}
