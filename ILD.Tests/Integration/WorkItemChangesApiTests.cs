using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Remote;
using ILD.Api.Services;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.Integration;

/// <summary>
/// <c>GET /api/v1/agent/workitems/changes</c> (ADR-0037): a grant waits for work items to change instead of
/// polling them, and a cursor from an earlier answer never loses a change made between two calls.
/// </summary>
public class WorkItemChangesApiTests(WorkItemChangesApiTests.Host host) : IClassFixture<WorkItemChangesApiTests.Host>
{
    // Short of the 30 seconds the calls below ask to wait, and the feed here never ends a wait just to look again.
    private static readonly TimeSpan AtOnce = TimeSpan.FromSeconds(25);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Route = "/api/v1/agent/workitems/changes";

    /// <summary>The real feed, counting the waits a watcher has begun after it read the state, so a test can make its change while one is under way.</summary>
    public sealed class WaitCountingFeed : IWorkItemChangeFeed
    {
        private readonly WorkItemChangeFeed _inner = new();
        private int _waits;

        public int Waits => Volatile.Read(ref _waits);
        public long Version => _inner.Version;
        public void Pulse() => _inner.Pulse();
        public Task PublishAsync(WorkItemChange change) => _inner.PublishAsync(change);
        public IDisposable Subscribe(Func<WorkItemChange, Task> handler) => _inner.Subscribe(handler);
        public IDisposable? TryOpenWait(string owner, int limit) => _inner.TryOpenWait(owner, limit);
        public int OpenWaits(string owner) => _inner.OpenWaits(owner);

        public Task WaitAsync(long seen, TimeSpan timeout, CancellationToken ct)
        {
            // Without its periodic look, only a pulse can answer a call before the time it asked to wait is over.
            if (timeout == WorkItemChangeWatcher.RecheckInterval) timeout = TimeSpan.FromMinutes(1);
            var wait = _inner.WaitAsync(seen, timeout, ct);
            Interlocked.Increment(ref _waits);
            return wait;
        }
    }

    public sealed class Host : IAsyncLifetime
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ild-changes-tests", Guid.NewGuid().ToString("N"));

        public Host()
        {
            // Waits woken together read at the same time, which one shared SqliteConnection does not survive.
            var database = SqliteDatabaseFile.Create(_root);
            Factory = new ApiFactory(configureServices: services =>
            {
                SqliteDatabaseFile.Use(services, database);
                services.AddSingleton<IWorkItemChangeFeed, WaitCountingFeed>();
                services.ReplaceSingleton<ILD.Core.Services.Interfaces.ILocalNameBook>(new EveryItemHasALoop());
            });
        }

        public ApiFactory Factory { get; }
        public HttpClient Operator { get; private set; } = null!;
        public Guid RepositoryId { get; private set; }

