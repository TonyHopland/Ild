using ILD.Data.Entities;
using ILD.Data.Migrations;
using Microsoft.EntityFrameworkCore;

namespace ILD.Tests;

/// <summary>
/// The upgrade's naming of what is stored, as SQLite runs it, with the Postgres cast swapped for the upper case SQLite keeps
/// ids in. This is not the PostgreSQL migration: how the real SQL behaves on PostgreSQL is untested.
/// </summary>
public sealed class ItemRecordServerMigrationTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Stored_rows_about_items_belong_to_the_server_in_use_after_the_upgrade()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = Guid.NewGuid();
        var edit = new Request { Id = Guid.NewGuid(), Kind = RequestKinds.WorkItemEdit, WorkItemId = "166", TargetKey = "e" };
        var variable = new Request { Id = Guid.NewGuid(), Kind = RequestKinds.GlobalVariable, TargetKey = "v" };
        _db.Context.Requests.AddRange(edit, variable);
        await _db.LoopRuns.SetWorkItemStatusReasonAsync("166", "why");
        await _db.Settings.UpsertAsync(LoopRun.ServerIdSetting, server.ToString(), ct);

        await _db.Context.Database.ExecuteSqlRawAsync(ItemRecordServer.StampSql.Replace("\"Value\"::uuid", "upper(\"Value\")"), ct);

        var requests = await _db.Context.Requests.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.ServerId, ct);
        Assert.Equal((server, null), (requests[edit.Id], requests[variable.Id]));
        Assert.Equal(server, (await _db.LoopRuns.GetWorkItemStatusReasonAsync("166"))!.ServerId);
    }
}
