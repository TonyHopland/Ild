using System.Data.Common;
using ILD.WorkItemServer;
using ILD.WorkItemServer.Dtos;
using ILD.WorkItemServer.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ILD.Tests.WorkItemServer;

/// <summary>
/// Two creates with the same idempotency key at the same moment: both find no item with the key, both insert, and the
/// unique index has to turn the loser into an answer with the winner's item. A file-backed database on two connections,
/// because the shared in-memory database the other tests use is a single connection.
/// </summary>
public sealed class WorkItemCreateOnceConcurrencyTests : IAsyncLifetime
{
    private string _directory = null!;
    private string _connectionString = null!;

    public async ValueTask InitializeAsync()
    {
        _directory = Directory.CreateTempSubdirectory("ild-create-once-").FullName;
        _connectionString = $"Data Source={Path.Combine(_directory, "workitems.db")}";
        await using var db = NewContext();
        await db.Database.EnsureCreatedAsync();
        // Readers do not block the other connection's write, as on PostgreSQL.
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
    }

    public ValueTask DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best effort */ }
        return ValueTask.CompletedTask;
    }

    private WorkItemServerDbContext NewContext(IInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<WorkItemServerDbContext>().UseSqlite(_connectionString);
        if (interceptor is not null) options.AddInterceptors(interceptor);
        return new(options.Options) { HistoryActor = TestActors.ServerHuman };
    }

    /// <summary>Runs <c>between</c> once, right after the first query of the context it is on has run.</summary>
    private sealed class AfterFirstRead(Func<Task> between) : DbCommandInterceptor
    {
        private Func<Task>? _between = between;

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _between, null) is { } run) await run();
            return result;
        }
    }

    [Fact]
    public async Task Two_creates_with_the_same_key_at_the_same_moment_make_one_item_and_both_answer_with_it()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var secondContext = NewContext();
        (WorkItemDto Item, bool Created) second = default;
        // The second create runs entirely after the first has found no item with the key and before it inserts its own.
        await using var firstContext = NewContext(new AfterFirstRead(async () =>
            second = await new WorkItemService(secondContext, TimeProvider.System)
                .CreateOnceAsync(new CreateWorkItemRequest { Title = "second" }, "request:1", ct)));

        var first = await new WorkItemService(firstContext, TimeProvider.System)
            .CreateOnceAsync(new CreateWorkItemRequest { Title = "first" }, "request:1", ct);

        Assert.NotNull(second.Item);
        Assert.Equal((second.Item.Id, true), (first.Item.Id, second.Created));
        Assert.False(first.Created);
        await using var reader = NewContext();
        Assert.Equal("second", Assert.Single(await reader.WorkItems.ToListAsync(ct)).Title);
    }
}
