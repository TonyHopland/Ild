using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace ILD.Tests.WorkItemServer;

/// <summary>What the WorkItem Server lets happen to an item's Ild block (ADR-0049): it keeps its permissions and its version never goes down; defaults are written in one batch without a trace.</summary>
public sealed class WorkItemServerIldBlockTests : IClassFixture<WorkItemServerIldBlockTests.Server>
{
    public sealed class Server() : WorkItemServerFactory("ild-block-key");

    private readonly HttpClient _http;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public WorkItemServerIldBlockTests(Server server) => _http = server.AuthedClient();

    private static object Permissions(string state) => new { openPr = state, merge = state, prComments = state, issueComments = state, createWorkItems = state };

    private async Task<string> CreateAsync(object? ild = null)
    {
        var resp = await _http.PostAsJsonAsync("/workitems", new { title = "Title", ild }, Ct);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString()!;
    }

    private async Task<JsonElement> GetAsync(string id) => await _http.GetFromJsonAsync<JsonElement>($"/workitems/{id}", Ct);

    private async Task<int> HistoryCountAsync(string id)
        => (await _http.GetFromJsonAsync<JsonElement>($"/workitems/{id}/history", Ct)).GetArrayLength();

    [Fact]
    public async Task A_block_without_permissions_cannot_replace_one_that_has_them()
    {
        var id = await CreateAsync(new { version = 1, permissions = Permissions("ask") });

        var resp = await _http.PutAsJsonAsync($"/workitems/{id}", new { ild = new { version = 1, permissions = (object?)null } }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Equal("ask", (await GetAsync(id)).GetProperty("ild").GetProperty("permissions").GetProperty("merge").GetString());
    }

    [Fact]
    public async Task A_lower_version_than_the_stored_one_is_refused()
    {
        var id = await CreateAsync(new { version = 2, permissions = Permissions("ask") });

        var resp = await _http.PutAsJsonAsync($"/workitems/{id}", new { ild = new { version = 1, permissions = Permissions("allow") } }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Equal(2, (await GetAsync(id)).GetProperty("ild").GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task The_same_or_a_higher_version_with_permissions_is_stored()
    {
        var id = await CreateAsync(new { version = 1, permissions = Permissions("ask") });

        var resp = await _http.PutAsJsonAsync($"/workitems/{id}", new { ild = new { version = 2, permissions = Permissions("allow") } }, Ct);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(2, (await GetAsync(id)).GetProperty("ild").GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task A_block_without_permissions_is_fine_over_an_item_that_has_none()
    {
        var id = await CreateAsync(new { version = 1 });

        var resp = await _http.PutAsJsonAsync($"/workitems/{id}", new { ild = new { version = 1, permissions = (object?)null } }, Ct);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task Defaults_are_written_in_one_call_only_where_the_item_has_no_block_and_leave_no_trace()
    {
        var bare = await CreateAsync();
        var held = await CreateAsync(new { version = 1, permissions = Permissions("allow") });
        var updatedBefore = (await GetAsync(bare)).GetProperty("updatedAt").GetString();
        var historyBefore = await HistoryCountAsync(bare);

        var resp = await _http.PostAsJsonAsync("/workitems/ild/defaults", new[]
        {
            new { id = bare, ild = new { version = 1, permissions = Permissions("ask") } },
            new { id = held, ild = new { version = 1, permissions = Permissions("ask") } },
            new { id = "missing", ild = new { version = 1, permissions = Permissions("ask") } },
        }, Ct);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var written = await _http.GetFromJsonAsync<JsonElement>($"/workitems/{bare}", Ct);
        Assert.Equal("ask", written.GetProperty("ild").GetProperty("permissions").GetProperty("merge").GetString());
        Assert.Equal(updatedBefore, written.GetProperty("updatedAt").GetString());
        Assert.Equal(historyBefore, await HistoryCountAsync(bare));
        Assert.Equal("allow", (await GetAsync(held)).GetProperty("ild").GetProperty("permissions").GetProperty("merge").GetString());
    }
}