        public async ValueTask InitializeAsync()
        {
            Operator = await Factory.CreateAuthenticatedClientAsync();
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "changes-provider", Type = "forgejo", Url = "https://example.invalid", CreatedAt = DateTime.UtcNow };
            var repository = new Repository
            {
                Id = Guid.NewGuid(), Name = "repo", CloneUrl = "https://example.invalid/repo.git", RemoteProviderId = provider.Id,
                DefaultIntakeStatus = WorkItemStatus.Backlog, CreatedAt = DateTime.UtcNow,
            };
            db.AddRange(provider, repository);
            await db.SaveChangesAsync();
            RepositoryId = repository.Id;
        }

        public async ValueTask DisposeAsync()
        {
            await Factory.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    private sealed record Issued(Guid Id, string Token);

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();

    private async Task<Issued> CreateGrantAsync(string scope = "Control", ApiFactory? factory = null)
    {
        var operatorClient = factory is null ? host.Operator : await factory.CreateAuthenticatedClientAsync();
        var response = await operatorClient.PostAsJsonAsync("/api/v1/external-grants", new { name = "waiter", lifetimeMinutes = 60, permissions = GrantPresets.Of(scope) }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await ReadAsync(response);
        return new Issued(json.GetProperty("grant").GetProperty("id").GetGuid(), json.GetProperty("token").GetString()!);
    }

    private HttpClient As(Issued grant, ApiFactory? factory = null)
    {
        var client = (factory ?? host.Factory).CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", grant.Token);
        return client;
    }

    private async Task<string> CreateItemAsync()
    {
        var response = await host.Operator.PostAsJsonAsync("/api/v1/workitems",
            new { title = "watched", description = "", repositoryId = host.RepositoryId.ToString() }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await ReadAsync(response)).GetProperty("id").GetString()!;
    }

    private static string Url(string ids, string? since = null, int? waitSeconds = null)
        => $"{Route}?ids={ids}" + (since is null ? "" : $"&since={since}") + (waitSeconds is null ? "" : $"&waitSeconds={waitSeconds}");

    private async Task<(string Cursor, List<JsonElement> Changed)> WaitAsync(HttpClient client, string ids, string? since, int waitSeconds)
    {
        var response = await client.GetAsync(Url(ids, since, waitSeconds), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        return (body.GetProperty("cursor").GetString()!, body.GetProperty("changed").EnumerateArray().ToList());
    }

    private async Task<Guid> SeedRunAsync(string workItemId, Guid? nodeId = null, NodeType nodeType = NodeType.Human)
    {
        using var scope = host.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = $"changes-template-{Guid.NewGuid():N}" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = workItemId, LoopTemplateVersionId = version.Id, Status = LoopRunStatus.Running,
            StartedAt = DateTime.UtcNow, RepositoryId = host.RepositoryId,
        };
        db.AddRange(template, version, run);
        if (nodeId is { } id)
            db.Add(new LoopNode { Id = id, LoopTemplateVersionId = version.Id, NodeType = nodeType, Label = "Review", CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);
        return run.Id;
    }

    private async Task UpdateRunAsync(Guid runId, Action<LoopRun> change, params EventType[] events)
    {
        using var scope = host.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = await db.LoopRuns.FindAsync([runId], Ct);
        change(run!);
        foreach (var type in events)
            db.EventLogs.Add(new ILD.Data.Entities.EventLog { LoopRunId = runId, EventType = type, Timestamp = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);
        // As the engine does after it changes a run: the notification is what wakes a waiting call.
        await scope.ServiceProvider.GetRequiredService<ILD.Core.Services.Interfaces.IRunNotifier>().RunStateChangedAsync(runId, LoopRunStatus.Running, run!.Status);
    }

    /// <summary>Starts a wait on <paramref name="ids"/>, makes <paramref name="change"/> while it runs, and returns what it answered and how long it took after the change.</summary>
    private async Task<(JsonElement Body, TimeSpan Took)> ChangeDuringWaitAsync(HttpClient client, string ids, string cursor, Func<Task> change)
    {
        var feed = (WaitCountingFeed)host.Factory.Services.GetRequiredService<IWorkItemChangeFeed>();
        var before = feed.Waits;
        var wait = client.GetAsync(Url(ids, cursor, 30), Ct);
        while (feed.Waits == before)
        {
            Assert.False(wait.IsCompleted, "the call answered before it began to wait");
            await Task.Delay(10, Ct);
        }
        var changedAt = Stopwatch.StartNew();
        await change();
        var response = await wait;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await ReadAsync(response), changedAt.Elapsed);
    }

    [Fact]
    public async Task It_is_refused_without_a_valid_token()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Factory.CreateClient().GetAsync(Url("1"), Ct)).StatusCode);

        using var bad = host.Factory.CreateClient();
        bad.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await bad.GetAsync(Url("1"), Ct)).StatusCode);
    }

    [Fact]
    public async Task A_run_agent_token_and_the_operator_are_refused()
    {
        using var run = host.Factory.CreateClient();
        run.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.Factory.Services.IssueAgentToken());

        Assert.Equal(HttpStatusCode.Forbidden, (await run.GetAsync(Url("1"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Operator.GetAsync(Url("1"), Ct)).StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("&waitSeconds=-1")]
    [InlineData("&waitSeconds=301")]
    [InlineData("&since=not-a-cursor!")]
    public async Task A_request_outside_the_limits_or_with_a_bad_cursor_is_refused(string extra)
    {
        var client = As(await CreateGrantAsync());
        var ids = extra == "" ? "" : "1";

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"{Route}?ids={ids}{extra}", Ct)).StatusCode);
    }

    [Fact]
    public async Task More_than_fifty_ids_are_refused()
    {
        var client = As(await CreateGrantAsync());

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Url(string.Join(',', Enumerable.Range(1, 51))), Ct)).StatusCode);
    }

    [Theory]
    [InlineData("ReadOnly")]
    [InlineData("Full")]
    [InlineData("Control")]
    public async Task Every_grant_level_may_wait(string scope)
    {
        var client = As(await CreateGrantAsync(scope));
        var id = await CreateItemAsync();

        var (_, changed) = await WaitAsync(client, id, null, 0);

        Assert.Equal(id, Assert.Single(changed).GetProperty("id").GetString());
    }

    [Fact]
    public async Task Without_a_cursor_every_item_is_reported_with_its_state_and_a_cursor_is_returned()
    {
        var client = As(await CreateGrantAsync());
        var first = await CreateItemAsync();
        var second = await CreateItemAsync();

        var (cursor, changed) = await WaitAsync(client, $"{first},{second}", null, 30);

        Assert.NotEmpty(cursor);
        Assert.Equal([first, second], changed.Select(c => c.GetProperty("id").GetString()).ToArray());
        Assert.Equal("Backlog", changed[0].GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, changed[0].GetProperty("currentRunId").ValueKind);
        Assert.Equal(JsonValueKind.Null, changed[0].GetProperty("parkedNode").ValueKind);
        Assert.False(changed[0].GetProperty("deleted").GetBoolean());
    }

    [Fact]
    public async Task With_nothing_changed_it_answers_empty_at_the_timeout_with_the_same_cursor()
    {
        var client = As(await CreateGrantAsync());
        var id = await CreateItemAsync();
        var (cursor, _) = await WaitAsync(client, id, null, 0);

        var clock = Stopwatch.StartNew();
        var (again, changed) = await WaitAsync(client, id, cursor, 1);

        Assert.Empty(changed);
        Assert.Equal(cursor, again);
        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(800), AtOnce);
    }

    [Fact]
    public async Task A_status_change_during_a_wait_answers_it_within_seconds()
    {
        var grant = await CreateGrantAsync();
        var client = As(grant);
        var id = await CreateItemAsync();
        var (cursor, _) = await WaitAsync(client, id, null, 0);

        var (body, took) = await ChangeDuringWaitAsync(client, id, cursor, async () =>
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/v1/agent/workitems/{id}/queue", new { }, Ct)).StatusCode));

        var item = Assert.Single(body.GetProperty("changed").EnumerateArray());
        Assert.Equal(id, item.GetProperty("id").GetString());
        Assert.NotEqual("Backlog", item.GetProperty("status").GetString());
        Assert.NotEqual(cursor, body.GetProperty("cursor").GetString());
        Assert.True(took < AtOnce, $"answered after {took}");
    }

    [Theory]
    [InlineData(NodeType.Human)]
    [InlineData(NodeType.PR)]
    public async Task A_run_parking_on_a_Human_or_PR_node_is_answered_with_the_node(NodeType type)
    {
        var client = As(await CreateGrantAsync());
        var id = await CreateItemAsync();
        var nodeId = Guid.NewGuid();
        var runId = await SeedRunAsync(id, nodeId, type);
        var (cursor, _) = await WaitAsync(client, id, null, 0);

        var (body, took) = await ChangeDuringWaitAsync(client, id, cursor, () => UpdateRunAsync(runId,
            r => { r.Status = LoopRunStatus.WaitingHuman; r.CurrentNodeId = nodeId; }, EventType.HumanFeedbackRequested));

        var item = Assert.Single(body.GetProperty("changed").EnumerateArray());
        Assert.Equal("WaitingHuman", item.GetProperty("runStatus").GetString());
        Assert.Equal(runId, item.GetProperty("currentRunId").GetGuid());
        var parked = item.GetProperty("parkedNode");
        Assert.Equal(nodeId, parked.GetProperty("id").GetGuid());
        Assert.Equal("Review", parked.GetProperty("label").GetString());
        Assert.Equal(type.ToString(), parked.GetProperty("type").GetString());
        Assert.True(took < AtOnce, $"answered after {took}");
    }

    [Theory]
    [InlineData(LoopRunStatus.Completed, EventType.LoopRunCompleted)]
    [InlineData(LoopRunStatus.Failed, EventType.LoopRunFailed)]
    public async Task A_run_completing_or_failing_is_answered_within_seconds(LoopRunStatus end, EventType eventType)
    {
        var client = As(await CreateGrantAsync());
        var id = await CreateItemAsync();
        var runId = await SeedRunAsync(id);
        var (cursor, _) = await WaitAsync(client, id, null, 0);

        var (body, took) = await ChangeDuringWaitAsync(client, id, cursor, () => UpdateRunAsync(runId, r => r.Status = end, eventType));

        Assert.Equal(end.ToString(), Assert.Single(body.GetProperty("changed").EnumerateArray()).GetProperty("runStatus").GetString());
        Assert.True(took < AtOnce, $"answered after {took}");
    }

    [Fact]
    public async Task A_change_made_between_two_calls_is_reported_at_once_by_the_next_call()
    {
        var client = As(await CreateGrantAsync());
        var quiet = await CreateItemAsync();
        var moved = await CreateItemAsync();
        var runId = await SeedRunAsync(moved);
        var (cursor, _) = await WaitAsync(client, $"{quiet},{moved}", null, 0);

        await UpdateRunAsync(runId, r => r.IsPaused = true, EventType.RunPaused);

        var clock = Stopwatch.StartNew();
        var (next, changed) = await WaitAsync(client, $"{quiet},{moved}", cursor, 30);
        Assert.True(clock.Elapsed < AtOnce);
        var item = Assert.Single(changed);
        Assert.Equal(moved, item.GetProperty("id").GetString());
        Assert.True(item.GetProperty("isPaused").GetBoolean());
        Assert.Empty((await WaitAsync(client, $"{quiet},{moved}", next, 1)).Changed);
    }

    [Fact]
    public async Task A_change_that_was_undone_between_two_calls_is_still_reported()
    {
        var client = As(await CreateGrantAsync());
        var id = await CreateItemAsync();
        var runId = await SeedRunAsync(id);
        var (cursor, _) = await WaitAsync(client, id, null, 0);

        await UpdateRunAsync(runId, r => r.IsPaused = true, EventType.RunPaused);
        await UpdateRunAsync(runId, r => r.IsPaused = false, EventType.RunResumed);

        var (_, changed) = await WaitAsync(client, id, cursor, 30);
        Assert.Equal(id, Assert.Single(changed).GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_sixth_open_wait_of_one_grant_is_refused_and_one_that_ended_frees_its_place()
    {
        var grant = await CreateGrantAsync();
        var client = As(grant);
        var id = await CreateItemAsync();
        var (cursor, _) = await WaitAsync(client, id, null, 0);
        var signal = host.Factory.Services.GetRequiredService<IWorkItemChangeFeed>();

        // One at a time, each seen to be open before the next starts, so the call after the loop is the sixth.
        var open = new List<Task<HttpResponseMessage>>();
        for (var n = 1; n <= WorkItemChangeWatcher.MaxOpenWaitsPerGrant; n++)
        {
            open.Add(client.GetAsync(Url(id, cursor, 30), Ct));
            while (signal.OpenWaits(grant.Id.ToString()) < n)
            {
                Assert.False(open[^1].IsCompleted, "a wait ended before it was open");
                await Task.Delay(20, Ct);
            }
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync(Url(id, cursor, 1), Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/v1/agent/workitems/{id}/queue", new { }, Ct)).StatusCode);
        foreach (var wait in open)
            Assert.Equal(HttpStatusCode.OK, (await wait).StatusCode);
        Assert.Equal(0, signal.OpenWaits(grant.Id.ToString()));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Url(id, cursor, 0), Ct)).StatusCode);
    }

    [Fact]
    public void A_wait_is_given_back_once_and_the_limit_is_per_owner()
    {
        var signal = new WorkItemChangeFeed();
        var held = Enumerable.Range(0, 2).Select(_ => signal.TryOpenWait("a", 2)).ToList();

        Assert.All(held, Assert.NotNull);
        Assert.Null(signal.TryOpenWait("a", 2));
        Assert.NotNull(signal.TryOpenWait("b", 2));
        Assert.Equal(2, signal.OpenWaits("a"));

        held[0]!.Dispose();
        held[0]!.Dispose();
        Assert.Equal(1, signal.OpenWaits("a"));
        Assert.NotNull(signal.TryOpenWait("a", 2));
    }

    [Fact]
    public async Task A_deleted_item_is_reported_as_deleted()
    {
        var grant = await CreateGrantAsync();
        var client = As(grant);
        var created = await client.PostAsJsonAsync("/api/v1/agent/workitems",
            new { title = "mine", description = "", repositoryId = host.RepositoryId.ToString() }, Ct);
        var id = (await ReadAsync(created)).GetProperty("id").GetString()!;
        var (cursor, _) = await WaitAsync(client, id, null, 0);

        var (body, _) = await ChangeDuringWaitAsync(client, id, cursor, async () =>
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/agent/workitems/{id}", Ct)).StatusCode));

        var item = Assert.Single(body.GetProperty("changed").EnumerateArray());
        Assert.True(item.GetProperty("deleted").GetBoolean());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("status").ValueKind);
    }

    [Fact]
    public async Task A_wait_writes_one_audit_entry_and_spends_one_request_of_the_budget()
    {
        await using var factory = new ApiFactory(new Dictionary<string, string?>
        {
            [ILD.Api.Authentication.ExternalAgentRateLimit.EnvVar] = "2",
        });
        var grant = await CreateGrantAsync(factory: factory);
        var client = As(grant, factory);

        var wait = await client.GetAsync(Url("1", null, 1), Ct);
        Assert.Equal(HttpStatusCode.OK, wait.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/agent/repositories", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("/api/v1/agent/repositories", Ct)).StatusCode);

        var detail = await ReadAsync(await (await factory.CreateAuthenticatedClientAsync()).GetAsync($"/api/v1/external-grants/{grant.Id}", Ct));
        var entry = Assert.Single(detail.GetProperty("activity").EnumerateArray(), a => a.GetProperty("path").GetString()!.Contains("workitems/changes"));
        Assert.Equal(200, entry.GetProperty("statusCode").GetInt32());
    }

    [Fact]
    public async Task The_discovery_document_describes_the_wait()
    {
        var body = await host.Factory.CreateClient().GetStringAsync("/api/v1/agent/_about", Ct);

        Assert.Contains("workitems/changes", body);
        Assert.Contains("waitSeconds", body);
        Assert.Contains("parkedNode", body);
    }
}
