using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace ILD.Tests.WorkItemServer;

/// <summary>What the WorkItem Server lets happen to an item's Ild block (ADR-0049): it keeps its permissions and its repository address and its version never goes down; what a block lacks is filled in one batch without a trace.</summary>
public sealed class WorkItemServerIldBlockTests : IClassFixture<WorkItemServerIldBlockTests.Server>
{
    public sealed class Server() : WorkItemServerFactory("ild-block-key");

    private const string Address = "example.com/owner/repo";

    private readonly Server _server;
    private readonly HttpClient _http;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public WorkItemServerIldBlockTests(Server server)
    {
        _server = server;
        _http = server.AuthedClient();
    }

    private static object Permissions(string state) => new { openPr = state, merge = state, prComments = state, issueComments = state, createWorkItems = state };

    private async Task<string> CreateAsync(object? ild = null, Guid? repositoryId = null)
    {
        var resp = await _http.PostAsJsonAsync("/workitems", new { title = "Title", ild, repositoryId }, Ct);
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

    private Task<HttpResponseMessage> PutAsync(string id, object body) => _http.PutAsJsonAsync($"/workitems/{id}", body, Ct);

    private async Task<JsonElement> IldAsync(string id) => (await GetAsync(id)).GetProperty("ild");

    private static string? AddressOf(JsonElement ild)
        => ild.TryGetProperty("repositoryAddress", out var address) ? address.GetString() : null;

    private static string? MergeOf(JsonElement ild) => ild.GetProperty("permissions").GetProperty("merge").GetString();

    [Theory]
    [InlineData(" ", 1, HttpStatusCode.BadRequest)]
    [InlineData("a", 512, HttpStatusCode.Created)]
    [InlineData("a", 513, HttpStatusCode.BadRequest)]
    public async Task A_repository_address_is_not_blank_and_at_most_512_characters(string text, int times, HttpStatusCode expected)
    {
        var address = string.Concat(Enumerable.Repeat(text, times));

        var resp = await _http.PostAsJsonAsync("/workitems", new { title = "Title", ild = new { version = 3, repositoryAddress = address } }, Ct);

        Assert.Equal(expected, resp.StatusCode);
    }

    [Fact]
    public async Task A_block_without_the_address_cannot_replace_one_that_has_it()
    {
        var id = await CreateAsync(new { version = 3, permissions = Permissions("ask"), repositoryAddress = Address });

        var resp = await PutAsync(id, new { ild = new { version = 3, permissions = Permissions("allow") } });

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Equal(Address, AddressOf(await IldAsync(id)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_repository_sent_without_an_address_clears_the_stored_one_and_keeps_the_rest(bool withBlock)
    {
        var id = await CreateAsync(new { version = 3, permissions = Permissions("allow"), repositoryAddress = Address }, Guid.NewGuid());

        var resp = await PutAsync(id, new { repositoryId = Guid.NewGuid(), ild = withBlock ? new { version = 3, permissions = Permissions("allow") } : null });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var ild = await IldAsync(id);
        Assert.Equal((null, "allow", 3), (AddressOf(ild), MergeOf(ild), ild.GetProperty("version").GetInt32()));
    }

    [Fact]
    public async Task The_repository_the_item_already_has_leaves_its_address()
    {
        var repository = Guid.NewGuid();
        var id = await CreateAsync(new { version = 3, repositoryAddress = Address }, repository);

        await PutAsync(id, new { repositoryId = repository });

        Assert.Equal(Address, AddressOf(await IldAsync(id)));
    }

    [Theory]
    [InlineData(Address)]
    [InlineData("example.com/owner/other")]
    public async Task Another_repository_id_sent_with_an_address_stores_that_address(string address)
    {
        var id = await CreateAsync(new { version = 3, repositoryAddress = Address }, Guid.NewGuid());

        var resp = await PutAsync(id, new { repositoryId = Guid.NewGuid(), ild = new { version = 3, repositoryAddress = address } });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(address, AddressOf(await IldAsync(id)));
    }

    /// <summary>The block as an ILD from before addresses reads and writes it.</summary>
    private sealed class BlockBeforeAddresses
    {
        [JsonPropertyName("version")]
        public int Version { get; set; }

        [JsonPropertyName("permissions")]
        public object? Permissions { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    [Fact]
    public async Task A_client_that_does_not_know_the_address_saves_permissions_and_keeps_it()
    {
        var id = await CreateAsync(new { version = 3, permissions = Permissions("ask"), repositoryAddress = Address });
        var read = (await IldAsync(id)).Deserialize<BlockBeforeAddresses>()!;
        var next = new BlockBeforeAddresses { Version = read.Version, Permissions = Permissions("allow"), Extra = read.Extra };

        var resp = await PutAsync(id, new { ild = next, expectedIld = read });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var ild = await IldAsync(id);
        Assert.Equal((Address, "allow"), (AddressOf(ild), MergeOf(ild)));
    }

    [Fact]
    public async Task A_save_that_expects_another_address_conflicts()
    {
        var id = await CreateAsync(new { version = 3, repositoryAddress = Address });

        var resp = await PutAsync(id, new
        {
            ild = new { version = 3, repositoryAddress = "example.com/owner/new" },
            expectedIld = new { version = 3, repositoryAddress = "example.com/owner/other" },
        });

        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
    }

    [Fact]
    public async Task Defaults_add_the_part_a_block_lacks_and_never_lower_its_version()
    {
        var noAddress = await CreateAsync(new { version = 2, permissions = Permissions("allow") });
        var noPermissions = await CreateAsync(new { version = 4, repositoryAddress = "example.com/owner/other" });

        var resp = await _http.PostAsJsonAsync("/workitems/ild/defaults", new[] { noAddress, noPermissions }
            .Select(id => new { id, ild = new { version = 3, permissions = Permissions("ask"), repositoryAddress = Address } }), Ct);

        Assert.Equal(2, (await resp.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("written").GetInt32());
        var addressed = await IldAsync(noAddress);
        Assert.Equal((3, "allow", Address), (addressed.GetProperty("version").GetInt32(), MergeOf(addressed), AddressOf(addressed)));
        var permitted = await IldAsync(noPermissions);
        Assert.Equal((4, "ask", "example.com/owner/other"), (permitted.GetProperty("version").GetInt32(), MergeOf(permitted), AddressOf(permitted)));
    }

    [Fact]
    public async Task Defaults_leave_a_block_that_cannot_be_read_as_it_is_and_still_fill_the_next_item()
    {
        const string unreadable = """{"version":"?"}""";
        var broken = await CreateAsync();
        var bare = await CreateAsync();
        await using var db = _server.NewDbContext();
        await db.WorkItems.Where(w => w.Id == broken).ExecuteUpdateAsync(s => s.SetProperty(w => w.IldJson, unreadable), Ct);

        var resp = await _http.PostAsJsonAsync("/workitems/ild/defaults", new[] { broken, bare }
            .Select(id => new { id, ild = new { version = 3, repositoryAddress = Address } }), Ct);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(unreadable, await db.WorkItems.Where(w => w.Id == broken).Select(w => w.IldJson).SingleAsync(Ct));
        Assert.Equal(Address, AddressOf(await IldAsync(bare)));
    }

    [Fact]
    public async Task A_brief_names_the_address_of_the_items_repository_or_null_when_it_has_none_or_an_unreadable_block()
    {
        var addressed = await CreateAsync(new { version = 3, repositoryAddress = Address });
        var bare = await CreateAsync();
        var broken = await CreateAsync();
        await using var db = _server.NewDbContext();
        await db.WorkItems.Where(w => w.Id == broken).ExecuteUpdateAsync(s => s.SetProperty(w => w.IldJson, """{"version":"?"}"""), Ct);

        var briefs = await _http.GetFromJsonAsync<JsonElement>($"/workitems/brief?ids={addressed},{bare},{broken}", Ct);

        Assert.Equal([Address, null, null], new[] { addressed, bare, broken }
            .Select(id => briefs.EnumerateArray().Single(b => b.GetProperty("id").GetString() == id).GetProperty("repositoryAddress").GetString()));
    }

    private static string? NameOf(JsonElement ild, string name) => ild.TryGetProperty(name, out var value) ? value.GetString() : null;

    private static object Named(string loop, string agent) => new { version = 4, repositoryAddress = Address, loopName = loop, agentName = agent };

    private async Task<string> CreateNamedAsync(Guid agentId)
    {
        var resp = await _http.PostAsJsonAsync("/workitems", new { title = "Title", tags = new[] { "feature", "small" }, ild = Named("Feature", "Fast") }, Ct);
        var id = (await resp.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString()!;
        await PutAsync(id, new { aiProviderOverride = 1, aiProviderOverrideId = agentId, ild = Named("Feature", "Fast") });
        return id;
    }

    public static TheoryData<string, object, string?, string?> UpdatesWithoutABlock => new()
    {
        { "other tags", new { tags = new[] { "bug" } }, null, "Fast" },
        { "the same tags and agent", new { tags = new[] { "small", "feature" }, aiProviderOverride = 1, aiProviderOverrideId = Guid.Empty }, "Feature", "Fast" },
        { "another agent", new { aiProviderOverride = 1, aiProviderOverrideId = Guid.NewGuid() }, "Feature", null },
        { "another mode", new { aiProviderOverride = 2, aiProviderOverrideId = Guid.Empty }, "Feature", null },
    };

    [Theory]
    [MemberData(nameof(UpdatesWithoutABlock))]
    public async Task An_ild_that_does_not_know_the_names_clears_the_one_its_change_makes_wrong(string _, object update, string? loop, string? agent)
    {
        var id = await CreateNamedAsync(Guid.Empty);

        var resp = await PutAsync(id, update);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var ild = await IldAsync(id);
        Assert.Equal((loop, agent, Address), (NameOf(ild, "loopName"), NameOf(ild, "agentName"), AddressOf(ild)));
    }

    [Fact]
    public async Task A_replacement_may_drop_the_names_and_one_that_expects_other_names_conflicts()
    {
        var id = await CreateNamedAsync(Guid.Empty);

        Assert.Equal(HttpStatusCode.Conflict, (await PutAsync(id, new { ild = Named("Other", "Fast"), expectedIld = Named("Feature", "Slow") })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(id, new { ild = new { version = 4, repositoryAddress = Address } })).StatusCode);

        var ild = await IldAsync(id);
        Assert.Equal((null, null), (NameOf(ild, "loopName"), NameOf(ild, "agentName")));
    }

    [Theory]
    [InlineData(256, HttpStatusCode.Created)]
    [InlineData(257, HttpStatusCode.BadRequest)]
    public async Task A_loop_name_is_at_most_256_characters(int length, HttpStatusCode expected)
        => Assert.Equal(expected, (await _http.PostAsJsonAsync("/workitems",
            new { title = "Title", ild = new { version = 4, loopName = new string('a', length) } }, Ct)).StatusCode);

    [Fact]
    public async Task Defaults_fill_a_name_only_while_the_item_has_the_expected_tags_and_agent()
    {
        var agent = Guid.NewGuid();
        var id = await CreateNamedAsync(agent);
        await PutAsync(id, new { ild = new { version = 4, repositoryAddress = Address } });
        async Task FillAsync(string[] tags, Guid agentId) => await _http.PostAsJsonAsync("/workitems/ild/defaults",
            new[] { new { id, ild = Named("Feature", "Fast"), expectedTags = tags, expectedAiProviderOverrideId = agentId } }, Ct);

        await FillAsync(["bug"], Guid.NewGuid());
        var unfilled = await IldAsync(id);
        await FillAsync(["feature", "small"], agent);
        var filled = await IldAsync(id);

        Assert.Equal((null, null), (NameOf(unfilled, "loopName"), NameOf(unfilled, "agentName")));
        Assert.Equal(("Feature", "Fast"), (NameOf(filled, "loopName"), NameOf(filled, "agentName")));
    }
}
