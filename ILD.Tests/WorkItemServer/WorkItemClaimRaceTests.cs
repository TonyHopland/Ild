using System.Data.Common;
using System.Text.Json;
using ILD.Tests.Fakes;
using ILD.WorkItemServer;
using ILD.WorkItemServer.Auth;
using ILD.WorkItemServer.Domain;
using ILD.WorkItemServer.Dtos;
using ILD.WorkItemServer.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.WorkItemServer;

/// <summary>
/// The server's own writes meeting an ILD's between what they read and what they write. On two connections to a
/// file-backed database, because the in-memory one the other tests use is a single connection.
/// </summary>
public sealed class WorkItemClaimRaceTests : IAsyncLifetime
{
    private static readonly Guid Gaming = Guid.NewGuid();

    private readonly TestClock _clock = new(new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc));
    private string _directory = null!;
    private string _connectionString = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _directory = Directory.CreateTempSubdirectory("ild-claim-race-").FullName;
        _connectionString = $"Data Source={Path.Combine(_directory, "workitems.db")}";
        await using var db = Context(Gaming);
        await db.Database.EnsureCreatedAsync();
        // Readers do not block the other connection's write, as on PostgreSQL.
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        db.Instances.Add(new IldInstance { Id = Gaming, Name = "Gaming PC", LastSeenAt = _clock.Now });
        await db.SaveChangesAsync(Ct);
    }

    public ValueTask DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_directory, recursive: true); } catch { /* best effort */ }
        return ValueTask.CompletedTask;
    }

    private WorkItemServerDbContext Context(Guid? ild, IInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<WorkItemServerDbContext>().UseSqlite(_connectionString);
        if (interceptor is not null) options.AddInterceptors(interceptor);
        return new(options.Options) { HistoryActor = TestActors.ServerHuman, CallerInstanceId = ild };
    }

    /// <summary>Runs <c>between</c> once, after the first read of <c>column</c>, and counts the statements that failed.</summary>
    private sealed class AfterReading(string column, Func<Task> between) : DbCommandInterceptor
    {
        private Func<Task>? _between = between;

        public int Failed { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains($"\"{column}\"") && Interlocked.Exchange(ref _between, null) is { } run) await run();
            return result;
        }

        public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            Failed++;
            return Task.CompletedTask;
        }
    }

    private async Task<string> CreateAsync(WorkItemStatus status)
    {
        await using var db = Context(Gaming);
        return (await new WorkItemService(db, _clock).CreateAsync(new CreateWorkItemRequest { Title = "raced for", ForceStatus = status }, Ct)).Id;
    }

    private async Task<WorkItemDto> ReadAsync(string id)
    {
        await using var db = Context(Gaming);
        return (await new WorkItemService(db, _clock).GetAsync(id, Ct))!;
    }

    [Fact]
    public async Task A_heartbeat_that_arrives_while_its_claim_is_judged_silent_keeps_the_claim()
    {
        var id = await CreateAsync(WorkItemStatus.Ready);
        await using var gamingDb = Context(Gaming);
        var gaming = new WorkItemService(gamingDb, _clock);
        await gaming.TransitionAsync(id, new TransitionRequest { TargetStatus = WorkItemStatus.Running }, Ct);
        _clock.Now = _clock.Now.AddMinutes(20);
        await using var sweeping = Context(null, new AfterReading("DependenciesJson", () =>
            gaming.HeartbeatAsync(new HeartbeatRequest { Held = [new HeldItemDto(id, 1)] }, Ct)));

        Assert.Equal(0, await new WorkItemService(sweeping, _clock).SweepAsync(sweeping, _clock.Now, Ct));

        Assert.True((await ReadAsync(id)).Claim.Holder!.IsYou);
    }

    [Fact]
    public async Task An_item_promoted_and_claimed_while_the_queue_is_reconciled_stays_claimed()
    {
        var id = await CreateAsync(WorkItemStatus.WorkQueue);
        await using var gamingDb = Context(Gaming);
        var gaming = new WorkItemService(gamingDb, _clock);
        await using var reconciling = Context(null, new AfterReading("DependenciesJson", async () =>
        {
            await gaming.TransitionAsync(id, new TransitionRequest { TargetStatus = WorkItemStatus.Ready }, Ct);
            await gaming.TransitionAsync(id, new TransitionRequest { TargetStatus = WorkItemStatus.Running }, Ct);
        }));

        Assert.Equal(0, await new WorkItemService(reconciling, _clock).ReconcileWorkQueueAsync(Ct));

        var item = await ReadAsync(id);
        Assert.Equal((WorkItemStatus.Running, true), (item.Status, item.Claim.Holder?.IsYou));
    }

    [Fact]
    public async Task Two_first_requests_of_an_ILD_at_the_same_time_both_go_through_without_a_database_error()
    {
        var ild = Guid.NewGuid();
        var race = new AfterReading("LastSeenAt", () => CallAsync("First", null));

        await CallAsync("Second", race);

        Assert.Equal(0, race.Failed);
        await using var db = Context(null);
        Assert.Equal("Second", (await db.Instances.SingleAsync(i => i.Id == ild, Ct)).Name);

        async Task CallAsync(string name, IInterceptor? interceptor)
        {
            await using var called = Context(null, interceptor);
            await using var services = new ServiceCollection().AddSingleton(called).BuildServiceProvider();
            var http = new DefaultHttpContext { RequestServices = services };
            http.Request.Headers[InstanceMiddleware.HeaderName] = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { id = ild, name }));
            await new InstanceMiddleware(_ => Task.CompletedTask, _clock).InvokeAsync(http);
            Assert.Equal(ild, called.CallerInstanceId);
        }
    }
}
