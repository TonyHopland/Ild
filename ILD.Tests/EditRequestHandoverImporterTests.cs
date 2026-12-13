using ILD.Core.Services.Implementations;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.WorkItemServer.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ILD.Tests;

/// <summary>The edit proposals the WorkItem server still holds become requests on Ild, once each, and are then handed back (ADR-0048).</summary>
public sealed class EditRequestHandoverImporterTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly ServiceProvider _services;

    public EditRequestHandoverImporterTests()
    {
        _services = new ServiceCollection()
            .AddSingleton(_db.ServerClient)
            .AddSingleton(_db.ServerOptions)
            .AddScoped<IRequestStore>(_ => new RequestStore(_db.Context))
            .BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private EditRequestHandoverImporter Importer()
        => new(_services.GetRequiredService<IServiceScopeFactory>(), TestActors.Instance, NullLogger<EditRequestHandoverImporter>.Instance);

    private async Task<Guid> HandOverAsync(
        string state, Guid? requester = null, bool withSnapshot = true, DateTime? createdAt = null, bool ofThisInstance = true)
    {
        var id = Guid.NewGuid();
        var asker = requester ?? Guid.NewGuid();
        if (ofThisInstance && !await _db.Context.ExternalAgentGrants.AnyAsync(g => g.Id == asker, Ct))
        {
            _db.Context.ExternalAgentGrants.Add(new ExternalAgentGrant
            {
                Id = asker, Name = "ext", TokenHash = asker.ToString(), CreatedBy = "ada", CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(1), Permissions = AgentSessions.FullGrant(),
            });
            await _db.Context.SaveChangesAsync(Ct);
        }
        _db.Server.ServerDb.EditRequestHandovers.Add(new EditRequestHandover
        {
            Id = id,
            WorkItemId = "WI-7",
            State = state,
            Payload = """{"title":"Better","rationale":"clearer"}""",
            Snapshot = withSnapshot ? """{"title":"Old","tags":[],"useExistingBranch":false}""" : null,
            RequesterKind = "grant",
            RequesterId = asker,
            RunNodeId = Guid.NewGuid(),
            Reason = state == "rejected" ? "Too vague." : null,
            CreatedAt = createdAt ?? new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc),
            DecidedAt = state == "pending" ? null : new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc),
        });
        await _db.Server.ServerDb.SaveChangesAsync(Ct);
        return id;
    }

    [Fact]
    public async Task Every_handed_over_edit_becomes_a_request_under_its_own_id_and_the_server_is_told_to_drop_them()
    {
        var pending = await HandOverAsync("pending");
        var rejected = await HandOverAsync("rejected");
        var approved = await HandOverAsync("approved");

        var count = await Importer().ImportOnceAsync(Ct);

        Assert.Equal(3, count);
        var requests = await _db.Context.Requests.AsNoTracking().ToDictionaryAsync(r => r.Id, Ct);
        Assert.Equal(new[] { pending, rejected, approved }.Order(), requests.Keys.Order());
        var request = requests[pending];
        Assert.Equal((RequestKinds.WorkItemEdit, "WI-7", "workItemEdit:WI-7", RequestStates.Pending), (request.Kind, request.WorkItemId, request.TargetKey, request.State));
        Assert.Equal("Better", RequestPayloads.WorkItemEdit.Read(request.Payload).Title);
        Assert.Equal("Old", RequestPayloads.WorkItemEditSnapshot.Read(request.Snapshot!).Title);
        Assert.Equal((RequestStates.Rejected, "Too vague."), (requests[rejected].State, requests[rejected].Reason));
        Assert.Equal(RequestStates.Approved, requests[approved].State);
        Assert.Empty(await _db.Server.ServerDb.EditRequestHandovers.ToListAsync(Ct));
    }

    [Fact]
    public async Task Running_it_twice_stores_each_request_once()
    {
        await HandOverAsync("pending");
        await HandOverAsync("stale");

        await Importer().ImportOnceAsync(Ct);
        Assert.Equal(0, await Importer().ImportOnceAsync(Ct));

        Assert.Equal(2, await _db.Context.Requests.CountAsync(Ct));
    }

    [Fact]
    public async Task A_crash_between_storing_and_acknowledging_stores_nothing_twice_when_it_runs_again()
    {
        var grant = Guid.NewGuid();
        var id = await HandOverAsync("pending", grant);
        // The first run stored the request but never acknowledged it.
        await new RequestStore(_db.Context).ImportAsync(
            [new Request
            {
                Id = id, Kind = RequestKinds.WorkItemEdit, WorkItemId = "WI-7", TargetKey = "workItemEdit:WI-7", Payload = "{}", State = RequestStates.Pending,
                RequesterKind = RequesterKinds.Grant, RequesterId = grant, CreatedAt = DateTime.UtcNow,
            }], Ct);

        await Importer().ImportOnceAsync(Ct);

        Assert.Equal(1, await _db.Context.Requests.CountAsync(Ct));
        Assert.Empty(await _db.Server.ServerDb.EditRequestHandovers.ToListAsync(Ct));
    }

    [Fact]
    public async Task A_requesters_older_pending_edit_of_one_item_is_the_one_kept_stale()
    {
        var requester = Guid.NewGuid();
        var older = await HandOverAsync("pending", requester, createdAt: new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
        var newer = await HandOverAsync("pending", requester, createdAt: new DateTime(2026, 12, 1, 11, 0, 0, DateTimeKind.Utc));

        await Importer().ImportOnceAsync(Ct);

        var states = await _db.Context.Requests.ToDictionaryAsync(r => r.Id, r => r.State, Ct);
        Assert.Equal((RequestStates.Stale, RequestStates.Pending), (states[older], states[newer]));
    }

    [Fact]
    public async Task An_edit_asked_by_another_instances_session_is_left_on_the_server_for_that_instance()
    {
        var ours = await HandOverAsync("pending");
        var theirs = await HandOverAsync("pending", ofThisInstance: false);

        await Importer().ImportOnceAsync(Ct);

        Assert.Equal(ours, Assert.Single(_db.Context.Requests).Id);
        Assert.Equal(theirs, Assert.Single(await _db.Server.ServerDb.EditRequestHandovers.ToListAsync(Ct)).Id);
    }

    [Fact]
    public async Task An_unreachable_server_leaves_everything_where_it_was_and_the_next_run_picks_it_up()
    {
        await HandOverAsync("pending");
        var client = (FakeWorkItemServerClient)_db.ServerClient;

        client.HandoverUnreachable = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => Importer().ImportOnceAsync(Ct));
        Assert.Empty(_db.Context.Requests);
        Assert.Single(await _db.Server.ServerDb.EditRequestHandovers.ToListAsync(Ct));

        client.HandoverUnreachable = false;
        await Importer().ImportOnceAsync(Ct);

        Assert.Single(_db.Context.Requests);
        Assert.Empty(await _db.Server.ServerDb.EditRequestHandovers.ToListAsync(Ct));
    }
}
