using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests.Integration;

/// <summary>
/// Integration tests for the agent-scoped API surface (<c>/api/v1/agent/...</c>)
/// consumed by the ILD MCP server. Two contracts matter most:
///   - items created via this surface MUST land in Backlog regardless of the
///     repository's <c>DefaultIntakeStatus</c>, because agents may not start work,
///   - items MUST be stamped with the originating LoopRun id (from header or
///     body) so a user can batch-clean up rogue agent output.
/// </summary>
public class AgentApiIntegrationTests(SharedApiFactory factory) : IClassFixture<SharedApiFactory>
{
    [Fact]
    public async Task CreateWorkItem_forces_backlog_even_when_repo_default_is_workqueue()
    {
        var client = await factory.CreateAuthenticatedClientAsync();

        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.WorkQueue);

        var resp = await client.PostAsJsonAsync("/api/v1/agent/workitems", new
        {
            title = "Agent-created",
            description = "from MCP",
            repositoryId = repoId.ToString(),
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);

        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Backlog", doc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task CreateWorkItem_stamps_run_id_from_header()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);
        var runId = await SeedRunAsync(factory);

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agent/workitems")
        {
            Content = JsonContent.Create(new { title = "stamped", description = "", repositoryId = repoId.ToString() })
        };
        req.ActAsRun(factory.Services, runId);

        var resp = await client.SendAsync(req, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);

        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(runId.ToString(), doc.RootElement.GetProperty("createdByLoopRunId").GetString());
    }

