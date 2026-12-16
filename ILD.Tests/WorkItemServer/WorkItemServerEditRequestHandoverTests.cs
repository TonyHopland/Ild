using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using ILD.WorkItemServer;
using ILD.WorkItemServer.Domain;
using ILD.WorkItemServer.Migrations;
using Microsoft.EntityFrameworkCore;

namespace ILD.Tests.WorkItemServer;

/// <summary>
/// The edit requests the server hands over to Ild (ADR-0048): the migration's copy of every old edit proposal into the handover
/// table as SQLite runs it with the Postgres spellings swapped (the PostgreSQL migration itself is untested), and Ild reading the
/// rows and acknowledging them.
/// </summary>
public sealed class WorkItemServerEditRequestHandoverTests : IClassFixture<WorkItemServerEditRequestHandoverTests.Server>
{
    public sealed class Server() : WorkItemServerFactory("handover-key");

    private readonly Server _server;
    private readonly HttpClient _http;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public WorkItemServerEditRequestHandoverTests(Server server)
    {
        _server = server;
        _http = server.AuthedClient();
    }

    private async Task<(string Id, int Key)> ItemAsync()
    {
        var resp = await _http.PostAsJsonAsync("/workitems", new { title = "Item" }, Ct);
        var id = (await resp.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString()!;
        await using var db = _server.NewDbContext();
        return (id, (await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == id, Ct)).InternalId);
    }

    private static string SqliteOf(string sql)
        => Regex.Replace(sql.Replace("jsonb_strip_nulls(", "(").Replace("jsonb_build_object", "json_object").Replace("::text", string.Empty),
            @"(p\.""\w+"")::jsonb", "json($1)");

    private static async Task ProposalAsync(
        WorkItemServerDbContext db, Guid id, int key, int status, Guid? run, Guid? chat, Guid? grant, string? rejection = null)
    {
        var at = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var runNode = run is null ? (Guid?)null : Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO ""WorkItemEditProposals"" (""Id"", ""WorkItemId"", ""ProposedTitle"", ""ProposedTagsJson"", ""ProposedAddDependenciesJson"",
                ""SnapshotTitle"", ""SnapshotTagsJson"", ""SnapshotUseExistingBranch"", ""SnapshotDependenciesJson"", ""Rationale"",
                ""CreatedByLoopRunId"", ""CreatedByChatSessionId"", ""CreatedByExternalGrantId"", ""CreatedByRunNodeId"", ""ChatReplySequence"",
                ""Status"", ""RejectionReason"", ""CreatedAt"", ""DecidedAt"")
            VALUES ({id}, {key}, 'New title', '[""x""]', '[""WI-9""]', 'Old title', '[]', 1, '[""WI-8""]', 'Because.',
                {run}, {chat}, {grant}, {runNode}, {(chat is null ? null : 3)}, {status}, {rejection}, {at}, {(status == 0 ? null : at)})", Ct);
    }

