using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using ILD.WorkItemServer;
using ILD.WorkItemServer.Dtos;
using Microsoft.AspNetCore.Mvc.Testing;

namespace ILD.Tests.WorkItemServer;

/// <summary>
/// End-to-end tests of the REST surface using <see cref="WebApplicationFactory{T}"/>.
/// Uses an in-memory SQLite shared via a kept-open connection so EF migrations
/// land on a database that survives the request scope.
/// </summary>
public sealed class WorkItemServerApiTests : IClassFixture<WorkItemServerApiTests.Factory>
{
    public sealed class Factory() : WorkItemServerFactory(ApiKey)
    {
        public const string ApiKey = "test-key";
    }

    private readonly Factory _factory;
    public WorkItemServerApiTests(Factory factory) => _factory = factory;

    private HttpClient AuthedClient() => _factory.AuthedClient();

    [Fact]
    public async Task Health_endpoint_reports_the_stamped_version()
    {
        var c = _factory.CreateClient();
        var body = await c.GetFromJsonAsync<HealthBody>("/health", TestContext.Current.CancellationToken);

        var expected = typeof(WorkItemServerProgram).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

        Assert.NotNull(body);
        Assert.Equal("ok", body!.Status);
        // The image's in-image version is the build-time informational version
        // (release stamp == tag; docs/adr/0012), with no source-revision suffix.
        Assert.Equal(expected, body.Version);
        Assert.DoesNotContain("+", body.Version);
    }

    private sealed record HealthBody(string Status, string Version);

