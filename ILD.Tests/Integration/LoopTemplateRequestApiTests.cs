using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.Entities;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.Integration;

/// <summary>
/// Loop template requests over HTTP (ADR-0028, ADR-0048): an AI asks against the latest version, a person saves it as
/// asked or from the Loop Editor, and any new version makes the template's other pending requests stale.
/// </summary>
public class LoopTemplateRequestApiTests(SharedApiFactory factory) : IClassFixture<SharedApiFactory>
{
    private const string TemplatesUrl = "/api/v1/looptemplates";
    private const string AgentRequestsUrl = "/api/v1/agent/loop-templates/requests";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static object Graph(string buildCommand = "make") => new
    {
        nodes = new object[]
        {
            new { id = "start", type = "Start", label = "Start", config = new { } },
            new { id = "build", type = "Cmd", label = "Build", config = new { command = buildCommand } },
            new { id = "cleanup", type = "Cleanup", label = "Cleanup", config = new { } },
        },
        edges = new object[]
        {
            new { id = "e1", sourceNodeId = "start", targetNodeId = "build", edgeType = "OnSuccess", name = (string?)null },
            new { id = "e2", sourceNodeId = "build", targetNodeId = "cleanup", edgeType = "OnSuccess", name = (string?)null },
        },
    };

    private static JsonObject SaveBody(string name, string buildCommand, Guid? fromRequestId = null)
    {
        var body = JsonSerializer.SerializeToNode(Graph(buildCommand))!.AsObject();
        body["name"] = name;
        body["description"] = "A loop.";
        body["recoveryPolicy"] = "AutoResume";
        if (fromRequestId is { } id) body["fromRequestId"] = id;
        return body;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage resp)
        => JsonDocument.Parse(await resp.Content.ReadAsStringAsync(Ct)).RootElement;

    private sealed record Setup(HttpClient Human, HttpClient Agent, string Name, Guid TemplateId);

