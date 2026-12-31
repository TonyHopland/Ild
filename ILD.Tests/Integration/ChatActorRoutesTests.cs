using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace ILD.Tests.Integration;

/// <summary>
/// A chat reaches the control routes of the agent API by its actor permissions and scope (ADR-0050): inside its scope it acts or asks as each
/// permission says, outside it it asks. The permissions and the selected list are read at every call.
/// </summary>
public class ChatActorRoutesTests(ChatActorRoutesTests.Host host) : IClassFixture<ChatActorRoutesTests.Host>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class Host : IAsyncLifetime
    {
        /// <summary>The gate a pull request comment is queued with, and the issue tracker, are recorded, so a comment route is seen to queue or post without a forge.</summary>
        public List<PrWriteGate> CommentGates { get; } = [];
        public Mock<IIssueTracker> Issues { get; } = new();
        public ApiFactory Factory { get; }

        public Host()
        {
            Factory = new(configureServices: services =>
            {
                SettlingFinishedRunCleaner.Register(services);
                services.ReplaceSingleton<ILD.Core.Services.Interfaces.ILocalNameBook>(new EveryItemHasALoop());
                services.Replace(ServiceDescriptor.Scoped<IPrReviewService>(sp => new GateRecordingReviews(sp.GetRequiredService<PrReviewService>(), CommentGates)));
                services.Replace(ServiceDescriptor.Singleton(Issues.Object));
            });
        }

        public HttpClient Operator { get; private set; } = null!;
        public Guid RepositoryId { get; private set; }

        /// <summary>The real service for everything but the general comment, which it answers as queued after noting its gate.</summary>
        private sealed class GateRecordingReviews(IPrReviewService inner, List<PrWriteGate> gates) : IPrReviewService
        {
            public Task<RemotePrReviewLedger> ReadAsync(string workItemId, string? sinceCommit, Guid? callerRunId) => inner.ReadAsync(workItemId, sinceCommit, callerRunId);
            public Task<RemotePrWriteResult> ReplyAsync(string workItemId, string commentId, string body, Guid? callerRunId, Guid? callerChatSessionId = null, PrWriteGate gate = PrWriteGate.BySwitch, Guid? callerGrantId = null)
                => inner.ReplyAsync(workItemId, commentId, body, callerRunId, callerChatSessionId, gate, callerGrantId);
            public Task<RemotePrWriteResult> ResolveAsync(string workItemId, string threadId, Guid? callerRunId, Guid? callerChatSessionId = null, PrWriteGate gate = PrWriteGate.BySwitch, Guid? callerGrantId = null)
                => inner.ResolveAsync(workItemId, threadId, callerRunId, callerChatSessionId, gate, callerGrantId);
            public Task<RemotePrWriteResult> PublishArtifactAsync(string workItemId, string name, string markdown, Guid? callerRunId, Guid? callerChatSessionId = null, PrWriteGate gate = PrWriteGate.BySwitch, Guid? callerGrantId = null)
            {
                lock (gates) gates.Add(gate);
                return Task.FromResult(new RemotePrWriteResult(true, "w1", "Queued."));
            }
            public Task<RemotePrWriteResult> CommentAsync(string workItemId, string body, Guid? callerRunId, Guid? callerChatSessionId = null, PrWriteGate gate = PrWriteGate.BySwitch, Guid? callerGrantId = null)
            {
                lock (gates) gates.Add(gate);
                return Task.FromResult(new RemotePrWriteResult(true, "w1", "Queued."));
            }
            public Task<RemotePrWriteResult> CloseAsync(string workItemId, string commentId, bool resolve, Guid? callerRunId, Guid? callerChatSessionId = null, PrWriteGate gate = PrWriteGate.BySwitch, Guid? callerGrantId = null)
                => inner.CloseAsync(workItemId, commentId, resolve, callerRunId, callerChatSessionId, gate, callerGrantId);
            public Task<RemotePrWriteResult> WithdrawAsync(string workItemId, string writeId, Guid? callerRunId, Guid? callerChatSessionId, Guid? callerGrantId = null)
                => inner.WithdrawAsync(workItemId, writeId, callerRunId, callerChatSessionId, callerGrantId);
            public Task<PrQueuedWritesView> ListQueuedAsync(string workItemId, Guid? callerRunId, Guid? callerChatSessionId, Guid? callerGrantId = null)
                => inner.ListQueuedAsync(workItemId, callerRunId, callerChatSessionId, callerGrantId);
        }

        public async ValueTask InitializeAsync()
        {
            Operator = await Factory.CreateAuthenticatedClientAsync();
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "chat-control-provider", Type = "forgejo", Url = "https://example.invalid", CreatedAt = DateTime.UtcNow };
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

    private static readonly (string Suffix, object Body)[] ControlRoutes =
    [
        ("start", new { }),
        ("queue", new { }),
        ("reorder", new { aboveId = Guid.NewGuid().ToString() }),
        ("human-feedback/input", new { runId = Guid.NewGuid(), input = "go" }),
        ("human-feedback/respond", new { runId = Guid.NewGuid(), input = "go" }),
        ("human-feedback/reject", new { runId = Guid.NewGuid() }),
        ("human-feedback/edge", new { runId = Guid.NewGuid(), name = "Rework" }),
        ("pr/merge", new { }),
        ("runs/pause", new { runId = Guid.NewGuid() }),
        ("runs/resume", new { runId = Guid.NewGuid() }),
        ("runs/stop", new { runId = Guid.NewGuid() }),
    ];

    /// <summary>A chat that controls and answers when its scope reaches past its own items, and asks when it does not.</summary>
    private static ActorPermissions Permitting(ActorScope reach)
    {
        var permissions = ActorPermissions.ForNewChat();
        permissions.Scope = reach;
        if (reach != ActorScope.Own)
            permissions.ManageRuns = ActorPermissionState.Allow;
        return permissions;
    }

    private async Task<Guid> SeedChatAsync(ActorScope reach, string? name = "Release chat", params string[] selected)
    {
        using var scope = host.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var chat = new ChatSession
        {
            Id = Guid.NewGuid(), UserId = "alice", Name = name, AiAgentId = Guid.NewGuid(), ProviderType = "claude-code",
            ToolAllowlistCsv = "ild", ScratchPath = "/tmp/ild-test-chat-control", CreatedAt = DateTime.UtcNow, Permissions = Permitting(reach),
        };
        db.ChatSessions.Add(chat);
        foreach (var item in selected)
            db.ActorSelectedWorkItems.Add(new ActorSelectedWorkItem { Id = Guid.NewGuid(), ChatSessionId = chat.Id, WorkItemId = item, AddedAt = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);
        return chat.Id;
    }

    private async Task SetScopeAsync(Guid chat, ActorScope reach)
    {
        using var scope = host.Factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().ChatSessions
            .Where(c => c.Id == chat).ExecuteUpdateAsync(s => s.SetProperty(c => c.Permissions.Scope, reach), Ct);
    }

    private async Task UnlistAsync(Guid chat)
    {
        using var scope = host.Factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().ActorSelectedWorkItems
            .Where(i => i.ChatSessionId == chat).ExecuteDeleteAsync(Ct);
    }

    private async Task<HttpResponseMessage> SendAsync(string token, HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await host.Factory.CreateClient().SendAsync(request, Ct);
    }

    private string TokenFor(Guid chat) => host.Factory.Services.IssueAgentToken(AgentTokenSource.Chat, chat);

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();

    private async Task<string> CreateOperatorItemAsync()
    {
        var response = await host.Operator.PostAsJsonAsync("/api/v1/workitems",
            new { title = "operator item", description = "", repositoryId = host.RepositoryId.ToString() }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await ReadAsync(response)).GetProperty("id").GetString()!;
    }

    private async Task<string> CreateChatItemAsync(string token)
    {
        var response = await SendAsync(token, HttpMethod.Post, "/api/v1/agent/workitems",
            new { title = "chat item", description = "", repositoryId = host.RepositoryId.ToString() });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await ReadAsync(response)).GetProperty("id").GetString()!;
    }

    private async Task<Guid> SeedRunAsync(string workItemId, LoopRunStatus status = LoopRunStatus.Running, HaltReason? halt = null, int aiTraversals = 0)
    {
        using var scope = host.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = $"chat-control-template-{Guid.NewGuid():N}" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = workItemId, LoopTemplateVersionId = version.Id, Status = status,
            IsHalted = halt is not null, HaltReason = halt, AiTraversalCount = aiTraversals,
            StartedAt = DateTime.UtcNow, RepositoryId = host.RepositoryId, PrUrl = "https://example.invalid/owner/repo/pulls/1",
        };
        db.AddRange(template, version, run);
        await db.SaveChangesAsync(Ct);
        if (status is LoopRunStatus.Running or LoopRunStatus.WaitingHuman) await host.Factory.PutFromBeforeClaimsAsync(workItemId, ILD.Core.Services.Remote.RemoteWorkItemStatus.Running);
        return run.Id;
    }

    private async Task<List<string>> RunEventsAsync(Guid runId, EventType type)
    {
        using var scope = host.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().EventLogs
            .Where(e => e.LoopRunId == runId && e.EventType == type).Select(e => e.Data!).ToListAsync(Ct);
    }

    private static string Route(string id, string suffix) => $"/api/v1/agent/workitems/{id}/{suffix}";

    // A merge is managing runs, and an answer needs a run waiting for a person: asked for, each finds nothing to ask about.
    private static HttpStatusCode AskedFor(string suffix) => suffix == "pr/merge" || suffix.StartsWith("human-feedback/") ? HttpStatusCode.Conflict : HttpStatusCode.Accepted;

    [Fact]
    public async Task A_chat_whose_scope_is_its_own_items_asks_on_every_control_route_of_an_item_it_did_not_create()
    {
        var token = TokenFor(await SeedChatAsync(ActorScope.Own));
        var id = await CreateOperatorItemAsync();

        foreach (var (suffix, body) in ControlRoutes)
            Assert.Equal(AskedFor(suffix), (await SendAsync(token, HttpMethod.Post, Route(id, suffix), body)).StatusCode);
        Assert.Equal("Backlog", (await ReadAsync(await host.Operator.GetAsync($"/api/v1/workitems/{id}", Ct))).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_chat_with_control_and_answer_off_is_refused_on_those_routes_and_creates_no_request()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        using (var scope = host.Factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().ChatSessions.Where(c => c.Id == chat)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Permissions.ManageRuns, ActorPermissionState.Off), Ct);
        var token = TokenFor(chat);
        var id = await CreateOperatorItemAsync();

        foreach (var (suffix, body) in ControlRoutes.Where(r => r.Suffix != "pr/merge"))
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(token, HttpMethod.Post, Route(id, suffix), body)).StatusCode);
        Assert.Equal("Backlog", (await ReadAsync(await host.Operator.GetAsync($"/api/v1/workitems/{id}", Ct))).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_chat_with_selected_scope_controls_an_item_it_created_and_one_on_its_list_and_asks_for_any_other()
    {
        var listed = await CreateOperatorItemAsync();
        var other = await CreateOperatorItemAsync();
        var chat = await SeedChatAsync(ActorScope.Selected, "Release chat", listed);
        var token = TokenFor(chat);
        var own = await CreateChatItemAsync(token);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(token, HttpMethod.Post, Route(own, "queue"), new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(token, HttpMethod.Post, Route(listed, "queue"), new { })).StatusCode);
        foreach (var (suffix, body) in ControlRoutes)
        {
            Assert.Equal(AskedFor(suffix), (await SendAsync(token, HttpMethod.Post, Route(other, suffix), body)).StatusCode);
        }
        Assert.Equal("Backlog", (await ReadAsync(await host.Operator.GetAsync($"/api/v1/workitems/{other}", Ct))).GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(ActorScope.Own)]
    [InlineData(ActorScope.Selected)]
    [InlineData(ActorScope.All)]
    public async Task A_chat_reads_the_conversation_pull_request_and_worktree_of_any_item_whatever_its_scope(ActorScope reach)
    {
        var other = await CreateOperatorItemAsync();
        var token = TokenFor(await SeedChatAsync(reach));

        foreach (var route in new[] { "?includeConversation=true", "/pr-review", "/ci-log?checkId=1", "/preview", "/worktree/status", "/worktree/log" })
            Assert.NotEqual(HttpStatusCode.Forbidden, (await SendAsync(token, HttpMethod.Get, $"/api/v1/agent/workitems/{other}{route}")).StatusCode);
    }

    [Fact]
    public async Task A_chat_with_selected_scope_asks_to_reorder_its_item_against_one_outside_its_scope()
    {
        var id = await CreateOperatorItemAsync();
        var outside = await CreateOperatorItemAsync();
        var token = TokenFor(await SeedChatAsync(ActorScope.Selected, "Release chat", id));

        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(token, HttpMethod.Post, Route(id, "reorder"), new { aboveId = outside })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(token, HttpMethod.Post, Route(id, "reorder"), new { belowId = outside })).StatusCode);
    }

    [Fact]
    public async Task A_chat_with_scope_all_queues_and_reorders_an_item_it_did_not_create()
    {
        var token = TokenFor(await SeedChatAsync(ActorScope.All, "Release chat"));
        var id = await CreateOperatorItemAsync();
        var other = await CreateOperatorItemAsync();

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(token, HttpMethod.Post, Route(other, "reorder"), new { aboveId = id })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(token, HttpMethod.Post, Route(id, "queue"), new { })).StatusCode);

        var history = await ReadAsync(await host.Operator.GetAsync($"/api/v1/workitems/{id}/history", Ct));
        Assert.Contains(history.EnumerateArray(), e => e.GetProperty("actorKind").GetString() == "Chat" && e.GetProperty("actorDetail").GetString() == "Release chat (chat)");
    }

    private async Task<Guid> SeedOperatorsChatAsync(string name = "Release chat")
    {
        var chat = await SeedChatAsync(ActorScope.All, name);
        using var scope = host.Factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().ChatSessions.Where(c => c.Id == chat)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.UserId, host.Factory.AdminUsername), Ct);
        return chat;
    }

    private async Task SetOverrideAsync(Guid chat, bool value)
        => Assert.Equal(HttpStatusCode.NoContent, (await host.Operator.PutAsJsonAsync($"/api/v1/chat/{chat}/settings", new { overrideWorkItemPermissions = value }, Ct)).StatusCode);

    private async Task<string> CreateItemAskingAsync(string? issueUrl = null)
    {
        host.Issues.Setup(i => i.CheckUrlAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<IssueReach>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid? _, string url, IssueReach _, CancellationToken _) => new IssueUrlCheck(url, null));
        var response = await host.Operator.PostAsJsonAsync("/api/v1/workitems",
            new { title = "asking item", description = "", repositoryId = host.RepositoryId.ToString(), issueUrl }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await ReadAsync(response)).GetProperty("id").GetString()!;
        var put = await host.Operator.PutAsJsonAsync($"/api/v1/workitems/{id}/permissions",
            new { openPr = "ask", merge = "ask", prComments = "ask", issueComments = "ask", createWorkItems = "ask" }, Ct);
        Assert.True(put.IsSuccessStatusCode, await put.Content.ReadAsStringAsync(Ct));
        return id;
    }

    [Fact]
    public async Task With_the_override_on_a_pr_comment_the_item_asks_for_is_queued_cleared_and_with_it_off_it_is_held()
    {
        var chat = await SeedOperatorsChatAsync();
        var token = TokenFor(chat);
        var id = await CreateItemAskingAsync();
        host.CommentGates.Clear();

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(token, HttpMethod.Post, Route(id, "pr-review/comment"), new { body = "Rebased." })).StatusCode);
        await SetOverrideAsync(chat, true);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(token, HttpMethod.Post, Route(id, "pr-review/comment"), new { body = "Rebased." })).StatusCode);
        await SetOverrideAsync(chat, false);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(token, HttpMethod.Post, Route(id, "pr-review/comment"), new { body = "Rebased." })).StatusCode);

        // The first and last are the item's switch deciding, and so a request; only the middle is cleared.
        Assert.Equal([PrWriteGate.AskFirst, PrWriteGate.Cleared, PrWriteGate.AskFirst], host.CommentGates);
    }

    [Fact]
    public async Task With_the_override_on_an_issue_comment_the_item_asks_for_is_posted_and_with_it_off_it_is_a_request()
    {
        var chat = await SeedOperatorsChatAsync();
        var token = TokenFor(chat);
        var issue = "https://example.invalid/owner/repo/issues/7";
        var id = await CreateItemAskingAsync(issue);
        host.Issues.Setup(i => i.CommentAsync(It.IsAny<Guid?>(), issue, "Fixed in the PR.", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteIssueCommentResult(true, "https://example.invalid/owner/repo/issues/7#c1", null));

        var asked = await SendAsync(token, HttpMethod.Post, Route(id, "issue-comments"), new { body = "Fixed in the PR." });
        Assert.Equal(HttpStatusCode.Accepted, asked.StatusCode);
        host.Issues.Verify(i => i.CommentAsync(It.IsAny<Guid?>(), issue, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        await SetOverrideAsync(chat, true);
        var posted = await SendAsync(token, HttpMethod.Post, Route(id, "issue-comments"), new { body = "Fixed in the PR." });

        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        Assert.True((await ReadAsync(posted)).GetProperty("posted").GetBoolean());
        host.Issues.Verify(i => i.CommentAsync(It.IsAny<Guid?>(), issue, "Fixed in the PR.", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task With_the_override_on_a_merge_the_item_asks_for_goes_to_the_merge_and_not_to_a_request()
    {
        var chat = await SeedChatAsync(ActorScope.All, "Release chat");
        using (var scope = host.Factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().ChatSessions.Where(c => c.Id == chat)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.UserId, host.Factory.AdminUsername), Ct);
        var token = TokenFor(chat);
        var id = await CreateOperatorItemAsync();
        var put = await host.Operator.PutAsJsonAsync($"/api/v1/workitems/{id}/permissions", new { openPr = "ask", merge = "ask", prComments = "ask", issueComments = "ask", createWorkItems = "ask" }, Ct);
        Assert.True(put.IsSuccessStatusCode, await put.Content.ReadAsStringAsync(Ct));

        // Override off: the call is a request, which finds no run parked on its pull request.
        var asked = await SendAsync(token, HttpMethod.Post, Route(id, "pr/merge"), new { });
        Assert.Equal(HttpStatusCode.Conflict, asked.StatusCode);
        Assert.DoesNotContain("(the work item has no run)", (await ReadAsync(asked)).GetProperty("error").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await host.Operator.PutAsJsonAsync($"/api/v1/chat/{chat}/settings", new { overrideWorkItemPermissions = true }, Ct)).StatusCode);

        // Override on, with no further change: the very next call is the merge itself, through its green-CI gate.
        var merged = await SendAsync(token, HttpMethod.Post, Route(id, "pr/merge"), new { });
        Assert.Equal(HttpStatusCode.Conflict, merged.StatusCode);
        Assert.Contains("(the work item has no run)", (await ReadAsync(merged)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_chat_with_scope_all_reaches_the_start_answer_merge_and_run_routes_on_an_item_it_did_not_create()
    {
        var chat = await SeedChatAsync(ActorScope.All, "Release chat");
        var token = TokenFor(chat);
        var id = await CreateOperatorItemAsync();
        var other = await CreateOperatorItemAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(token, HttpMethod.Post, Route(Guid.NewGuid().ToString(), "start"), new { })).StatusCode);
        // Not Ready: the route was reached and the item refused, not the chat.
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(token, HttpMethod.Post, Route(other, "start"), new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await SendAsync(token, HttpMethod.Post, Route(id, "human-feedback/input"), new { runId = Guid.NewGuid(), input = "go" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await SendAsync(token, HttpMethod.Post, Route(id, "human-feedback/respond"), new { runId = Guid.NewGuid(), input = "go" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(token, HttpMethod.Post, Route(id, "human-feedback/reject"), new { runId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await SendAsync(token, HttpMethod.Post, Route(id, "human-feedback/edge"), new { runId = Guid.NewGuid(), name = "Rework" })).StatusCode);

        var runId = await SeedRunAsync(id);
        // The merge keeps its refusals: the run is not parked on its PR node.
        var merge = await SendAsync(token, HttpMethod.Post, Route(id, "pr/merge"), new { });
        Assert.Equal(HttpStatusCode.Conflict, merge.StatusCode);
        Assert.Contains("not parked", (await ReadAsync(merge)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(token, HttpMethod.Post, Route(id, "runs/pause"), new { runId })).StatusCode);
        Assert.Contains("Release chat (chat)", Assert.Single(await RunEventsAsync(runId, EventType.RunPaused)));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(token, HttpMethod.Post, Route(id, "runs/resume"), new { runId })).StatusCode);
        // Resuming launches the run in the background; let it settle before the shared test connection is used again.
        await SettlingFinishedRunCleaner.WaitUntilSettledAsync(host.Factory.Services, runId);
        Assert.Contains("Release chat (chat)", Assert.Single(await RunEventsAsync(runId, EventType.RunResumed)));
        var stopped = await SendAsync(token, HttpMethod.Post, Route(id, "runs/stop"), new { runId });
        Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
        Assert.Equal("Backlog", (await ReadAsync(stopped)).GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("human-feedback/respond", "Respond")]
    [InlineData("human-feedback/input", "OnSuccess")]
    [InlineData("human-feedback/reject", "OnFailure")]
    public async Task An_answer_asked_for_takes_the_output_its_route_stands_for(string suffix, string output)
    {
        var token = TokenFor(await SeedChatAsync(ActorScope.Own));
        var id = await CreateOperatorItemAsync();
        var runId = await SeedRunAtQuestionAsync(id);

        var asked = await SendAsync(token, HttpMethod.Post, Route(id, suffix), new { runId, input = "go on" });

        Assert.Equal(HttpStatusCode.Accepted, asked.StatusCode);
        using var scope = host.Factory.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Requests.AsNoTracking().SingleAsync(r => r.WorkItemId == id, Ct);
        Assert.Equal(output, JsonDocument.Parse(stored.Payload).RootElement.GetProperty("output").GetString());
    }

    /// <summary>A run waiting at a Human node that offers OnSuccess, OnFailure and Respond.</summary>
    private async Task<Guid> SeedRunAtQuestionAsync(string workItemId)
    {
        var runId = await SeedRunAsync(workItemId, LoopRunStatus.WaitingHuman);
        using var scope = host.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = await db.LoopRuns.SingleAsync(r => r.Id == runId, Ct);
        var human = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = run.LoopTemplateVersionId, NodeType = NodeType.Human, Label = "Question", Config = "{}" };
        var next = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = run.LoopTemplateVersionId, NodeType = NodeType.Cleanup, Label = "Done", Config = "{}" };
        db.AddRange(human, next);
        foreach (var (type, name) in new (EdgeType, string?)[] { (EdgeType.OnSuccess, null), (EdgeType.OnFailure, null), (EdgeType.Custom, "Respond") })
            db.Add(new LoopNodeEdge { Id = Guid.NewGuid(), SourceNodeId = human.Id, TargetNodeId = next.Id, EdgeType = type, Name = name });
        db.Add(new LoopRunNode { Id = Guid.NewGuid(), LoopRunId = runId, LoopNodeId = human.Id, Status = LoopRunNodeStatus.WaitingHuman, StartedAt = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);
        run.CurrentNodeId = human.Id;
        run.HumanFeedbackReason = HumanFeedbackReasons.HumanInputNeeded;
        await db.SaveChangesAsync(Ct);
        return runId;
    }

    [Fact]
    public async Task A_chat_cannot_answer_resume_or_stop_the_AI_step_limit_stop_and_is_told_why()
    {
        var token = TokenFor(await SeedChatAsync(ActorScope.All));
        var id = await CreateOperatorItemAsync();
        var runId = await SeedRunAsync(id, LoopRunStatus.WaitingHuman, HaltReason.MaxAiTraversals, aiTraversals: 25);

        var resume = await SendAsync(token, HttpMethod.Post, Route(id, "runs/resume"), new { runId });
        var stop = await SendAsync(token, HttpMethod.Post, Route(id, "runs/stop"), new { runId });
        var answer = await SendAsync(token, HttpMethod.Post, Route(id, "human-feedback/respond"), new { runId, input = "go on" });

        foreach (var response in new[] { resume, answer, stop })
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("AI step limit (25 steps", (await ReadAsync(response)).GetProperty("error").GetString());
        }
        using var scope = host.Factory.Services.CreateScope();
        var run = await scope.ServiceProvider.GetRequiredService<AppDbContext>().LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, Ct);
        Assert.Equal(25, run.AiTraversalCount);
        Assert.True(run.IsHalted);
    }

    [Fact]
    public async Task The_operator_answering_the_AI_step_limit_stop_is_told_to_resume_it_not_that_only_the_operator_can()
    {
        var id = await CreateOperatorItemAsync();
        var runId = await SeedRunAsync(id, LoopRunStatus.WaitingHuman, HaltReason.MaxAiTraversals, aiTraversals: 25);

        var answer = await host.Operator.PostAsJsonAsync($"/api/v1/workitems/{id}/human-feedback/respond", new { runId, input = "go on" }, Ct);

        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        var error = (await ReadAsync(answer)).GetProperty("error").GetString();
        Assert.Contains("resume it instead", error);
        Assert.DoesNotContain("only the operator", error);
    }

    [Fact]
    public async Task A_chat_without_a_name_is_shown_in_history_as_an_untitled_chat()
    {
        var token = TokenFor(await SeedChatAsync(ActorScope.All, name: null));
        var id = await CreateOperatorItemAsync();

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(token, HttpMethod.Post, Route(id, "queue"), new { })).StatusCode);

        var history = await ReadAsync(await host.Operator.GetAsync($"/api/v1/workitems/{id}/history", Ct));
        Assert.Contains(history.EnumerateArray(), e => e.GetProperty("actorDetail").GetString() == "Untitled chat (chat)");
    }

    [Fact]
    public async Task A_chat_reaches_an_unknown_item_as_a_404_and_the_operators_routes_stay_closed_to_it()
    {
        var token = TokenFor(await SeedChatAsync(ActorScope.All));
        var id = await CreateOperatorItemAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(token, HttpMethod.Post, Route(Guid.NewGuid().ToString(), "queue"), new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(token, HttpMethod.Post, $"/api/v1/workitems/{id}/transition", new { targetStatus = "Done" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(token, HttpMethod.Post, $"/api/v1/workitems/{id}/pr/merge", new { })).StatusCode);
    }

    [Fact]
    public async Task A_control_call_after_the_scope_was_narrowed_mid_turn_asks_with_the_same_token()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        var token = TokenFor(chat);
        var id = await CreateOperatorItemAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(token, HttpMethod.Post, Route(id, "reorder"), new { aboveId = await CreateOperatorItemAsync() })).StatusCode);

        await SetScopeAsync(chat, ActorScope.Own);

        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(token, HttpMethod.Post, Route(id, "queue"), new { })).StatusCode);
        Assert.Equal("Backlog", (await ReadAsync(await host.Operator.GetAsync($"/api/v1/workitems/{id}", Ct))).GetProperty("status").GetString());

        await SetScopeAsync(chat, ActorScope.Selected);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(token, HttpMethod.Post, Route(id, "queue"), new { })).StatusCode);
    }

    [Fact]
    public async Task A_control_call_after_the_item_was_removed_from_the_list_mid_turn_asks_with_the_same_token()
    {
        var id = await CreateOperatorItemAsync();
        var neighbour = await CreateOperatorItemAsync();
        var chat = await SeedChatAsync(ActorScope.Selected, "Release chat", id, neighbour);
        var token = TokenFor(chat);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(token, HttpMethod.Post, Route(id, "reorder"), new { aboveId = neighbour })).StatusCode);

        await UnlistAsync(chat);

        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(token, HttpMethod.Post, Route(id, "queue"), new { })).StatusCode);
    }

    [Fact]
    public async Task A_chat_that_no_longer_exists_is_refused()
    {
        var chat = await SeedChatAsync(ActorScope.All);
        var token = TokenFor(chat);
        var id = await CreateOperatorItemAsync();
        using (var scope = host.Factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().ChatSessions.Where(c => c.Id == chat).ExecuteDeleteAsync(Ct);

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(token, HttpMethod.Post, Route(id, "queue"), new { })).StatusCode);
    }

    // ── allow creating work items ────────────────────────────────────────────

    private async Task<Guid> SeedChatNotAllowedToCreateAsync(ActorScope reach)
    {
        var chat = await SeedChatAsync(reach);
        using var scope = host.Factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().ChatSessions.Where(c => c.Id == chat)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Permissions.CreateWorkItems, ActorPermissionState.Off)
                .SetProperty(c => c.UserId, host.Factory.AdminUsername), Ct);
        return chat;
    }

    private Task<HttpResponseMessage> CreateAsAgentAsync(string token, string title)
        => SendAsync(token, HttpMethod.Post, "/api/v1/agent/workitems",
            new { title, description = "", repositoryId = host.RepositoryId.ToString() });

    private async Task<bool> ItemTitledExistsAsync(string title)
    {
        using var scope = host.Factory.Services.CreateScope();
        var items = await scope.ServiceProvider.GetRequiredService<ILD.Core.Services.Interfaces.IWorkItemManager>()
            .ListAsync(null, null, host.RepositoryId, 0, 1000);
        return items.Any(w => w.Title == title);
    }

    [Theory]
    [InlineData(ActorScope.Own)]
    [InlineData(ActorScope.Selected)]
    [InlineData(ActorScope.All)]
    public async Task A_chat_not_allowed_to_create_is_refused_at_any_scope_and_nothing_is_created(ActorScope reach)
    {
        var chat = await SeedChatNotAllowedToCreateAsync(reach);
        var title = $"refused {Guid.NewGuid():N}";

        var response = await CreateAsAgentAsync(TokenFor(chat), title);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("Creating work items is off for this actor. The operator can change it in its settings.",
            (await ReadAsync(response)).GetProperty("error").GetString());
        Assert.False(await ItemTitledExistsAsync(title));
    }

    [Fact]
    public async Task Allowing_creation_again_mid_turn_lets_the_same_token_create()
    {
        var chat = await SeedChatNotAllowedToCreateAsync(ActorScope.All);
        var token = TokenFor(chat);
        var after = $"after {Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.Forbidden, (await CreateAsAgentAsync(token, "before")).StatusCode);

        var put = await host.Operator.PutAsJsonAsync($"/api/v1/chat/{chat}/settings", new { permissions = new { createWorkItems = "allow" } }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);

        Assert.Equal(HttpStatusCode.Created, (await CreateAsAgentAsync(token, after)).StatusCode);
        Assert.True(await ItemTitledExistsAsync(after));

        put = await host.Operator.PutAsJsonAsync($"/api/v1/chat/{chat}/settings", new { permissions = new { createWorkItems = "off" } }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await CreateAsAgentAsync(token, "off again")).StatusCode);
    }

    [Fact]
    public async Task A_run_or_a_grant_still_creates_work_items()
    {
        await SeedChatNotAllowedToCreateAsync(ActorScope.All);
        var runId = await SeedRunAsync(await CreateOperatorItemAsync());
        var runToken = host.Factory.Services.IssueAgentToken(AgentTokenSource.Run, runId);
        var grant = await host.Operator.PostAsJsonAsync("/api/v1/external-grants", new { name = "create-check", lifetimeMinutes = 60, permissions = GrantPresets.Of("Full") }, Ct);
        Assert.Equal(HttpStatusCode.Created, grant.StatusCode);
        var grantToken = (await ReadAsync(grant)).GetProperty("token").GetString()!;

        Assert.Equal(HttpStatusCode.Created, (await CreateAsAgentAsync(runToken, "by a run")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await CreateAsAgentAsync(grantToken, "by a grant")).StatusCode);
    }

    [Fact]
    public async Task A_chat_follows_only_what_its_scope_covers_and_lists_and_unfollows_it_over_the_agent_routes()
    {
        var listed = await CreateOperatorItemAsync();
        var other = await CreateOperatorItemAsync();
        var token = TokenFor(await SeedChatAsync(ActorScope.Selected, "Release chat", listed));

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(token, HttpMethod.Post, "/api/v1/agent/chat/follows", new { workItemId = listed })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(token, HttpMethod.Post, "/api/v1/agent/chat/follows", new { workItemId = other })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(token, HttpMethod.Post, "/api/v1/agent/chat/follows", new { workItemId = "no-such-item" })).StatusCode);

        var followed = (await ReadAsync(await SendAsync(token, HttpMethod.Get, "/api/v1/agent/chat/follows"))).GetProperty("items");
        Assert.Equal(listed, Assert.Single(followed.EnumerateArray()).GetProperty("workItemId").GetString());

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(token, HttpMethod.Delete, $"/api/v1/agent/chat/follows/{listed}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(token, HttpMethod.Delete, $"/api/v1/agent/chat/follows/{listed}")).StatusCode);
        Assert.Empty((await ReadAsync(await SendAsync(token, HttpMethod.Get, "/api/v1/agent/chat/follows"))).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task A_chat_whose_scope_is_its_own_items_cannot_follow_another_item_and_a_run_has_no_chat_to_follow_with()
    {
        var id = await CreateOperatorItemAsync();
        var runToken = host.Factory.Services.IssueAgentToken(AgentTokenSource.Run, await SeedRunAsync(id));

        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(TokenFor(await SeedChatAsync(ActorScope.Own)), HttpMethod.Post, "/api/v1/agent/chat/follows", new { workItemId = id })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(runToken, HttpMethod.Post, "/api/v1/agent/chat/follows", new { workItemId = id })).StatusCode);
    }

    [Fact]
    public async Task The_operator_makes_their_own_chat_follow_and_unfollow_a_covered_item_only()
    {
        var listed = await CreateOperatorItemAsync();
        var other = await CreateOperatorItemAsync();
        var chat = await SeedChatAsync(ActorScope.Selected, "Release chat", listed);
        var someoneElses = await SeedChatAsync(ActorScope.All);
        using (var scope = host.Factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().ChatSessions.Where(c => c.Id == chat)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.UserId, host.Factory.AdminUsername), Ct);

        Assert.Equal(HttpStatusCode.NoContent, (await host.Operator.PostAsJsonAsync($"/api/v1/chat/{chat}/follows", new { workItemId = listed }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Operator.PostAsJsonAsync($"/api/v1/chat/{chat}/follows", new { workItemId = other }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Operator.PostAsJsonAsync($"/api/v1/chat/{someoneElses}/follows", new { workItemId = listed }, Ct)).StatusCode);

        var view = await ReadAsync(await host.Operator.GetAsync($"/api/v1/chat/{chat}", Ct));
        Assert.Equal(listed, Assert.Single(view.GetProperty("followedItems").EnumerateArray()).GetProperty("workItemId").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await host.Operator.DeleteAsync($"/api/v1/chat/{chat}/follows/{listed}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Operator.DeleteAsync($"/api/v1/chat/{chat}/follows/{listed}", Ct)).StatusCode);
    }

    [Fact]
    public async Task The_owner_lists_the_work_items_their_chat_created_newest_first()
    {
        var chat = await SeedChatAsync(ActorScope.Own);
        var older = await CreateChatItemAsync(TokenFor(chat));
        var newer = await CreateChatItemAsync(TokenFor(chat));
        await CreateChatItemAsync(TokenFor(await SeedChatAsync(ActorScope.Own)));
        await CreateOperatorItemAsync();
        var someoneElses = await SeedChatAsync(ActorScope.Own);
        using (var scope = host.Factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().ChatSessions.Where(c => c.Id == chat)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.UserId, host.Factory.AdminUsername), Ct);

        var listed = await ReadAsync(await host.Operator.GetAsync($"/api/v1/chat/{chat}/created-workitems", Ct));

        Assert.Equal([newer, older], listed.EnumerateArray().Select(i => i.GetProperty("workItemId").GetString()));
        Assert.Equal(HttpStatusCode.NotFound, (await host.Operator.GetAsync($"/api/v1/chat/{someoneElses}/created-workitems", Ct)).StatusCode);
    }

    // ── the operator's permissions API ───────────────────────────────────────

    [Fact]
    public async Task A_permission_change_is_read_back_written_to_the_setting_log_and_holds_for_the_same_token()
    {
        var chat = await SeedChatNotAllowedToCreateAsync(ActorScope.Own);
        var token = TokenFor(chat);
        Assert.Equal(HttpStatusCode.Forbidden, (await CreateAsAgentAsync(token, "before")).StatusCode);

        var put = await host.Operator.PutAsJsonAsync($"/api/v1/chat/{chat}/settings", new { permissions = new { createWorkItems = "allow", manageRuns = "off" } }, Ct);

        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
        var view = await ReadAsync(await host.Operator.GetAsync($"/api/v1/chat/{chat}/permissions", Ct));
        Assert.Equal("allow", view.GetProperty("permissions").GetProperty("createWorkItems").GetString());
        Assert.Equal("off", view.GetProperty("permissions").GetProperty("manageRuns").GetString());
        Assert.Equal(HttpStatusCode.Created, (await CreateAsAgentAsync(token, $"after {Guid.NewGuid():N}")).StatusCode);
        using var scope = host.Factory.Services.CreateScope();
        var lines = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ChatSettingChanges.Where(c => c.ChatSessionId == chat).Select(c => c.Setting).ToListAsync(Ct);
        Assert.Contains("Create new work items", lines);
        Assert.Contains("Manage runs", lines);
    }

    [Fact]
    public async Task Only_the_owner_reads_or_changes_a_chats_permissions()
    {
        var chat = await SeedChatAsync(ActorScope.Own);

        Assert.Equal(HttpStatusCode.NotFound, (await host.Operator.GetAsync($"/api/v1/chat/{chat}/permissions", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Operator.PutAsJsonAsync($"/api/v1/chat/{chat}/settings", new { permissions = new { scope = "all" } }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(TokenFor(chat), HttpMethod.Put, $"/api/v1/chat/{chat}/settings", new { permissions = new { scope = "all" } })).StatusCode);
    }
}
