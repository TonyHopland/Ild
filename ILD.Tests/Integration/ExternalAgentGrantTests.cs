using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Remote;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.Integration;

/// <summary>
/// An external-agent grant (ADR-0037): a token the operator hands an AI session outside ILD. It is its own
/// session on the agent API, never the operator, and ends by expiry or revocation.
/// </summary>
public class ExternalAgentGrantTests(ExternalAgentGrantTests.Host host) : IClassFixture<ExternalAgentGrantTests.Host>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class Host : IAsyncLifetime
    {
        public ApiFactory Factory { get; } = new(configureServices: services =>
        {
            SettlingFinishedRunCleaner.Register(services);
            services.ReplaceSingleton<ILD.Core.Services.Interfaces.ILocalNameBook>(new EveryItemHasALoop());
        });
        public HttpClient Operator { get; private set; } = null!;
        public Guid RepositoryId { get; private set; }

        public async ValueTask InitializeAsync()
        {
            Operator = await Factory.CreateAuthenticatedClientAsync();
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "grant-provider", Type = "forgejo", Url = "https://example.invalid", CreatedAt = DateTime.UtcNow };
            var repository = new Repository
            {
                Id = Guid.NewGuid(),
                Name = "repo",
                CloneUrl = "https://example.invalid/repo.git",
                RemoteProviderId = provider.Id,
                DefaultIntakeStatus = WorkItemStatus.Backlog,
                CreatedAt = DateTime.UtcNow,
            };
            db.AddRange(provider, repository);
            await db.SaveChangesAsync();
            RepositoryId = repository.Id;
        }

        public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
    }

    private sealed record Issued(Guid Id, string Token);

    private async Task<Issued> CreateGrantAsync(string name = "claude-session", int lifetimeMinutes = 60, string scope = "Full")
    {
        var response = await host.Operator.PostAsJsonAsync("/api/v1/external-grants", new { name, lifetimeMinutes, permissions = GrantPresets.Of(scope) }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await ReadAsync(response);
        return new Issued(json.GetProperty("grant").GetProperty("id").GetGuid(), json.GetProperty("token").GetString()!);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();

    private HttpRequestMessage As(Issued grant, HttpMethod method, string url, object? body = null, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", grant.Token);
        foreach (var (name, value) in headers)
            request.Headers.Add(name, value);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(Issued grant, HttpMethod method, string url, object? body = null, params (string Name, string Value)[] headers)
        => await host.Factory.CreateClient().SendAsync(As(grant, method, url, body, headers), Ct);

    private async Task<string> CreateItemAsync(Issued grant, string title = "item")
    {
        var response = await SendAsync(grant, HttpMethod.Post, "/api/v1/agent/workitems",
            new { title, description = "", repositoryId = host.RepositoryId.ToString() });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await ReadAsync(response)).GetProperty("id").GetString()!;
    }

    private async Task<string> CreateOperatorItemAsync()
    {
        var response = await host.Operator.PostAsJsonAsync("/api/v1/workitems",
            new { title = "operator item", description = "original", repositoryId = host.RepositoryId.ToString() }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await ReadAsync(response)).GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task The_token_is_shown_once_and_only_its_hash_is_stored()
    {
        var grant = await CreateGrantAsync("hash-check");

        using var scope = host.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.ExternalAgentGrants.AsNoTracking().SingleAsync(g => g.Id == grant.Id, Ct);
        Assert.Equal(SessionTokenHasher.Hash(grant.Token), row.TokenHash);
        Assert.NotEqual(grant.Token, row.TokenHash);

        var list = await host.Operator.GetStringAsync("/api/v1/external-grants", Ct);
        var detail = await host.Operator.GetStringAsync($"/api/v1/external-grants/{grant.Id}", Ct);
        Assert.DoesNotContain(grant.Token, list);
        Assert.DoesNotContain(grant.Token, detail);
        Assert.DoesNotContain(row.TokenHash, list);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(7 * 24 * 60 + 1)]
    public async Task A_lifetime_that_is_not_positive_or_longer_than_a_week_is_refused(int minutes)
    {
        var response = await host.Operator.PostAsJsonAsync("/api/v1/external-grants", new { name = "x", lifetimeMinutes = minutes }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_grant_token_works_on_the_agent_api_and_is_recorded_as_used()
    {
        var grant = await CreateGrantAsync();

        var response = await SendAsync(grant, HttpMethod.Get, "/api/v1/agent/repositories");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var detail = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct));
        Assert.NotEqual(JsonValueKind.Null, detail.GetProperty("grant").GetProperty("lastUsedAt").ValueKind);
        var entry = Assert.Single(detail.GetProperty("activity").EnumerateArray());
        Assert.Equal("/api/v1/agent/repositories", entry.GetProperty("path").GetString());
        Assert.Equal(200, entry.GetProperty("statusCode").GetInt32());
        Assert.Equal("active", detail.GetProperty("grant").GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("/api/v1/settings")]
    [InlineData("/api/v1/aiproviders")]
    [InlineData("/api/v1/storage/backups")]
    [InlineData("/api/v1/auth/sessions")]
    [InlineData("/api/v1/external-grants")]
    [InlineData("/api/v1/workitems")]
    public async Task A_grant_token_is_refused_by_the_operator_only_endpoints(string path)
    {
        var grant = await CreateGrantAsync();

        var response = await SendAsync(grant, HttpMethod.Get, path);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_grant_cannot_create_or_revoke_grants()
    {
        var grant = await CreateGrantAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Post, "/api/v1/external-grants", new { name = "mine", lifetimeMinutes = 60 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/external-grants/{grant.Id}/revoke")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Post, "/api/v1/external-grants/revoke-all")).StatusCode);
    }

    [Fact]
    public async Task An_expired_grant_stops_authenticating()
    {
        var grant = await CreateGrantAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(grant, HttpMethod.Get, "/api/v1/agent/repositories")).StatusCode);

        using (var scope = host.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.ExternalAgentGrants.Where(g => g.Id == grant.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.ExpiresAt, DateTime.UtcNow.AddSeconds(-1)), Ct);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(grant, HttpMethod.Get, "/api/v1/agent/repositories")).StatusCode);
        var listed = await ReadAsync(await host.Operator.GetAsync("/api/v1/external-grants", Ct));
        Assert.Equal("expired", listed.EnumerateArray().Single(g => g.GetProperty("id").GetGuid() == grant.Id).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_revoked_grant_is_refused_on_the_next_request()
    {
        var grant = await CreateGrantAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(grant, HttpMethod.Get, "/api/v1/agent/repositories")).StatusCode);

        var revoke = await host.Operator.PostAsync($"/api/v1/external-grants/{grant.Id}/revoke", null, Ct);

        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(grant, HttpMethod.Get, "/api/v1/agent/repositories")).StatusCode);
        var listed = await ReadAsync(await host.Operator.GetAsync("/api/v1/external-grants", Ct));
        Assert.Equal("revoked", listed.EnumerateArray().Single(g => g.GetProperty("id").GetGuid() == grant.Id).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Revoke_all_ends_every_live_grant()
    {
        var first = await CreateGrantAsync("first");
        var second = await CreateGrantAsync("second");

        var response = await host.Operator.PostAsync("/api/v1/external-grants/revoke-all", null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await ReadAsync(response)).GetProperty("revoked").GetInt32() >= 2);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(first, HttpMethod.Get, "/api/v1/agent/repositories")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(second, HttpMethod.Get, "/api/v1/agent/repositories")).StatusCode);
    }

    [Fact]
    public async Task A_grant_token_in_the_query_string_is_refused_even_though_it_is_live()
    {
        var grant = await CreateGrantAsync();

        var response = await host.Factory.CreateClient().GetAsync($"/api/v1/agent/repositories?access_token={grant.Token}", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(grant, HttpMethod.Get, "/api/v1/agent/repositories")).StatusCode);
    }

    [Theory]
    [InlineData("X-ILD-Run-Id")]
    [InlineData("X-ILD-Chat-Session-Id")]
    public async Task A_grant_cannot_act_as_a_run_or_a_chat_through_a_header(string header)
    {
        var grant = await CreateGrantAsync();

        var response = await SendAsync(grant, HttpMethod.Get, "/api/v1/agent/repositories", headers: (header, Guid.NewGuid().ToString()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_grant_has_no_run_or_chat_so_their_endpoints_answer_a_clear_4xx()
    {
        var grant = await CreateGrantAsync();

        foreach (var (method, url) in new[]
                 {
                     (HttpMethod.Get, "/api/v1/agent/variables"),
                     (HttpMethod.Get, "/api/v1/agent/current-loop"),
                     (HttpMethod.Post, $"/api/v1/agent/chat/repositories/{host.RepositoryId}/clone"),
                 })
        {
            var response = await SendAsync(grant, method, url);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("Only an agent launched for", await response.Content.ReadAsStringAsync(Ct));
        }
    }

    [Fact]
    public async Task A_grant_edits_and_deletes_the_items_it_created_and_asks_to_edit_the_others()
    {
        var grant = await CreateGrantAsync("owner");
        var other = await CreateGrantAsync("other");
        var own = await CreateItemAsync(grant, "mine");
        var operatorItem = await CreateOperatorItemAsync();
        var othersItem = await CreateItemAsync(other, "theirs");

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(grant, HttpMethod.Put, $"/api/v1/agent/workitems/{own}", new { title = "mine, edited", description = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(grant, HttpMethod.Put, $"/api/v1/agent/workitems/{operatorItem}", new { title = "x", description = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(grant, HttpMethod.Put, $"/api/v1/agent/workitems/{othersItem}", new { title = "x", description = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Delete, $"/api/v1/agent/workitems/{operatorItem}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(grant, HttpMethod.Delete, $"/api/v1/agent/workitems/{own}")).StatusCode);

        var item = await ReadAsync(await host.Operator.GetAsync($"/api/v1/workitems/{othersItem}", Ct));
        Assert.Equal(other.Id, item.GetProperty("createdByExternalGrantId").GetGuid());
    }

    [Fact]
    public async Task A_grant_cannot_name_a_run_as_the_creator_of_an_item()
    {
        var grant = await CreateGrantAsync();

        var response = await SendAsync(grant, HttpMethod.Post, "/api/v1/agent/workitems",
            new { title = "x", repositoryId = host.RepositoryId.ToString(), createdByLoopRunId = Guid.NewGuid().ToString() });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task The_history_names_the_grant_as_an_external_agent()
    {
        var grant = await CreateGrantAsync("history-grant");
        var id = await CreateItemAsync(grant);
        await SendAsync(grant, HttpMethod.Put, $"/api/v1/agent/workitems/{id}", new { title = "renamed", description = "" });

        var history = await ReadAsync(await host.Operator.GetAsync($"/api/v1/workitems/{id}/history", Ct));

        var entries = history.EnumerateArray().ToList();
        Assert.NotEmpty(entries);
        Assert.All(entries, e =>
        {
            Assert.Equal("ExternalAgent", e.GetProperty("actorKind").GetString());
            Assert.Contains("history-grant", e.GetProperty("actorDetail").GetString());
        });
    }

    [Fact]
    public async Task A_proposal_of_a_grant_is_listed_on_the_grant_and_stays_decidable_after_it_is_revoked()
    {
        var grant = await CreateGrantAsync("proposer");
        var item = await CreateOperatorItemAsync();

        var proposed = await SendAsync(grant, HttpMethod.Put, $"/api/v1/agent/workitems/{item}",
            new { description = "better description", rationale = "clearer" });
        Assert.Equal(HttpStatusCode.Accepted, proposed.StatusCode);
        var proposalId = (await ReadAsync(proposed)).GetProperty("requestId").GetString()!;

        var detail = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct));
        var pending = Assert.Single(detail.GetProperty("pendingRequests").EnumerateArray());
        Assert.Equal("workItemEdit", pending.GetProperty("kind").GetString());
        Assert.Equal(item, pending.GetProperty("target").GetString());

        await host.Operator.PostAsync($"/api/v1/external-grants/{grant.Id}/revoke", null, Ct);
        var approved = await host.Operator.PostAsync($"/api/v1/requests/{proposalId}/approve", null, Ct);

        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var after = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct));
        Assert.Empty(after.GetProperty("pendingRequests").EnumerateArray());
        var changed = await ReadAsync(await host.Operator.GetAsync($"/api/v1/workitems/{item}", Ct));
        Assert.Equal("better description", changed.GetProperty("description").GetString());
    }

    [Fact]
    public async Task A_pending_proposal_names_what_it_is_about_the_loop_template_when_it_has_no_work_item_and_every_kind_has_a_target_or_none()
    {
        var grant = await CreateGrantAsync("many-kinds");
        var item = await CreateOperatorItemAsync();
        var templateId = Guid.NewGuid();
        using (var scope = host.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Requests.AddRange(
                new Request
                {
                    Id = Guid.NewGuid(), Kind = RequestKinds.LoopTemplate, WorkItemId = null, TargetKey = templateId.ToString(),
                    Payload = new RequestPayloads.LoopTemplate(templateId, 1, "{}", null, "why").ToJson(),
                    RequesterKind = RequesterKinds.Grant, RequesterId = grant.Id, State = RequestStates.Pending, CreatedAt = DateTime.UtcNow,
                },
                new Request
                {
                    Id = Guid.NewGuid(), Kind = RequestKinds.Merge, WorkItemId = item, TargetKey = $"{RequestKinds.Merge}:{item}",
                    RequesterKind = RequesterKinds.Grant, RequesterId = grant.Id, State = RequestStates.Pending, CreatedAt = DateTime.UtcNow.AddMinutes(-1),
                });
            await db.SaveChangesAsync(Ct);
        }

        var detail = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct));

        var proposals = detail.GetProperty("pendingRequests").EnumerateArray().ToDictionary(p => p.GetProperty("kind").GetString()!);
        Assert.Equal(templateId.ToString(), proposals["loopTemplate"].GetProperty("target").GetString());
        Assert.Equal(item, proposals["merge"].GetProperty("target").GetString());
    }

    [Fact]
    public async Task A_grant_may_propose_a_global_variable_change_and_read_back_only_its_own()
    {
        var grant = await CreateGrantAsync("globals");
        var other = await CreateGrantAsync("other-globals");

        var proposed = await SendAsync(grant, HttpMethod.Put, "/api/v1/agent/global-variables/review_rules",
            new { name = "review_rules", value = "be kind", rationale = "tone" });
        Assert.Equal(HttpStatusCode.Accepted, proposed.StatusCode);

        var own = await ReadAsync(await SendAsync(grant, HttpMethod.Get, "/api/v1/agent/requests?kind=globalVariable"));
        var others = await ReadAsync(await SendAsync(other, HttpMethod.Get, "/api/v1/agent/requests?kind=globalVariable"));
        Assert.Single(own.EnumerateArray());
        Assert.Empty(others.EnumerateArray());
        var detail = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct));
        Assert.Equal("globalVariable", Assert.Single(detail.GetProperty("pendingRequests").EnumerateArray()).GetProperty("kind").GetString());
    }

    [Fact]
    public async Task The_pages_where_proposals_are_decided_name_the_grant_that_made_them()
    {
        var grant = await CreateGrantAsync("outside-ai");
        var proposed = await SendAsync(grant, HttpMethod.Put, "/api/v1/agent/global-variables/tone",
            new { name = "tone", value = "kind", rationale = "why" });
        Assert.Equal(HttpStatusCode.Accepted, proposed.StatusCode);
        var requests = await ReadAsync(await host.Operator.GetAsync($"/api/v1/requests?state=pending&kind=globalVariable&grantId={grant.Id}", Ct));

        var requester = requests.EnumerateArray().Single().GetProperty("requester");
        Assert.Equal("grant", requester.GetProperty("kind").GetString());
        Assert.Equal(grant.Id, requester.GetProperty("id").GetGuid());
        Assert.Equal("outside-ai", requester.GetProperty("grantName").GetString());
        Assert.False(requester.GetProperty("linkable").GetBoolean());
    }

    [Fact]
    public async Task A_read_only_grant_reads_but_neither_creates_nor_proposes()
    {
        var grant = await CreateGrantAsync("reader", scope: "ReadOnly");
        var item = await CreateOperatorItemAsync();

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(grant, HttpMethod.Get, $"/api/v1/agent/workitems/{item}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Post, "/api/v1/agent/workitems",
            new { title = "x", repositoryId = host.RepositoryId.ToString() })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Put, $"/api/v1/agent/workitems/{item}",
            new { description = "y", rationale = "z" })).StatusCode);
    }

    [Fact]
    public async Task A_grant_that_acts_pulls_the_branch_of_its_own_items_only()
    {
        var grant = await CreateGrantAsync();
        await host.Operator.PutAsJsonAsync($"/api/v1/external-grants/{grant.Id}/permissions", new { permissions = new { manageRuns = "allow" } }, Ct);
        var own = await CreateItemAsync(grant);
        var operatorItem = await CreateOperatorItemAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{operatorItem}/pull-branch")).StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{own}/pull-branch")).StatusCode);
    }

    [Fact]
    public async Task A_grant_with_scope_own_reads_no_worktree_not_even_of_its_own_items()
    {
        var grant = await CreateGrantAsync();
        var own = await CreateItemAsync(grant);

        foreach (var route in new[] { "status", "diff", "file?path=a.txt", "search?pattern=a", "log", "commits/abcdef1" })
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Get, $"/api/v1/agent/workitems/{own}/worktree/{route}")).StatusCode);
    }

    private static readonly string[] WorktreeReadRoutes = ["status", "diff", "file?path=a.txt", "search?pattern=a", "log", "commits/abcdef1"];

    [Fact]
    public async Task The_ci_log_route_refuses_an_invalid_search_pattern_with_400_and_the_reason()
    {
        var grant = await CreateGrantAsync("reviewer");
        var item = await CreateItemAsync(grant);

        var response = await SendAsync(grant, HttpMethod.Get, $"/api/v1/agent/workitems/{item}/ci-log?checkId=1&pattern=(unclosed&regex=true");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("regular expression", (await ReadAsync(response)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task The_ci_log_route_refuses_an_empty_search_pattern_instead_of_reading_the_tail()
    {
        var grant = await CreateGrantAsync("reviewer");
        var item = await CreateItemAsync(grant);

        var response = await SendAsync(grant, HttpMethod.Get, $"/api/v1/agent/workitems/{item}/ci-log?checkId=1&pattern=");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static readonly string[] DeepReadRoutes =
    [
        "?includeConversation=true", "/pr-review", "/pr-review/queue", "/ci-log?checkId=1", "/preview", "/preview/logs?service=web",
        "/preview/services/web/config", $"/attachments/{Guid.Empty}",
    ];

    private async Task<Issued> GrantOfScopeAsync(string scope, params string[] selected)
    {
        var grant = await CreateGrantAsync();
        var response = await host.Operator.PutAsJsonAsync($"/api/v1/external-grants/{grant.Id}/permissions",
            new { permissions = new { scope }, addWorkItemIds = selected }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return grant;
    }

    [Fact]
    public async Task A_grants_permissions_cannot_carry_the_chat_only_override()
    {
        var grant = await CreateGrantAsync();

        var response = await host.Operator.PutAsJsonAsync($"/api/v1/external-grants/{grant.Id}/permissions",
            new { permissions = new { manageRuns = "allow", overrideWorkItemPermissions = true }, overrideWorkItemPermissions = true }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var view = await ReadAsync(response);
        Assert.True(!view.TryGetProperty("overrideWorkItemPermissions", out var shown) || shown.ValueKind == JsonValueKind.Null);
    }

    private async Task<bool> RefusedAsync(Issued grant, string route)
        => (await SendAsync(grant, HttpMethod.Get, $"/api/v1/agent/workitems/{route}")).StatusCode == HttpStatusCode.Forbidden;

    [Theory]
    [InlineData("own", true, false, false)]
    [InlineData("selected", true, true, false)]
    [InlineData("all", true, true, true)]
    public async Task A_grant_reads_the_conversation_preview_pull_request_and_attachments_of_the_items_it_created_and_those_in_its_scope(
        string scope, bool created, bool selected, bool other)
    {
        var listed = await CreateOperatorItemAsync();
        var outside = await CreateOperatorItemAsync();
        var grant = await GrantOfScopeAsync(scope, listed);
        var own = await CreateItemAsync(grant);

        foreach (var route in DeepReadRoutes)
        {
            Assert.Equal(!created, await RefusedAsync(grant, $"{own}{Joined(route)}"));
            Assert.Equal(!selected, await RefusedAsync(grant, $"{listed}{Joined(route)}"));
            Assert.Equal(!other, await RefusedAsync(grant, $"{outside}{Joined(route)}"));
        }
    }

    [Theory]
    [InlineData("own", false, false, false)]
    [InlineData("selected", true, true, false)]
    [InlineData("all", true, true, true)]
    public async Task A_grant_reads_a_worktree_only_inside_scope_selected_or_all_and_never_for_scope_own(
        string scope, bool created, bool selected, bool other)
    {
        var listed = await CreateOperatorItemAsync();
        var outside = await CreateOperatorItemAsync();
        var grant = await GrantOfScopeAsync(scope, listed);
        var own = await CreateItemAsync(grant);

        foreach (var route in WorktreeReadRoutes)
        {
            Assert.Equal(!created, await RefusedAsync(grant, $"{own}/worktree/{route}"));
            Assert.Equal(!selected, await RefusedAsync(grant, $"{listed}/worktree/{route}"));
            Assert.Equal(!other, await RefusedAsync(grant, $"{outside}/worktree/{route}"));
        }
    }

    [Theory]
    [InlineData("own")]
    [InlineData("selected")]
    [InlineData("all")]
    public async Task Every_grant_reads_the_work_items_of_the_backlog_whatever_its_scope(string scope)
    {
        var outside = await CreateOperatorItemAsync();
        var grant = await GrantOfScopeAsync(scope);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(grant, HttpMethod.Get, $"/api/v1/agent/workitems/{outside}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(grant, HttpMethod.Get, "/api/v1/agent/workitems")).StatusCode);
    }

    [Fact]
    public async Task What_a_grant_may_read_of_an_item_is_told_by_get_permissions()
    {
        var listed = await CreateOperatorItemAsync();
        var outside = await CreateOperatorItemAsync();
        var grant = await GrantOfScopeAsync("selected", listed);

        var inside = (await ReadAsync(await SendAsync(grant, HttpMethod.Get, $"/api/v1/agent/permissions?workItemId={listed}"))).GetProperty("workItem").GetProperty("reads");
        var beyond = (await ReadAsync(await SendAsync(grant, HttpMethod.Get, $"/api/v1/agent/permissions?workItemId={outside}"))).GetProperty("workItem").GetProperty("reads");

        Assert.True(inside.GetProperty("details").GetBoolean());
        Assert.True(inside.GetProperty("worktree").GetBoolean());
        Assert.False(beyond.GetProperty("details").GetBoolean());
        Assert.False(beyond.GetProperty("worktree").GetBoolean());
    }

    private static string Joined(string route) => route.StartsWith('?') || route.StartsWith('/') ? route : "/" + route;

    [Fact]
    public async Task A_grant_with_every_permission_off_cannot_write_to_the_review_or_preview_of_an_item_it_did_not_create()
    {
        var grant = await CreateGrantAsync(scope: "ReadOnly");
        var item = await CreateOperatorItemAsync();

        foreach (var route in new[] { "reply", "resolve", "comment", "close" })
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{item}/pr-review/{route}",
                new { commentId = "c1", threadId = "t1", body = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{item}/preview/start", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Get, $"/api/v1/agent/workitems/{item}/pr-review/queue")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Get, $"/api/v1/agent/workitems/{item}/preview")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{item}/pull-branch")).StatusCode);
    }

    [Fact]
    public async Task Every_request_a_grant_makes_is_audited_with_its_status()
    {
        var grant = await CreateGrantAsync();
        await SendAsync(grant, HttpMethod.Get, "/api/v1/agent/repositories");
        await SendAsync(grant, HttpMethod.Get, "/api/v1/settings");

        var detail = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct));

        var activity = detail.GetProperty("activity").EnumerateArray().Select(a => (a.GetProperty("path").GetString(), a.GetProperty("statusCode").GetInt32())).ToList();
        Assert.Contains(("/api/v1/agent/repositories", 200), activity);
        Assert.Contains(("/api/v1/settings", 403), activity);
    }

    // -- Control of work (ADR-0050) ---------------------------------------------

    private static readonly (HttpMethod Method, string Suffix, object Body)[] ControlRoutes =
    [
        (HttpMethod.Post, "start", new { }),
        (HttpMethod.Post, "queue", new { }),
        (HttpMethod.Post, "reorder", new { aboveId = Guid.NewGuid().ToString() }),
        (HttpMethod.Post, "human-feedback/input", new { runId = Guid.NewGuid(), input = "go" }),
        (HttpMethod.Post, "human-feedback/respond", new { runId = Guid.NewGuid(), input = "go" }),
        (HttpMethod.Post, "human-feedback/reject", new { runId = Guid.NewGuid() }),
        (HttpMethod.Post, "human-feedback/edge", new { runId = Guid.NewGuid(), name = "Rework" }),
        (HttpMethod.Post, "pr/merge", new { }),
        (HttpMethod.Post, "runs/pause", new { runId = Guid.NewGuid() }),
        (HttpMethod.Post, "runs/resume", new { runId = Guid.NewGuid() }),
        (HttpMethod.Post, "runs/stop", new { runId = Guid.NewGuid() }),
    ];

    [Theory]
    [InlineData("ReadOnly")]
    [InlineData("Full")]
    public async Task A_grant_that_may_not_control_runs_is_refused_on_every_control_route(string scope)
    {
        var grant = await CreateGrantAsync(scope: scope);
        var id = await CreateOperatorItemAsync();

        foreach (var (method, suffix, body) in ControlRoutes)
            {
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, method, $"/api/v1/agent/workitems/{id}/{suffix}", body)).StatusCode);
        }
    }

    [Fact]
    public async Task A_run_token_is_refused_on_every_control_route()
    {
        using var client = host.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.Factory.Services.IssueAgentToken());
        var id = await CreateOperatorItemAsync();

        foreach (var (method, suffix, body) in ControlRoutes)
            Assert.Equal(HttpStatusCode.Forbidden,
                (await client.SendAsync(new HttpRequestMessage(method, $"/api/v1/agent/workitems/{id}/{suffix}") { Content = JsonContent.Create(body) }, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_Control_grant_queues_an_item_it_did_not_create_and_the_history_names_the_grant()
    {
        var grant = await CreateGrantAsync("driver", scope: "Control");
        var id = await CreateOperatorItemAsync();

        var response = await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/queue", new { });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await ReadAsync(await host.Operator.GetAsync($"/api/v1/workitems/{id}", Ct));
        // The scheduler may already have promoted it from the queue.
        Assert.Contains(item.GetProperty("status").GetString(), new[] { "WorkQueue", "Ready" });
        var history = await ReadAsync(await host.Operator.GetAsync($"/api/v1/workitems/{id}/history", Ct));
        var mine = history.EnumerateArray().Where(e => e.GetProperty("actorKind").GetString() == "ExternalAgent").ToList();
        Assert.NotEmpty(mine);
        Assert.All(mine, e => Assert.Contains($"driver (grant {grant.Id})", e.GetProperty("actorDetail").GetString()));
    }

    [Fact]
    public async Task A_Control_grant_reorders_items_it_did_not_create_and_the_request_is_audited_under_the_grant()
    {
        var grant = await CreateGrantAsync("sorter", scope: "Control");
        var older = await CreateOperatorItemAsync();
        var newer = await CreateOperatorItemAsync();
        async Task<double> PriorityAsync(string id)
            => (await ReadAsync(await SendAsync(grant, HttpMethod.Get, $"/api/v1/agent/workitems/{id}", null))).GetProperty("priority").GetDouble();
        // A new item lands above every other one.
        Assert.True(await PriorityAsync(newer) < await PriorityAsync(older));

        var response = await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{newer}/reorder", new { aboveId = older });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(await PriorityAsync(older) < await PriorityAsync(newer));
        // The server does not track priority in an item's history, so the grant's activity is where the reorder shows.
        var detail = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct));
        Assert.Contains(detail.GetProperty("activity").EnumerateArray(), a => a.GetProperty("path").GetString()!.EndsWith($"/{newer}/reorder"));
    }

    [Fact]
    public async Task A_Control_grant_reorder_refuses_a_bad_neighbour_and_an_unknown_item_and_never_changes_status()
    {
        var grant = await CreateGrantAsync(scope: "Control");
        var id = await CreateOperatorItemAsync();
        var other = await CreateOperatorItemAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/reorder", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/reorder", new { aboveId = id })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/reorder", new { aboveId = Guid.NewGuid().ToString() })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{Guid.NewGuid()}/reorder", new { aboveId = other })).StatusCode);
        // A status in the body is not read: the item stays in the Backlog.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/reorder", new { aboveId = other, targetStatus = "WorkQueue" })).StatusCode);
        var item = await ReadAsync(await host.Operator.GetAsync($"/api/v1/workitems/{id}", Ct));
        Assert.Equal("Backlog", item.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_Control_grant_is_refused_on_the_operators_reorder_route()
    {
        var grant = await CreateGrantAsync(scope: "Control");
        var id = await CreateOperatorItemAsync();
        var other = await CreateOperatorItemAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/workitems/{id}/reorder", new { aboveId = other })).StatusCode);
    }

    [Fact]
    public async Task A_Control_grant_reaches_start_and_the_answer_routes_on_an_item_it_did_not_create()
    {
        var grant = await CreateGrantAsync(scope: "Control");
        var id = await CreateOperatorItemAsync();

        // A Backlog item is not Ready: the route was reached and the item refused, not the grant.
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/start", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{Guid.NewGuid()}/start", new { })).StatusCode);
        // No run is waiting on it: refused as a conflict, and an answer naming no run is a bad request.
        Assert.Equal(HttpStatusCode.Conflict,
            (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/human-feedback/input", new { runId = Guid.NewGuid(), input = "go" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/human-feedback/reject", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/human-feedback/edge", new { runId = Guid.NewGuid() })).StatusCode);
    }

    [Fact]
    public async Task A_Control_grant_merge_is_404_for_an_unknown_item_and_409_with_the_reason_for_an_item_with_no_run()
    {
        var grant = await CreateGrantAsync(scope: "Control");
        var id = await CreateOperatorItemAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{Guid.NewGuid()}/pr/merge", new { })).StatusCode);
        var noRun = await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/pr/merge", new { });
        Assert.Equal(HttpStatusCode.Conflict, noRun.StatusCode);
        Assert.Contains("not parked", (await ReadAsync(noRun)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_Control_grant_merge_is_refused_with_409_and_the_reason_when_the_run_is_not_parked_on_its_pr_node()
    {
        var grant = await CreateGrantAsync(scope: "Control");
        var id = await CreateOperatorItemAsync();
        using (var scope = host.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "merge-template" };
            var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
            db.AddRange(template, version, new LoopRun
            {
                Id = Guid.NewGuid(), WorkItemId = id, LoopTemplateVersionId = version.Id, Status = LoopRunStatus.Running,
                StartedAt = DateTime.UtcNow, RepositoryId = host.RepositoryId, PrUrl = "https://example.invalid/owner/repo/pulls/1",
            });
            await db.SaveChangesAsync(Ct);
        }
        await host.Factory.PutFromBeforeClaimsAsync(id, ILD.Core.Services.Remote.RemoteWorkItemStatus.Running);

        var response = await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/pr/merge", new { });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("not parked", (await ReadAsync(response)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_Control_grant_still_cannot_transition_or_use_the_operators_merge_and_asks_to_edit_an_item_it_did_not_create()
    {
        var grant = await CreateGrantAsync(scope: "Control");
        await host.Operator.PutAsJsonAsync($"/api/v1/external-grants/{grant.Id}/permissions", new { permissions = new { scope = "own" } }, Ct);
        var id = await CreateOperatorItemAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/workitems/{id}/transition", new { targetStatus = "Done" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/workitems/{id}/pr/merge", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/workitems/{id}/human-feedback/input", new { runId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(grant, HttpMethod.Put, $"/api/v1/agent/workitems/{id}", new { title = "x", description = "" })).StatusCode);
    }

    private async Task<Guid> SeedRunAsync(string workItemId, LoopRunStatus status = LoopRunStatus.Running, bool paused = false, HaltReason? halt = null, int aiTraversals = 0)
    {
        using var scope = host.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = $"run-template-{Guid.NewGuid():N}" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = workItemId, LoopTemplateVersionId = version.Id, Status = status, IsPaused = paused,
            IsHalted = halt is not null, HaltReason = halt, AiTraversalCount = aiTraversals,
            StartedAt = DateTime.UtcNow, RepositoryId = host.RepositoryId,
        };
        db.AddRange(template, version, run);
        await db.SaveChangesAsync(Ct);
        if (status is LoopRunStatus.Running or LoopRunStatus.WaitingHuman) await host.Factory.PutFromBeforeClaimsAsync(workItemId, ILD.Core.Services.Remote.RemoteWorkItemStatus.Running);
        return run.Id;
    }

    private async Task<LoopRun> RunAsync(Guid runId)
    {
        using var scope = host.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, Ct);
    }

    private async Task<List<string>> RunEventsAsync(Guid runId, EventType type)
    {
        using var scope = host.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().EventLogs
            .Where(e => e.LoopRunId == runId && e.EventType == type).Select(e => e.Data!).ToListAsync(Ct);
    }

    [Theory]
    [InlineData("ReadOnly")]
    [InlineData("Full")]
    public async Task A_grant_below_Control_cannot_pause_resume_or_stop_a_run(string scope)
    {
        var grant = await CreateGrantAsync(scope: scope);
        var id = await CreateOperatorItemAsync();
        var runId = await SeedRunAsync(id);

        foreach (var action in new[] { "pause", "resume", "stop" })
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/runs/{action}", new { runId })).StatusCode);
        Assert.False((await RunAsync(runId)).IsPaused);
    }

    [Fact]
    public async Task A_run_token_cannot_pause_resume_or_stop_a_run()
    {
        using var client = host.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.Factory.Services.IssueAgentToken());
        var id = await CreateOperatorItemAsync();
        var runId = await SeedRunAsync(id);

        foreach (var action in new[] { "pause", "resume", "stop" })
            Assert.Equal(HttpStatusCode.Forbidden,
                (await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/api/v1/agent/workitems/{id}/runs/{action}") { Content = JsonContent.Create(new { runId }) }, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_Control_grant_pauses_and_resumes_a_run_and_the_run_events_name_the_grant()
    {
        var grant = await CreateGrantAsync("pauser", scope: "Control");
        var id = await CreateOperatorItemAsync();
        var runId = await SeedRunAsync(id);

        var paused = await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/runs/pause", new { runId });

        Assert.Equal(HttpStatusCode.OK, paused.StatusCode);
        Assert.Equal(id, (await ReadAsync(paused)).GetProperty("id").GetString());
        Assert.True((await RunAsync(runId)).IsPaused);
        Assert.Contains("pauser", Assert.Single(await RunEventsAsync(runId, EventType.RunPaused)));
        // Already paused.
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/runs/pause", new { runId })).StatusCode);

        var resumed = await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/runs/resume", new { runId });
        // Resuming launches the run in the background; let it settle before the shared test connection is used again.
        await SettlingFinishedRunCleaner.WaitUntilSettledAsync(host.Factory.Services, runId);

        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        Assert.False((await RunAsync(runId)).IsPaused);
        Assert.Contains("pauser", Assert.Single(await RunEventsAsync(runId, EventType.RunResumed)));
        // Not paused any more.
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/runs/resume", new { runId })).StatusCode);
    }

    [Fact]
    public async Task A_Control_grant_resume_lifts_a_pause_laid_on_a_run_that_waits_for_a_human()
    {
        var grant = await CreateGrantAsync(scope: "Control");
        var id = await CreateOperatorItemAsync();
        var runId = await SeedRunAsync(id, LoopRunStatus.WaitingHuman, paused: true);

        var response = await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/runs/resume", new { runId });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var run = await RunAsync(runId);
        Assert.False(run.IsPaused);
        Assert.Equal(LoopRunStatus.WaitingHuman, run.Status);
        // Not paused any more: the wait is answered, not resumed.
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/runs/resume", new { runId })).StatusCode);
    }

    [Fact]
    public async Task A_Control_grant_cannot_stop_a_run_halted_at_the_AI_step_limit()
    {
        var grant = await CreateGrantAsync(scope: "Control");
        var id = await CreateOperatorItemAsync();
        var runId = await SeedRunAsync(id, LoopRunStatus.WaitingHuman, halt: HaltReason.MaxAiTraversals, aiTraversals: 25);

        var stop = await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/runs/stop", new { runId });

        Assert.Equal(HttpStatusCode.Conflict, stop.StatusCode);
        Assert.Contains("only the operator can continue it", (await ReadAsync(stop)).GetProperty("error").GetString());
        Assert.Null((await RunAsync(runId)).CompletedAt);
    }

    [Theory]
    [InlineData("ReadOnly", false)]
    [InlineData("Full", false)]
    [InlineData("Control", true)]
    public async Task A_run_digest_follows_the_read_gate_and_is_whole_for_a_grant_that_may_read_the_item(string scope, bool reads)
    {
        var grant = await CreateGrantAsync(scope: scope);
        var id = await CreateOperatorItemAsync();
        var runId = await SeedRunAsync(id, LoopRunStatus.WaitingHuman);
        var reason = new string('r', 2500);
        using (var db = host.Factory.Services.CreateScope())
            await db.ServiceProvider.GetRequiredService<AppDbContext>().LoopRuns.Where(r => r.Id == runId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.HumanFeedbackReason, reason), Ct);

        var response = await SendAsync(grant, HttpMethod.Get, $"/api/v1/agent/loop-runs/{runId}?fullText=true");

        if (!reads)
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            return;
        }
        Assert.Equal(reason, (await ReadAsync(response)).GetProperty("humanFeedbackReason").GetString());
    }

    [Fact]
    public async Task A_Control_grant_resume_is_refused_for_a_paused_run_halted_while_it_waits_for_a_person()
    {
        var grant = await CreateGrantAsync(scope: "Control");
        var id = await CreateOperatorItemAsync();
        var runId = await SeedRunAsync(id, LoopRunStatus.WaitingHuman, paused: true, halt: HaltReason.Human);

        var response = await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/runs/resume", new { runId });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.True((await RunAsync(runId)).IsPaused);
        Assert.Empty(await RunEventsAsync(runId, EventType.RunResumed));
    }

    [Fact]
    public async Task A_Control_grant_cannot_answer_or_resume_the_AI_step_limit_stop_and_is_told_why()
    {
        var grant = await CreateGrantAsync(scope: "Control");
        var id = await CreateOperatorItemAsync();
        var runId = await SeedRunAsync(id, LoopRunStatus.WaitingHuman, halt: HaltReason.MaxAiTraversals, aiTraversals: 25);

        var resume = await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/runs/resume", new { runId });
        var answer = await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/human-feedback/input", new { runId, input = "go on" });

        foreach (var response in new[] { resume, answer })
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var error = (await ReadAsync(response)).GetProperty("error").GetString();
            Assert.Contains("AI step limit (25 steps", error);
            Assert.Contains("only the operator can continue it", error);
        }
        var run = await RunAsync(runId);
        Assert.Equal(25, run.AiTraversalCount);
        Assert.Equal(HaltReason.MaxAiTraversals, run.HaltReason);
    }

    [Fact]
    public async Task A_Control_grant_stops_a_run_and_the_item_goes_to_Backlog_with_the_grant_in_its_history()
    {
        var grant = await CreateGrantAsync("stopper", scope: "Control");
        var id = await CreateOperatorItemAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/queue", new { })).StatusCode);
        var runId = await SeedRunAsync(id);

        var response = await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/runs/stop", new { runId });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Backlog", (await ReadAsync(response)).GetProperty("status").GetString());
        var run = await RunAsync(runId);
        Assert.NotNull(run.CompletedAt);
        var history = await ReadAsync(await host.Operator.GetAsync($"/api/v1/workitems/{id}/history", Ct));
        Assert.Contains(history.EnumerateArray(), e =>
            e.GetProperty("actorKind").GetString() == "ExternalAgent"
            && e.GetProperty("actorDetail").GetString()!.Contains("stopper")
            && e.GetProperty("field").GetString() == "status" && e.GetProperty("newValue").GetString() == "Backlog");
        // The run has ended: a second stop is refused.
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/runs/stop", new { runId })).StatusCode);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("stop")]
    public async Task A_Control_grant_run_calls_refuse_a_missing_run_id_an_unknown_item_a_stale_run_and_an_ended_run(string action)
    {
        var grant = await CreateGrantAsync(scope: "Control");
        var id = await CreateOperatorItemAsync();
        var older = await SeedRunAsync(id, LoopRunStatus.Failed, paused: true);
        await Task.Delay(20, Ct);
        var current = await SeedRunAsync(id, paused: true);
        var route = $"/api/v1/agent/workitems/{id}/runs/{action}";

        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(grant, HttpMethod.Post, route, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(grant, HttpMethod.Post, route, new { runId = Guid.Empty })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{Guid.NewGuid()}/runs/{action}", new { runId = current })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(grant, HttpMethod.Post, route, new { runId = older })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(grant, HttpMethod.Post, route, new { runId = Guid.NewGuid() })).StatusCode);

        using (var scope = host.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.LoopRuns.Where(r => r.Id == current).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, LoopRunStatus.Completed), Ct);
        }
        var ended = await SendAsync(grant, HttpMethod.Post, route, new { runId = current });
        Assert.Equal(HttpStatusCode.Conflict, ended.StatusCode);
        Assert.Equal("The run has already ended.", (await ReadAsync(ended)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task The_discovery_document_lists_the_control_routes_and_the_request_fields()
    {
        var body = await host.Factory.CreateClient().GetStringAsync("/api/v1/agent/_about", Ct);

        Assert.Contains("POST workitems/{id}/start", body);
        Assert.Contains("pr/merge", body);
        Assert.Contains("runs/pause", body);
        Assert.Contains("runs/resume", body);
        Assert.Contains("runs/stop", body);
        Assert.DoesNotContain("merging stay", body);
        Assert.Contains("/edge", body);
        Assert.Contains("tags", body);
        Assert.Contains("repositoryId", body);
    }

    [Fact]
    public async Task The_discovery_document_is_open_and_reveals_no_secret()
    {
        var response = await host.Factory.CreateClient().GetAsync("/api/v1/agent/_about", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("/mcp", body);
        Assert.Contains("Authorization", body);
        Assert.DoesNotContain(host.Factory.AdminPassword, body);
    }

    [Fact]
    public async Task A_grant_token_without_the_Bearer_scheme_is_refused()
    {
        var grant = await CreateGrantAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/repositories");
        request.Headers.TryAddWithoutValidation("Authorization", grant.Token);

        var response = await host.Factory.CreateClient().SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task The_discovery_document_names_the_public_address_not_the_internal_one()
    {
        await using var factory = new ApiFactory(new Dictionary<string, string?>
        {
            [ILD.Api.Configuration.PublicUrl.EnvVar] = "https://ild.example.com",
        });

        var about = await ReadAsync(await factory.CreateClient().GetAsync("/api/v1/agent/_about", Ct));

        Assert.Equal("https://ild.example.com/api/v1/agent", about.GetProperty("rest").GetProperty("baseUrl").GetString());
        Assert.Equal("https://ild.example.com/mcp", about.GetProperty("mcp").GetProperty("url").GetString());
    }

    [Fact]
    public async Task The_discovery_document_ignores_forwarded_headers_from_a_caller_that_is_no_trusted_proxy()
    {
        await using var factory = new ApiFactory(new Dictionary<string, string?>());
        var client = factory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/_about");
        request.Headers.Add("X-Forwarded-Host", "ild.example.com");
        request.Headers.Add("X-Forwarded-Proto", "https");

        var untrusted = await ReadAsync(await client.SendAsync(request, Ct));

        Assert.StartsWith("http://localhost", untrusted.GetProperty("mcp").GetProperty("url").GetString());
    }

    [Fact]
    public async Task A_proposal_on_an_item_that_was_then_deleted_does_not_linger_on_the_grants_page()
    {
        var grant = await CreateGrantAsync("deleter");
        var item = await CreateOperatorItemAsync();
        var proposed = await SendAsync(grant, HttpMethod.Put, $"/api/v1/agent/workitems/{item}",
            new { description = "x", rationale = "y" });
        Assert.Equal(HttpStatusCode.Accepted, proposed.StatusCode);

        (await host.Operator.DeleteAsync($"/api/v1/workitems/{item}", Ct)).EnsureSuccessStatusCode();

        var detail = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct));
        Assert.Empty(detail.GetProperty("pendingRequests").EnumerateArray());
    }

    [Fact]
    public async Task A_grant_that_asks_too_often_is_limited_and_the_operator_is_not()
    {
        await using var factory = new ApiFactory(new Dictionary<string, string?>
        {
            [ILD.Api.Authentication.ExternalAgentRateLimit.EnvVar] = "3",
        });
        var operatorClient = await factory.CreateAuthenticatedClientAsync();
        var response = await operatorClient.PostAsJsonAsync("/api/v1/external-grants", new { name = "busy", lifetimeMinutes = 60 }, Ct);
        var token = (await ReadAsync(response)).GetProperty("token").GetString()!;
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
            statuses.Add((await client.GetAsync("/api/v1/agent/repositories", Ct)).StatusCode);

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests], statuses);
        var limited = await client.GetAsync("/api/v1/agent/repositories", Ct);
        Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        var body = await ReadAsync(limited);
        Assert.Equal("Too Many Requests", body.GetProperty("error").GetString());
        Assert.Contains("3 requests per minute", body.GetProperty("message").GetString());
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.OK, (await operatorClient.GetAsync("/api/v1/agent/repositories", Ct)).StatusCode);
    }

    private async Task<HttpResponseMessage> RenewAsync(Guid id, object body)
        => await host.Operator.PostAsJsonAsync($"/api/v1/external-grants/{id}/renew", body, Ct);

    private async Task<Issued> RenewedAsync(Issued grant, int lifetimeMinutes = 120, string scope = "Full", string? name = null)
    {
        var response = await RenewAsync(grant.Id, new { name, lifetimeMinutes, permissions = GrantPresets.Of(scope) });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await ReadAsync(response);
        return new Issued(json.GetProperty("grant").GetProperty("id").GetGuid(), json.GetProperty("token").GetString()!);
    }

    [Fact]
    public async Task Renewing_replaces_the_token_and_keeps_the_session()
    {
        var grant = await CreateGrantAsync("renew-me");
        var item = await CreateItemAsync(grant, "mine");
        var other = await CreateOperatorItemAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(grant, HttpMethod.Get, "/api/v1/agent/repositories")).StatusCode);
        var before = (await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct))).GetProperty("grant");

        var renewed = await RenewedAsync(grant);

        Assert.Equal(grant.Id, renewed.Id);
        Assert.NotEqual(grant.Token, renewed.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(grant, HttpMethod.Get, "/api/v1/agent/repositories")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(renewed, HttpMethod.Get, "/api/v1/agent/repositories")).StatusCode);

        var after = (await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct))).GetProperty("grant");
        Assert.Equal("renew-me", after.GetProperty("name").GetString());
        Assert.Equal(before.GetProperty("createdAt").GetDateTime(), after.GetProperty("createdAt").GetDateTime());
        Assert.NotEqual(JsonValueKind.Null, after.GetProperty("lastUsedAt").ValueKind);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(renewed, HttpMethod.Put, $"/api/v1/agent/workitems/{item}", new { title = "edited", description = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(renewed, HttpMethod.Put, $"/api/v1/agent/workitems/{other}", new { title = "nope", description = "" })).StatusCode);
        var proposal = await SendAsync(renewed, HttpMethod.Put, $"/api/v1/agent/workitems/{other}", new { description = "better", rationale = "clearer" });
        Assert.Equal(HttpStatusCode.Accepted, proposal.StatusCode);
    }

    [Fact]
    public async Task Renewing_does_not_reset_last_used()
    {
        var grant = await CreateGrantAsync();
        await SendAsync(grant, HttpMethod.Get, "/api/v1/agent/repositories", null, ("X-Forwarded-For", "203.0.113.9"));
        var before = (await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct))).GetProperty("grant");

        await RenewedAsync(grant);

        var after = (await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct))).GetProperty("grant");
        Assert.Equal(before.GetProperty("lastUsedAt").GetDateTime(), after.GetProperty("lastUsedAt").GetDateTime());
        Assert.Equal(before.GetProperty("lastUsedFrom").ValueKind, after.GetProperty("lastUsedFrom").ValueKind);
        Assert.Equal(before.GetProperty("lastUsedFrom").GetString(), after.GetProperty("lastUsedFrom").GetString());
    }

    [Fact]
    public async Task Rights_and_expiry_come_from_the_renewal_and_a_name_can_change()
    {
        var grant = await CreateGrantAsync("old-name", 60, "Full");

        var renewed = await RenewedAsync(grant, 600, "ReadOnly", " new-name ");

        var view = (await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct))).GetProperty("grant");
        var permissions = view.GetProperty("permissions");
        Assert.Equal("off", permissions.GetProperty("editWorkItems").GetString());
        Assert.Equal("off", permissions.GetProperty("createWorkItems").GetString());
        Assert.Equal("new-name", view.GetProperty("name").GetString());
        var left = view.GetProperty("expiresAt").GetDateTime() - DateTime.UtcNow;
        Assert.InRange(left, TimeSpan.FromMinutes(595), TimeSpan.FromMinutes(601));
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(renewed, HttpMethod.Post, "/api/v1/agent/workitems",
            new { title = "x", description = "", repositoryId = host.RepositoryId.ToString() })).StatusCode);
    }

    [Fact]
    public async Task Renewing_a_revoked_grant_makes_it_active_and_is_logged()
    {
        var grant = await CreateGrantAsync();
        await host.Operator.PostAsync($"/api/v1/external-grants/{grant.Id}/revoke", null, Ct);

        var renewed = await RenewedAsync(grant);

        var detail = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct));
        Assert.Equal("active", detail.GetProperty("grant").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("grant").GetProperty("revokedAt").ValueKind);
        var entry = Assert.Single(detail.GetProperty("activity").EnumerateArray(), a => a.GetProperty("method").GetString() == "RENEW");
        Assert.Contains("reactivated from revoked", entry.GetProperty("path").GetString());
        var operatorName = detail.GetProperty("grant").GetProperty("createdBy").GetString();
        Assert.Contains($"renewed by {operatorName}: expires ", entry.GetProperty("path").GetString());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(renewed, HttpMethod.Get, "/api/v1/agent/repositories")).StatusCode);
    }

    [Fact]
    public async Task Renewing_an_expired_grant_makes_it_active_and_an_active_one_is_logged_without_reactivation()
    {
        var expired = await CreateGrantAsync();
        using (var scope = host.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.ExternalAgentGrants.Where(g => g.Id == expired.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.ExpiresAt, DateTime.UtcNow.AddSeconds(-1)), Ct);
        }
        var active = await CreateGrantAsync();

        var renewed = await RenewedAsync(expired);
        await RenewedAsync(active);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(renewed, HttpMethod.Get, "/api/v1/agent/repositories")).StatusCode);
        var expiredDetail = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{expired.Id}", Ct));
        Assert.Equal("active", expiredDetail.GetProperty("grant").GetProperty("status").GetString());
        Assert.Contains("reactivated from expired", Assert.Single(expiredDetail.GetProperty("activity").EnumerateArray(), a => a.GetProperty("method").GetString() == "RENEW").GetProperty("path").GetString());
        var activeDetail = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{active.Id}", Ct));
        Assert.DoesNotContain("reactivated", Assert.Single(activeDetail.GetProperty("activity").EnumerateArray()).GetProperty("path").GetString());
    }

    [Fact]
    public async Task Renewing_stores_only_the_hash_of_the_new_token()
    {
        var grant = await CreateGrantAsync();

        var renewed = await RenewedAsync(grant);

        using var scope = host.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.ExternalAgentGrants.AsNoTracking().SingleAsync(g => g.Id == grant.Id, Ct);
        Assert.Equal(SessionTokenHasher.Hash(renewed.Token), row.TokenHash);
        var detail = await host.Operator.GetStringAsync($"/api/v1/external-grants/{grant.Id}", Ct);
        Assert.DoesNotContain(renewed.Token, detail);
        Assert.DoesNotContain(renewed.Token, await host.Operator.GetStringAsync("/api/v1/external-grants", Ct));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(7 * 24 * 60 + 1)]
    public async Task A_renewal_lifetime_that_is_not_positive_or_longer_than_a_week_is_refused_and_changes_nothing(int minutes)
    {
        var grant = await CreateGrantAsync();

        var response = await RenewAsync(grant.Id, new { lifetimeMinutes = minutes, permissions = GrantPresets.Of("Full") });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(grant, HttpMethod.Get, "/api/v1/agent/repositories")).StatusCode);
    }

    [Fact]
    public async Task Renewing_an_unknown_grant_is_a_404()
        => Assert.Equal(HttpStatusCode.NotFound, (await RenewAsync(Guid.NewGuid(), new { lifetimeMinutes = 60, permissions = GrantPresets.Of("Full") })).StatusCode);

    [Fact]
    public async Task A_grant_token_and_an_anonymous_caller_cannot_renew()
    {
        var grant = await CreateGrantAsync();
        var body = new { lifetimeMinutes = 60, permissions = GrantPresets.Of("Full") };

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/external-grants/{grant.Id}/renew", body)).StatusCode);
        var anonymous = await host.Factory.CreateClient().PostAsJsonAsync($"/api/v1/external-grants/{grant.Id}/renew", body, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    // -- The operator's permissions API (ADR-0050) --------------------------------

    [Fact]
    public async Task A_permission_change_is_read_back_audited_and_holds_from_the_grants_next_call()
    {
        var grant = await CreateGrantAsync();
        var item = await CreateOperatorItemAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{item}/queue", new { })).StatusCode);

        var put = await host.Operator.PutAsJsonAsync($"/api/v1/external-grants/{grant.Id}/permissions", new { permissions = new { manageRuns = "allow", scope = "all" }, addWorkItemIds = new[] { item } }, Ct);

        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var view = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}/permissions", Ct));
        Assert.Equal("allow", view.GetProperty("permissions").GetProperty("manageRuns").GetString());
        Assert.Equal("all", view.GetProperty("permissions").GetProperty("scope").GetString());
        Assert.Equal("allow", view.GetProperty("permissions").GetProperty("editWorkItems").GetString());
        Assert.Equal(item, Assert.Single(view.GetProperty("selectedWorkItemIds").EnumerateArray()).GetString());
        var detail = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct));
        var entry = Assert.Single(detail.GetProperty("activity").EnumerateArray(), a => a.GetProperty("method").GetString() == "PERMISSIONS");
        Assert.Contains("Manage runs off -> allow", entry.GetProperty("path").GetString());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(grant, HttpMethod.Post, $"/api/v1/agent/workitems/{item}/queue", new { })).StatusCode);
    }

    [Fact]
    public async Task Saying_what_a_grant_already_has_writes_no_audit_entry_and_an_unknown_state_is_refused()
    {
        var grant = await CreateGrantAsync();

        Assert.Equal(HttpStatusCode.OK, (await host.Operator.PutAsJsonAsync($"/api/v1/external-grants/{grant.Id}/permissions", new { permissions = new { editWorkItems = "allow" } }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Operator.PutAsJsonAsync($"/api/v1/external-grants/{grant.Id}/permissions", new { permissions = new { scope = "everything" } }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Operator.PutAsJsonAsync($"/api/v1/external-grants/{Guid.NewGuid()}/permissions", new { }, Ct)).StatusCode);

        var detail = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct));
        Assert.DoesNotContain(detail.GetProperty("activity").EnumerateArray(), a => a.GetProperty("method").GetString() == "PERMISSIONS");
    }

    [Fact]
    public async Task A_grant_token_cannot_change_its_own_permissions()
    {
        var grant = await CreateGrantAsync();

        var response = await SendAsync(grant, HttpMethod.Put, $"/api/v1/external-grants/{grant.Id}/permissions", new { permissions = new { scope = "all" } });

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        var view = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}/permissions", Ct));
        Assert.Equal("own", view.GetProperty("permissions").GetProperty("scope").GetString());
    }

    [Fact]
    public async Task A_renewal_without_permissions_keeps_them_and_one_with_permissions_audits_what_it_changed()
    {
        var grant = await CreateGrantAsync();
        var custom = new { createWorkItems = "ask", editWorkItems = "off", manageRuns = "off", scope = "selected" };
        await host.Operator.PutAsJsonAsync($"/api/v1/external-grants/{grant.Id}/permissions", new { permissions = custom }, Ct);

        await host.Operator.PostAsJsonAsync($"/api/v1/external-grants/{grant.Id}/renew", new { lifetimeMinutes = 90 }, Ct);
        var kept = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}/permissions", Ct));
        Assert.Equal("selected", kept.GetProperty("permissions").GetProperty("scope").GetString());
        Assert.Equal("ask", kept.GetProperty("permissions").GetProperty("createWorkItems").GetString());

        await host.Operator.PostAsJsonAsync($"/api/v1/external-grants/{grant.Id}/renew", new { lifetimeMinutes = 90, permissions = GrantPresets.Of("Full") }, Ct);
        var detail = await ReadAsync(await host.Operator.GetAsync($"/api/v1/external-grants/{grant.Id}", Ct));
        var renewals = detail.GetProperty("activity").EnumerateArray().Where(a => a.GetProperty("method").GetString() == "RENEW").Select(a => a.GetProperty("path").GetString()!).ToList();
        Assert.Contains(renewals, p => p.Contains("Create new work items ask -> allow") && p.Contains("Scope selected -> own"));
        Assert.Single(renewals, p => p.Contains("permissions:"));
    }
}