    [Fact]
    public async Task The_SQLite_copy_takes_every_proposal_whatever_its_status_and_who_made_it()
    {
        var (publicId, key) = await ItemAsync();
        await using var db = _server.NewDbContext();
        await db.Database.ExecuteSqlRawAsync(@"
            CREATE TABLE ""WorkItemEditProposals"" (""Id"" TEXT PRIMARY KEY, ""WorkItemId"" INTEGER, ""ProposedTitle"" TEXT NULL, ""ProposedDescription"" TEXT NULL,
                ""ProposedTagsJson"" TEXT NULL, ""ProposedBranchNameOverride"" TEXT NULL, ""ProposedBaseBranchOverride"" TEXT NULL, ""ProposedLinkedIssueUrl"" TEXT NULL,
                ""ProposedUseExistingBranch"" INTEGER NULL, ""ProposedAddDependenciesJson"" TEXT NULL, ""ProposedRemoveDependenciesJson"" TEXT NULL,
                ""SnapshotTitle"" TEXT, ""SnapshotDescription"" TEXT NULL, ""SnapshotTagsJson"" TEXT, ""SnapshotBranchNameOverride"" TEXT NULL,
                ""SnapshotBaseBranchOverride"" TEXT NULL, ""SnapshotUseExistingBranch"" INTEGER, ""SnapshotLinkedIssueUrl"" TEXT NULL, ""SnapshotDependenciesJson"" TEXT NULL,
                ""Rationale"" TEXT NULL, ""CreatedByLoopRunId"" TEXT NULL, ""CreatedByChatSessionId"" TEXT NULL, ""CreatedByExternalGrantId"" TEXT NULL,
                ""CreatedByRunNodeId"" TEXT NULL, ""ChatReplySequence"" INTEGER NULL, ""Status"" INTEGER, ""RejectionReason"" TEXT NULL,
                ""CreatedAt"" TEXT, ""DecidedAt"" TEXT NULL, ""DecisionDeliveredAt"" TEXT NULL)", Ct);
        Guid pending = Guid.NewGuid(), approved = Guid.NewGuid(), rejected = Guid.NewGuid(), stale = Guid.NewGuid(), nobody = Guid.NewGuid();
        Guid run = Guid.NewGuid(), chat = Guid.NewGuid(), grant = Guid.NewGuid();
        await ProposalAsync(db, pending, key, 0, run, null, null);
        await ProposalAsync(db, approved, key, 1, null, chat, null);
        await ProposalAsync(db, rejected, key, 2, null, null, grant, rejection: "Not now");
        await ProposalAsync(db, stale, key, 3, run, null, null);
        await ProposalAsync(db, nobody, key, 0, null, null, null);

        await db.Database.ExecuteSqlRawAsync(SqliteOf(EditRequestsToHandover.Sql), Ct);

        var rows = await db.EditRequestHandovers.AsNoTracking().ToDictionaryAsync(h => h.Id, Ct);
        Assert.Equal(4, rows.Count);
        Assert.All(rows.Values, h => Assert.Equal(publicId, h.WorkItemId));
        Assert.Equal(("pending", "run", run), (rows[pending].State, rows[pending].RequesterKind, rows[pending].RequesterId));
        Assert.NotNull(rows[pending].RunNodeId);
        Assert.Equal(("approved", "chat", chat, 3), (rows[approved].State, rows[approved].RequesterKind, rows[approved].RequesterId, rows[approved].ChatReplySequence));
        Assert.Equal(("rejected", "grant", grant, "Not now"), (rows[rejected].State, rows[rejected].RequesterKind, rows[rejected].RequesterId, rows[rejected].Reason));
        Assert.Equal("stale", rows[stale].State);

        using var payload = JsonDocument.Parse(rows[pending].Payload);
        Assert.Equal("New title", payload.RootElement.GetProperty("title").GetString());
        Assert.Equal(["x"], payload.RootElement.GetProperty("tags").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(["WI-9"], payload.RootElement.GetProperty("addDependencies").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal("Because.", payload.RootElement.GetProperty("rationale").GetString());
        using var snapshot = JsonDocument.Parse(rows[pending].Snapshot!);
        Assert.Equal("Old title", snapshot.RootElement.GetProperty("title").GetString());
        Assert.Equal(["WI-8"], snapshot.RootElement.GetProperty("dependencies").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [Fact]
    public async Task The_rows_are_read_with_their_json_embedded_and_gone_once_acknowledged_however_often()
    {
        var (publicId, _) = await ItemAsync();
        var id = Guid.NewGuid();
        await using (var db = _server.NewDbContext())
        {
            db.EditRequestHandovers.Add(new EditRequestHandover
            {
                Id = id, WorkItemId = publicId, State = "pending", Payload = """{"title":"New"}""", Snapshot = """{"title":"Old"}""",
                RequesterKind = "run", RequesterId = Guid.NewGuid(), CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(Ct);
        }

        var listed = (await _http.GetFromJsonAsync<JsonElement>("/handover/edit-requests", Ct)).EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == id);
        Assert.Equal("New", listed.GetProperty("payload").GetProperty("title").GetString());
        Assert.Equal("Old", listed.GetProperty("snapshot").GetProperty("title").GetString());
        Assert.Equal(publicId, listed.GetProperty("workItemId").GetString());

        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.NoContent, (await _http.PostAsJsonAsync("/handover/edit-requests/ack", new { ids = new[] { id, Guid.NewGuid() } }, Ct)).StatusCode);
        Assert.DoesNotContain((await _http.GetFromJsonAsync<JsonElement>("/handover/edit-requests", Ct)).EnumerateArray(), e => e.GetProperty("id").GetGuid() == id);
    }
}
