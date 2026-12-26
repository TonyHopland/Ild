using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace ILD.Tests.WorkItemServer;

/// <summary>Claims over HTTP: the header that names an ILD, and the answers its refusals have.</summary>
public sealed class WorkItemClaimApiTests : IClassFixture<WorkItemClaimApiTests.Server>
{
    public sealed class Server() : WorkItemServerFactory("claim-key");

    private const string HeaderName = "X-ILD-Instance";

    private readonly Server _server;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public WorkItemClaimApiTests(Server server) => _server = server;

    private static string Encode(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

    private HttpClient Ild(string name, string? url = null)
    {
        var client = _server.AuthedClient();
        client.DefaultRequestHeaders.Add(HeaderName, Encode(JsonSerializer.Serialize(new { id = Guid.NewGuid(), name, url })));
        return client;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> ClaimedByAsync(HttpClient ild, string? branch = null)
    {
        var ildBlock = new { version = 4, repositoryAddress = "example.com/owner/repo" };
        var created = await JsonAsync(await ild.PostAsJsonAsync("/workitems", new { title = "x", forceStatus = 2, branchNameOverride = branch, ild = ildBlock }, Ct));
        var id = created.GetProperty("id").GetString()!;
        Assert.True((await JsonAsync(await ild.PostAsJsonAsync($"/workitems/{id}/transition", new { targetStatus = 3 }, Ct))).GetProperty("success").GetBoolean());
        return id;
    }

    [Fact]
    public async Task A_write_to_an_item_another_ILD_holds_is_a_conflict_that_names_it_and_attachments_are_writes_too()
    {
        using var gaming = Ild("Gaming PC");
        using var cluster = Ild("Clustér");
        var id = await ClaimedByAsync(cluster);
        MultipartFormDataContent File() => new() { { new ByteArrayContent([1, 2, 3]), "files", "a.png" } };
        var attached = await JsonAsync(await cluster.PostAsync($"/workitems/{id}/attachments", File(), Ct));

        HttpResponseMessage[] refusals =
        [
            await gaming.PutAsJsonAsync($"/workitems/{id}", new { title = "mine" }, Ct),
            await gaming.PostAsync($"/workitems/{id}/attachments", File(), Ct),
            await gaming.DeleteAsync($"/workitems/{id}/attachments/{attached[0].GetProperty("id").GetString()}", Ct),
        ];

        foreach (var refusal in refusals)
        {
            Assert.Equal(HttpStatusCode.Conflict, refusal.StatusCode);
            var body = await JsonAsync(refusal);
            Assert.Equal(("Claimed by Clustér", "Clustér"), (body.GetProperty("error").GetString(), body.GetProperty("claimedBy").GetString()));
        }
        Assert.Equal(1, (await gaming.GetFromJsonAsync<JsonElement>($"/workitems/{id}/attachments", Ct)).GetArrayLength());
    }

    [Fact]
    public async Task A_heartbeat_that_leaves_the_branch_out_keeps_it_and_one_with_null_frees_it()
    {
        using var gaming = Ild("Gaming PC");
        using var cluster = Ild("Cluster");
        var first = await ClaimedByAsync(gaming, "feature/x");
        var second = await ClaimedByAsync(cluster, "feature/y");
        Task<HttpResponseMessage> TakeBranchAsync() => cluster.PutAsJsonAsync($"/workitems/{second}", new { branchNameOverride = "feature/x" }, Ct);
        Task<HttpResponseMessage> BeatAsync(object held) => gaming.PostAsJsonAsync("/workitems/heartbeat", new { held = new[] { held } }, Ct);

        await BeatAsync(new { id = first, number = 1 });
        var refused = await TakeBranchAsync();
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var body = await JsonAsync(refused);
        Assert.Equal(($"The branch feature/x is in use by #{first}", "branchInUse"), (body.GetProperty("error").GetString(), body.GetProperty("refusal").GetString()));

        await BeatAsync(new { id = first, number = 1, branch = (string?)null });
        Assert.Equal(HttpStatusCode.OK, (await TakeBranchAsync()).StatusCode);
    }

    [Fact]
    public async Task The_ILDs_are_listed_by_name_and_no_answer_holds_an_id()
    {
        using var gaming = Ild("Gaming PC", "https://gaming.example.test");
        using var cluster = Ild("Cluster", "javascript:alert(1)");
        var id = await ClaimedByAsync(gaming);

        var item = await cluster.GetStringAsync($"/workitems/{id}", Ct);
        var instances = await cluster.GetFromJsonAsync<JsonElement>("/instances", Ct);

        (string?, bool) Of(string name)
        {
            var one = instances.EnumerateArray().First(i => i.GetProperty("name").GetString() == name && i.GetProperty("url").ValueKind
                == (name == "Cluster" ? JsonValueKind.Null : JsonValueKind.String));
            return (one.GetProperty("url").GetString(), one.GetProperty("isYou").GetBoolean());
        }
        Assert.Equal(("https://gaming.example.test", false), Of("Gaming PC"));
        Assert.Equal((null, true), Of("Cluster"));
        await using var db = _server.NewDbContext();
        Assert.All(db.Instances.Select(i => i.Id).ToList(), known =>
        {
            Assert.DoesNotContain(known.ToString(), item, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(known.ToString(), instances.GetRawText(), StringComparison.OrdinalIgnoreCase);
        });
    }

    [Theory]
    [InlineData("not base64")]
    [InlineData("bnVsbA==")]
    [InlineData("eyJpZCI6IngiLCJuYW1lIjoiUEMifQ==")]
    public async Task An_unreadable_identity_is_refused(string header)
    {
        using var client = _server.AuthedClient();
        client.DefaultRequestHeaders.Add(HeaderName, header);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/workitems", Ct)).StatusCode);
    }

    [Fact]
    public async Task An_ILD_without_an_identity_gets_the_reason_when_it_heartbeats()
    {
        using var identified = Ild("Gaming PC");
        await identified.GetAsync("/workitems", Ct);
        using var old = _server.AuthedClient();

        var refused = await old.GetAsync("/workitems/poll?activeIds=1", Ct);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("This ILD is too old for this WorkItem Server. Update it.", (await JsonAsync(refused)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.OK, (await old.GetAsync("/workitems/poll", Ct)).StatusCode);
    }
}