    private async Task<Guid> SeedChatAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var session = new ChatSession
        {
            Id = Guid.NewGuid(), UserId = "request-tester", AiProviderId = Guid.NewGuid(), ProviderType = "claude-code", ToolAllowlistCsv = "ild",
            ScratchPath = Path.Combine(Path.GetTempPath(), "ild-test-request-chat", Guid.NewGuid().ToString("N")), CreatedAt = DateTime.UtcNow,
        };
        db.ChatSessions.Add(session);
        await db.SaveChangesAsync(Ct);
        return session.Id;
    }

    private async Task<Setup> StartAsync()
    {
        var human = await factory.CreateAuthenticatedClientAsync();
        var agent = factory.CreateClient();
        agent.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", factory.Services.IssueAgentToken(AgentTokenSource.Chat, await SeedChatAsync()));
        var name = $"Release {Guid.NewGuid():N}";
        var created = await human.PostAsJsonAsync(TemplatesUrl, SaveBody(name, "make"), Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return new(human, agent, name, (await ReadAsync(created)).GetProperty("id").GetGuid());
    }

    private static async Task<HttpResponseMessage> AskAsync(Setup s, int baseVersion, string buildCommand)
    {
        var document = SaveBody(s.Name, buildCommand);
        document["$schema"] = "ild-loop-template/v2";
        return await s.Agent.PostAsJsonAsync(AgentRequestsUrl, new
        {
            nameOrId = s.TemplateId.ToString(), baseVersion, document = document.ToJsonString(), rationale = "Builds keep failing.",
        }, Ct);
    }

    private static async Task<Guid> AskOkAsync(Setup s, int baseVersion, string buildCommand)
    {
        var resp = await AskAsync(s, baseVersion, buildCommand);
        Assert.True(resp.StatusCode == HttpStatusCode.Created, $"{(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync(Ct)}");
        return (await ReadAsync(resp)).GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> RequestAsync(Setup s, Guid id)
        => await ReadAsync(await s.Human.GetAsync($"/api/v1/requests/{id}", Ct));

    private static async Task<int> LatestVersionAsync(Setup s)
        => (await ReadAsync(await s.Human.GetAsync($"{TemplatesUrl}/{s.TemplateId}", Ct))).GetProperty("version").GetInt32();

    [Fact]
    public async Task A_request_against_the_latest_version_waits_and_its_detail_carries_the_document_a_list_leaves_out()
    {
        var s = await StartAsync();

        var id = await AskOkAsync(s, 1, "make -j4");

        var detail = await RequestAsync(s, id);
        Assert.Equal(("loopTemplate", "pending"), (detail.GetProperty("kind").GetString(), detail.GetProperty("state").GetString()));
        Assert.Equal(JsonValueKind.String, detail.GetProperty("payload").GetProperty("document").ValueKind);
        var listed = await ReadAsync(await s.Human.GetAsync("/api/v1/requests?state=pending&kind=loopTemplate", Ct));
        var row = listed.EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == id);
        Assert.False(row.GetProperty("payload").TryGetProperty("document", out _));
        Assert.Equal(1, await LatestVersionAsync(s));
    }

    [Fact]
    public async Task A_request_against_an_older_version_is_refused_with_the_latest_and_stores_nothing()
    {
        var s = await StartAsync();
        var saved = await s.Human.PutAsJsonAsync($"{TemplatesUrl}/{s.TemplateId}", SaveBody(s.Name, "make -j2"), Ct);
        Assert.True(saved.IsSuccessStatusCode);

        var resp = await AskAsync(s, 1, "make -j4");

        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        Assert.Equal(2, (await ReadAsync(resp)).GetProperty("latestVersion").GetInt32());
        var pending = await ReadAsync(await s.Human.GetAsync("/api/v1/requests?state=pending&kind=loopTemplate", Ct));
        Assert.DoesNotContain(pending.EnumerateArray(), r => r.GetProperty("payload").GetProperty("loopTemplateId").GetGuid() == s.TemplateId);
    }

    [Fact]
    public async Task Approving_the_request_as_it_is_saves_the_stored_document_as_the_next_version()
    {
        var s = await StartAsync();
        var id = await AskOkAsync(s, 1, "make -j4");

        var approved = await s.Human.PostAsync($"/api/v1/requests/{id}/approve", null, Ct);

        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var body = await ReadAsync(approved);
        Assert.Equal(("approved", "version 2"), (body.GetProperty("state").GetString(), body.GetProperty("outcome").GetString()));
        Assert.Equal(2, await LatestVersionAsync(s));
    }

    [Fact]
    public async Task Saving_from_the_loop_editor_with_the_request_id_approves_it_and_says_so()
    {
        var s = await StartAsync();
        var id = await AskOkAsync(s, 1, "make -j4");

        var saved = await s.Human.PutAsJsonAsync($"{TemplatesUrl}/{s.TemplateId}", SaveBody(s.Name, "make -j8 --edited", fromRequestId: id), Ct);

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.True((await ReadAsync(saved)).GetProperty("requestApplied").GetBoolean());
        var detail = await RequestAsync(s, id);
        Assert.Equal("approved", detail.GetProperty("state").GetString());
        Assert.StartsWith("version 2", detail.GetProperty("outcome").GetString());
        Assert.Equal(2, await LatestVersionAsync(s));
    }

    [Fact]
    public async Task Saving_with_a_request_id_that_is_no_longer_pending_is_a_plain_save()
    {
        var s = await StartAsync();
        var id = await AskOkAsync(s, 1, "make -j4");
        await s.Human.PostAsJsonAsync($"/api/v1/requests/{id}/reject", new { reason = "No." }, Ct);

        var saved = await s.Human.PutAsJsonAsync($"{TemplatesUrl}/{s.TemplateId}", SaveBody(s.Name, "make -j8", fromRequestId: id), Ct);

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.False((await ReadAsync(saved)).GetProperty("requestApplied").GetBoolean());
        Assert.Equal("rejected", (await RequestAsync(s, id)).GetProperty("state").GetString());
        Assert.Equal(2, await LatestVersionAsync(s));
    }

    [Fact]
    public async Task A_new_version_makes_the_other_pending_requests_for_the_template_stale_and_approving_one_is_refused()
    {
        var s = await StartAsync();
        var id = await AskOkAsync(s, 1, "make -j4");

        var plain = await s.Human.PutAsJsonAsync($"{TemplatesUrl}/{s.TemplateId}", SaveBody(s.Name, "make -j2"), Ct);
        Assert.True(plain.IsSuccessStatusCode);

        Assert.Equal("stale", (await RequestAsync(s, id)).GetProperty("state").GetString());
        var approve = await s.Human.PostAsync($"/api/v1/requests/{id}/approve", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, approve.StatusCode);
        Assert.Equal(2, await LatestVersionAsync(s));
    }

    [Fact]
    public async Task Rejecting_the_request_keeps_the_reason_and_saves_nothing()
    {
        var s = await StartAsync();
        var id = await AskOkAsync(s, 1, "make -j4");

        var rejected = await s.Human.PostAsJsonAsync($"/api/v1/requests/{id}/reject", new { reason = "Keep one job." }, Ct);

        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        var body = await ReadAsync(rejected);
        Assert.Equal(("rejected", "Keep one job."), (body.GetProperty("state").GetString(), body.GetProperty("reason").GetString()));
        Assert.Equal(1, await LatestVersionAsync(s));
    }

    [Fact]
    public async Task Asking_again_supersedes_the_earlier_request_and_the_agent_reads_its_own_by_kind()
    {
        var s = await StartAsync();
        var first = await AskOkAsync(s, 1, "make -j4");
        var second = await AskOkAsync(s, 1, "make -j6");

        var earlier = await RequestAsync(s, first);
        Assert.Equal(("stale", true), (earlier.GetProperty("state").GetString(), earlier.GetProperty("superseded").GetBoolean()));
        var own = await ReadAsync(await s.Agent.GetAsync("/api/v1/agent/requests?kind=loopTemplate", Ct));
        Assert.Equal(new[] { first, second }.Order(), own.EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).Order());
        Assert.All(own.EnumerateArray(), r => Assert.False(r.GetProperty("payload").TryGetProperty("document", out _)));
    }
}