    [Fact]
    public async Task The_icon_is_served_without_a_key()
    {
        var c = _factory.CreateClient();
        var resp = await c.GetAsync("/favicon.ico", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("image/svg+xml", resp.Content.Headers.ContentType?.MediaType);
        Assert.Equal(TimeSpan.FromDays(1), resp.Headers.CacheControl?.MaxAge);
    }

    [Fact]
    public async Task Unauthenticated_requests_return_401()
    {
        var c = _factory.CreateClient();
        var resp = await c.GetAsync("/workitems", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Bad_token_returns_401()
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong");
        var resp = await c.GetAsync("/workitems", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Pull_requests_round_trip_on_the_work_item()
    {
        var c = AuthedClient();
        var create = await c.PostAsJsonAsync("/workitems", new CreateWorkItemRequest { Title = "with a PR" }, cancellationToken: TestContext.Current.CancellationToken);
        var dto = (await create.Content.ReadFromJsonAsync<WorkItemDto>(TestContext.Current.CancellationToken))!;

        var recorded = await c.PostAsJsonAsync($"/workitems/{dto.Id}/pull-requests", new RecordPullRequestRequest
        {
            Url = "https://forgejo/repo/pulls/1",
            LoopRunId = Guid.NewGuid(),
            CreatedAt = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc),
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, recorded.StatusCode);

        var fetched = await c.GetFromJsonAsync<WorkItemDto>($"/workitems/{dto.Id}", TestContext.Current.CancellationToken);
        Assert.Equal("https://forgejo/repo/pulls/1", Assert.Single(fetched!.PullRequests).Url);
    }

    [Fact]
    public async Task Recording_a_PR_answers_a_missing_item_and_a_bad_report_differently()
    {
        var c = AuthedClient();
        var create = await c.PostAsJsonAsync("/workitems", new CreateWorkItemRequest { Title = "x" }, cancellationToken: TestContext.Current.CancellationToken);
        var dto = (await create.Content.ReadFromJsonAsync<WorkItemDto>(TestContext.Current.CancellationToken))!;

        var missing = await c.PostAsJsonAsync("/workitems/WI-nope/pull-requests",
            new RecordPullRequestRequest { Url = "https://forgejo/repo/pulls/1" }, cancellationToken: TestContext.Current.CancellationToken);
        var bad = await c.PostAsJsonAsync($"/workitems/{dto.Id}/pull-requests",
            new RecordPullRequestRequest { Url = "" }, cancellationToken: TestContext.Current.CancellationToken);

        // Only a genuinely absent work item may answer 404 — a client that is
        // told that stops asking, and the PR link it was reporting is lost.
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Dependents_answers_the_ids_and_titles_of_the_items_that_depend_on_one()
    {
        var c = AuthedClient();
        async Task<string> CreateAsync(string title, params string[] dependencies)
        {
            var created = await c.PostAsJsonAsync("/workitems", new { title, dependencies }, TestContext.Current.CancellationToken);
            return (await created.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("id").GetString()!;
        }
        var blocker = await CreateAsync("blocker");
        var waiting = await CreateAsync("waiting", blocker);
        await CreateAsync("unrelated", waiting);

        var dependents = await c.GetFromJsonAsync<JsonElement>($"/workitems/{blocker}/dependents", TestContext.Current.CancellationToken);

        var dependent = Assert.Single(dependents.EnumerateArray());
        Assert.Equal(waiting, dependent.GetProperty("id").GetString());
        Assert.Equal("waiting", dependent.GetProperty("title").GetString());
    }

    private const string AllAsk = """{"version":1,"permissions":{"openPr":"ask","merge":"ask","prComments":"ask","issueComments":"ask","createWorkItems":"ask"}}""";
    private const string Mixed = """{"version":1,"permissions":{"openPr":"allow","merge":"ask","prComments":"allow","issueComments":"ask","createWorkItems":"allow"}}""";

    private static StringContent Json(string body) => new(body, System.Text.Encoding.UTF8, "application/json");

    private async Task<JsonElement> CreateWithAsync(HttpClient c, string? ildJson)
    {
        var body = ildJson == null ? """{"title":"permissions"}""" : $$"""{"title":"permissions","ild":{{ildJson}}}""";
        var create = await c.PostAsync("/workitems", Json(body), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        return await create.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
    }

    private static async Task<JsonElement> GetAsync(HttpClient c, string id)
        => await c.GetFromJsonAsync<JsonElement>($"/workitems/{id}", TestContext.Current.CancellationToken);

    [Fact]
    public async Task Permissions_round_trip_through_create_and_update()
    {
        var c = AuthedClient();
        var created = await CreateWithAsync(c, Mixed);
        var id = created.GetProperty("id").GetString()!;

        var ild = (await GetAsync(c, id)).GetProperty("ild");
        Assert.Equal(1, ild.GetProperty("version").GetInt32());
        var p = ild.GetProperty("permissions");
        Assert.Equal("allow", p.GetProperty("openPr").GetString());
        Assert.Equal("ask", p.GetProperty("merge").GetString());
        Assert.Equal("allow", p.GetProperty("prComments").GetString());
        Assert.Equal("ask", p.GetProperty("issueComments").GetString());
        Assert.Equal("allow", p.GetProperty("createWorkItems").GetString());

        var update = await c.PutAsync($"/workitems/{id}", Json($$"""{"ild":{{AllAsk}}}"""), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var after = (await GetAsync(c, id)).GetProperty("ild").GetProperty("permissions");
        Assert.All(new[] { "openPr", "merge", "prComments", "issueComments", "createWorkItems" }, k => Assert.Equal("ask", after.GetProperty(k).GetString()));
    }

    [Fact]
    public async Task An_item_without_permissions_reports_them_as_not_set()
    {
        var c = AuthedClient();
        var created = await CreateWithAsync(c, null);

        var fetched = await GetAsync(c, created.GetProperty("id").GetString()!);
        Assert.Equal(JsonValueKind.Null, fetched.GetProperty("ild").ValueKind);
    }

    [Fact]
    public async Task A_block_without_permissions_is_kept_as_such()
    {
        var c = AuthedClient();
        var created = await CreateWithAsync(c, """{"version":1}""");

        var ild = (await GetAsync(c, created.GetProperty("id").GetString()!)).GetProperty("ild");
        Assert.Equal(1, ild.GetProperty("version").GetInt32());
        Assert.Equal(JsonValueKind.Null, ild.GetProperty("permissions").ValueKind);
    }

    [Fact]
    public async Task An_update_without_a_block_keeps_the_stored_one()
    {
        var c = AuthedClient();
        var id = (await CreateWithAsync(c, Mixed)).GetProperty("id").GetString()!;

        var update = await c.PutAsync($"/workitems/{id}", Json("""{"title":"renamed"}"""), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);

        var p = (await GetAsync(c, id)).GetProperty("ild").GetProperty("permissions");
        Assert.Equal("allow", p.GetProperty("openPr").GetString());
    }

    [Theory]
    [InlineData("""{"version":1,"permissions":{"openPr":"ask","merge":"ask"}}""")]
    [InlineData("""{"version":1,"permissions":{"openPr":"ask","merge":"ask","prComments":"ask","issueComments":"ask","createWorkItems":null}}""")]
    [InlineData("""{"version":1,"permissions":{"openPr":"off","merge":"ask","prComments":"ask","issueComments":"ask","createWorkItems":"ask"}}""")]
    [InlineData("""{"version":1,"permissions":{"openPr":1,"merge":"ask","prComments":"ask","issueComments":"ask","createWorkItems":"ask"}}""")]
    [InlineData("""{"version":0,"permissions":{"openPr":"ask","merge":"ask","prComments":"ask","issueComments":"ask","createWorkItems":"ask"}}""")]
    public async Task A_block_that_breaks_a_rule_is_refused_and_changes_nothing(string ild)
    {
        var c = AuthedClient();
        var id = (await CreateWithAsync(c, Mixed)).GetProperty("id").GetString()!;

        var create = await c.PostAsync("/workitems", Json($$"""{"title":"refused","ild":{{ild}}}"""), TestContext.Current.CancellationToken);
        var update = await c.PutAsync($"/workitems/{id}", Json($$"""{"ild":{{ild}}}"""), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, update.StatusCode);
        var p = (await GetAsync(c, id)).GetProperty("ild").GetProperty("permissions");
        Assert.Equal("allow", p.GetProperty("openPr").GetString());
    }

    [Fact]
    public async Task Keys_the_server_does_not_know_survive_a_round_trip()
    {
        var c = AuthedClient();
        var ild = """{"version":2,"future":{"a":[1,2]},"permissions":{"openPr":"ask","merge":"ask","prComments":"ask","issueComments":"ask","createWorkItems":"ask","deploy":"allow"}}""";
        var id = (await CreateWithAsync(c, ild)).GetProperty("id").GetString()!;

        var fetched = (await GetAsync(c, id)).GetProperty("ild");
        Assert.Equal(2, fetched.GetProperty("version").GetInt32());
        Assert.Equal(2, fetched.GetProperty("future").GetProperty("a")[1].GetInt32());
        Assert.Equal("allow", fetched.GetProperty("permissions").GetProperty("deploy").GetString());
    }

    private static async Task<HttpResponseMessage> PutAsync(HttpClient c, string id, string body)
        => await c.PutAsync($"/workitems/{id}", Json(body), TestContext.Current.CancellationToken);

    private static async Task<int> IldHistoryCountAsync(HttpClient c, string id)
        => (await c.GetFromJsonAsync<JsonElement>($"/workitems/{id}/history", TestContext.Current.CancellationToken))
            .EnumerateArray().Count(e => e.GetProperty("field").GetString() == "ild");

    [Fact]
    public async Task An_update_expecting_the_stored_block_writes()
    {
        var c = AuthedClient();
        var id = (await CreateWithAsync(c, Mixed)).GetProperty("id").GetString()!;

        var resp = await PutAsync(c, id, $$"""{"ild":{{AllAsk}},"expectedIld":{{Mixed}}}""");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("ask", (await GetAsync(c, id)).GetProperty("ild").GetProperty("permissions").GetProperty("openPr").GetString());
    }

    [Fact]
    public async Task An_update_expecting_another_block_is_a_409_and_changes_nothing()
    {
        var c = AuthedClient();
        var id = (await CreateWithAsync(c, Mixed)).GetProperty("id").GetString()!;
        var history = await IldHistoryCountAsync(c, id);

        var resp = await PutAsync(c, id, $$$"""{"title":"renamed","ild":{"version":1,"permissions":{"openPr":"allow","merge":"allow","prComments":"allow","issueComments":"allow","createWorkItems":"allow"}},"expectedIld":{{{AllAsk}}}}""");

        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        var item = await GetAsync(c, id);
        Assert.Equal("permissions", item.GetProperty("title").GetString());
        Assert.Equal("ask", item.GetProperty("ild").GetProperty("permissions").GetProperty("merge").GetString());
        Assert.Equal(history, await IldHistoryCountAsync(c, id));
    }

    [Fact]
    public async Task Expecting_no_block_succeeds_on_an_item_without_one_and_conflicts_on_one_with_one()
    {
        var c = AuthedClient();
        var bare = (await CreateWithAsync(c, null)).GetProperty("id").GetString()!;
        var withBlock = (await CreateWithAsync(c, Mixed)).GetProperty("id").GetString()!;

        var written = await PutAsync(c, bare, $$"""{"ild":{{AllAsk}},"expectNoIld":true}""");
        var refused = await PutAsync(c, withBlock, $$"""{"ild":{{AllAsk}},"expectNoIld":true}""");
        var again = await PutAsync(c, bare, $$"""{"ild":{{Mixed}},"expectNoIld":true}""");

        Assert.Equal(HttpStatusCode.OK, written.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("allow", (await GetAsync(c, withBlock)).GetProperty("ild").GetProperty("permissions").GetProperty("openPr").GetString());
        Assert.Equal("ask", (await GetAsync(c, bare)).GetProperty("ild").GetProperty("permissions").GetProperty("openPr").GetString());
    }

    [Fact]
    public async Task Expecting_a_block_and_expecting_none_together_is_a_400_and_a_missing_item_is_a_404()
    {
        var c = AuthedClient();
        var id = (await CreateWithAsync(c, null)).GetProperty("id").GetString()!;

        var both = await PutAsync(c, id, $$"""{"expectedIld":{{AllAsk}},"expectNoIld":true}""");
        var missing = await PutAsync(c, "WI-nope", """{"expectNoIld":true}""");

        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }
}
