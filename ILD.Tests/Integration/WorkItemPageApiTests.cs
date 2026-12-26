using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.WorkItemServer.Dtos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using WiStatus = ILD.WorkItemServer.Domain.WorkItemStatus;

namespace ILD.Tests.Integration;

/// <summary>
/// The taskboard's server-side listing: one status column's page with its total
/// under a search, repository and all-tags filter, the per-status counts under
/// the same filter, and every tag in use. Items are seeded straight into the
/// WorkItem server so creation times and ids are exact.
/// </summary>
// A host per test: the tests page and count every work item on the host's board.
public class WorkItemPageApiTests
{
    private static readonly string[] StatusNames =
        ["Backlog", "WorkQueue", "Ready", "Running", "HumanFeedback", "WaitingForIld", "Done"];

    private static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private sealed class RecordingDefaultsWriter : ILD.Core.Services.Implementations.IWorkItemDefaultsWriter
    {
        public List<string> Ids { get; } = [];
        public int Calls { get; private set; }

        public void Enqueue(ILD.Core.Services.Remote.WorkItemServerOptions opts, ILD.Core.Services.Remote.WorkItemActor actor, IReadOnlyList<ILD.Core.Services.Remote.RemoteIldDefault> items)
        {
            Calls++;
            Ids.AddRange(items.Select(i => i.Id));
        }
    }

    private sealed class Host : IAsyncDisposable
    {
        public FakeWorkItemServerHarness Server { get; } = new();
        public ApiFactory Factory { get; }
        public HttpClient Human { get; private set; } = null!;
        public RecordingDefaultsWriter Defaults { get; } = new();

        public Host()
        {
            // Records what a read hands over instead of writing it: the fake server shares one context, which a write in the background would race.
            Factory = new ApiFactory(configureServices: services =>
            {
                services.ReplaceSingleton(Server.Client);
                services.ReplaceSingleton<ILD.Core.Services.Interfaces.ILocalNameBook>(new EveryItemHasALoop());
                services.ReplaceSingleton<ILD.Core.Services.Implementations.IWorkItemDefaultsWriter>(Defaults);
            });
        }

        public async Task<Host> StartAsync()
        {
            Human = await Factory.CreateAuthenticatedClientAsync();
            return this;
        }

