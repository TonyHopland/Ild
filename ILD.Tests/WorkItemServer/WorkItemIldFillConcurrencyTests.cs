using System.Data.Common;
using ILD.WorkItemServer;
using ILD.WorkItemServer.Domain;
using ILD.WorkItemServer.Dtos;
using ILD.WorkItemServer.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ILD.Tests.WorkItemServer;

/// <summary>
/// The fill of an item's Ild block and an update of the same item at the same moment. A file-backed database on two
/// connections, because the shared in-memory database the other tests use is a single connection.
/// </summary>
public sealed class WorkItemIldFillConcurrencyTests : IAsyncLifetime
{
    private const string Address = "example.com/owner/repo";

    private string _directory = null!;
    private string _connectionString = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _directory = Directory.CreateTempSubdirectory("ild-block-fill-").FullName;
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

    private static WorkItemService Service(WorkItemServerDbContext db) => new(db, TimeProvider.System);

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

    private static WorkItemPermissionsDto All(WorkItemPermissionState state)
        => new() { OpenPr = state, Merge = state, PrComments = state, IssueComments = state, CreateWorkItems = state };

    private static IldDefaultDto[] Fill(string id)
        => [new() { Id = id, Ild = new IldBlockDto { Version = 3, Permissions = All(WorkItemPermissionState.Ask), RepositoryAddress = Address } }];

    private async Task<string> CreateAsync()
    {
        await using var db = NewContext();
        return (await Service(db).CreateAsync(new CreateWorkItemRequest { Title = "raced for", RepositoryId = Guid.NewGuid() }, Ct)).Id;
    }

    private async Task<IldBlockDto?> StoredAsync(string id)
    {
        await using var db = NewContext();
        return (await Service(db).GetAsync(id, Ct))!.Ild;
    }

    [Fact]
    public async Task Permissions_a_person_sets_while_the_block_is_filled_stay_and_only_the_address_is_added()
    {
        var id = await CreateAsync();
        await using var personsContext = NewContext();
        await using var fillingContext = NewContext(new AfterFirstRead(() => Service(personsContext).UpdateAsync(
            id, new UpdateWorkItemRequest { Ild = new IldBlockDto { Version = 2, Permissions = All(WorkItemPermissionState.Allow) } }, Ct)));

        Assert.Equal(1, await Service(fillingContext).WriteIldDefaultsAsync(Fill(id), Ct));

        var stored = await StoredAsync(id);
        Assert.Equal((WorkItemPermissionState.Allow, Address), (stored!.Permissions!.Merge, stored.RepositoryAddress));
    }

    [Fact]
    public async Task An_address_is_not_filled_in_once_the_item_has_another_repository_than_expected()
    {
        var id = await CreateAsync();
        await using var changingContext = NewContext();
        var expected = (await Service(changingContext).GetAsync(id, Ct))!.RepositoryId;
        await using var fillingContext = NewContext(new AfterFirstRead(() => Service(changingContext).UpdateAsync(
            id, new UpdateWorkItemRequest { RepositoryId = Guid.NewGuid() }, Ct)));
        var fill = new IldDefaultDto { Id = id, Ild = new IldBlockDto { Version = 3, RepositoryAddress = Address }, ExpectedRepositoryId = expected };

        Assert.Equal(0, await Service(fillingContext).WriteIldDefaultsAsync([fill], Ct));

        Assert.Null(await StoredAsync(id));
    }

    [Fact]
    public async Task An_address_filled_while_the_repository_changes_does_not_stay_on_the_item()
    {
        var id = await CreateAsync();
        await using var fillingContext = NewContext();
        fillingContext.Database.SetCommandTimeout(1);
        Exception? refused = null;
        await using var changingContext = NewContext(new AfterFirstRead(async () =>
            refused = await Record.ExceptionAsync(() => Service(fillingContext).WriteIldDefaultsAsync(Fill(id), Ct))));

        await Service(changingContext).UpdateAsync(id, new UpdateWorkItemRequest { RepositoryId = Guid.NewGuid() }, Ct);

        Assert.IsAssignableFrom<DbException>(refused);
        Assert.Null((await StoredAsync(id))?.RepositoryAddress);
    }
}
