using ILD.Core.Services.Remote;

using ILD.WorkItemServer;
using ILD.WorkItemServer.Attachments;
using ILD.WorkItemServer.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ILD.Tests;

/// <summary>
/// Bundles a real <see cref="WorkItemService"/> backed by a private
/// in-memory SQLite database and a <see cref="FakeWorkItemServerClient"/>
/// that delegates to it. Tests that exercise the remote-backed
/// WorkItemManager hold one of these for the lifetime of the test.
/// </summary>
public sealed class FakeWorkItemServerHarness : IDisposable
{
    private readonly SqliteConnection _connection;
    public WorkItemServerDbContext ServerDb { get; }
    public IWorkItemService Service { get; }
    public IWorkItemAttachmentService Attachments { get; }
    public IWorkItemServerClient Client { get; }

    /// <summary>Puts an item where a live run a test seeds without a claim belongs, as an ILD from before claims left it.</summary>
    public async Task PutFromBeforeClaimsAsync(string id, RemoteWorkItemStatus status)
    {
        await ServerDb.WorkItems.Where(w => w.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(w => w.Status, (ILD.WorkItemServer.Domain.WorkItemStatus)(int)status)
            .SetProperty(w => w.ClaimNumber, 0)
            .SetProperty(w => w.LastInstanceId, (Guid?)null));
        ServerDb.ChangeTracker.Clear();
    }
    public IWorkItemServerOptionsResolver Options { get; } = new StubWorkItemServerOptionsResolver();

    /// <param name="limits">
    /// What the attachment service enforces; by default what the server itself
    /// would read from the process environment.
    /// </param>
    public FakeWorkItemServerHarness(TimeProvider? clock = null, AttachmentLimits? limits = null)
    {
        _connection = SqliteSchemaTemplate<WorkItemServerDbContext>.OpenCopy(options => new WorkItemServerDbContext(options));
        var opts = new DbContextOptionsBuilder<WorkItemServerDbContext>()
            .UseSqlite(_connection)
            .Options;
        // Tests that seed through the service directly act as the test user; a call
        // through the client replaces it with the actor that call names.
        ServerDb = new WorkItemServerDbContext(opts, clock ?? TimeProvider.System) { HistoryActor = TestActors.ServerHuman };
        Service = new WorkItemService(ServerDb, clock ?? TimeProvider.System);
        Attachments = new WorkItemAttachmentService(
            ServerDb, limits ?? AttachmentLimits.FromEnvironment(), clock ?? TimeProvider.System);
        Client = new FakeWorkItemServerClient(ServerDb, Service, Attachments);
    }

    public void Dispose()
    {
        ServerDb.Dispose();
        _connection.Dispose();
    }
}