    [Fact]
    public async Task CreateWorkItem_stamps_chat_session_id_from_header()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.WorkQueue);
        var chatSessionId = await SeedChatSessionAsync(factory);

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agent/workitems")
        {
            Content = JsonContent.Create(new { title = "from chat", description = "", repositoryId = repoId.ToString() })
        };
        req.ActAsChat(factory.Services, chatSessionId);

        var resp = await client.SendAsync(req, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);

        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        // Chat-created items carry the chat stamp (not a run stamp) and still land in Backlog.
        Assert.Equal(chatSessionId.ToString(), doc.RootElement.GetProperty("createdByChatSessionId").GetString());
        Assert.Equal("Backlog", doc.RootElement.GetProperty("status").GetString());
        Assert.True(doc.RootElement.GetProperty("createdByLoopRunId").ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task ListWorkItems_filters_by_createdByLoopRunId()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);
        var runA = await SeedRunAsync(factory);
        var runB = await SeedRunAsync(factory);

        await CreateAsync(client, "from A 1", runA, repoId);
        await CreateAsync(client, "from A 2", runA, repoId);
        await CreateAsync(client, "from B",   runB, repoId);

        var resp = await client.GetAsync($"/api/v1/agent/workitems?createdByLoopRunId={runA}", TestContext.Current.CancellationToken);
        resp.EnsureSuccessStatusCode();
        var arr = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal(2, arr.GetArrayLength());
    }

    [Fact]
    public async Task UpdateWorkItem_succeeds_for_item_created_by_the_same_run()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);
        var runId = await SeedRunAsync(factory);

        var itemId = await CreateAsync(client, "original", runId, repoId);

        var put = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/agent/workitems/{itemId}")
        {
            Content = JsonContent.Create(new { title = "edited", description = "new body" }),
        };
        put.ActAsRun(factory.Services, runId);
        var resp = await client.SendAsync(put, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal("edited", doc.GetProperty("title").GetString());
        Assert.Equal("new body", doc.GetProperty("description").GetString());
    }

    [Fact]
    public async Task UpdateWorkItem_only_asks_for_an_item_created_by_a_different_run()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);
        var ownerRun = await SeedRunAsync(factory);
        var otherRun = await SeedRunAsync(factory);

        var itemId = await CreateAsync(client, "owned by A", ownerRun, repoId);

        var put = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/agent/workitems/{itemId}")
        {
            Content = JsonContent.Create(new { title = "hijacked", description = "" }),
        };
        put.ActAsRun(factory.Services, otherRun);
        var resp = await client.SendAsync(put, TestContext.Current.CancellationToken);
        // An edit of an item the run did not create is a request for a person to decide, never a change.
        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);

        // The item is untouched.
        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/agent/workitems/{itemId}", TestContext.Current.CancellationToken);
        Assert.Equal("owned by A", detail.GetProperty("title").GetString());
    }

    [Fact]
    public async Task UpdateWorkItem_without_a_session_header_is_refused_and_changes_nothing()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);
        var runId = await SeedRunAsync(factory);

        var itemId = await CreateAsync(client, "owned", runId, repoId);

        var resp = await client.PutAsJsonAsync(
            $"/api/v1/agent/workitems/{itemId}",
            new { title = "anon edit", description = "" }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    // -- Custom branch name (ADR-0008) ---------------------------------------
    //
    // The name reaches git verbatim, as both a ref and a worktree directory, so
    // the agent surface refuses an illegal one rather than sanitising it. These
    // drive the real endpoints because the validation on this path is its own
    // copy, independent of the human controller's.

    [Theory]
    [InlineData("feature foo")]
    public async Task CreateWorkItem_rejects_an_illegal_branch_name(string branchName)
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);

        var resp = await client.PostAsJsonAsync("/api/v1/agent/workitems", new
        {
            title = "bad branch",
            description = "",
            repositoryId = repoId.ToString(),
            branchNameOverride = branchName,
        }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task CreateWorkItem_persists_a_legal_branch_name_trimmed()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);

        var resp = await client.PostAsJsonAsync("/api/v1/agent/workitems", new
        {
            title = "custom branch",
            description = "",
            repositoryId = repoId.ToString(),
            branchNameOverride = "  feature/foo  ",
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        var itemId = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
            .RootElement.GetProperty("id").GetString();

        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/agent/workitems/{itemId}", TestContext.Current.CancellationToken);
        Assert.Equal("feature/foo", detail.GetProperty("branchNameOverride").GetString());
    }

    [Fact]
    public async Task UpdateWorkItem_rejects_an_illegal_branch_name_and_leaves_the_existing_one()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);
        var runId = await SeedRunAsync(factory);
        var itemId = await CreateAsync(client, "owned", runId, repoId, branchNameOverride: "feature/foo");

        var put = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/agent/workitems/{itemId}")
        {
            Content = JsonContent.Create(new { title = "edited", description = "", branchNameOverride = "feature foo" }),
        };
        put.ActAsRun(factory.Services, runId);
        var resp = await client.SendAsync(put, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/agent/workitems/{itemId}", TestContext.Current.CancellationToken);
        Assert.Equal("feature/foo", detail.GetProperty("branchNameOverride").GetString());
        Assert.Equal("owned", detail.GetProperty("title").GetString());
    }

    [Fact]
    public async Task UpdateWorkItem_replaces_clears_and_leaves_the_branch_name_alone()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);
        var runId = await SeedRunAsync(factory);
        var itemId = await CreateAsync(client, "owned", runId, repoId, branchNameOverride: "feature/foo");

        var replaced = await PutAsync(client, itemId, runId, new { title = "owned", description = "", branchNameOverride = "feature/bar" });
        Assert.Equal("feature/bar", replaced.GetProperty("branchNameOverride").GetString());

        // Omitted means "not part of this edit" — a title-only save keeps it.
        var titleOnly = await PutAsync(client, itemId, runId, new { title = "renamed", description = "" });
        Assert.Equal("feature/bar", titleOnly.GetProperty("branchNameOverride").GetString());

        // Blank is a deliberate "go back to the generated per-run name".
        var cleared = await PutAsync(client, itemId, runId, new { title = "renamed", description = "", branchNameOverride = "" });
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("branchNameOverride").ValueKind);

        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/agent/workitems/{itemId}", TestContext.Current.CancellationToken);
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("branchNameOverride").ValueKind);
    }

    [Theory]
    [InlineData("release 1.0")]
    public async Task CreateWorkItem_rejects_an_illegal_base_branch(string baseBranch)
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);

        var resp = await client.PostAsJsonAsync("/api/v1/agent/workitems", new
        {
            title = "bad base",
            description = "",
            repositoryId = repoId.ToString(),
            baseBranchOverride = baseBranch,
        }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task UpdateWorkItem_replaces_clears_and_leaves_the_base_branch_alone()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);
        var runId = await SeedRunAsync(factory);

        var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agent/workitems")
        {
            Content = JsonContent.Create(new
            {
                title = "owned",
                description = "",
                repositoryId = repoId.ToString(),
                baseBranchOverride = "  release/1.0  ",
            }),
        };
        create.ActAsRun(factory.Services, runId);
        var createResp = await client.SendAsync(create, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var itemId = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
            .RootElement.GetProperty("id").GetString();

        // An agent that may set the base has to be able to read back what stuck.
        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/agent/workitems/{itemId}", TestContext.Current.CancellationToken);
        Assert.Equal("release/1.0", detail.GetProperty("baseBranchOverride").GetString());

        var moved = await PutAsync(client, itemId!, runId, new { title = "owned", description = "", baseBranchOverride = "release/2.0" });
        Assert.Equal("release/2.0", moved.GetProperty("baseBranchOverride").GetString());

        // Omitted means "not part of this edit" — a title-only save keeps it.
        var titleOnly = await PutAsync(client, itemId!, runId, new { title = "renamed", description = "" });
        Assert.Equal("release/2.0", titleOnly.GetProperty("baseBranchOverride").GetString());

        // Blank is a deliberate "go back to the repository's default branch".
        var cleared = await PutAsync(client, itemId!, runId, new { title = "renamed", description = "", baseBranchOverride = "" });
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("baseBranchOverride").ValueKind);
    }

    [Fact]
    public async Task CreateWorkItem_refuses_use_existing_branch_without_a_branch_name()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);

        var resp = await client.PostAsJsonAsync("/api/v1/agent/workitems", new
        {
            title = "no name",
            description = "",
            repositoryId = repoId.ToString(),
            useExistingBranch = true,
        }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains("useExistingBranch needs a branchNameOverride", await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpdateWorkItem_sets_and_leaves_use_existing_branch_alone()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);
        var runId = await SeedRunAsync(factory);

        var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agent/workitems")
        {
            Content = JsonContent.Create(new
            {
                title = "owned",
                description = "",
                repositoryId = repoId.ToString(),
                branchNameOverride = "Planning",
                useExistingBranch = true,
            }),
        };
        create.ActAsRun(factory.Services, runId);
        var createResp = await client.SendAsync(create, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var itemId = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
            .RootElement.GetProperty("id").GetString();

        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/agent/workitems/{itemId}", TestContext.Current.CancellationToken);
        Assert.True(detail.GetProperty("useExistingBranch").GetBoolean());

        var titleOnly = await PutAsync(client, itemId!, runId, new { title = "renamed", description = "" });
        Assert.True(titleOnly.GetProperty("useExistingBranch").GetBoolean());

        var off = await PutAsync(client, itemId!, runId, new { title = "renamed", description = "", useExistingBranch = false });
        Assert.False(off.GetProperty("useExistingBranch").GetBoolean());
    }

    private async Task<JsonElement> PutAsync(HttpClient client, string itemId, Guid runId, object body)
    {
        var put = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/agent/workitems/{itemId}")
        {
            Content = JsonContent.Create(body),
        };
        put.ActAsRun(factory.Services, runId);
        var resp = await client.SendAsync(put);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
    }

    [Fact]
    public async Task GetWorkItem_reports_the_runs_repository_apart_from_the_items_edited_one()
    {
        // An agent working in a run's worktree must still see which repository
        // that run belongs to after a human re-points the item for its next run.
        var client = await factory.CreateAuthenticatedClientAsync();
        var runRepoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);
        var editedRepoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);
        var itemId = await CreateAsync(client, "repointed", runId: null, runRepoId);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var template = new LoopTemplate { Id = Guid.NewGuid(), Name = $"repoint-{Guid.NewGuid():N}" };
            var version = new LoopTemplateVersion
            {
                Id = Guid.NewGuid(),
                LoopTemplateId = template.Id,
                VersionNumber = 1,
                CreatedAt = DateTime.UtcNow,
            };
            db.LoopTemplates.Add(template);
            db.LoopTemplateVersions.Add(version);
            db.LoopRuns.Add(new LoopRun
            {
                Id = Guid.NewGuid(),
                WorkItemId = itemId,
                LoopTemplateVersionId = version.Id,
                Status = LoopRunStatus.Running,
                RecoveryPolicy = RecoveryPolicy.AutoResume,
                StartedAt = DateTime.UtcNow,
                RepositoryId = runRepoId,
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var put = await client.PutAsJsonAsync($"/api/v1/workitems/{itemId}", new
        {
            title = "repointed",
            description = "",
            repositoryId = editedRepoId.ToString(),
        }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/agent/workitems/{itemId}", TestContext.Current.CancellationToken);
        Assert.Equal(editedRepoId.ToString(), detail.GetProperty("repositoryId").GetString());
        Assert.Equal(runRepoId.ToString(), detail.GetProperty("runRepositoryId").GetString());
    }

    [Fact]
    public async Task UpdateWorkItem_for_unknown_item_returns_not_found()
    {
        var client = await factory.CreateAuthenticatedClientAsync();

        var put = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/agent/workitems/{Guid.NewGuid()}")
        {
            Content = JsonContent.Create(new { title = "ghost", description = "" }),
        };
        put.ActAsRun(factory.Services, Guid.NewGuid());
        var resp = await client.SendAsync(put, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task DeleteWorkItem_succeeds_for_item_created_by_the_same_run()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);
        var runId = await SeedRunAsync(factory);

        var itemId = await CreateAsync(client, "disposable", runId, repoId);

        var del = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/agent/workitems/{itemId}");
        del.ActAsRun(factory.Services, runId);
        var resp = await client.SendAsync(del, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, resp.StatusCode);

        var detail = await client.GetAsync($"/api/v1/agent/workitems/{itemId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
    }

    [Fact]
    public async Task DeleteWorkItem_is_forbidden_for_item_created_by_a_different_run()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);
        var ownerRun = await SeedRunAsync(factory);
        var otherRun = await SeedRunAsync(factory);

        var itemId = await CreateAsync(client, "protected", ownerRun, repoId);

        var del = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/agent/workitems/{itemId}");
        del.ActAsRun(factory.Services, otherRun);
        var resp = await client.SendAsync(del, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);

        // Still there.
        var detail = await client.GetAsync($"/api/v1/agent/workitems/{itemId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
    }

    [Fact]
    public async Task DeleteWorkItem_is_scoped_to_the_creating_chat_session()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);
        var chatSessionId = await SeedChatSessionAsync(factory);

        // Create via a chat session (chat header, no run header).
        var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agent/workitems")
        {
            Content = JsonContent.Create(new { title = "from chat", description = "", repositoryId = repoId.ToString() }),
        };
        create.ActAsChat(factory.Services, chatSessionId);
        var createResp = await client.SendAsync(create, TestContext.Current.CancellationToken);
        createResp.EnsureSuccessStatusCode();
        var itemId = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
            .RootElement.GetProperty("id").GetString();

        // A different chat session may not delete it.
        var forbidden = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/agent/workitems/{itemId}");
        forbidden.ActAsChat(factory.Services, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(forbidden, TestContext.Current.CancellationToken)).StatusCode);

        // The creating chat session may.
        var allowed = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/agent/workitems/{itemId}");
        allowed.ActAsChat(factory.Services, chatSessionId);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(allowed, TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task UpdateWorkItem_is_scoped_to_the_creating_chat_session()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);
        var chatSessionId = await SeedChatSessionAsync(factory);

        // Create via a chat session (chat header, no run header).
        var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agent/workitems")
        {
            Content = JsonContent.Create(new { title = "chat original", description = "", repositoryId = repoId.ToString() }),
        };
        create.ActAsChat(factory.Services, chatSessionId);
        var createResp = await client.SendAsync(create, TestContext.Current.CancellationToken);
        createResp.EnsureSuccessStatusCode();
        var itemId = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
            .RootElement.GetProperty("id").GetString();

        // A different chat session may not edit it.
        var forbidden = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/agent/workitems/{itemId}")
        {
            Content = JsonContent.Create(new { title = "hijacked", description = "" }),
        };
        forbidden.ActAsChat(factory.Services, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(forbidden, TestContext.Current.CancellationToken)).StatusCode);

        // The creating chat session may.
        var allowed = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/agent/workitems/{itemId}")
        {
            Content = JsonContent.Create(new { title = "chat edited", description = "by chat" }),
        };
        allowed.ActAsChat(factory.Services, chatSessionId);
        var resp = await client.SendAsync(allowed, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal("chat edited", doc.GetProperty("title").GetString());
    }

    [Fact]
    public async Task CreateWorkItem_rejects_unknown_dependency()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);

        var resp = await client.PostAsJsonAsync("/api/v1/agent/workitems", new
        {
            title = "bad-dep",
            description = "",
            repositoryId = repoId.ToString(),
            dependencies = new[] { Guid.NewGuid().ToString() },
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task CreateWorkItem_attaches_known_dependency()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);

        var depId = await CreateAsync(client, "dep", null, repoId);
        var resp = await client.PostAsJsonAsync("/api/v1/agent/workitems", new
        {
            title = "child",
            description = "",
            repositoryId = repoId.ToString(),
            dependencies = new[] { depId.ToString() },
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);

        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var newId = doc.RootElement.GetProperty("id").GetString();
        Assert.False(string.IsNullOrWhiteSpace(newId));

        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/agent/workitems/{newId}", TestContext.Current.CancellationToken);
        Assert.Equal(1, detail.GetProperty("dependencies").GetArrayLength());
    }

    [Fact]
    public async Task Agent_surface_does_not_expose_transition_and_refuses_start_to_anyone_but_a_Control_grant()
    {
        var client = await factory.CreateAuthenticatedClientAsync();

        // Either status proves no POST endpoint exists at the path. Which of the two
        // comes back depends on whether the SPA is present: with a wwwroot — every
        // real deployment, and now the test host too — MapFallbackToFile matches the
        // path but accepts only GET/HEAD, so an unrouted POST is 405 rather than 404.
        var notRouted = new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed };

                // Start exists for a grant with Manage runs on (ADR-0051); the operator is not one, so 403.
var startResp = await client.PostAsync("/api/v1/agent/workitems/" + Guid.NewGuid() + "/start", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, startResp.StatusCode);

        var trResp = await client.PostAsJsonAsync(
            "/api/v1/agent/workitems/" + Guid.NewGuid() + "/transition",
            new { targetStatus = "Ready" }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(trResp.StatusCode, notRouted);
    }

    [Fact]
    public async Task SetVariable_then_ListVariables_round_trips_for_the_run()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var runId = await SeedRunAsync(factory);

        var put = new HttpRequestMessage(HttpMethod.Put, "/api/v1/agent/variables/handoff")
        {
            Content = JsonContent.Create(new { value = "ready for review" }),
        };
        put.ActAsRun(factory.Services, runId);
        var putResp = await client.SendAsync(put, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);

        var get = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/variables");
        get.ActAsRun(factory.Services, runId);
        var getResp = await client.SendAsync(get, TestContext.Current.CancellationToken);
        getResp.EnsureSuccessStatusCode();

        var arr = JsonDocument.Parse(await getResp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal(1, arr.GetArrayLength());
        Assert.Equal("handoff", arr[0].GetProperty("name").GetString());
        Assert.Equal("ready for review", arr[0].GetProperty("value").GetString());

        // Only a Set Variable node's writes are logged as events; an agent's are not.
        var events = JsonDocument.Parse(await client.GetStringAsync($"/api/v1/loopruns/{runId}/events", TestContext.Current.CancellationToken)).RootElement;
        Assert.DoesNotContain(events.GetProperty("entries").EnumerateArray(), e => e.GetProperty("eventType").GetString() == nameof(EventType.VariableSet));
    }

    [Fact]
    public async Task A_value_of_200000_characters_set_by_an_agent_is_read_back_whole_by_the_agent_and_the_run_view()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.CreateAuthenticatedClientAsync();
        var runId = await SeedRunAsync(factory);
        var big = new string('v', 200_000);

        var put = new HttpRequestMessage(HttpMethod.Put, "/api/v1/agent/variables/log") { Content = JsonContent.Create(new { value = big }) };
        put.ActAsRun(factory.Services, runId);
        var putAnswer = JsonDocument.Parse(await (await client.SendAsync(put, ct)).Content.ReadAsStringAsync(ct)).RootElement;
        Assert.Equal(200_000, putAnswer.GetProperty("length").GetInt32());
        Assert.False(putAnswer.TryGetProperty("value", out _));

        var get = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/variables");
        get.ActAsRun(factory.Services, runId);
        var list = JsonDocument.Parse(await (await client.SendAsync(get, ct)).Content.ReadAsStringAsync(ct)).RootElement;
        Assert.Equal(big, list[0].GetProperty("value").GetString());

        using var view = JsonDocument.Parse(await client.GetStringAsync($"/api/v1/loopruns/{runId}", ct));
        Assert.Equal(big, view.RootElement.GetProperty("availableVariables")[0].GetProperty("value").GetString());
    }

    [Fact]
    public async Task AppendVariable_creates_adds_a_line_and_answers_the_length_not_the_value()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = await factory.CreateAuthenticatedClientAsync();
        var runId = await SeedRunAsync(factory);

        async Task<JsonElement> AppendAsync(string name, string text)
        {
            var post = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/agent/variables/{name}/append")
            {
                Content = JsonContent.Create(new { text }),
            };
            post.ActAsRun(factory.Services, runId);
            var resp = await client.SendAsync(post, ct);
            resp.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct)).RootElement;
        }

        var first = await AppendAsync("problems", "one");
        var second = await AppendAsync("problems", "two");

        Assert.Equal(3, first.GetProperty("length").GetInt32());
        Assert.Equal(7, second.GetProperty("length").GetInt32());
        Assert.False(second.TryGetProperty("value", out _));
        var get = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/variables");
        get.ActAsRun(factory.Services, runId);
        var list = JsonDocument.Parse(await (await client.SendAsync(get, ct)).Content.ReadAsStringAsync(ct)).RootElement;
        Assert.Equal("one\ntwo", list[0].GetProperty("value").GetString());
    }

    [Fact]
    public async Task AppendVariable_rejects_an_illegal_name()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var runId = await SeedRunAsync(factory);

        var post = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agent/variables/bad-name/append")
        {
            Content = JsonContent.Create(new { text = "x" }),
        };
        post.ActAsRun(factory.Services, runId);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(post, TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task SetVariable_overwrites_an_existing_value()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var runId = await SeedRunAsync(factory);

        await PutVariableAsync(client, runId, "summary", "draft");
        await PutVariableAsync(client, runId, "summary", "final");

        var get = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/variables");
        get.ActAsRun(factory.Services, runId);
        var arr = JsonDocument.Parse(await (await client.SendAsync(get, TestContext.Current.CancellationToken)).Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal(1, arr.GetArrayLength());
        Assert.Equal("final", arr[0].GetProperty("value").GetString());
    }

    [Fact]
    public async Task SetVariable_rejects_an_illegal_name()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var runId = await SeedRunAsync(factory);

        var put = new HttpRequestMessage(HttpMethod.Put, "/api/v1/agent/variables/bad-name")
        {
            Content = JsonContent.Create(new { value = "x" }),
        };
        put.ActAsRun(factory.Services, runId);
        var resp = await client.SendAsync(put, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task SetVariable_rejects_a_name_longer_than_the_column_bound()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var runId = await SeedRunAsync(factory);

        // 129 chars: pattern-shaped but one over the 128-char Name column, so it
        // must surface as a clean 400 rather than overflowing the column.
        var tooLong = "a" + new string('b', 128);
        var put = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/agent/variables/{tooLong}")
        {
            Content = JsonContent.Create(new { value = "x" }),
        };
        put.ActAsRun(factory.Services, runId);
        var resp = await client.SendAsync(put, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task SetVariable_for_unknown_run_returns_not_found()
    {
        var client = await factory.CreateAuthenticatedClientAsync();

        var put = new HttpRequestMessage(HttpMethod.Put, "/api/v1/agent/variables/handoff")
        {
            Content = JsonContent.Create(new { value = "x" }),
        };
        put.ActAsRun(factory.Services, Guid.NewGuid());
        var resp = await client.SendAsync(put, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task ListVariables_without_run_header_is_rejected()
    {
        var client = await factory.CreateAuthenticatedClientAsync();

        var resp = await client.GetAsync("/api/v1/agent/variables", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task GetPreview_for_unknown_workitem_returns_not_found()
    {
        var client = await factory.CreateAuthenticatedClientAsync();

        var resp = await client.GetAsync($"/api/v1/agent/workitems/{Guid.NewGuid()}/preview", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task GetPreview_for_workitem_without_a_worktree_returns_bad_request()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);

        // A freshly-created agent work item has no run and therefore no worktree,
        // so the preview surface refuses it the same way the human controller does.
        var itemId = await CreateAsync(client, "no worktree", null, repoId);

        var resp = await client.GetAsync($"/api/v1/agent/workitems/{itemId}/preview", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task GetLoopTemplate_finds_a_guid_shaped_name_unless_a_template_has_that_id()
    {
        var client = await factory.CreateAuthenticatedClientAsync();

        var byId = Guid.NewGuid();
        var guidNamed = Guid.NewGuid();
        var shadowed = Guid.NewGuid();
        var guidName = Guid.NewGuid().ToString();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var (id, name) in new[]
            {
                (byId, "by-id"),
                (guidNamed, guidName),
                (shadowed, byId.ToString()),
            })
            {
                db.LoopTemplates.Add(new LoopTemplate { Id = id, Name = name });
                db.LoopTemplateVersions.Add(new LoopTemplateVersion
                {
                    Id = Guid.NewGuid(), LoopTemplateId = id, VersionNumber = 1, CreatedAt = DateTime.UtcNow,
                });
            }
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        async Task<Guid> ResolveAsync(string nameOrId)
        {
            var resp = await client.GetAsync(
                $"/api/v1/agent/loop-templates/document?nameOrId={Uri.EscapeDataString(nameOrId)}",
                TestContext.Current.CancellationToken);
            var body = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.True(resp.StatusCode == HttpStatusCode.OK, $"{nameOrId}: {(int)resp.StatusCode} {body}");
            return JsonDocument.Parse(body).RootElement.GetProperty("templateId").GetGuid();
        }

        Assert.Equal(guidNamed, await ResolveAsync(guidName.ToUpperInvariant()));
        Assert.Equal(byId, await ResolveAsync(byId.ToString()));
    }

    [Fact]
    public async Task ListLoopRuns_includes_cost_and_token_totals_per_run()
    {
        var client = await factory.CreateAuthenticatedClientAsync();

        var (runId, workItemId) = await SeedRunWithUsageAsync(factory);

        var resp = await client.GetAsync($"/api/v1/agent/loop-runs?workItemId={workItemId}", TestContext.Current.CancellationToken);
        resp.EnsureSuccessStatusCode();
        var arr = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;

        Assert.Equal(1, arr.GetArrayLength());
        var run = arr[0];
        Assert.Equal(runId.ToString(), run.GetProperty("id").GetString());
        // Two nodes contributed 0.25 + 0.75 USD and 30 + 70 = 100 input / 200 output tokens.
        Assert.Equal(1.0m, run.GetProperty("costUsd").GetDecimal());
        Assert.Equal(100, run.GetProperty("inputTokens").GetInt64());
        Assert.Equal(200, run.GetProperty("outputTokens").GetInt64());
    }

    [Fact]
    public async Task GetCurrentLoop_returns_the_session_scratchpad_document()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var chatSessionId = await SeedChatSessionAsync(factory);

        const string document = "{\"$schema\":\"ild-loop-template/v2\",\"name\":\"Live Loop\",\"nodes\":[]}";
        factory.Services.GetRequiredService<IChatLoopScratchpad>().Set(chatSessionId, document);

        var get = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/current-loop");
        get.ActAsChat(factory.Services, chatSessionId);
        var resp = await client.SendAsync(get, TestContext.Current.CancellationToken);
        resp.EnsureSuccessStatusCode();

        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal("ild-loop-template/v2", doc.GetProperty("$schema").GetString());
        Assert.Equal("Live Loop", doc.GetProperty("name").GetString());
    }

    [Fact]
    public async Task GetCurrentLoop_reports_not_open_when_no_loop_is_stashed()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var chatSessionId = await SeedChatSessionAsync(factory);

        var get = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/current-loop");
        get.ActAsChat(factory.Services, chatSessionId);
        var resp = await client.SendAsync(get, TestContext.Current.CancellationToken);
        resp.EnsureSuccessStatusCode();

        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.False(doc.GetProperty("loopEditorOpen").GetBoolean());
    }

    [Fact]
    public async Task GetCurrentLoop_without_a_chat_session_header_is_rejected()
    {
        var client = await factory.CreateAuthenticatedClientAsync();

        var resp = await client.GetAsync("/api/v1/agent/current-loop", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task CurrentLoop_for_an_unknown_chat_session_is_forbidden()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        // A header GUID that names no chat session is not the caller's to act on.
        var unknown = Guid.NewGuid().ToString();

        var get = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/current-loop");
        get.ActAsChat(factory.Services, Guid.Parse(unknown));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(get, TestContext.Current.CancellationToken)).StatusCode);

        var put = new HttpRequestMessage(HttpMethod.Put, "/api/v1/agent/current-loop")
        {
            Content = JsonContent.Create(new { document = "{\"$schema\":\"ild-loop-template/v2\",\"name\":\"x\",\"nodes\":[]}" }),
        };
        put.ActAsChat(factory.Services, Guid.Parse(unknown));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(put, TestContext.Current.CancellationToken)).StatusCode);
    }

    // A valid ild-loop-template/v2 with Start → AI → Cleanup. Used by the scoped-edit
    // integration tests as the document the browser stashed this turn.
    private const string ValidLoopDocument =
        "{\"$schema\":\"ild-loop-template/v2\",\"name\":\"Live\",\"description\":\"\",\"recoveryPolicy\":\"AutoResume\"," +
        "\"nodes\":[" +
        "{\"id\":\"start\",\"type\":\"Start\",\"label\":\"Start\",\"config\":{}}," +
        "{\"id\":\"ai\",\"type\":\"AI\",\"label\":\"Reviewer\",\"config\":{\"prompt\":\"Review the code.\",\"aiProviderId\":\"prov\"}}," +
        "{\"id\":\"cleanup\",\"type\":\"Cleanup\",\"label\":\"Cleanup\",\"config\":{}}]," +
        "\"edges\":[" +
        "{\"id\":\"e1\",\"sourceNodeId\":\"start\",\"targetNodeId\":\"ai\",\"edgeType\":\"OnSuccess\",\"name\":null}," +
        "{\"id\":\"e2\",\"sourceNodeId\":\"ai\",\"targetNodeId\":\"cleanup\",\"edgeType\":\"OnSuccess\",\"name\":null}]}";

    [Fact]
    public async Task UpdateCurrentLoop_applies_a_valid_document_and_returns_the_ack()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var chatSessionId = await SeedChatSessionAsync(factory);

        var put = new HttpRequestMessage(HttpMethod.Put, "/api/v1/agent/current-loop")
        {
            Content = JsonContent.Create(new { document = ValidLoopDocument }),
        };
        put.ActAsChat(factory.Services, chatSessionId);
        var resp = await client.SendAsync(put, TestContext.Current.CancellationToken);
        resp.EnsureSuccessStatusCode();

        var ack = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.True(ack.GetProperty("applied").GetBoolean());
        Assert.Empty(ack.GetProperty("validationErrors").EnumerateArray());
        // The applied document is stashed so later scoped edits build on it.
        Assert.Equal(ValidLoopDocument, factory.Services.GetRequiredService<IChatLoopScratchpad>().Get(chatSessionId));
    }

    [Fact]
    public async Task UpdateCurrentLoop_rejects_an_invalid_graph_without_touching_the_scratchpad()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var chatSessionId = await SeedChatSessionAsync(factory);
        factory.Services.GetRequiredService<IChatLoopScratchpad>().Set(chatSessionId, ValidLoopDocument);

        // A graph with no Start/Cleanup fails validation.
        var put = new HttpRequestMessage(HttpMethod.Put, "/api/v1/agent/current-loop")
        {
            Content = JsonContent.Create(new
            {
                document = "{\"$schema\":\"ild-loop-template/v2\",\"name\":\"Broken\",\"nodes\":[],\"edges\":[]}",
            }),
        };
        put.ActAsChat(factory.Services, chatSessionId);
        var resp = await client.SendAsync(put, TestContext.Current.CancellationToken);
        resp.EnsureSuccessStatusCode();

        var ack = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.False(ack.GetProperty("applied").GetBoolean());
        Assert.NotEmpty(ack.GetProperty("validationErrors").EnumerateArray());
        // Canvas/scratchpad left as it was.
        Assert.Equal(ValidLoopDocument, factory.Services.GetRequiredService<IChatLoopScratchpad>().Get(chatSessionId));
    }

    [Fact]
    public async Task EditLoopNodeField_replaces_a_unique_match_and_stashes_the_result()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var chatSessionId = await SeedChatSessionAsync(factory);
        factory.Services.GetRequiredService<IChatLoopScratchpad>().Set(chatSessionId, ValidLoopDocument);

        var post = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agent/current-loop/nodes/ai/edit-field")
        {
            Content = JsonContent.Create(new { field = "prompt", oldString = "Review the code.", newString = "Review the code thoroughly." }),
        };
        post.ActAsChat(factory.Services, chatSessionId);
        var resp = await client.SendAsync(post, TestContext.Current.CancellationToken);
        resp.EnsureSuccessStatusCode();

        var ack = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.True(ack.GetProperty("applied").GetBoolean());
        Assert.Equal(1, ack.GetProperty("matchCount").GetInt32());

        var stashed = factory.Services.GetRequiredService<IChatLoopScratchpad>().Get(chatSessionId)!;
        var ai = JsonDocument.Parse(stashed).RootElement.GetProperty("nodes").EnumerateArray()
            .First(n => n.GetProperty("id").GetString() == "ai");
        Assert.Equal("Review the code thoroughly.", ai.GetProperty("config").GetProperty("prompt").GetString());
    }

    [Fact]
    public async Task EditLoopNodeField_reports_a_missing_match_without_changing_anything()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var chatSessionId = await SeedChatSessionAsync(factory);
        factory.Services.GetRequiredService<IChatLoopScratchpad>().Set(chatSessionId, ValidLoopDocument);

        var post = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agent/current-loop/nodes/ai/edit-field")
        {
            Content = JsonContent.Create(new { field = "prompt", oldString = "nowhere in the prompt", newString = "x" }),
        };
        post.ActAsChat(factory.Services, chatSessionId);
        var resp = await client.SendAsync(post, TestContext.Current.CancellationToken);
        resp.EnsureSuccessStatusCode();

        var ack = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.False(ack.GetProperty("applied").GetBoolean());
        Assert.Equal(0, ack.GetProperty("matchCount").GetInt32());
        Assert.Equal(ValidLoopDocument, factory.Services.GetRequiredService<IChatLoopScratchpad>().Get(chatSessionId));
    }

    [Fact]
    public async Task GetLoopNode_returns_the_decoded_node()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var chatSessionId = await SeedChatSessionAsync(factory);
        factory.Services.GetRequiredService<IChatLoopScratchpad>().Set(chatSessionId, ValidLoopDocument);

        var get = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/current-loop/nodes/ai");
        get.ActAsChat(factory.Services, chatSessionId);
        var resp = await client.SendAsync(get, TestContext.Current.CancellationToken);
        resp.EnsureSuccessStatusCode();

        var node = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal("AI", node.GetProperty("type").GetString());
        Assert.Equal("Review the code.", node.GetProperty("config").GetProperty("prompt").GetString());
    }

    [Fact]
    public async Task GetLoopNode_reports_not_open_when_no_loop_is_stashed()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var chatSessionId = await SeedChatSessionAsync(factory);

        var get = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agent/current-loop/nodes/ai");
        get.ActAsChat(factory.Services, chatSessionId);
        var resp = await client.SendAsync(get, TestContext.Current.CancellationToken);
        resp.EnsureSuccessStatusCode();

        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.False(doc.GetProperty("loopEditorOpen").GetBoolean());
    }

    [Fact]
    public async Task EditLoopFile_rejects_an_edit_that_breaks_the_graph()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var chatSessionId = await SeedChatSessionAsync(factory);
        factory.Services.GetRequiredService<IChatLoopScratchpad>().Set(chatSessionId, ValidLoopDocument);

        var post = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agent/current-loop/file/edit")
        {
            Content = JsonContent.Create(new { oldString = "\"targetNodeId\":\"ai\"", newString = "\"targetNodeId\":\"nowhere\"" }),
        };
        post.ActAsChat(factory.Services, chatSessionId);
        var resp = await client.SendAsync(post, TestContext.Current.CancellationToken);
        resp.EnsureSuccessStatusCode();

        var ack = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.False(ack.GetProperty("applied").GetBoolean());
        Assert.NotEmpty(ack.GetProperty("validationErrors").EnumerateArray());
        Assert.Equal(ValidLoopDocument, factory.Services.GetRequiredService<IChatLoopScratchpad>().Get(chatSessionId));
    }

    [Fact]
    public async Task ScopedEdit_without_an_open_loop_returns_a_clean_not_open_ack()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var chatSessionId = await SeedChatSessionAsync(factory);

        var post = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agent/current-loop/nodes/ai/edit-field")
        {
            Content = JsonContent.Create(new { field = "prompt", oldString = "a", newString = "b" }),
        };
        post.ActAsChat(factory.Services, chatSessionId);
        var resp = await client.SendAsync(post, TestContext.Current.CancellationToken);
        resp.EnsureSuccessStatusCode();

        var ack = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.False(ack.GetProperty("applied").GetBoolean());
        Assert.Contains("No loop is open", ack.GetProperty("error").GetString());
    }

    [Fact]
    public async Task UpdateCurrentLoop_rejects_an_empty_document()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var chatSessionId = await SeedChatSessionAsync(factory);

        var put = new HttpRequestMessage(HttpMethod.Put, "/api/v1/agent/current-loop")
        {
            Content = JsonContent.Create(new { document = "" }),
        };
        put.ActAsChat(factory.Services, chatSessionId);
        var resp = await client.SendAsync(put, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task UpdateCurrentLoop_rejects_an_oversized_document()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var chatSessionId = await SeedChatSessionAsync(factory);

        // Just over the 1 MB server-side bound.
        var huge = new string('x', 1_000_001);
        var put = new HttpRequestMessage(HttpMethod.Put, "/api/v1/agent/current-loop")
        {
            Content = JsonContent.Create(new { document = huge }),
        };
        put.ActAsChat(factory.Services, chatSessionId);
        var resp = await client.SendAsync(put, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task ListWorkItems_returns_lightweight_projection_without_full_body()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);

        var longBody = "First line of the body.\n" + new string('x', 400);
        var create = await client.PostAsJsonAsync("/api/v1/agent/workitems", new
        {
            title = $"triage me {repoId:N}",
            description = longBody,
            repositoryId = repoId.ToString(),
            tags = new[] { "backend-loop" },
        }, cancellationToken: TestContext.Current.CancellationToken);
        create.EnsureSuccessStatusCode();

        var arr = JsonDocument.Parse(await (await client.GetAsync("/api/v1/agent/workitems", TestContext.Current.CancellationToken)).Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        var row = arr.EnumerateArray().Single(e => e.GetProperty("title").GetString() == $"triage me {repoId:N}");

        // No full body by default; a single-line, truncated preview stands in for it.
        Assert.Equal(JsonValueKind.Null, row.GetProperty("description").ValueKind);
        var preview = row.GetProperty("descriptionPreview").GetString()!;
        Assert.DoesNotContain('\n', preview);
        Assert.True(preview.Length <= 161); // 160 chars + the ellipsis
        Assert.EndsWith("…", preview);

        // Lightweight triage fields are present.
        Assert.Equal(JsonValueKind.Number, row.GetProperty("priority").ValueKind);
        Assert.Equal("backend-loop", row.GetProperty("tags")[0].GetString());
        Assert.Equal(0, row.GetProperty("blockedByCount").GetInt32());
        Assert.Equal(0, row.GetProperty("blocksCount").GetInt32());
        Assert.True(row.GetProperty("actionable").GetBoolean());

        // Opt back in to the full body for backward compatibility.
        var withBody = JsonDocument.Parse(await (await client.GetAsync("/api/v1/agent/workitems?includeDescription=true", TestContext.Current.CancellationToken)).Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        var full = withBody.EnumerateArray().Single(e => e.GetProperty("title").GetString() == $"triage me {repoId:N}");
        Assert.Equal(longBody, full.GetProperty("description").GetString());
    }

    [Fact]
    public async Task ListWorkItems_orders_by_priority_in_board_order_and_get_carries_the_number()
    {
        // Own host: it orders and counts every work item on the board.
        await using var ownHost = new ApiFactory();
        var client = await ownHost.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(ownHost, intake: WorkItemStatus.Backlog);
        var runId = await SeedRunAsync(ownHost);
        var older = await CreateAsync(client, "older", runId, repoId, services: ownHost.Services);
        var newer = await CreateAsync(client, "newer", runId, repoId, services: ownHost.Services);
        // Renaming the older item makes it the most recently updated.
        var put = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/agent/workitems/{older}")
        {
            Content = JsonContent.Create(new { title = "older, renamed" }),
        };
        put.ActAsRun(ownHost.Services, runId);
        (await client.SendAsync(put, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        var rows = await client.GetFromJsonAsync<JsonElement>("/api/v1/agent/workitems?orderBy=priority", TestContext.Current.CancellationToken);

        // The run's own item (created first, so last) is on the board too.
        var created = rows.EnumerateArray().Where(r => r.GetProperty("id").GetString() == newer || r.GetProperty("id").GetString() == older).ToList();
        Assert.Equal(new[] { newer, older }, created.Select(r => r.GetProperty("id").GetString()));
        var priorities = created.Select(r => r.GetProperty("priority").GetDouble()).ToList();
        Assert.True(priorities[0] < priorities[1]);
        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/agent/workitems/{newer}", TestContext.Current.CancellationToken);
        Assert.Equal(priorities[0], detail.GetProperty("priority").GetDouble());
    }

    [Fact]
    public async Task ListWorkItems_refuses_the_removed_priority_filter_and_points_at_board_order()
    {
        var client = await factory.CreateAuthenticatedClientAsync();

        var resp = await client.GetAsync("/api/v1/agent/workitems?priority=High", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var error = (await resp.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("error").GetString();
        Assert.Contains("orderBy=priority", error);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.GetAsync("/api/v1/agent/workitems?priority=", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task ListWorkItems_exposes_dependency_and_reverse_edges()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);

        var depId = await CreateAsync(client, $"dep {repoId:N}", null, repoId);
        var create = await client.PostAsJsonAsync("/api/v1/agent/workitems", new
        {
            title = $"child {repoId:N}",
            description = "",
            repositoryId = repoId.ToString(),
            dependencies = new[] { depId.ToString() },
        }, cancellationToken: TestContext.Current.CancellationToken);
        create.EnsureSuccessStatusCode();

        var arr = JsonDocument.Parse(await (await client.GetAsync("/api/v1/agent/workitems", TestContext.Current.CancellationToken)).Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        var child = arr.EnumerateArray().Single(e => e.GetProperty("title").GetString() == $"child {repoId:N}");
        var dep = arr.EnumerateArray().Single(e => e.GetProperty("title").GetString() == $"dep {repoId:N}");

        Assert.Equal(1, child.GetProperty("blockedByCount").GetInt32());
        Assert.Equal(depId, child.GetProperty("blockedBy")[0].GetString());
        Assert.Equal(1, dep.GetProperty("blocksCount").GetInt32());
    }

    [Fact]
    public async Task ListWorkItems_caps_the_blockedBy_id_array_but_keeps_an_exact_count()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);

        // 51 dependencies — one over the 50-id cap — so the array is bounded while
        // blockedByCount still reports the true total.
        const int depCount = 51;
        var server = factory.Services.GetRequiredService<IWorkItemServerClient>();
        var options = await factory.Services.GetRequiredService<IWorkItemServerOptionsResolver>()
            .ResolveForRepositoryAsync(repoId, TestContext.Current.CancellationToken);
        async Task<string> SeedAsync(string title, IReadOnlyList<string>? dependencies = null)
            => (await server.CreateAsync(options,
                new RemoteCreateWorkItemRequest { Title = title, RepositoryId = repoId, Dependencies = dependencies },
                TestActors.Human, TestContext.Current.CancellationToken)).Id;

        var depIds = new List<string>();
        for (var i = 0; i < depCount; i++)
            depIds.Add(await SeedAsync($"dep-{i}-{repoId:N}"));
        await SeedAsync($"hub {repoId:N}", depIds);

        var arr = JsonDocument.Parse(await (await client.GetAsync("/api/v1/agent/workitems", TestContext.Current.CancellationToken)).Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        var hub = arr.EnumerateArray().Single(e => e.GetProperty("title").GetString() == $"hub {repoId:N}");

        Assert.Equal(depCount, hub.GetProperty("blockedByCount").GetInt32());
        Assert.Equal(50, hub.GetProperty("blockedBy").GetArrayLength()); // capped
    }

    [Fact]
    public async Task GetWorkItem_returns_reverse_blocks_and_no_conversation()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);

        var depId = await CreateAsync(client, "dep", null, repoId);
        var create = await client.PostAsJsonAsync("/api/v1/agent/workitems", new
        {
            title = "child",
            description = "",
            repositoryId = repoId.ToString(),
            dependencies = new[] { depId.ToString() },
        }, cancellationToken: TestContext.Current.CancellationToken);
        create.EnsureSuccessStatusCode();
        var childId = JsonDocument.Parse(await create.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.GetProperty("id").GetString();

        // The dependency's record surfaces the reverse "blocks" edge to its child.
        var dep = await client.GetFromJsonAsync<JsonElement>($"/api/v1/agent/workitems/{depId}", TestContext.Current.CancellationToken);
        var blocks = dep.GetProperty("blocks");
        Assert.Equal(1, blocks.GetArrayLength());
        Assert.Equal(childId, blocks[0].GetProperty("id").GetString());

        // The child's forward dependency is still resolved to {id,title,status}.
        var childDetail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/agent/workitems/{childId}", TestContext.Current.CancellationToken);
        Assert.Equal(depId, childDetail.GetProperty("dependencies")[0].GetProperty("id").GetString());

        // The conversation belongs to a run's event log now, not to the work item.
        Assert.False(dep.TryGetProperty("conversation", out _));
    }

    [Fact]
    public async Task GetWorkItem_with_includeConversation_returns_only_the_latest_runs_projected_conversation()
    {
        var client = await factory.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(factory, intake: WorkItemStatus.Backlog);
        var itemId = await CreateAsync(client, "conversing", runId: null, repoId);
        var ct = TestContext.Current.CancellationToken;

        var none = await client.GetFromJsonAsync<JsonElement>($"/api/v1/agent/workitems/{itemId}?includeConversation=true", ct);
        Assert.Equal(JsonValueKind.Null, none.GetProperty("conversation").ValueKind);

        Guid older, latest, aiRunNode;
        long latestStarted, latestAi, latestReply;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var events = scope.ServiceProvider.GetRequiredService<IEventLogService>();
            var template = new LoopTemplate { Id = Guid.NewGuid(), Name = $"conv-{Guid.NewGuid():N}" };
            var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
            var coder = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = version.Id, NodeType = NodeType.AI, Label = "Coder", CreatedAt = DateTime.UtcNow };
            db.LoopTemplates.Add(template);
            db.LoopTemplateVersions.Add(version);
            db.LoopNodes.Add(coder);
            LoopRun Run(DateTime startedAt) => new()
            {
                Id = Guid.NewGuid(),
                WorkItemId = itemId,
                LoopTemplateVersionId = version.Id,
                Status = LoopRunStatus.Completed,
                RecoveryPolicy = RecoveryPolicy.AutoResume,
                StartedAt = startedAt,
                CompletedAt = startedAt.AddMinutes(1),
            };
            var now = DateTime.UtcNow;
            var a = Run(now.AddHours(-2));
            var b = Run(now.AddHours(-1));
            b.Status = LoopRunStatus.Running;
            b.CompletedAt = null;
            db.LoopRuns.AddRange(a, b);
            var rnB = new LoopRunNode { Id = Guid.NewGuid(), LoopRunId = b.Id, LoopNodeId = coder.Id, NodeLabel = "Coder", Status = LoopRunNodeStatus.Succeeded };
            db.LoopRunNodes.Add(rnB);
            await db.SaveChangesAsync(ct);
            (older, latest, aiRunNode) = (a.Id, b.Id, rnB.Id);

            db.EventLogs.AddRange(
                new EventLog { LoopRunId = older, EventType = EventType.LoopRunStarted, Data = "older run started", Timestamp = now.AddHours(-2) },
                new EventLog { LoopRunId = older, EventType = EventType.HumanFeedbackReceived, Data = "a reply to the older run", Timestamp = now.AddHours(-2) });
            await db.SaveChangesAsync(ct);
            latestStarted = await events.AppendAsync(latest, EventType.LoopRunStarted, "latest run started");
            db.EventLogs.Add(new EventLog { LoopRunId = older, EventType = EventType.HumanFeedbackReceived, Data = "a late reply to the older run", Timestamp = now });
            await db.SaveChangesAsync(ct);
            latestAi = await events.AppendAsync(latest, EventType.NodeCompleted, "a plan", coder.Id, aiRunNode);
            latestReply = await events.AppendAsync(latest, EventType.HumanFeedbackReceived, "go on");
        }

        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/agent/workitems/{itemId}?includeConversation=true", ct);
        var conversation = detail.GetProperty("conversation");
        Assert.Equal(latest, conversation.GetProperty("runId").GetGuid());
        var messages = conversation.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(new[] { latestStarted, latestAi, latestReply }, messages.Select(m => m.GetProperty("id").GetInt64()));
        Assert.Equal(
            new (string?, string?)[] { ("system", "latest run started"), ("ai", "a plan"), ("human", "go on") },
            messages.Select(m => (m.GetProperty("role").GetString(), m.GetProperty("text").GetString())));
        Assert.All(messages, m => Assert.Equal(latest, m.GetProperty("runId").GetGuid()));
        Assert.Equal("Coder", messages[1].GetProperty("name").GetString());
        Assert.Equal(aiRunNode, messages[1].GetProperty("runNodeId").GetGuid());
        Assert.Equal(JsonValueKind.Null, messages[2].GetProperty("runNodeId").ValueKind);
        Assert.All(messages, m => Assert.True(m.GetProperty("timestamp").TryGetDateTime(out _)));

        var without = await client.GetFromJsonAsync<JsonElement>($"/api/v1/agent/workitems/{itemId}?includeConversation=false", ct);
        Assert.False(without.TryGetProperty("conversation", out _));
    }

    [Fact]
    public async Task GetBacklogSummary_returns_counts_and_blocked_vs_actionable()
    {
        // Own host: it orders and counts every work item on the board.
        await using var ownHost = new ApiFactory();
        var client = await ownHost.CreateAuthenticatedClientAsync();
        var repoId = await SeedRepositoryAsync(ownHost, intake: WorkItemStatus.Backlog);

        await CreateAsync(client, "one", null, repoId);
        await CreateAsync(client, "two", null, repoId);

        var summary = await client.GetFromJsonAsync<JsonElement>("/api/v1/agent/workitems/summary", TestContext.Current.CancellationToken);

        Assert.Equal(2, summary.GetProperty("total").GetInt32());
        Assert.Equal(2, summary.GetProperty("countsByStatus").GetProperty("Backlog").GetInt32());
        Assert.False(summary.TryGetProperty("countsByPriority", out _));
        // No dependencies, so both items are actionable now.
        Assert.Equal(2, summary.GetProperty("actionable").GetInt32());
        Assert.Equal(0, summary.GetProperty("blocked").GetInt32());
    }

    private static async Task<(Guid RunId, string WorkItemId)> SeedRunWithUsageAsync(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = $"cost-{Guid.NewGuid():N}" };
        db.LoopTemplates.Add(template);
        var version = new LoopTemplateVersion
        {
            Id = Guid.NewGuid(),
            LoopTemplateId = template.Id,
            VersionNumber = 1,
            CreatedAt = DateTime.UtcNow,
        };
        db.LoopTemplateVersions.Add(version);
        var node = new LoopNode
        {
            Id = Guid.NewGuid(),
            LoopTemplateVersionId = version.Id,
            NodeType = NodeType.AI,
            Label = "ai",
            CreatedAt = DateTime.UtcNow,
        };
        db.LoopNodes.Add(node);
        var workItemId = Guid.NewGuid().ToString();
        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = workItemId,
            LoopTemplateVersionId = version.Id,
            Status = LoopRunStatus.Running,
            RecoveryPolicy = RecoveryPolicy.AutoResume,
            StartedAt = DateTime.UtcNow,
        };
        db.LoopRuns.Add(run);
        db.LoopRunNodes.Add(new LoopRunNode
        {
            Id = Guid.NewGuid(),
            LoopRunId = run.Id,
            LoopNodeId = node.Id,
            Status = LoopRunNodeStatus.Succeeded,
            InputTokens = 30,
            OutputTokens = 70,
            CostUsd = 0.25m,
        });
        db.LoopRunNodes.Add(new LoopRunNode
        {
            Id = Guid.NewGuid(),
            LoopRunId = run.Id,
            LoopNodeId = node.Id,
            Status = LoopRunNodeStatus.Succeeded,
            InputTokens = 70,
            OutputTokens = 130,
            CostUsd = 0.75m,
        });
        await db.SaveChangesAsync();
        return (run.Id, workItemId);
    }

    private async Task PutVariableAsync(HttpClient client, Guid runId, string name, string value)
    {
        var put = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/agent/variables/{name}")
        {
            Content = JsonContent.Create(new { value }),
        };
        put.ActAsRun(factory.Services, runId);
        (await client.SendAsync(put)).EnsureSuccessStatusCode();
    }

    private static async Task<Guid> SeedChatSessionAsync(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var session = new ChatSession
        {
            Id = Guid.NewGuid(),
            UserId = "loop-editor-tester",
            AiAgentId = Guid.NewGuid(),
            ProviderType = "claude-code",
            ToolAllowlistCsv = "ild",
            ScratchPath = "/tmp/ild-test-chat-session",
            CreatedAt = DateTime.UtcNow,
        };
        db.ChatSessions.Add(session);
        await db.SaveChangesAsync();
        return session.Id;
    }

    private static async Task<Guid> SeedRunAsync(ApiFactory factory)
    {
        // A run works on an item that exists: a run whose item cannot be read asks before it creates.
        var ownItem = await SeedOwnItemAsync(factory);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "vars-template" };
        db.LoopTemplates.Add(template);
        var version = new LoopTemplateVersion
        {
            Id = Guid.NewGuid(),
            LoopTemplateId = template.Id,
            VersionNumber = 1,
            CreatedAt = DateTime.UtcNow,
        };
        db.LoopTemplateVersions.Add(version);
        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = ownItem,
            LoopTemplateVersionId = version.Id,
            Status = LoopRunStatus.Running,
            RecoveryPolicy = RecoveryPolicy.AutoResume,
            StartedAt = DateTime.UtcNow,
        };
        db.LoopRuns.Add(run);
        await db.SaveChangesAsync();
        return run.Id;
    }

    private async Task<string> CreateAsync(
        HttpClient client, string title, Guid? runId, Guid repositoryId, string? branchNameOverride = null, IServiceProvider? services = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/agent/workitems")
        {
            Content = JsonContent.Create(new { title, description = "", repositoryId = repositoryId.ToString(), branchNameOverride })
        };
        if (runId.HasValue)
            req.ActAsRun(services ?? factory.Services, runId.Value);
        var resp = await client.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetString()
            ?? throw new InvalidOperationException("Created work item response did not include an id.");
    }

    [Fact]
    public async Task ListRepositories_never_exposes_the_repository_custom_env_to_agents()
    {
        // The custom .env holds repo secrets. It is injected into preview processes
        // as environment variables, never returned to a coding agent — so the agent
        // API must not surface it (not even a "hasPreviewEnv" hint) or leak its value.
        var client = await factory.CreateAuthenticatedClientAsync();

        const string secret = "API_TOKEN=super-secret-value";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var provider = new RemoteProvider
            {
                Id = Guid.NewGuid(),
                Name = "p",
                Type = "forgejo",
                Url = "https://example.invalid",
                CreatedAt = DateTime.UtcNow,
            };
            db.RemoteProviders.Add(provider);
            db.Repositories.Add(new Repository
            {
                Id = Guid.NewGuid(),
                Name = "secret-repo",
                CloneUrl = "https://example.invalid/repo.git",
                RemoteProviderId = provider.Id,
                PreviewEnv = secret,
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var resp = await client.GetAsync("/api/v1/agent/repositories", TestContext.Current.CancellationToken);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain("super-secret-value", body);
        Assert.DoesNotContain("previewEnv", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hasPreviewEnv", body, StringComparison.OrdinalIgnoreCase);
        // The row is still returned, just without the secret field.
        var repos = JsonDocument.Parse(body).RootElement;
        Assert.Contains(repos.EnumerateArray(), r => r.GetProperty("name").GetString() == "secret-repo");
    }

    private static async Task<string> SeedOwnItemAsync(ApiFactory factory)
    {
        var repositoryId = await SeedRepositoryAsync(factory, WorkItemStatus.Backlog);
        var resp = await (await factory.CreateAuthenticatedClientAsync()).PostAsJsonAsync("/api/v1/workitems",
            new { title = "the run's own item", description = "", repositoryId = repositoryId.ToString() });
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private static async Task<Guid> SeedRepositoryAsync(ApiFactory factory, WorkItemStatus intake)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var provider = new RemoteProvider
        {
            Id = Guid.NewGuid(),
            Name = "test-provider",
            Type = "forgejo",
            Url = "https://example.invalid",
            CreatedAt = DateTime.UtcNow,
        };
        db.RemoteProviders.Add(provider);
        var repo = new Repository
        {
            Id = Guid.NewGuid(),
            Name = "repo",
            CloneUrl = "https://example.invalid/repo.git",
            RemoteProviderId = provider.Id,
            DefaultIntakeStatus = intake,
            CreatedAt = DateTime.UtcNow,
        };
        db.Repositories.Add(repo);
        await db.SaveChangesAsync();
        return repo.Id;
    }
}