        public HttpClient Agent()
        {
            var client = Factory.CreateClient();
            var token = Factory.Services.IssueAgentToken();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        public async Task<string> SeedAsync(
            string title,
            WiStatus status = WiStatus.Backlog,
            DateTime? createdAt = null,
            string[]? tags = null,
            Guid? repositoryId = null,
            string? description = null,
            string? id = null,
            Guid? createdByLoopRunId = null,
            double? priority = null,
            string[]? dependencies = null)
        {
            var dto = await Server.Service.CreateAsync(new CreateWorkItemRequest
            {
                Title = title,
                Description = description,
                Tags = tags ?? Array.Empty<string>(),
                ForceStatus = status,
                RepositoryId = repositoryId,
                CreatedByLoopRunId = createdByLoopRunId,
                Dependencies = dependencies,
            }, TestContext.Current.CancellationToken);

            var entity = await Server.ServerDb.WorkItems.FirstAsync(w => w.Id == dto.Id, TestContext.Current.CancellationToken);
            entity.CreatedAt = createdAt ?? Epoch;
            entity.UpdatedAt = createdAt ?? Epoch;
            if (id is not null) entity.Id = id;
            if (priority is not null) entity.Priority = priority.Value;
            await Server.ServerDb.SaveChangesAsync(TestContext.Current.CancellationToken);
            EndSeedRequestLikeTheServersPerRequestContext();
            return entity.Id;
        }

        private void EndSeedRequestLikeTheServersPerRequestContext() => Server.ServerDb.ChangeTracker.Clear();

        /// <summary>A run of <paramref name="workItemId"/> that names <paramref name="createdByLoopRunId"/> as the item's creator.</summary>
        public async Task SeedRunAsync(string workItemId, LoopRunStatus status, Guid? createdByLoopRunId)
        {
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var template = new LoopTemplate { Id = Guid.NewGuid(), Name = $"page-{Guid.NewGuid():N}" };
            var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = Epoch };
            db.LoopTemplates.Add(template);
            db.LoopTemplateVersions.Add(version);
            db.LoopRuns.Add(new LoopRun
            {
                Id = Guid.NewGuid(),
                WorkItemId = workItemId,
                LoopTemplateVersionId = version.Id,
                Status = status,
                StartedAt = Epoch,
                CreatedByLoopRunId = createdByLoopRunId,
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            await Factory.DisposeAsync();
            Server.Dispose();
        }
    }

    private static async Task<Host> StartHostAsync() => await new Host().StartAsync();

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
    {
        var resp = await client.GetAsync(path, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<(string[] Ids, int Total)> GetPageAsync(HttpClient client, string query)
    {
        var page = await GetJsonAsync(client, $"/api/v1/workitems/page?{query}");
        var ids = page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToArray();
        return (ids, page.GetProperty("total").GetInt32());
    }

    /// <summary>Every id of a filter, fetched page by page the way the board's Load more does.</summary>
    private static async Task<List<string>> PageThroughAsync(HttpClient client, string filter, int take)
    {
        var all = new List<string>();
        for (var skip = 0; ; skip += take)
        {
            var (ids, total) = await GetPageAsync(client, $"{filter}&skip={skip}&take={take}");
            all.AddRange(ids);
            if (ids.Length == 0 || skip + take >= total) return all;
        }
    }

    [Fact]
    public async Task A_page_of_items_without_permissions_reads_as_the_defaults_and_writes_nothing_itself()
    {
        await using var host = await StartHostAsync();
        var ids = new List<string>();
        for (var i = 0; i < 40; i++) ids.Add(await host.SeedAsync($"bare {i}", createdAt: Epoch.AddHours(i)));

        var page = await GetJsonAsync(host.Human, "/api/v1/workitems/page?status=Backlog&skip=0&take=40");

        Assert.Equal(40, page.GetProperty("items").GetArrayLength());
        Assert.All(page.GetProperty("items").EnumerateArray(), i => Assert.Equal("ask", i.GetProperty("permissions").GetProperty("merge").GetString()));
        Assert.Equal(1, host.Defaults.Calls);
        Assert.Equal(ids.Order().ToList(), host.Defaults.Ids.Order().ToList());
        var stored = await host.Server.ServerDb.WorkItems.AsNoTracking().Where(w => ids.Contains(w.Id)).ToListAsync(TestContext.Current.CancellationToken);
        Assert.All(stored, w => Assert.Null(w.IldJson));
        Assert.All(stored, w => Assert.Equal(Epoch.AddHours(ids.IndexOf(w.Id)), w.UpdatedAt));
    }

    [Fact]
    public async Task Paging_a_status_reaches_every_item_once_in_board_order_with_ties_broken_by_id()
    {
        await using var host = await StartHostAsync();
        // More than the 100 the plain list returns, created oldest to newest so
        // newest-first would read them backwards, fifteen to an order value so
        // the id decides inside each group and across page edges: "2" before
        // "12" before "102", where a string comparison would not.
        var backlog = new List<(string Id, double Priority)>();
        for (var i = 0; i < 150; i++)
        {
            var priority = i % 10 - 4.5;
            backlog.Add((await host.SeedAsync($"backlog {i}", createdAt: Epoch.AddHours(i), priority: priority), priority));
        }
        for (var i = 0; i < 30; i++)
            await host.SeedAsync($"done {i}", WiStatus.Done, createdAt: Epoch.AddDays(30).AddHours(i), priority: -100 + i);

        var expected = backlog
            .OrderBy(b => b.Priority)
            .ThenBy(b => b.Id.Length)
            .ThenBy(b => b.Id, StringComparer.Ordinal)
            .Select(b => b.Id)
            .ToList();

        var paged = await PageThroughAsync(host.Human, "status=Backlog", take: 7);

        Assert.Equal(expected, paged);
        var page = await GetJsonAsync(host.Human, "/api/v1/workitems/page?status=Backlog&skip=0&take=7");
        Assert.Equal(150, page.GetProperty("total").GetInt32());
        var first = page.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(expected.Take(7), first.Select(i => i.GetProperty("id").GetString()));
        Assert.All(first, i => Assert.Equal(-4.5, i.GetProperty("priority").GetDouble()));
    }

    [Fact]
    public async Task Paging_several_statuses_reaches_every_item_of_each_once_in_one_board_order()
    {
        await using var host = await StartHostAsync();
        var queue = new List<(string Id, double Priority, WiStatus Status)>();
        for (var i = 0; i < 40; i++)
        {
            var priority = i % 8 - 3.5;
            var status = i % 3 == 0 ? WiStatus.Ready : WiStatus.WorkQueue;
            queue.Add((await host.SeedAsync($"queued {i}", status, createdAt: Epoch.AddHours(i), priority: priority), priority, status));
        }
        await host.SeedAsync("backlog", priority: -10);
        await host.SeedAsync("running", WiStatus.Running, priority: -10);
        var ordered = queue
            .OrderBy(q => q.Priority)
            .ThenBy(q => q.Id.Length)
            .ThenBy(q => q.Id, StringComparer.Ordinal)
            .ToList();
        var expected = ordered.Select(q => q.Id).ToList();

        Assert.Equal(expected, await PageThroughAsync(host.Human, "status=WorkQueue&status=Ready", take: 7));
        Assert.Equal(expected, await PageThroughAsync(host.Human, "status=ready&status=WorkQueue&status=Ready", take: 40));
        Assert.Equal(40, (await GetPageAsync(host.Human, "status=Ready&status=WorkQueue&skip=0&take=5")).Total);

        var (queuedOnly, queuedTotal) = await GetPageAsync(host.Human, "status=WorkQueue&take=100");
        Assert.Equal(ordered.Where(q => q.Status == WiStatus.WorkQueue).Select(q => q.Id), queuedOnly);
        Assert.Equal(26, queuedTotal);

        foreach (var refused in new[] { "status=WorkQueue&status=NotAStatus", "status=NotAStatus&status=Ready", "status=Ready&status=99" })
        {
            var resp = await host.Human.GetAsync($"/api/v1/workitems/page?{refused}", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }
    }

    [Fact]
    public async Task A_card_reordered_between_neighbours_of_the_other_status_keeps_its_status_and_takes_its_place()
    {
        await using var host = await StartHostAsync();
        var q1 = await host.SeedAsync("q1", WiStatus.WorkQueue, priority: 0);
        var r1 = await host.SeedAsync("r1", WiStatus.Ready, priority: 1);
        var q2 = await host.SeedAsync("q2", WiStatus.WorkQueue, priority: 2);
        var r2 = await host.SeedAsync("r2", WiStatus.Ready, priority: 3);
        const string column = "status=WorkQueue&status=Ready";

        var ready = await ReorderAsync(host.Human, r2, new { aboveId = q1, belowId = r1 });

        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        var readyView = JsonDocument.Parse(await ready.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal("Ready", readyView.GetProperty("status").GetString());
        Assert.Equal([q1, r2, r1, q2], (await GetPageAsync(host.Human, column)).Ids);

        var queued = await ReorderAsync(host.Human, q2, new { aboveId = r2, belowId = r1 });

        Assert.Equal(HttpStatusCode.OK, queued.StatusCode);
        var queuedView = JsonDocument.Parse(await queued.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal("WorkQueue", queuedView.GetProperty("status").GetString());
        Assert.Equal([q1, r2, q2, r1], (await GetPageAsync(host.Human, column)).Ids);
        Assert.Equal([q1, q2], (await GetPageAsync(host.Human, "status=WorkQueue")).Ids);
        Assert.Equal([r2, r1], (await GetPageAsync(host.Human, "status=Ready")).Ids);
    }

    [Fact]
    public async Task A_backlog_card_dropped_in_the_work_queue_column_is_queued_ready_or_waiting_at_its_drop_spot()
    {
        await using var host = await StartHostAsync();
        var open = await host.SeedAsync("open dependency", WiStatus.Running, priority: -50);
        var done = await host.SeedAsync("done dependency", WiStatus.Done, priority: -40);
        var q = await host.SeedAsync("q", WiStatus.WorkQueue, priority: 0);
        var r = await host.SeedAsync("r", WiStatus.Ready, priority: 1);
        var free = await host.SeedAsync("free", priority: 5, dependencies: [done]);
        var blocked = await host.SeedAsync("blocked", priority: 6, dependencies: [open]);

        var freeDrop = await ReorderAsync(host.Human, free, new { aboveId = q, belowId = r, targetStatus = "WorkQueue" });
        var blockedDrop = await ReorderAsync(host.Human, blocked, new { aboveId = free, belowId = r, targetStatus = "WorkQueue" });

        Assert.Equal(HttpStatusCode.OK, freeDrop.StatusCode);
        Assert.Equal(HttpStatusCode.OK, blockedDrop.StatusCode);
        Assert.Equal([q, free, blocked, r], (await GetPageAsync(host.Human, "status=WorkQueue&status=Ready")).Ids);
        Assert.Equal([free, r], (await GetPageAsync(host.Human, "status=Ready")).Ids);
        Assert.Equal([q, blocked], (await GetPageAsync(host.Human, "status=WorkQueue")).Ids);
        Assert.Empty((await GetPageAsync(host.Human, "status=Backlog")).Ids);
    }

    private static Task<HttpResponseMessage> ReorderAsync(HttpClient client, string id, object body)
        => client.PostAsync($"/api/v1/workitems/{id}/reorder", System.Net.Http.Json.JsonContent.Create(body), TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_card_dropped_in_another_column_moves_and_lands_in_place_in_one_request()
    {
        await using var host = await StartHostAsync();
        var a = await host.SeedAsync("a", WiStatus.Ready, priority: 0);
        var b = await host.SeedAsync("b", WiStatus.Ready, priority: 1);
        var x = await host.SeedAsync("x", priority: 5);
        var y = await host.SeedAsync("y", priority: 6);

        var resp = await ReorderAsync(host.Human, x, new { aboveId = a, belowId = b, targetStatus = "Ready" });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var view = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal("Ready", view.GetProperty("status").GetString());
        Assert.Equal([a, x, b], (await GetPageAsync(host.Human, "status=Ready")).Ids);
        Assert.Equal([y], (await GetPageAsync(host.Human, "status=Backlog")).Ids);

        Assert.Equal(HttpStatusCode.BadRequest, (await ReorderAsync(host.Human, y, new { aboveId = a, targetStatus = "Sideways" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ReorderAsync(host.Human, y, new { aboveId = a, targetStatus = "Running" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ReorderAsync(host.Human, y, new { aboveId = "999", targetStatus = "Ready" })).StatusCode);
        Assert.Equal([a, x, b], (await GetPageAsync(host.Human, "status=Ready")).Ids);
        Assert.Equal([y], (await GetPageAsync(host.Human, "status=Backlog")).Ids);
    }

    [Fact]
    public async Task A_person_marks_an_item_done_from_the_menu_or_by_a_drop_and_cannot_make_one_wait_for_ILD()
    {
        await using var host = await StartHostAsync();
        var picked = await host.SeedAsync("picked");
        var dropped = await host.SeedAsync("dropped");
        var other = await host.SeedAsync("other");
        Task<HttpResponseMessage> PickAsync(string id, string targetStatus) => host.Human.PostAsync($"/api/v1/workitems/{id}/transition",
            System.Net.Http.Json.JsonContent.Create(new { targetStatus }), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, (await PickAsync(picked, "Done")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ReorderAsync(host.Human, dropped, new { aboveId = picked, targetStatus = "Done" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PickAsync(other, "WaitingForIld")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ReorderAsync(host.Human, other, new { aboveId = picked, targetStatus = "WaitingForIld" })).StatusCode);

        Assert.Equal([dropped, picked], (await GetPageAsync(host.Human, "status=Done")).Ids);
        Assert.Equal([other], (await GetPageAsync(host.Human, "status=Backlog")).Ids);
    }

    [Fact]
    public async Task Reorder_places_the_card_between_its_drop_neighbours_and_refuses_what_it_cannot_place()
    {
        await using var host = await StartHostAsync();
        var a = await host.SeedAsync("a", priority: 0);
        var b = await host.SeedAsync("b", priority: 1);
        var c = await host.SeedAsync("c", priority: 2);
        await host.SeedAsync("done", WiStatus.Done, priority: 1.5);

        Assert.Equal(HttpStatusCode.Unauthorized, (await ReorderAsync(host.Factory.CreateClient(), c, new { aboveId = a, belowId = b })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ReorderAsync(host.Human, "999", new { aboveId = a })).StatusCode);
        foreach (var refused in new object[]
        {
            new { },
            new { aboveId = c },
            new { belowId = c },
            new { aboveId = "999" },
            new { belowId = "999" },
            new { aboveId = a, belowId = "999" },
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await ReorderAsync(host.Human, c, refused)).StatusCode);
        Assert.Equal([a, b, c], (await GetPageAsync(host.Human, "status=Backlog")).Ids);

        var resp = await ReorderAsync(host.Human, c, new { aboveId = a, belowId = b });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var view = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal(c, view.GetProperty("id").GetString());
        var priority = view.GetProperty("priority").GetDouble();
        Assert.True(priority is > 0 and < 1, $"priority {priority}");
        Assert.Equal([a, c, b], (await GetPageAsync(host.Human, "status=Backlog")).Ids);
    }

    [Fact]
    public async Task Search_matches_title_description_or_id_each_on_its_own_case_insensitively()
    {
        await using var host = await StartHostAsync();
        var oldest = await host.SeedAsync("Forgotten chore", createdAt: Epoch, id: "wi-old-7f3a");
        for (var i = 0; i < 25; i++)
            await host.SeedAsync($"newer {i}", createdAt: Epoch.AddDays(1 + i));
        var byTitle = await host.SeedAsync("Fix Login page", createdAt: Epoch.AddDays(40));
        var byDescription = await host.SeedAsync("Session work", createdAt: Epoch.AddDays(41), description: "the LOGIN flow drops tokens");
        await host.SeedAsync("Ends in alpha", createdAt: Epoch.AddDays(42), description: "beta starts here");
        await host.SeedAsync("Login in Done", WiStatus.Done, createdAt: Epoch.AddDays(43));

        var (byId, byIdTotal) = await GetPageAsync(host.Human, "status=Backlog&search=OLD-7F3A&skip=0&take=20");
        Assert.Equal([oldest], byId);
        Assert.Equal(1, byIdTotal);

        var (login, loginTotal) = await GetPageAsync(host.Human, "status=Backlog&search=%20%20login%20&skip=0&take=20");
        Assert.Equal([byDescription, byTitle], login);
        Assert.Equal(2, loginTotal);

        var (acrossFields, acrossTotal) = await GetPageAsync(host.Human, "status=Backlog&search=alpha%20beta&skip=0&take=20");
        Assert.Empty(acrossFields);
        Assert.Equal(0, acrossTotal);

        var (_, blankTotal) = await GetPageAsync(host.Human, "status=Backlog&search=%20%20&skip=0&take=20");
        Assert.Equal(29, blankTotal);
    }

    [Fact]
    public async Task Tags_require_every_requested_tag_and_combine_with_repository_and_status()
    {
        await using var host = await StartHostAsync();
        var repoA = Guid.NewGuid();
        var repoB = Guid.NewGuid();
        var both = await host.SeedAsync("both", createdAt: Epoch.AddDays(1), tags: ["Frontend", "urgent"], repositoryId: repoA);
        var frontendOnly = await host.SeedAsync("frontend only", createdAt: Epoch.AddDays(2), tags: ["frontend"], repositoryId: repoA);
        await host.SeedAsync("urgent only", createdAt: Epoch.AddDays(3), tags: ["urgent"], repositoryId: repoA);
        await host.SeedAsync("untagged", createdAt: Epoch.AddDays(4), repositoryId: repoA);
        var otherRepo = await host.SeedAsync("both, other repo", createdAt: Epoch.AddDays(5), tags: ["frontend", "urgent"], repositoryId: repoB);
        await host.SeedAsync("both, done", WiStatus.Done, createdAt: Epoch.AddDays(6), tags: ["frontend", "urgent"], repositoryId: repoA);

        var (allTags, allTotal) = await GetPageAsync(host.Human, "status=Backlog&tags=frontend&tags=URGENT&skip=0&take=20");
        Assert.Equal([otherRepo, both], allTags);
        Assert.Equal(2, allTotal);

        var (blankIgnored, _) = await GetPageAsync(host.Human, $"status=Backlog&repositoryId={repoA}&tags=frontend&tags=%20&skip=0&take=20");
        Assert.Equal([frontendOnly, both], blankIgnored);

        var (narrowed, narrowedTotal) = await GetPageAsync(host.Human, $"status=Backlog&repositoryId={repoA}&tags=frontend&tags=urgent&skip=0&take=20");
        Assert.Equal([both], narrowed);
        Assert.Equal(1, narrowedTotal);
    }

    [Fact]
    public async Task Page_items_have_the_shape_of_the_plain_list_which_stays_a_bare_array()
    {
        await using var host = await StartHostAsync();
        var repo = Guid.NewGuid();
        await host.SeedAsync("one", createdAt: Epoch.AddDays(1), tags: ["a"], repositoryId: repo, description: "first");
        await host.SeedAsync("two", WiStatus.Ready, createdAt: Epoch.AddDays(2));
        await host.SeedAsync("three", createdAt: Epoch.AddDays(3));

        var plain = await GetJsonAsync(host.Human, "/api/v1/workitems?status=Backlog");
        var page = await GetJsonAsync(host.Human, "/api/v1/workitems/page?status=Backlog");

        Assert.Equal(JsonValueKind.Array, plain.ValueKind);
        Assert.Equal(
            plain.EnumerateArray().Select(i => i.GetRawText()),
            page.GetProperty("items").EnumerateArray().Select(i => i.GetRawText()));
        Assert.Equal(2, page.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Paging_parameters_are_clamped_and_unparseable_filters_refused()
    {
        await using var host = await StartHostAsync();
        for (var i = 0; i < 499; i++)
            await host.SeedAsync($"backlog {i}", createdAt: Epoch.AddMinutes(i));
        await host.SeedAsync("ready", WiStatus.Ready, createdAt: Epoch.AddMinutes(600));
        await host.SeedAsync("done", WiStatus.Done, createdAt: Epoch.AddMinutes(601));

        var (defaultTake, total) = await GetPageAsync(host.Human, "status=Backlog&take=0");
        Assert.Equal(100, defaultTake.Length);
        Assert.Equal(499, total);

        var (capped, _) = await GetPageAsync(host.Human, "take=1000");
        Assert.Equal(500, capped.Length);

        var (negativeSkip, _) = await GetPageAsync(host.Human, "status=Backlog&skip=-5&take=3");
        var (fromStart, _) = await GetPageAsync(host.Human, "status=Backlog&skip=0&take=3");
        Assert.Equal(fromStart, negativeSkip);

        foreach (var refused in new[]
        {
            "/api/v1/workitems/page?status=NotAStatus",
            "/api/v1/workitems/page?status=99",
            "/api/v1/workitems/page?repositoryId=not-a-guid",
            "/api/v1/workitems/counts?repositoryId=not-a-guid",
        })
        {
            var resp = await host.Human.GetAsync(refused, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        var plain = await GetJsonAsync(host.Human, "/api/v1/workitems?status=NotAStatus&repositoryId=not-a-guid&take=500");
        Assert.Equal(500, plain.GetArrayLength());
    }

    [Fact]
    public async Task Counts_have_every_status_and_match_the_page_totals_under_the_same_filter()
    {
        await using var host = await StartHostAsync();
        var repo = Guid.NewGuid();
        await host.SeedAsync("a", createdAt: Epoch.AddDays(1), tags: ["x"], repositoryId: repo);
        await host.SeedAsync("b", createdAt: Epoch.AddDays(2), tags: ["x", "y"], repositoryId: repo, description: "needle");
        await host.SeedAsync("c", WiStatus.Ready, createdAt: Epoch.AddDays(3), tags: ["x", "y"], repositoryId: repo, description: "needle");
        await host.SeedAsync("d", WiStatus.Done, createdAt: Epoch.AddDays(4), tags: ["x", "y"], repositoryId: repo, description: "NEEDLE");
        await host.SeedAsync("e", WiStatus.Done, createdAt: Epoch.AddDays(5), tags: ["x", "y"], description: "needle");
        await host.SeedAsync("f", WiStatus.Running, createdAt: Epoch.AddDays(6), tags: ["y"], repositoryId: repo, description: "needle");

        var filter = $"repositoryId={repo}&search=needle&tags=x&tags=y";
        var counts = await GetJsonAsync(host.Human, $"/api/v1/workitems/counts?{filter}");

        Assert.Equal(
            StatusNames.Append("cannotStart").Append("waitingElsewhere").OrderBy(n => n, StringComparer.Ordinal),
            counts.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
        foreach (var status in StatusNames)
        {
            var (_, total) = await GetPageAsync(host.Human, $"status={status}&{filter}");
            Assert.Equal(total, counts.GetProperty(status).GetInt32());
        }
        Assert.Equal(1, counts.GetProperty("Backlog").GetInt32());
        Assert.Equal(1, counts.GetProperty("Ready").GetInt32());
        Assert.Equal(1, counts.GetProperty("Done").GetInt32());
        Assert.Equal(0, counts.GetProperty("Running").GetInt32());
        Assert.Equal(0, counts.GetProperty("WaitingForIld").GetInt32());
    }

    [Fact]
    public async Task Tags_lists_every_tag_in_use_once_sorted_case_insensitively_however_old_the_item()
    {
        await using var host = await StartHostAsync();
        await host.SeedAsync("oldest", WiStatus.Done, createdAt: Epoch, tags: ["ancient"]);
        for (var i = 0; i < 110; i++)
            await host.SeedAsync($"newer {i}", createdAt: Epoch.AddHours(1 + i), tags: i % 2 == 0 ? ["banana", "Cherry"] : ["apple"]);

        var tags = await GetJsonAsync(host.Human, "/api/v1/workitems/tags");

        Assert.Equal(
            ["ancient", "apple", "banana", "Cherry"],
            tags.EnumerateArray().Select(t => t.GetString()).ToArray());
    }

    [Fact]
    public async Task Tags_that_differ_only_in_case_are_listed_once()
    {
        await using var host = await StartHostAsync();
        await host.SeedAsync("lower", createdAt: Epoch.AddDays(1), tags: ["frontend"]);
        await host.SeedAsync("capital", createdAt: Epoch.AddDays(2), tags: ["Frontend", "api"]);
        await host.SeedAsync("shout", createdAt: Epoch.AddDays(3), tags: ["FRONTEND"]);

        var tags = await GetJsonAsync(host.Human, "/api/v1/workitems/tags");

        Assert.Equal(["api", "FRONTEND"], tags.EnumerateArray().Select(t => t.GetString()).ToArray());
    }

    [Fact]
    public async Task Suggested_tags_are_those_of_all_items_most_recently_used_first_without_loop_names()
    {
        await using var host = await StartHostAsync();
        using (var scope = host.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.LoopTemplates.Add(new LoopTemplate { Id = Guid.NewGuid(), Name = "Developer" });
            db.LoopTemplates.Add(new LoopTemplate { Id = Guid.NewGuid(), Name = "Retired loop", IsArchived = true });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await host.SeedAsync("oldest", WiStatus.Done, createdAt: Epoch, tags: ["HIL", "urgent"]);
        await host.SeedAsync("one", createdAt: Epoch.AddDays(1), tags: ["urgent", "developer", "retired loop"]);
        await host.SeedAsync("two", WiStatus.Ready, createdAt: Epoch.AddDays(2), tags: ["Urgent", "beta"]);
        await host.SeedAsync("three", WiStatus.HumanFeedback, createdAt: Epoch.AddDays(3), tags: ["gamma", "Alpha", "alpha"]);
        await host.SeedAsync("finished", WiStatus.Done, createdAt: Epoch.AddDays(4), tags: ["Maintenance"]);
        var deleted = await host.SeedAsync("gone", createdAt: Epoch.AddDays(5), tags: ["deleted-only"]);
        Assert.True((await host.Human.DeleteAsync($"/api/v1/workitems/{deleted}", TestContext.Current.CancellationToken)).IsSuccessStatusCode);

        var tags = await GetJsonAsync(host.Human, "/api/v1/workitems/tags?suggest=true");

        Assert.Equal(["Maintenance", "Alpha", "gamma", "beta", "Urgent", "HIL"], tags.EnumerateArray().Select(t => t.GetString()).ToArray());
    }

    [Fact]
    public async Task The_plain_list_filters_by_the_creator_its_items_show()
    {
        await using var host = await StartHostAsync();
        var creator = Guid.NewGuid();
        var byItsRun = await host.SeedAsync("created by its run", createdAt: Epoch.AddDays(1));
        await host.SeedRunAsync(byItsRun, LoopRunStatus.Running, creator);
        var byItself = await host.SeedAsync("created by the item", createdAt: Epoch.AddDays(2), createdByLoopRunId: creator);
        var overridden = await host.SeedAsync("run names another creator", createdAt: Epoch.AddDays(3), createdByLoopRunId: creator);
        await host.SeedRunAsync(overridden, LoopRunStatus.WaitingHuman, Guid.NewGuid());
        await host.SeedAsync("someone else's", createdAt: Epoch.AddDays(4));

        var rows = await GetJsonAsync(host.Human, $"/api/v1/workitems?createdByLoopRunId={creator}");

        Assert.Equal([byItself, byItsRun], rows.EnumerateArray().Select(r => r.GetProperty("id").GetString()!).ToArray());
        Assert.All(rows.EnumerateArray(), r => Assert.Equal(creator.ToString(), r.GetProperty("createdByLoopRunId").GetString()));
    }

    [Fact]
    public async Task The_agent_listing_still_matches_any_requested_tag()
    {
        await using var host = await StartHostAsync();
        var both = await host.SeedAsync("both", createdAt: Epoch.AddDays(1), tags: ["frontend", "urgent"]);
        var frontend = await host.SeedAsync("frontend", createdAt: Epoch.AddDays(2), tags: ["frontend"]);
        var urgent = await host.SeedAsync("urgent", createdAt: Epoch.AddDays(3), tags: ["urgent"]);
        await host.SeedAsync("untagged", createdAt: Epoch.AddDays(4));

        var rows = await GetJsonAsync(host.Agent(), "/api/v1/agent/workitems?tags=frontend&tags=urgent");

        Assert.Equal(
            new[] { both, frontend, urgent }.OrderBy(id => id, StringComparer.Ordinal),
            rows.EnumerateArray().Select(r => r.GetProperty("id").GetString()!).OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_column_page_asks_the_WorkItem_server_for_its_status_only()
    {
        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.ListAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<RemoteWorkItemStatus?>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RemoteWorkItem>());
        await using var factory = new ApiFactory(configureServices: services => services.ReplaceSingleton(client.Object));
        var human = await factory.CreateAuthenticatedClientAsync();

        await GetJsonAsync(human, "/api/v1/workitems/page?status=Ready");

        client.Verify(c => c.ListAsync(It.IsAny<WorkItemServerOptions>(), RemoteWorkItemStatus.Ready, It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.ListAsync(It.IsAny<WorkItemServerOptions>(), null, It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    public static TheoryData<string> BoardListingPaths =>
        new() { "/api/v1/workitems/page?status=Backlog", "/api/v1/workitems/counts", "/api/v1/workitems/tags" };

    [Theory]
    [MemberData(nameof(BoardListingPaths))]
    public async Task An_unreachable_WorkItem_server_is_a_503(string path)
    {
        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.ListAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<RemoteWorkItemStatus?>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Connection refused (workitem-server:8081)"));
        await using var factory = new ApiFactory(configureServices: services => services.ReplaceSingleton(client.Object));
        var human = await factory.CreateAuthenticatedClientAsync();

        var resp = await human.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
    }

    [Theory]
    [MemberData(nameof(BoardListingPaths))]
    public async Task No_configured_WorkItem_server_is_a_503(string path)
    {
        var options = new Mock<IWorkItemServerOptionsResolver>();
        options.Setup(o => o.ResolveForRepositoryAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("No WorkItem server is configured."));
        options.Setup(o => o.ResolveForWorkItemAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("No WorkItem server is configured."));
        await using var factory = new ApiFactory(configureServices: services => services.ReplaceSingleton(options.Object));
        var human = await factory.CreateAuthenticatedClientAsync();

        var resp = await human.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
    }
}
