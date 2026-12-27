using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ILD.Data;
using ILD.Data.Entities;
using System.Net.Http.Headers;
using ILD.Core.Services.Interfaces;
using ILD.Data.Enums;
using ILD.Data.Security;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.Integration;

/// <summary>
/// What an agent can see and do with attachments: the metadata arrives on the
/// work item it already reads and the bytes come from one route; a run alone adds
/// files to its work item and removes the ones an agent added, never a human's
/// (ADR-0044).
/// </summary>
public class AgentAttachmentApiTests(SharedApiFactory factory) : IClassFixture<SharedApiFactory>
{
    private static async Task<Guid> SeedRepositoryAsync(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var provider = new RemoteProvider
        {
            Id = Guid.NewGuid(),
            Name = "agent-attachments-provider",
            Type = "forgejo",
            Url = "https://example.invalid",
            CreatedAt = DateTime.UtcNow,
        };
        db.RemoteProviders.Add(provider);
        var repo = new Repository
        {
            Id = Guid.NewGuid(),
            Name = "agent-attachments-repo",
            CloneUrl = $"https://example.invalid/{Guid.NewGuid()}/repo.git",
            RemoteProviderId = provider.Id,
            CreatedAt = DateTime.UtcNow,
        };
        db.Repositories.Add(repo);
        await db.SaveChangesAsync();
        return repo.Id;
    }

    private static async Task<string> CreateWorkItemAsync(ApiFactory factory, HttpClient client)
    {
        var repositoryId = await SeedRepositoryAsync(factory);
        var resp = await client.PostAsJsonAsync("/api/v1/workitems", new
        {
            title = "an agent reads this",
            description = "",
            repositoryId = repositoryId.ToString(),
        });
        resp.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!;
    }

    private static async Task<Guid> UploadAsync(HttpClient client, string workItemId, string fileName, string contentType, byte[] bytes)
    {
        using var body = AttachmentUpload.Of(fileName, contentType, bytes);
        var resp = await client.PostAsync($"/api/v1/workitems/{workItemId}/attachments", body);
        resp.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement[0].GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task Get_workitem_carries_the_attachment_metadata_and_never_the_bytes()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var id = await CreateWorkItemAsync(factory, client);
        var bytes = Encoding.UTF8.GetBytes("a sketch of the layout");
        var attachmentId = await UploadAsync(client, id, "sketch.png", "image/png", bytes);

        var resp = await client.GetAsync($"/api/v1/agent/workitems/{id}", TestContext.Current.CancellationToken);
        resp.EnsureSuccessStatusCode();
        var raw = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var item = JsonDocument.Parse(raw).RootElement;

        var attachment = Assert.Single(item.GetProperty("attachments").EnumerateArray().ToList());
        Assert.Equal(attachmentId, attachment.GetProperty("id").GetGuid());
        Assert.Equal("sketch.png", attachment.GetProperty("fileName").GetString());
        Assert.Equal("image/png", attachment.GetProperty("contentType").GetString());
        Assert.Equal(bytes.Length, attachment.GetProperty("sizeBytes").GetInt64());
        Assert.DoesNotContain(Convert.ToBase64String(bytes), raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_item_with_no_attachments_reports_an_empty_array_rather_than_nothing()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var id = await CreateWorkItemAsync(factory, client);

        var item = await client.GetFromJsonAsync<JsonElement>($"/api/v1/agent/workitems/{id}", TestContext.Current.CancellationToken);

        Assert.True(item.TryGetProperty("attachments", out var attachments));
        Assert.Equal(JsonValueKind.Array, attachments.ValueKind);
        Assert.Empty(attachments.EnumerateArray().ToList());
    }

    [Fact]
    public async Task An_agent_can_download_an_attachment_it_saw_on_the_work_item()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var id = await CreateWorkItemAsync(factory, client);
        var bytes = AttachmentUpload.Bytes(512);
        var attachmentId = await UploadAsync(client, id, "diagram.png", "image/png", bytes);

        var download = await client.GetAsync($"/api/v1/agent/workitems/{id}/attachments/{attachmentId}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal("image/png", download.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("nosniff", Assert.Single(download.Headers.GetValues("X-Content-Type-Options")));
    }

    [Fact]
    public async Task The_agent_download_route_is_404_for_an_unknown_item_or_attachment()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var id = await CreateWorkItemAsync(factory, client);
        var real = await UploadAsync(client, id, "real.png", "image/png", AttachmentUpload.Bytes(8));

        // A route that exists, so a 404 cannot merely mean "no such route".
        var served = await client.GetAsync($"/api/v1/agent/workitems/{id}/attachments/{real}", TestContext.Current.CancellationToken);
        var unknownItem = await client.GetAsync($"/api/v1/agent/workitems/999999/attachments/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        var unknownAttachment = await client.GetAsync($"/api/v1/agent/workitems/{id}/attachments/{Guid.NewGuid()}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknownItem.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknownAttachment.StatusCode);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Guid> SeedRunAsync(string? workItemId = null)
    {
        // A run works on an item that exists: a run whose item cannot be read asks before it creates.
        var ownItem = workItemId ?? await CreateWorkItemAsync(factory, await factory.CreateAuthenticatedClientAsync());
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "agent-attachment-template" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = workItemId ?? ownItem,
            LoopTemplateVersionId = version.Id,
            Status = LoopRunStatus.Running,
            RecoveryPolicy = RecoveryPolicy.AutoResume,
            StartedAt = DateTime.UtcNow,
        };
        db.AddRange(template, version, run);
        await db.SaveChangesAsync(Ct);
        await factory.PutFromBeforeClaimsAsync(ownItem, ILD.Core.Services.Remote.RemoteWorkItemStatus.Running);
        return run.Id;
    }

