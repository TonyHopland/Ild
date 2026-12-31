using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Data.Entities;
using ILD.WorkItemServer.Domain;
using Moq;

namespace ILD.Tests.Integration;

/// <summary>An item runs on the loop and the AI agent it names, on whichever ILD has them (ADR-0058).</summary>
// A host per test: a rename, the fill and a scheduler pass act on every item of the board.
public sealed class WorkItemLoopByNameApiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string? Text(JsonElement item, string property) => item.GetProperty(property).GetString();

    private static async Task AssertOkAsync(HttpResponseMessage response)
        => Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));

    [Fact]
    public async Task The_scheduler_leaves_what_this_ILD_cannot_run_in_ready_with_the_reason()
    {
        await using var host = await new SharedBoardHost().StartAsync();
        var ai = Guid.NewGuid();
        await host.AddAsync(
            new AiProvider { Id = ai, Name = "second", Type = "claude-code", CreatedAt = DateTime.UtcNow },
            new AiAgent { Id = Guid.NewGuid(), AiProviderId = ai, Name = "Twin", CreatedAt = DateTime.UtcNow },
            new AiAgent { Id = Guid.NewGuid(), AiProviderId = ai, Name = "twin ", CreatedAt = DateTime.UtcNow },
            new LoopTemplate { Id = Guid.NewGuid(), Name = "Old", IsArchived = true });
        Task<string> Item(string title, string? loop = "Build", string[]? tags = null, string? agent = null)
            => host.WrittenElsewhereAsync(title, host.SharedId, SharedBoardHost.OwnersAddress, loopName: loop, tags: tags,
                agentId: agent is null ? null : Guid.NewGuid(), agentName: agent);
        var startable = await Item("startable", loop: " build", agent: "reviewer");
        var blocked = new Dictionary<string, (string?, string?)>
        {
            // The tag names a loop here, but not the one the item was queued with.
            [await Item("missing", loop: "Release", tags: ["Docs"])] = ("missingLoop", "Release"),
            [await Item("archived", loop: "Old")] = ("missingLoop", "Old"),
            [await Item("none", loop: null, tags: ["Docs"])] = ("noLoopSet", null),
            [await Item("several", loop: null, tags: ["Docs", "Build"])] = ("severalLoopsMatch", null),
            [await Item("agent", agent: "Nobody")] = ("missingAgent", "Nobody"),
            [await Item("twins", agent: "Twin")] = ("severalAgentsMatch", "Twin"),
        };

        var pass = await host.SchedulerPassAsync();

        Assert.Equal(startable, Assert.Single(pass.Claimed).Id);
        Assert.Empty(pass.EscalatedToHumanFeedback);
        foreach (var (id, block) in blocked)
        {
            var read = await host.GetAsync(id);
            Assert.Equal((block, "Ready"), (SharedBoardHost.Block(read), Text(read, "status")));
            Assert.Equal(HttpStatusCode.Conflict, (await host.StartItemAsync(id)).StatusCode);
        }
        Assert.Equal(host.ReviewerId, (await host.GetAsync(startable)).GetProperty("aiProviderOverrideId").GetGuid());
        var counts = await SharedBoardHost.ReadAsync(await host.Human.GetAsync("/api/v1/workitems/counts?tags=Docs", Ct));
        Assert.Equal((3, 3), (counts.GetProperty("Ready").GetInt32(), counts.GetProperty("cannotStart").GetInt32()));
    }

    [Fact]
    public async Task Queueing_keeps_the_loop_an_item_names_and_otherwise_stores_the_one_its_tags_name()
    {
        await using var host = await new SharedBoardHost().StartAsync();
        Task<string> Item(string? loop, params string[] tags)
            => host.WrittenElsewhereAsync("item", host.SharedId, SharedBoardHost.OwnersAddress, WorkItemStatus.Backlog, loop, tags);
        var named = await Item("Release", "Docs");
        var tagged = await Item(null, "docs", "urgent");
        var several = await Item(null, "Docs", "Build");

        foreach (var id in new[] { named, tagged, several })
            await AssertOkAsync(await host.MoveAsync(id, "WorkQueue"));

        Assert.Equal("Release", Text(await host.GetAsync(named), "loopName"));
        Assert.Equal("Docs", Text(await host.GetAsync(tagged), "loopName"));
        var unclear = await host.GetAsync(several);
        // An item queued before names were stored gets one as soon as a person saves its tags, changed or not.
        var legacy = await host.WrittenElsewhereAsync("legacy", host.SharedId, SharedBoardHost.OwnersAddress, WorkItemStatus.Ready, null, ["Docs"]);
        await AssertOkAsync(await host.PutAsync(legacy, new { tags = new[] { "Docs" } }));
        Assert.Equal("Docs", Text(await host.GetAsync(legacy), "loopName"));
        Assert.Equal((null, ("severalLoopsMatch", null)), (Text(unclear, "loopName"), SharedBoardHost.Block(unclear)));
    }

    [Fact]
    public async Task An_edit_changes_only_what_it_sends_and_a_label_does_not_change_the_loop()
    {
        await using var host = await new SharedBoardHost().StartAsync();
        var item = await host.WrittenElsewhereAsync("theirs", host.SharedId, SharedBoardHost.OwnersAddress, WorkItemStatus.Backlog,
            "Release", ["Release"], agentId: Guid.NewGuid(), agentName: "Nobody");

        await AssertOkAsync(await host.PutAsync(item, new { tags = new[] { "Release", "urgent" } }));

        var labelled = await host.GetAsync(item);
        Assert.Equal(("theirs", "Release", "Nobody", SharedBoardHost.OwnersAddress),
            (Text(labelled, "title"), Text(labelled, "loopName"), Text(labelled, "agentName"), Text(labelled, "repositoryAddress")));

        await AssertOkAsync(await host.PutAsync(item, new { aiProviderOverride = "OverrideDefault" }));

        var moded = await host.GetAsync(item);
        Assert.True(moded.GetProperty("agentIsMissing").GetBoolean());
        Assert.Equal(("OverrideDefault", "Nobody"), (Text(moded, "aiProviderOverride"), Text(moded, "agentName")));

        await AssertOkAsync(await host.PutAsync(item, new { }));

        Assert.Equal(moded.GetRawText(), (await host.GetAsync(item)).GetRawText());

        await AssertOkAsync(await host.PutAsync(item, new { tags = new[] { "Docs" }, aiProviderOverrideId = host.ReviewerId, repositoryId = host.SharedId }));

        var changed = await host.GetAsync(item);
        Assert.Equal(("Docs", "Reviewer", "example.com/other/unrelated", "OverrideDefault"),
            (Text(changed, "loopName"), Text(changed, "agentName"), Text(changed, "repositoryAddress"), Text(changed, "aiProviderOverride")));

        await AssertOkAsync(await host.PutAsync(item, new { tags = Array.Empty<string>(), aiProviderOverrideId = "" }));

        var cleared = await host.GetAsync(item);
        Assert.Equal((null, null, "theirs"), (Text(cleared, "loopName"), Text(cleared, "agentName"), Text(cleared, "title")));
        Assert.False(cleared.GetProperty("agentIsMissing").GetBoolean());
    }

    [Fact]
    public async Task A_renamed_loop_or_agent_keeps_its_unfinished_items()
    {
        await using var host = await new SharedBoardHost().StartAsync();
        Task<string> Item(WorkItemStatus status) => host.WrittenElsewhereAsync("item", host.SharedId, SharedBoardHost.OwnersAddress, status,
            agentId: host.ReviewerId, agentName: "Reviewer");
        var waiting = await Item(WorkItemStatus.Ready);
        var finished = await Item(WorkItemStatus.Done);
        var loops = await SharedBoardHost.ReadAsync(await host.Human.GetAsync("/api/v1/looptemplates", Ct));
        var build = loops.EnumerateArray().Single(l => Text(l, "name") == "Build").GetProperty("id").GetGuid();

        await AssertOkAsync(await host.Human.PutAsJsonAsync($"/api/v1/looptemplates/{build}", new
        {
            name = "Ship", description = "", recoveryPolicy = "AutoResume",
            nodes = new object[]
            {
                new { id = "s", type = "Start", label = "Start", config = new { } },
                new { id = "c", type = "Cleanup", label = "Cleanup", config = new { } },
            },
            edges = new object[] { new { id = "e", sourceNodeId = "s", targetNodeId = "c", edgeType = "OnSuccess" } },
        }, Ct));
        await AssertOkAsync(await host.Human.PutAsJsonAsync($"/api/v1/aiagents/{host.ReviewerId}", new { name = "Critic" }, Ct));

        var kept = await host.GetAsync(waiting);
        Assert.Equal(("Ship", "Critic", null), (Text(kept, "loopName"), Text(kept, "agentName"), SharedBoardHost.Block(kept).Kind));
        Assert.Equal("Build", Text(await host.GetAsync(finished), "loopName"));
    }

    private static async Task<int> ConfirmRepositoryAsync(SharedBoardHost host, string item)
    {
        var answer = await host.Human.PostAsJsonAsync($"/api/v1/workitems/{item}/repository-question", new { repositoryId = host.OwnersId }, Ct);
        await AssertOkAsync(answer);
        return (await SharedBoardHost.ReadAsync(answer)).GetProperty("written").GetInt32();
    }

    [Fact]
    public async Task Confirming_the_repository_names_the_one_loop_and_agent_of_items_from_before_names()
    {
        await using var host = await new SharedBoardHost().StartAsync();
        Task<string> Item(string title, WorkItemStatus status, string? loop, Guid? agent, params string[] tags)
            => host.WrittenElsewhereAsync(title, host.OwnersId, address: null, status, loop, tags, agent);
        var legacy = await Item("legacy", WorkItemStatus.Ready, null, host.ReviewerId, "build");
        var named = await Item("named", WorkItemStatus.Ready, "Docs", null, "Build");
        var running = await Item("running", WorkItemStatus.Running, null, host.ReviewerId, "Docs");
        var unclear = await Item("unclear", WorkItemStatus.WorkQueue, null, null, "Build", "Docs");
        var resting = await Item("not queued", WorkItemStatus.Backlog, null, null, "Build");
        // The run in progress goes on with the agent it was started with.
        Assert.Equal(host.ReviewerId, (await host.GetAsync(running)).GetProperty("aiProviderOverrideId").GetGuid());

        Assert.Equal(5, await ConfirmRepositoryAsync(host, legacy));

        async Task<(string?, string?)> NamesAsync(string id)
        {
            var item = await host.GetAsync(id);
            return (Text(item, "loopName"), Text(item, "agentName"));
        }

        Assert.Equal(("Build", "Reviewer"), await NamesAsync(legacy));
        Assert.Equal(("Docs", null), await NamesAsync(named));
        Assert.Equal(("Docs", "Reviewer"), await NamesAsync(running));
        Assert.Equal((null, null), await NamesAsync(resting));
        Assert.Equal("severalLoopsMatch", SharedBoardHost.Block(await host.GetAsync(unclear)).Kind);
    }

    [Fact]
    public async Task Changing_only_the_mode_of_an_item_from_before_names_keeps_its_agent_until_its_repository_is_confirmed()
    {
        await using var host = await new SharedBoardHost().StartAsync();
        var id = await host.WrittenElsewhereAsync("legacy", host.OwnersId, address: null, WorkItemStatus.Backlog, agentId: host.ReviewerId);

        await AssertOkAsync(await host.PutAsync(id, new { aiProviderOverride = "OverrideDefault" }));

        var changed = await host.GetAsync(id);
        Assert.Equal(("OverrideDefault", null, true),
            (Text(changed, "aiProviderOverride"), Text(changed, "agentName"), changed.GetProperty("agentIsMissing").GetBoolean()));
        await ConfirmRepositoryAsync(host, id);
        Assert.Equal("Reviewer", Text(await host.GetAsync(id), "agentName"));
    }

    [Fact]
    public async Task An_empty_tag_is_dropped_on_save_and_an_item_that_has_one_still_works()
    {
        await using var host = await new SharedBoardHost().StartAsync();
        static string?[] Tags(JsonElement item) => item.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ToArray();

        var created = await host.Human.PostAsJsonAsync("/api/v1/workitems",
            new { title = "item", description = "", repositoryId = host.OwnersId, tags = new[] { null, " ", "Docs" } }, Ct);

        await AssertOkAsync(created);
        var id = Text(await SharedBoardHost.ReadAsync(created), "id")!;
        Assert.Equal(["Docs"], Tags(await host.GetAsync(id)));

        await host.StoreTagsAsync(id, """[null,"Docs"]""");

        foreach (var list in new[] { "/api/v1/workitems", "/api/v1/workitems?tags=Docs" })
        {
            var listed = await host.Human.GetAsync(list, Ct);
            await AssertOkAsync(listed);
            Assert.Equal(["Docs"], Tags(Assert.Single((await SharedBoardHost.ReadAsync(listed)).EnumerateArray())));
        }
        await AssertOkAsync(await host.PutAsync(id, new { title = "renamed" }));
        await AssertOkAsync(await host.Human.DeleteAsync($"/api/v1/workitems/{id}", Ct));
    }

    [Fact]
    public async Task An_agent_nobody_can_tell_from_another_cannot_be_chosen()
    {
        await using var host = await new SharedBoardHost().StartAsync();
        var ai = Guid.NewGuid();
        await host.AddAsync(
            new AiProvider { Id = ai, Name = "second", Type = "claude-code", CreatedAt = DateTime.UtcNow },
            new AiAgent { Id = Guid.NewGuid(), AiProviderId = ai, Name = "reviewer", CreatedAt = DateTime.UtcNow });

        var refused = await host.Human.PostAsJsonAsync("/api/v1/workitems", new
        {
            title = "item", description = "", repositoryId = host.OwnersId, aiProviderOverride = "OverrideAll", aiProviderOverrideId = host.ReviewerId,
        }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Several AI agents are named", Text(await SharedBoardHost.ReadAsync(refused), "error"));
        Assert.Empty((await SharedBoardHost.ReadAsync(await host.Human.GetAsync("/api/v1/workitems/page?status=Backlog", Ct))).GetProperty("items").EnumerateArray());
    }
}
