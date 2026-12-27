using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace ILD.Tests.Integration;

/// <summary>A merge asked for under Ask, read and decided over the HTTP API (ADR-0047, ADR-0048).</summary>
public class MergeRequestApiTests(MergeRequestApiTests.Host host) : IClassFixture<MergeRequestApiTests.Host>
{
    private const string PrUrl = "https://example.invalid/owner/repo/pulls/1";
    private const string Head = "0123456789abcdef";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class Host : IAsyncLifetime
    {
        public Mock<IRemoteProvider> Provider { get; } = new();
        public ApiFactory Factory { get; }
        public HttpClient Operator { get; private set; } = null!;
        public Guid RepositoryId { get; private set; }

        public Host()
        {
            Provider.Setup(p => p.GetPullRequestSnapshotAsync(It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(() => Snapshot(RemotePrCiStatus.Pending));
            Factory = new ApiFactory(configureServices: services => services.AddScoped(_ => Provider.Object));
        }

        public static RemotePrSnapshot Snapshot(RemotePrCiStatus ci) => new(
            "title", "body", "open", false, true, "clean", ci, [], false, false, [], DateTime.UtcNow) { HeadSha = Head };

        public async ValueTask InitializeAsync()
        {
            Operator = await Factory.CreateAuthenticatedClientAsync();
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "merge-provider", Type = "forgejo", Url = "https://example.invalid", CreatedAt = DateTime.UtcNow };
            var repository = new Repository
            {
                Id = Guid.NewGuid(), Name = "repo", CloneUrl = "https://example.invalid/repo.git", RemoteProviderId = provider.Id,
                DefaultIntakeStatus = WorkItemStatus.Backlog, CreatedAt = DateTime.UtcNow,
            };
            db.AddRange(provider, repository);
            await db.SaveChangesAsync();
            RepositoryId = repository.Id;
        }

        public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
    }

    private sealed record Asked(string WorkItemId, string Token, Guid RequestId);

    private async Task<Asked> AskToMergeAsync()
    {
        var created = await host.Operator.PostAsJsonAsync("/api/v1/workitems",
            new { title = "to merge", description = "", repositoryId = host.RepositoryId.ToString() }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await ReadAsync(created)).GetProperty("id").GetString()!;
        using (var scope = host.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var template = new LoopTemplate { Id = Guid.NewGuid(), Name = $"merge-{id}" };
            var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
            db.AddRange(template, version, new LoopRun
            {
                Id = Guid.NewGuid(), WorkItemId = id, LoopTemplateVersionId = version.Id, Status = LoopRunStatus.WaitingHuman,
                HumanFeedbackReason = HumanFeedbackReasons.PrAwaitingMerge, StartedAt = DateTime.UtcNow,
                RepositoryId = host.RepositoryId, PrUrl = PrUrl,
            });
            await db.SaveChangesAsync(Ct);
        }
        await host.Factory.PutFromBeforeClaimsAsync(id, ILD.Core.Services.Remote.RemoteWorkItemStatus.HumanFeedback);

        var grant = await host.Operator.PostAsJsonAsync("/api/v1/external-grants",
            new { name = "merger", lifetimeMinutes = 60, permissions = GrantPresets.Of("Control") }, Ct);
        Assert.Equal(HttpStatusCode.Created, grant.StatusCode);
        var token = (await ReadAsync(grant)).GetProperty("token").GetString()!;

        var asked = await AgentAsync(token, HttpMethod.Post, $"/api/v1/agent/workitems/{id}/pr/merge");
        Assert.Equal(HttpStatusCode.Accepted, asked.StatusCode);
        return new Asked(id, token, (await ReadAsync(asked)).GetProperty("requestId").GetGuid());
    }

    private async Task<HttpResponseMessage> AgentAsync(string token, HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(new { }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await host.Factory.CreateClient().SendAsync(request, Ct);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();

    private static void AssertMergeRequest(JsonElement list, Guid id)
    {
        var view = list.EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == id);
        Assert.Equal(Head, view.GetProperty("snapshot").GetProperty("headSha").GetString());
        Assert.Equal(Head, view.GetProperty("payload").GetProperty("headSha").GetString());
    }

    [Fact]
    public async Task A_merge_asked_under_Ask_shows_in_every_request_list()
    {
        var asked = await AskToMergeAsync();

        var pending = await host.Operator.GetAsync("/api/v1/requests?state=pending", Ct);
        var item = await host.Operator.GetAsync($"/api/v1/requests?workItemId={asked.WorkItemId}", Ct);
        var own = await AgentAsync(asked.Token, HttpMethod.Get, "/api/v1/agent/requests");
        var one = await host.Operator.GetAsync($"/api/v1/requests/{asked.RequestId}", Ct);

        Assert.Equal(HttpStatusCode.OK, pending.StatusCode);
        AssertMergeRequest(await ReadAsync(pending), asked.RequestId);
        Assert.Equal(HttpStatusCode.OK, item.StatusCode);
        AssertMergeRequest(await ReadAsync(item), asked.RequestId);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        AssertMergeRequest(await ReadAsync(own), asked.RequestId);
        Assert.Equal(HttpStatusCode.OK, one.StatusCode);
    }

    [Fact]
    public async Task Rejecting_a_merge_request_answers_with_the_decided_request()
    {
        var asked = await AskToMergeAsync();

        var rejected = await host.Operator.PostAsJsonAsync($"/api/v1/requests/{asked.RequestId}/reject", new { reason = "not now" }, Ct);

        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Equal("rejected", (await ReadAsync(rejected)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Approving_a_merge_the_gate_refuses_answers_409_with_the_request_still_readable()
    {
        var asked = await AskToMergeAsync();

        var approved = await host.Operator.PostAsync($"/api/v1/requests/{asked.RequestId}/approve", null, Ct);

        Assert.Equal(HttpStatusCode.Conflict, approved.StatusCode);
        Assert.Equal(Head, (await ReadAsync(approved)).GetProperty("request").GetProperty("snapshot").GetProperty("headSha").GetString());
    }

    [Fact]
    public async Task A_row_that_does_not_parse_shows_without_failing_the_list()
    {
        var asked = await AskToMergeAsync();
        using (var scope = host.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Requests.Add(new Request
            {
                Id = Guid.NewGuid(), Kind = RequestKinds.Merge, WorkItemId = asked.WorkItemId, TargetKey = "merge:other",
                Payload = "not json", Snapshot = "0123abc", RequesterKind = RequesterKinds.Chat, RequesterId = Guid.NewGuid(),
                State = RequestStates.Pending, CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(Ct);
        }

        var item = await host.Operator.GetAsync($"/api/v1/requests?workItemId={asked.WorkItemId}", Ct);

        Assert.Equal(HttpStatusCode.OK, item.StatusCode);
        Assert.Equal(2, (await ReadAsync(item)).GetArrayLength());
    }
}
