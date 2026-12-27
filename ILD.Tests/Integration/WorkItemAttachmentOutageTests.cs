using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ILD.Core.Services.Remote;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Security;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace ILD.Tests.Integration;

/// <summary>
/// What every attachment route answers when the WorkItem server — which holds
/// the bytes — cannot be reached. It is a 503 naming the outage, never a 500 and
/// never a 404: a caller told "no such attachment" goes looking for a file that
/// is sitting safely in a database nobody can currently reach, and a delete
/// answered 204 or 404 would have them believe it is gone.
/// </summary>
public sealed class WorkItemAttachmentOutageTests : IClassFixture<WorkItemAttachmentOutageTests.Host>
{
    public sealed class Host : IAsyncLifetime
    {
        public ApiFactory Factory { get; } = UnreachableWorkItemServer();

        public ValueTask InitializeAsync() => ValueTask.CompletedTask;

        public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
    }

    private readonly ApiFactory _factory;

    public WorkItemAttachmentOutageTests(Host host) => _factory = host.Factory;

    private const string WorkItemId = "42";

    /// <summary>An ILD API whose WorkItem server refuses every attachment call the way a dead one does.</summary>
    private static ApiFactory UnreachableWorkItemServer()
    {
        var outage = new HttpRequestException("Connection refused (workitem-server:8081)");
        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.ListAttachmentsAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(outage);
        client.Setup(c => c.UploadAttachmentsAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<RemoteAttachmentUpload>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(outage);
        client.Setup(c => c.GetAttachmentAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(outage);
        client.Setup(c => c.DeleteAttachmentAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(outage);

        return new ApiFactory(configureServices: services => services.ReplaceSingleton(client.Object));
    }

    private static async Task AssertReportsTheOutageAsync(HttpResponseMessage resp)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("WorkItem Server unreachable", body.GetProperty("error").GetString());
        Assert.Contains("Connection refused", body.GetProperty("detail").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Listing_attachments_while_the_server_is_unreachable_is_reported_as_the_outage()
    {
        var factory = _factory;
        var client = await factory.CreateAuthenticatedClientAsync();

        await AssertReportsTheOutageAsync(await client.GetAsync($"/api/v1/workitems/{WorkItemId}/attachments", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Uploading_while_the_server_is_unreachable_is_reported_as_the_outage_and_not_as_a_refusal()
    {
        var factory = _factory;
        var client = await factory.CreateAuthenticatedClientAsync();

        using var body = AttachmentUpload.Of("sketch.png", "image/png", Encoding.UTF8.GetBytes("a sketch"));
        await AssertReportsTheOutageAsync(await client.PostAsync($"/api/v1/workitems/{WorkItemId}/attachments", body, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Downloading_while_the_server_is_unreachable_is_reported_as_the_outage()
    {
        var factory = _factory;
        var client = await factory.CreateAuthenticatedClientAsync();

        await AssertReportsTheOutageAsync(
            await client.GetAsync($"/api/v1/workitems/{WorkItemId}/attachments/{Guid.NewGuid()}", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Deleting_while_the_server_is_unreachable_is_the_outage_and_never_a_404()
    {
        var factory = _factory;
        var client = await factory.CreateAuthenticatedClientAsync();

        var resp = await client.DeleteAsync($"/api/v1/workitems/{WorkItemId}/attachments/{Guid.NewGuid()}", TestContext.Current.CancellationToken);

        Assert.NotEqual(HttpStatusCode.NotFound, resp.StatusCode);
        await AssertReportsTheOutageAsync(resp);
    }

    [Fact]
    public async Task An_agent_downloading_while_the_server_is_unreachable_is_told_so_too()
    {
        var factory = _factory;
        var client = await factory.CreateAuthenticatedClientAsync();

        await AssertReportsTheOutageAsync(
            await client.GetAsync($"/api/v1/agent/workitems/{WorkItemId}/attachments/{Guid.NewGuid()}", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_run_uploading_or_deleting_while_the_server_is_unreachable_is_told_so_too()
    {
        var runId = Guid.NewGuid();
        var token = _factory.Services.IssueAgentToken(AgentTokenSource.Run, runId);
        var http = _factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        using var body = AttachmentUpload.Of("shot.png", "image/png", Encoding.UTF8.GetBytes("a screenshot"));
        await AssertReportsTheOutageAsync(await http.PostAsync($"/api/v1/agent/workitems/{WorkItemId}/attachments", body, TestContext.Current.CancellationToken));

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var attachmentId = Guid.NewGuid();
            db.AgentAttachments.Add(new AgentAttachment { AttachmentId = attachmentId, WorkItemId = WorkItemId, LoopRunId = runId, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            await AssertReportsTheOutageAsync(await http.DeleteAsync($"/api/v1/agent/workitems/{WorkItemId}/attachments/{attachmentId}", TestContext.Current.CancellationToken));
        }
    }
}

/// <summary>A WorkItem server that times out while ILD checks whether a run may change an item's attachments is the outage too.</summary>
public sealed class WorkItemAttachmentTimeoutTests
{
    [Fact]
    public async Task A_run_whose_attachment_check_times_out_is_told_of_the_outage_and_nothing_is_uploaded()
    {
        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.GetAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."));
        await using var factory = new ApiFactory(configureServices: services => services.ReplaceSingleton(client.Object));
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", factory.Services.IssueAgentToken(AgentTokenSource.Run, Guid.NewGuid()));

        using var body = AttachmentUpload.Of("shot.png", "image/png", Encoding.UTF8.GetBytes("a screenshot"));
        var resp = await http.PostAsync("/api/v1/agent/workitems/42/attachments", body, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        Assert.Equal("The WorkItem Server did not answer. Nothing was changed.",
            JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.GetProperty("error").GetString());
        client.Verify(c => c.UploadAttachmentsAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<string>(),
            It.IsAny<IReadOnlyList<RemoteAttachmentUpload>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
