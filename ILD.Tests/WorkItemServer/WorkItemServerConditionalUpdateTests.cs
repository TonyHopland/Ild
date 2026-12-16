using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace ILD.Tests.WorkItemServer;

/// <summary>
/// The conditional update (ADR-0048): a PUT that carries what it expects the item to hold is made whole or not at all,
/// and answers 409 when the item moved on. Dependencies are added and removed in the same write.
/// </summary>
public sealed class WorkItemServerConditionalUpdateTests : IClassFixture<WorkItemServerConditionalUpdateTests.Server>
{
    public sealed class Server() : WorkItemServerFactory("conditional-update-key");

    private readonly HttpClient _http;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public WorkItemServerConditionalUpdateTests(Server server) => _http = server.AuthedClient();

    private async Task<string> CreateAsync(string title = "Title", IReadOnlyList<string>? dependencies = null)
    {
        var resp = await _http.PostAsJsonAsync("/workitems", new
        {
            title,
            description = "Body",
            tags = new[] { "a", "b" },
            branchNameOverride = "feature/x",
            baseBranchOverride = "main",
            useExistingBranch = true,
            linkedIssueUrl = "https://example.test/issues/1",
            dependencies,
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString()!;
    }

    private async Task<string> DependencyAsync() => await CreateAsync("Dependency");

    private static Dictionary<string, object?> Expected(string title = "Title") => new()
    {
        ["title"] = title,
        ["description"] = "Body",
        ["tags"] = new[] { "a", "b" },
        ["branchNameOverride"] = "feature/x",
        ["baseBranchOverride"] = "main",
        ["useExistingBranch"] = true,
        ["linkedIssueUrl"] = "https://example.test/issues/1",
    };

    private Task<HttpResponseMessage> PutAsync(string id, object body) => _http.PutAsJsonAsync($"/workitems/{id}", body, Ct);

    private async Task<JsonElement> GetAsync(string id) => await _http.GetFromJsonAsync<JsonElement>($"/workitems/{id}", Ct);

    private async Task<int> HistoryCountAsync(string id)
        => (await _http.GetFromJsonAsync<JsonElement>($"/workitems/{id}/history", Ct)).GetArrayLength();

    [Fact]
    public async Task An_update_whose_expectations_hold_is_applied_with_the_reason_in_the_history()
    {
        var id = await CreateAsync();
        var before = await HistoryCountAsync(id);

        var resp = await PutAsync(id, new { title = "New title", description = "New body", expected = Expected(), reason = "Because." });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var item = await GetAsync(id);
        Assert.Equal("New title", item.GetProperty("title").GetString());
        Assert.Equal("New body", item.GetProperty("description").GetString());
        var history = await _http.GetFromJsonAsync<JsonElement>($"/workitems/{id}/history", Ct);
        Assert.Equal(before + 2, history.GetArrayLength());
        Assert.Contains(history.EnumerateArray(), e => e.GetProperty("field").GetString() == "title" && e.GetProperty("reason").GetString() == "Because.");
    }

    [Theory]
    [InlineData("title", "Other")]
    [InlineData("description", "Other")]
    [InlineData("branchNameOverride", "other")]
    [InlineData("baseBranchOverride", "other")]
    [InlineData("linkedIssueUrl", "https://example.test/issues/2")]
    [InlineData("useExistingBranch", false)]
    [InlineData("tags", new[] { "b", "a" })]
    [InlineData("dependencies", new string[0])]
    public async Task An_update_whose_expectation_does_not_hold_changes_nothing_at_all(string member, object wrong)
    {
        var dependency = await DependencyAsync();
        var id = await CreateAsync(dependencies: [dependency]);
        var expected = Expected();
        expected["dependencies"] = new[] { dependency };
        expected[member] = wrong;
        var before = await HistoryCountAsync(id);

        var resp = await PutAsync(id, new { title = "New title", addDependencies = new[] { await DependencyAsync() }, expected, reason = "Because." });

        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        Assert.False((await resp.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("error").GetString() is null);
        var item = await GetAsync(id);
        Assert.Equal("Title", item.GetProperty("title").GetString());
        Assert.Single(item.GetProperty("dependencies").EnumerateArray());
        Assert.Equal(before, await HistoryCountAsync(id));
    }

    [Fact]
    public async Task Dependencies_are_compared_as_a_set_so_their_order_is_no_conflict()
    {
        var (a, b) = (await DependencyAsync(), await DependencyAsync());
        var id = await CreateAsync(dependencies: [a, b]);
        var expected = Expected();
        expected["dependencies"] = new[] { b, a };

        Assert.Equal(HttpStatusCode.OK, (await PutAsync(id, new { title = "New title", expected })).StatusCode);
    }

    [Fact]
    public async Task Dependencies_left_out_of_the_expectation_are_not_compared()
    {
        var id = await CreateAsync(dependencies: [await DependencyAsync()]);

        Assert.Equal(HttpStatusCode.OK, (await PutAsync(id, new { title = "New title", expected = Expected() })).StatusCode);
    }

    [Fact]
    public async Task Dependencies_are_added_and_removed_in_the_same_write_and_the_change_is_in_the_history()
    {
        var (a, b, c) = (await DependencyAsync(), await DependencyAsync(), await DependencyAsync());
        var id = await CreateAsync(dependencies: [a, b]);
        var expected = Expected();
        expected["dependencies"] = new[] { a, b };

        var resp = await PutAsync(id, new
        {
            expected,
            addDependencies = new[] { c, a },
            removeDependencies = new[] { b, "not-a-dependency" },
            reason = "Rewired.",
        });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var dependencies = (await GetAsync(id)).GetProperty("dependencies").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal([a, c], dependencies);
        var history = await _http.GetFromJsonAsync<JsonElement>($"/workitems/{id}/history", Ct);
        Assert.Contains(history.EnumerateArray(), e => e.GetProperty("field").GetString() == "dependencies" && e.GetProperty("reason").GetString() == "Rewired.");
    }

    [Fact]
    public async Task Dependencies_are_added_and_removed_without_an_expectation_too()
    {
        var (a, b) = (await DependencyAsync(), await DependencyAsync());
        var id = await CreateAsync(dependencies: [a]);

        Assert.Equal(HttpStatusCode.OK, (await PutAsync(id, new { addDependencies = new[] { b }, removeDependencies = new[] { a } })).StatusCode);

        Assert.Equal([b], (await GetAsync(id)).GetProperty("dependencies").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [Fact]
    public async Task An_expectation_on_a_missing_item_is_not_found()
        => Assert.Equal(HttpStatusCode.NotFound, (await PutAsync("no-such-item", new { title = "x", expected = Expected() })).StatusCode);
}