    private static HttpRequestMessage AgentRequest(HttpMethod method, string url, string token, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private string RunToken(Guid runId) => factory.Services.IssueAgentToken(AgentTokenSource.Run, runId);

    private Task<HttpResponseMessage> AgentUploadAsync(string token, string workItemId, string fileName = "shot.png", string contentType = "image/png", byte[]? bytes = null)
        => factory.CreateClient().SendAsync(
            AgentRequest(HttpMethod.Post, $"/api/v1/agent/workitems/{workItemId}/attachments", token, AttachmentUpload.Of(fileName, contentType, bytes ?? AttachmentUpload.Bytes(64))), Ct);

    private async Task<string> RunCreatedItemAsync(string runToken)
    {
        var repositoryId = await SeedRepositoryAsync(factory);
        var created = await factory.CreateClient().SendAsync(AgentRequest(HttpMethod.Post, "/api/v1/agent/workitems", runToken,
            JsonContent.Create(new { title = "agent shows a screenshot", description = "", repositoryId = repositoryId.ToString() })), Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return JsonDocument.Parse(await created.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> ListedAsync(HttpClient human, string workItemId)
        => await human.GetFromJsonAsync<JsonElement>($"/api/v1/workitems/{workItemId}/attachments", Ct);

    private async Task<bool> RecordedAsync(Guid attachmentId)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentAttachments.AnyAsync(a => a.AttachmentId == attachmentId, Ct);
    }

    [Fact]
    public async Task A_run_uploads_to_its_own_item_and_the_item_lists_the_file_as_the_agents()
    {
        var human = await factory.CreateAuthenticatedClientAsync();
        var runToken = RunToken(await SeedRunAsync());
        var id = await RunCreatedItemAsync(runToken);
        var humansFile = await UploadAsync(human, id, "mine.png", "image/png", AttachmentUpload.Bytes(16));
        var bytes = AttachmentUpload.Bytes(300, seed: 3);

        var response = await AgentUploadAsync(runToken, id, bytes: bytes);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement[0];
        var agentsFile = created.GetProperty("id").GetGuid();
        Assert.Equal("shot.png", created.GetProperty("fileName").GetString());
        Assert.Equal(2, (await ListedAsync(human, id)).GetArrayLength());
        var download = await human.GetAsync($"/api/v1/workitems/{id}/attachments/{agentsFile}", Ct);
        Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync(Ct));

        var item = await human.GetFromJsonAsync<JsonElement>($"/api/v1/workitems/{id}", Ct);
        Assert.Equal([agentsFile], item.GetProperty("agentUploadedAttachmentIds").EnumerateArray().Select(e => e.GetGuid()).ToArray());

        var seenByAgent = await (await factory.CreateClient().SendAsync(AgentRequest(HttpMethod.Get, $"/api/v1/agent/workitems/{id}", runToken), Ct))
            .Content.ReadFromJsonAsync<JsonElement>(Ct);
        var flags = seenByAgent.GetProperty("attachments").EnumerateArray()
            .ToDictionary(a => a.GetProperty("id").GetGuid(), a => a.GetProperty("uploadedByAgent").GetBoolean());
        Assert.False(flags[humansFile]);
        Assert.True(flags[agentsFile]);
    }

    [Fact]
    public async Task Only_a_run_may_upload_and_only_to_an_item_it_reaches()
    {
        var human = await factory.CreateAuthenticatedClientAsync();
        var runToken = RunToken(await SeedRunAsync());
        var id = await RunCreatedItemAsync(runToken);
        var otherRunToken = RunToken(await SeedRunAsync());
        var chatToken = factory.Services.IssueAgentToken(AgentTokenSource.Chat, Guid.NewGuid());
        var grant = await human.PostAsJsonAsync("/api/v1/external-grants", new { name = "attach", lifetimeMinutes = 60, permissions = GrantPresets.Of("Full") }, Ct);
        var grantToken = JsonDocument.Parse(await grant.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("token").GetString()!;

        foreach (var token in new[] { otherRunToken, chatToken, grantToken })
            Assert.Equal(HttpStatusCode.Forbidden, (await AgentUploadAsync(token, id)).StatusCode);
        using var body = AttachmentUpload.Of("shot.png", "image/png", AttachmentUpload.Bytes(8));
        Assert.Equal(HttpStatusCode.Forbidden, (await human.PostAsync($"/api/v1/agent/workitems/{id}/attachments", body, Ct)).StatusCode);

        Assert.Empty((await ListedAsync(human, id)).EnumerateArray());
    }

    [Fact]
    public async Task An_upload_beyond_the_limits_is_a_400_as_it_is_for_a_human()
    {
        var human = await factory.CreateAuthenticatedClientAsync();
        var runToken = RunToken(await SeedRunAsync());
        var id = await RunCreatedItemAsync(runToken);

        var notAnUpload = await factory.CreateClient().SendAsync(
            AgentRequest(HttpMethod.Post, $"/api/v1/agent/workitems/{id}/attachments", runToken, JsonContent.Create(new { })), Ct);
        var tooMany = await factory.CreateClient().SendAsync(AgentRequest(HttpMethod.Post, $"/api/v1/agent/workitems/{id}/attachments", runToken,
            AttachmentUpload.Of(Enumerable.Range(0, 11).Select(i => ($"{i}.png", (string?)"image/png", AttachmentUpload.Bytes(4))).ToArray())), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, notAnUpload.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        Assert.Contains("at most", await tooMany.Content.ReadAsStringAsync(Ct));
        Assert.Empty((await ListedAsync(human, id)).EnumerateArray());
    }

    [Fact]
    public async Task A_run_deletes_an_attachment_an_agent_uploaded_even_from_an_earlier_run()
    {
        var human = await factory.CreateAuthenticatedClientAsync();
        var firstRun = await SeedRunAsync();
        var firstToken = RunToken(firstRun);
        var id = await RunCreatedItemAsync(firstToken);
        var stale = Guid.Parse(JsonDocument.Parse(await (await AgentUploadAsync(firstToken, id)).Content.ReadAsStringAsync(Ct)).RootElement[0].GetProperty("id").GetString()!);
        var secondToken = RunToken(await SeedRunAsync(workItemId: id));

        var deleted = await factory.CreateClient().SendAsync(AgentRequest(HttpMethod.Delete, $"/api/v1/agent/workitems/{id}/attachments/{stale}", secondToken), Ct);

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Empty((await ListedAsync(human, id)).EnumerateArray());
        Assert.False(await RecordedAsync(stale));
    }

    [Fact]
    public async Task A_run_may_not_delete_a_human_s_attachment_and_the_file_stays()
    {
        var human = await factory.CreateAuthenticatedClientAsync();
        var runToken = RunToken(await SeedRunAsync());
        var id = await RunCreatedItemAsync(runToken);
        var humansFile = await UploadAsync(human, id, "mine.png", "image/png", AttachmentUpload.Bytes(16));

        var refused = await factory.CreateClient().SendAsync(AgentRequest(HttpMethod.Delete, $"/api/v1/agent/workitems/{id}/attachments/{humansFile}", runToken), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("human", await refused.Content.ReadAsStringAsync(Ct));
        Assert.Equal(humansFile, Assert.Single((await ListedAsync(human, id)).EnumerateArray()).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Only_a_run_may_delete_an_agent_attachment()
    {
        var human = await factory.CreateAuthenticatedClientAsync();
        var runToken = RunToken(await SeedRunAsync());
        var id = await RunCreatedItemAsync(runToken);
        var agentsFile = Guid.Parse(JsonDocument.Parse(await (await AgentUploadAsync(runToken, id)).Content.ReadAsStringAsync(Ct)).RootElement[0].GetProperty("id").GetString()!);
        var chatToken = factory.Services.IssueAgentToken(AgentTokenSource.Chat, Guid.NewGuid());

        var chat = await factory.CreateClient().SendAsync(AgentRequest(HttpMethod.Delete, $"/api/v1/agent/workitems/{id}/attachments/{agentsFile}", chatToken), Ct);
        var user = await human.DeleteAsync($"/api/v1/agent/workitems/{id}/attachments/{agentsFile}", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, chat.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, user.StatusCode);
        Assert.Single((await ListedAsync(human, id)).EnumerateArray());
    }

    [Fact]
    public async Task The_record_goes_when_a_human_deletes_the_attachment()
    {
        var human = await factory.CreateAuthenticatedClientAsync();
        var runToken = RunToken(await SeedRunAsync());
        var id = await RunCreatedItemAsync(runToken);
        var first = Guid.Parse(JsonDocument.Parse(await (await AgentUploadAsync(runToken, id)).Content.ReadAsStringAsync(Ct)).RootElement[0].GetProperty("id").GetString()!);
        Assert.True(await RecordedAsync(first));

        await human.DeleteAsync($"/api/v1/workitems/{id}/attachments/{first}", Ct);
        Assert.False(await RecordedAsync(first));
    }

    [Fact]
    public async Task The_records_go_when_the_work_item_is_deleted()
    {
        var human = await factory.CreateAuthenticatedClientAsync();
        var runToken = RunToken(await SeedRunAsync());
        var id = await RunCreatedItemAsync(runToken);
        var first = Guid.Parse(JsonDocument.Parse(await (await AgentUploadAsync(runToken, id)).Content.ReadAsStringAsync(Ct)).RootElement[0].GetProperty("id").GetString()!);
        var second = Guid.Parse(JsonDocument.Parse(await (await AgentUploadAsync(runToken, id, "two.png")).Content.ReadAsStringAsync(Ct)).RootElement[0].GetProperty("id").GetString()!);
        Assert.True(await RecordedAsync(first));
        Assert.True(await RecordedAsync(second));

        Assert.Equal(HttpStatusCode.OK, (await human.DeleteAsync($"/api/v1/workitems/{id}", Ct)).StatusCode);

        Assert.False(await RecordedAsync(first));
        Assert.False(await RecordedAsync(second));
    }
}
