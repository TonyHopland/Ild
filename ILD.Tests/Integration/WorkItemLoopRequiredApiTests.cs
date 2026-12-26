using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Security;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace ILD.Tests.Integration;

/// <summary>
/// A work item needs a loop only to be queued or started: a tag that names no
/// loop keeps it out of WorkQueue and Ready, whichever way it is moved there.
/// </summary>
public class WorkItemLoopRequiredApiTests(WorkItemLoopRequiredApiTests.Host host) : IClassFixture<WorkItemLoopRequiredApiTests.Host>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed class Host : IAsyncLifetime
    {
        public Mock<ILoopEngine> Engine { get; } = new();
        public ApiFactory Factory { get; }
        public HttpClient Human { get; private set; } = null!;
        public Guid RepositoryId { get; } = Guid.NewGuid();
        public Guid QueueingRepositoryId { get; } = Guid.NewGuid();

        public Host() : this(resolver: null)
        {
        }

        internal Host(ILoopTemplateResolver? resolver)
        {
            Factory = new ApiFactory(configureServices: services =>
            {
                services.ReplaceSingleton(new Mock<IWorkItemNotifier>().Object);
                services.ReplaceSingleton(Engine.Object);
                if (resolver is not null) services.ReplaceSingleton(resolver);
            });
        }

        public async ValueTask InitializeAsync()
        {
            Human = await Factory.CreateAuthenticatedClientAsync();
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var provider = new RemoteProvider
            {
                Id = Guid.NewGuid(), Name = "test-provider", Type = "forgejo", Url = "https://example.com", CreatedAt = DateTime.UtcNow,
            };
            db.RemoteProviders.Add(provider);
            foreach (var (id, name, intake) in new[]
                     {
                         (RepositoryId, "repo", WorkItemStatus.Backlog),
                         (QueueingRepositoryId, "queueing", WorkItemStatus.WorkQueue),
                     })
                db.Repositories.Add(new Repository
                {
                    Id = id, Name = name, CloneUrl = $"https://example.com/{name}.git", RemoteProviderId = provider.Id,
                    DefaultIntakeStatus = intake, CreatedAt = DateTime.UtcNow,
                });
            db.LoopTemplates.Add(new LoopTemplate { Id = Guid.NewGuid(), Name = "Build" });
            db.LoopTemplates.Add(new LoopTemplate { Id = Guid.NewGuid(), Name = "Docs" });
            db.LoopTemplates.Add(new LoopTemplate { Id = Guid.NewGuid(), Name = "Old", IsArchived = true });
            await db.SaveChangesAsync(Ct);
        }

        public Task<string> CreateAsync(params string[] tags) => CreateInAsync(RepositoryId, startInBacklog: null, tags);

        public async Task<string> CreateInAsync(Guid repositoryId, bool? startInBacklog, params string[] tags)
        {
            var created = await Human.PostAsJsonAsync("/api/v1/workitems",
                new { title = "item", description = "", repositoryId = repositoryId.ToString(), tags, startInBacklog }, Ct);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            return (await ReadJsonAsync(created)).GetProperty("id").GetString()!;
        }

        public Task<HttpResponseMessage> MoveAsync(string id, string targetStatus)
            => Human.PostAsJsonAsync($"/api/v1/workitems/{id}/transition", new { targetStatus }, Ct);

        public async Task<string> StatusOfAsync(string id)
            => (await ReadJsonAsync(await Human.GetAsync($"/api/v1/workitems/{id}", Ct))).GetProperty("status").GetString()!;

        public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage resp)
        => JsonDocument.Parse(await resp.Content.ReadAsStringAsync(Ct)).RootElement;

    private static async Task AssertNeedsLoopAsync(HttpResponseMessage resp, HttpStatusCode status = HttpStatusCode.BadRequest)
    {
        Assert.Equal(status, resp.StatusCode);
        Assert.Equal(LoopRequiredException.Text, (await ReadJsonAsync(resp)).GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("WorkQueue")]
    [InlineData("Ready")]
    public async Task An_item_no_tag_of_which_names_a_live_loop_is_not_moved(string target)
    {
        var id = await host.CreateAsync("frontend", "Old");

        await AssertNeedsLoopAsync(await host.MoveAsync(id, target));
        await AssertNeedsLoopAsync(await host.Human.PostAsJsonAsync($"/api/v1/workitems/{id}/reorder",
            new { belowId = await host.CreateAsync(), targetStatus = target }, Ct));

        Assert.Equal("Backlog", await host.StatusOfAsync(id));
    }

    [Fact]
    public async Task A_parked_item_without_a_loop_is_not_queued_and_stays_parked()
    {
        var id = await host.CreateAsync();
        Assert.Equal(HttpStatusCode.OK, (await host.MoveAsync(id, "HumanFeedback")).StatusCode);

        await AssertNeedsLoopAsync(await host.MoveAsync(id, "WorkQueue"));

        Assert.Equal("HumanFeedback", await host.StatusOfAsync(id));
    }

    [Fact]
    public async Task A_loop_lost_after_the_item_was_queued_does_not_refuse_the_move()
    {
        var resolver = new Mock<ILoopTemplateResolver>();
        resolver.SetupSequence(r => r.Resolve(It.IsAny<IReadOnlyList<string>>()))
            .Returns(new LoopTemplateResolution(LoopTemplateResolutionKind.Single, Guid.NewGuid(), Array.Empty<string>()))
            .Returns(new LoopTemplateResolution(LoopTemplateResolutionKind.None, null, Array.Empty<string>()));
        await using var own = new Host(resolver.Object);
        await own.InitializeAsync();
        var id = await own.CreateAsync("Build");

        Assert.Equal(HttpStatusCode.OK, (await own.MoveAsync(id, "WorkQueue")).StatusCode);

        Assert.Equal("Ready", await own.StatusOfAsync(id));
    }

    [Fact]
    public async Task An_agent_queueing_an_item_without_a_loop_is_told_to_pick_one()
    {
        var id = await host.CreateAsync();
        var grant = await ReadJsonAsync(await host.Human.PostAsJsonAsync("/api/v1/external-grants",
            new { name = "driver", lifetimeMinutes = 60, permissions = GrantPresets.Of("Control") }, Ct));
        var agent = host.Factory.CreateClient();
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", grant.GetProperty("token").GetString());

        await AssertNeedsLoopAsync(await agent.PostAsJsonAsync($"/api/v1/agent/workitems/{id}/queue", new { }, Ct));

        Assert.Equal("Backlog", await host.StatusOfAsync(id));
    }

    [Theory]
    [InlineData("build")]
    [InlineData("Build", "Docs")]
    public async Task An_item_naming_a_loop_is_queued_as_before(params string[] tags)
    {
        var id = await host.CreateAsync(tags);

        Assert.Equal(HttpStatusCode.OK, (await host.MoveAsync(id, "WorkQueue")).StatusCode);
    }

    [Fact]
    public async Task A_create_that_asks_for_the_backlog_stays_there_in_a_queueing_repository_and_can_then_be_queued()
    {
        var id = await host.CreateInAsync(host.QueueingRepositoryId, startInBacklog: true, "Build");

        Assert.Equal("Backlog", await host.StatusOfAsync(id));
        Assert.Equal(HttpStatusCode.OK, (await host.MoveAsync(id, "WorkQueue")).StatusCode);
        Assert.NotEqual("Backlog", await host.StatusOfAsync(id));
    }

    [Theory]
    [InlineData("WorkQueue", "Build")]
    [InlineData("Backlog", "frontend")]
    [InlineData("Backlog", "Old")]
    public async Task A_queueing_repository_queues_a_new_item_only_when_a_tag_names_a_loop(string status, string tag)
    {
        var id = await host.CreateInAsync(host.QueueingRepositoryId, startInBacklog: null, tag);

        Assert.Equal(status, await host.StatusOfAsync(id));
    }

    [Fact]
    public async Task A_ready_item_that_lost_its_loop_can_be_edited_but_not_started()
    {
        host.Engine.Invocations.Clear();
        var id = await host.CreateAsync("Build");
        Assert.Equal(HttpStatusCode.OK, (await host.MoveAsync(id, "Ready")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await host.Human.PutAsJsonAsync($"/api/v1/workitems/{id}", new { title = "item", tags = Array.Empty<string>() }, Ct)).StatusCode);

        await AssertNeedsLoopAsync(await host.Human.PostAsJsonAsync($"/api/v1/workitems/{id}/start", new { }, Ct), HttpStatusCode.Conflict);

        Assert.Equal("Ready", await host.StatusOfAsync(id));
        host.Engine.Verify(e => e.StartRunAsync(It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
