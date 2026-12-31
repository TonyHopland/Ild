using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.Integration;

/// <summary>
/// The pipeline-level half of the authorization story: what the user-only
/// fallback policy must NOT break. Every endpoint being deny-by-default is only
/// safe if the handful of things that legitimately run without a session — the
/// SPA shell, its bundle, the probes — still do, and if the clients that cannot
/// send an Authorization header can still authenticate.
/// </summary>
public class AuthorizationPolicyTests(SharedApiFactory factory) : IClassFixture<SharedApiFactory>
{
    [Theory]
    [InlineData("/")]                    // UseDefaultFiles -> index.html
    [InlineData("/workitems")]           // an SPA route: served by the fallback
    [InlineData("/assets/app.js")]       // the bundle the shell then loads
    public async Task The_SPA_shell_is_served_to_a_caller_with_no_session(string path)
    {
        // Nobody can log in through a UI that itself demands a login, and the
        // fallback file is a routed endpoint, so it needs the explicit opt-out.
        var client = factory.CreateClient();

        var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/v1/health")]
    [InlineData("/metrics")]
    public async Task An_operational_endpoint_answers_without_a_session(string path)
    {
        var client = factory.CreateClient();

        var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/v1/loopruns/00000000-0000-0000-0000-000000000001/terminal")]
    [InlineData("/api/v1/aiproviders/00000000-0000-0000-0000-000000000001/interactive")]
    public async Task A_raw_WebSocket_endpoint_authenticates_from_the_access_token_query(string path)
    {
        // The worktree terminal and the interactive provider session are plain
        // controller actions the browser upgrades to a WebSocket, so the token
        // can only travel in the query string. Sent as an ordinary GET here: each
        // action's first act is to reject a non-upgrade request, so a 400 means
        // authorization let it through — which is the whole of what this pins.
        var client = factory.CreateClient();
        var token = await factory.GetAdminTokenAsync();

        var anonymous = await client.GetAsync(path, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var authenticated = await client.GetAsync($"{path}?access_token={token}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, authenticated.StatusCode);
    }

    [Theory]
    [InlineData("/api/v1/looprins")]
    [InlineData("/hubs/loop-runs")]
    [InlineData("/metrics/summary")]
    public async Task An_unknown_path_under_a_non_SPA_prefix_is_not_answered_with_the_SPA(string path)
    {
        // The SPA fallback is a catch-all over every extensionless path, so
        // without a narrower fallback ahead of it a mistyped API route would come
        // back as 200 text/html — and to an anonymous caller at that.
        var client = factory.CreateClient();

        var anonymous = await client.GetAsync(path, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var authenticated = await (await factory.CreateAuthenticatedClientAsync()).GetAsync(path, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, authenticated.StatusCode);
        Assert.DoesNotContain("ILD-UI-SPA-MARKER", await authenticated.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_rejected_request_keeps_the_401_body_clients_already_parse()
    {
        var client = factory.CreateClient();

        var missing = await client.GetAsync("/api/v1/repositories", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal("application/json", missing.Content.Headers.ContentType?.MediaType);
        var body = await missing.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal("Unauthorized", body.GetProperty("error").GetString());
        Assert.Equal("No authentication token provided", body.GetProperty("message").GetString());

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/repositories");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "not-a-session");
        var rejected = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Equal(
            "Invalid or expired session",
            (await rejected.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_hub_authenticates_from_the_access_token_query_on_negotiate_and_on_the_socket()
    {
        // A browser cannot put a header on a WebSocket handshake, so SignalR
        // appends the token to the query string instead. Both legs are separate
        // requests through the whole pipeline and both have to be let in.
        var token = await factory.GetAdminTokenAsync();
        var client = factory.CreateClient();

        var anonymous = await client.PostAsync("/hubs/loop-run/negotiate?negotiateVersion=1", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var negotiate = await client.PostAsync($"/hubs/loop-run/negotiate?negotiateVersion=1&access_token={token}", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, negotiate.StatusCode);
        var connectionToken = (await negotiate.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
            .GetProperty("connectionToken").GetString();

        var sockets = factory.Server.CreateWebSocketClient();
        var hub = new Uri(factory.Server.BaseAddress, $"/hubs/loop-run?id={connectionToken}&access_token={token}");
        using var socket = await sockets.ConnectAsync(hub, CancellationToken.None);
        Assert.Equal(WebSocketState.Open, socket.State);

        var unauthenticatedHub = new Uri(factory.Server.BaseAddress, $"/hubs/loop-run?id={connectionToken}");
        await Assert.ThrowsAnyAsync<Exception>(
            () => sockets.ConnectAsync(unauthenticatedHub, CancellationToken.None));
    }

    /// <summary>
    /// The hubs stream a user's chats, runs and backlog events, and ILD's own
    /// spawned agents have no business on any of them. They carry no opt-out, so
    /// the user-only fallback policy already refuses the agent service token —
    /// this pins that, on both legs of the handshake, so a later opt-out or a
    /// change to the fallback cannot quietly hand an agent a live event stream.
    /// </summary>
    [Theory]
    [InlineData("/hubs/chat")]
    [InlineData("/hubs/loop-run")]
    [InlineData("/hubs/work-item")]
    public async Task The_agent_token_is_refused_at_every_hub(string path)
    {
        var agentToken = factory.Services.IssueAgentToken();
        var client = factory.CreateClient();

        // Authenticated but not a user, so it is a 403 and not a 401: the token is
        // recognised, the role is what stops it.
        var negotiate = await client.PostAsync($"{path}/negotiate?negotiateVersion=1&access_token={agentToken}", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, negotiate.StatusCode);

        // The socket leg authorizes independently of negotiate, so it has to be
        // checked on its own — borrow a connection token from a legitimate user
        // negotiate and present the agent token on the upgrade.
        var userToken = await factory.GetAdminTokenAsync();
        var userNegotiate = await client.PostAsync($"{path}/negotiate?negotiateVersion=1&access_token={userToken}", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, userNegotiate.StatusCode);
        var connectionToken = (await userNegotiate.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
            .GetProperty("connectionToken").GetString();

        var sockets = factory.Server.CreateWebSocketClient();
        var asAgent = new Uri(factory.Server.BaseAddress, $"{path}?id={connectionToken}&access_token={agentToken}");
        await Assert.ThrowsAnyAsync<Exception>(() => sockets.ConnectAsync(asAgent, CancellationToken.None));
    }

    /// <summary>
    /// The other side of the fallback policy: the opt-out on AgentControllerBase has
    /// to actually admit the agent, or ILD's MCP server is locked out of every
    /// tool at once. These are the paths behind the read-only tools, requested
    /// exactly as <c>ILD.McpServer</c>'s <c>IldClient</c> sends them — the launch's
    /// agent token as a bearer header.
    /// </summary>
    [Theory]
    [InlineData("/api/v1/agent/repositories?skip=0&take=100")]
    [InlineData("/api/v1/agent/workitems?skip=0&take=100")]
    [InlineData("/api/v1/agent/workitems/summary")]
    [InlineData("/api/v1/agent/loop-templates?skip=0&take=100")]
    [InlineData("/api/v1/agent/loop-runs")]
    [InlineData("/api/v1/agent/loop-runs?from=2026-01-01&to=2026-12-31&templateId=6f1c2a4e-0b7d-4c55-9a8e-2f3d4c5b6a71")]
    [InlineData("/api/v1/agent/analytics/templates")]
    [InlineData("/api/v1/agent/analytics/templates?from=2026-01-01&to=2026-12-31&provider=claude")]
    public async Task The_agent_token_reaches_the_agent_surface(string path)
    {
        var client = factory.CreateClient();
        var token = factory.Services.IssueAgentToken(ILD.Data.Entities.AgentTokenSource.Run, Guid.NewGuid());
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);


        var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>
    /// The loop-retro read routes that need something to read: the agent token
    /// reaches each of them from a loop run and from a chat alike.
    /// </summary>
    [Theory]
    [InlineData("X-ILD-Run-Id")]
    [InlineData("X-ILD-Chat-Session-Id")]
    public async Task The_agent_token_reaches_the_loop_retro_read_routes_from_a_run_and_from_a_chat(string sessionHeader)
    {
        var templateId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var chatSessionId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ILD.Data.Entities.AppDbContext>();
            var versionId = Guid.NewGuid();
            db.LoopTemplates.Add(new ILD.Data.Entities.LoopTemplate { Id = templateId, Name = $"retro-auth-{templateId:N}" });
            db.LoopTemplateVersions.Add(new ILD.Data.Entities.LoopTemplateVersion
            {
                Id = versionId, LoopTemplateId = templateId, VersionNumber = 1, CreatedAt = DateTime.UtcNow,
            });
            db.LoopRuns.Add(new ILD.Data.Entities.LoopRun
            {
                Id = runId,
                WorkItemId = Guid.NewGuid().ToString(),
                LoopTemplateVersionId = versionId,
                Status = ILD.Data.Enums.LoopRunStatus.Running,
                RecoveryPolicy = ILD.Data.Enums.RecoveryPolicy.AutoResume,
                StartedAt = DateTime.UtcNow,
            });
            db.ChatSessions.Add(new ILD.Data.Entities.ChatSession
            {
                Id = chatSessionId,
                UserId = "retro-auth-tester",
                AiAgentId = Guid.NewGuid(),
                ProviderType = "claude-code",
                ToolAllowlistCsv = "ild",
                ScratchPath = "/tmp/ild-test-chat-session",
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var client = factory.CreateClient();
        var token = sessionHeader == "X-ILD-Run-Id"
            ? factory.Services.IssueAgentToken(ILD.Data.Entities.AgentTokenSource.Run, runId)
            : factory.Services.IssueAgentToken(ILD.Data.Entities.AgentTokenSource.Chat, chatSessionId);
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);


        foreach (var path in new[]
        {
            $"/api/v1/agent/loop-runs/{runId}",
            $"/api/v1/agent/loop-templates/document?nameOrId={templateId}",
            $"/api/v1/agent/analytics/templates?templateId={templateId}",
            $"/api/v1/agent/loop-runs?from=2020-01-01&templateId={templateId}",
        })
        {
            var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{sessionHeader} GET {path} -> {(int)response.StatusCode}");
        }
    }

    /// <summary>
    /// An Azure DevOps service hook proves itself with the Basic credential in its Authorization header,
    /// which is the webhook secret and never an ILD token: a session in the query does not stand in for it.
    /// </summary>
    [Fact]
    public async Task An_azure_devops_webhook_is_let_in_by_the_secret_in_its_basic_credential_and_by_nothing_else()
    {
        const string webhookSecret = "azure-hook-secret";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ILD.Data.Entities.AppDbContext>();
            db.RemoteProviders.Add(new ILD.Data.Entities.RemoteProvider
            {
                Id = Guid.NewGuid(),
                Name = "azure",
                Type = "AzureDevOps",
                Url = "https://dev.azure.com/contoso",
                WebhookSecret = webhookSecret,
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var token = await factory.GetAdminTokenAsync();
        var client = factory.CreateClient();
        System.Net.Http.Headers.AuthenticationHeaderValue Basic(string secret)
            => new("Basic", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"ild:{secret}")));
        var payload = """
            {"eventType":"git.pullrequest.merged","resource":{"pullRequestId":7,"status":"completed",
             "repository":{"id":"repo-guid","webUrl":"https://dev.azure.com/contoso/widgets/_git/app"}}}
            """;

        HttpRequestMessage Hook(string url, string secret)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(JsonDocument.Parse(payload).RootElement),
            };
            request.Headers.Authorization = Basic(secret);
            return request;
        }

        var withSecret = await client.SendAsync(Hook("/api/v1/webhooks/azuredevops", webhookSecret), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, withSecret.StatusCode);

        // An operator's session is no substitute for the secret.
        var wrongSecret = await client.SendAsync(Hook($"/api/v1/webhooks/azuredevops?access_token={token}", "not-the-secret"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongSecret.StatusCode);
    }

    /// <summary>
    /// The level is read without a sign-in, but changing it is a setting like any other, and what the process wrote carries
    /// hostnames, tokens and user data, so reading that takes a session too.
    /// </summary>
    [Fact]
    public async Task Changing_the_log_level_and_reading_the_log_take_a_session_while_reading_the_level_does_not()
    {
        var ct = TestContext.Current.CancellationToken;
        var anonymous = factory.CreateClient();
        var agent = factory.CreateClient();
        agent.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", factory.Services.IssueAgentToken());
        var signedIn = await factory.CreateAuthenticatedClientAsync();

        var current = await anonymous.GetFromJsonAsync<JsonElement>("/api/v1/logging/level", ct);
        // Set to what it is, so that the host the class shares is left as it was.
        var change = new { level = current.GetProperty("level").GetString() };

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PutAsJsonAsync("/api/v1/logging/level", change, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PutAsJsonAsync("/api/v1/logging/level", change, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await signedIn.PutAsJsonAsync("/api/v1/logging/level", change, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/logging/entries", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await signedIn.GetAsync("/api/v1/logging/entries?take=5", ct)).StatusCode);
    }

    /// <summary>
    /// A chat's own agent token cannot start a chat or change what a chat may do, its own or another's (ADR-0050).
    /// </summary>
    [Fact]
    public async Task An_agent_token_cannot_start_a_chat_or_change_a_chats_permissions_list_or_tools()
    {
        var chatSessionId = Guid.NewGuid();
        var agent = factory.CreateClient();
        agent.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", factory.Services.IssueAgentToken(ILD.Data.Entities.AgentTokenSource.Chat, chatSessionId));
        var settings = new { permissions = new { scope = "all" }, tools = new[] { "read" }, addWorkItemIds = new[] { "WI-1" }, overrideWorkItemPermissions = true };

        var own = await agent.PutAsJsonAsync($"/api/v1/chat/{chatSessionId}/settings", settings, TestContext.Current.CancellationToken);
        var other = await agent.PutAsJsonAsync($"/api/v1/chat/{Guid.NewGuid()}/settings", settings, TestContext.Current.CancellationToken);
        var start = await agent.PostAsJsonAsync("/api/v1/chat", new { aiProviderId = Guid.NewGuid(), permissions = new { scope = "all" } }, TestContext.Current.CancellationToken);

        Assert.All([own, other, start], r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden }));

        // The same request from the operator reaches the action: a chat that is not theirs is its 404.
        var user = await factory.CreateAuthenticatedClientAsync();
        var asUser = await user.PutAsJsonAsync($"/api/v1/chat/{chatSessionId}/settings", new { permissions = new { scope = "all" } }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, asUser.StatusCode);
    }

    [Fact]
    public async Task The_chat_mark_read_route_is_on_the_user_only_surface()
    {
        var route = $"/api/v1/chat/{Guid.NewGuid()}/read";
        var agent = factory.CreateClient();
        agent.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", factory.Services.IssueAgentToken());
        var user = await factory.CreateAuthenticatedClientAsync();

        var asAgent = await agent.PostAsJsonAsync(route, new { sequence = 1 }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, asAgent.StatusCode);

        // The same request from a user reaches the action: a bad sequence is its
        // 400, and a chat that is not theirs its 404.
        var negative = await user.PostAsJsonAsync(route, new { sequence = -1 }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, negative.StatusCode);
        var missing = await user.PostAsJsonAsync(route, new { sequence = 1 }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }
}
