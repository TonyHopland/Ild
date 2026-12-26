using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace ILD.Tests.Integration;

/// <summary>
/// What the chat-control routes answer when the WorkItem server cannot be reached: a 503 naming the outage, as every
/// other work item route does, never a 500.
/// </summary>
public sealed class ChatControlOutageTests(ChatControlOutageTests.Host host) : IClassFixture<ChatControlOutageTests.Host>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class Host : IAsyncLifetime
    {
        public ApiFactory Factory { get; } = new(configureServices: services =>
        {
            var client = new Mock<IWorkItemServerClient>();
            client.Setup(c => c.GetAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("Connection refused (workitem-server.invalid:8081)"));
            services.ReplaceSingleton(client.Object);
        });

        public HttpClient Operator { get; private set; } = null!;

        public async ValueTask InitializeAsync() => Operator = await Factory.CreateAuthenticatedClientAsync();

        public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
    }

    private async Task<Guid> SeedChatAsync()
    {
        using var scope = host.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var chat = new ChatSession
        {
            Id = Guid.NewGuid(), UserId = host.Factory.AdminUsername, Name = "Release chat", AiAgentId = Guid.NewGuid(), ProviderType = "claude-code",
            ToolAllowlistCsv = "ild", ScratchPath = "/tmp/ild-test-chat-outage", CreatedAt = DateTime.UtcNow, Permissions = ActorPermissions.ForNewChat(),
        };
        db.ChatSessions.Add(chat);
        await db.SaveChangesAsync(Ct);
        return chat.Id;
    }

    private async Task<HttpResponseMessage> AsChatAsync(Guid chat, string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.Factory.Services.IssueAgentToken(AgentTokenSource.Chat, chat));
        return await host.Factory.CreateClient().SendAsync(request, Ct);
    }

    private static async Task AssertReportsTheOutageAsync(HttpResponseMessage response, string error = "WorkItem Server unreachable")
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        Assert.Equal(error, body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_chat_calling_a_control_route_or_following_is_told_the_work_item_server_is_unreachable()
    {
        var chat = await SeedChatAsync();

        await AssertReportsTheOutageAsync(await AsChatAsync(chat, "/api/v1/agent/workitems/WI-1/queue", new { }), "The WorkItem Server did not answer. Nothing was changed.");
        await AssertReportsTheOutageAsync(await AsChatAsync(chat, "/api/v1/agent/chat/follows", new { workItemId = "WI-1" }));
    }

    [Fact]
    public async Task The_operator_following_or_listing_an_item_is_told_the_work_item_server_is_unreachable()
    {
        var chat = await SeedChatAsync();

        await AssertReportsTheOutageAsync(await host.Operator.PostAsJsonAsync($"/api/v1/chat/{chat}/follows", new { workItemId = "WI-1" }, Ct));
        await AssertReportsTheOutageAsync(await host.Operator.PutAsJsonAsync($"/api/v1/chat/{chat}/settings", new { addWorkItemIds = new[] { "WI-1" } }, Ct));
    }
}
