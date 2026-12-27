using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Tests.WorkItemServer;
using ILD.WorkItemServer.Domain;
using ILD.WorkItemServer.Dtos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace ILD.Tests.Integration;

/// <summary>
/// Two ILDs on one board (ADR-0057) have a repository with the id <see cref="SharedBoardHost.SharedId"/>, but not the same one:
/// only an item's address may say which repository it is about.
/// </summary>
// A host per test: confirming a repository and a scheduler pass act on every item of the board.
public sealed class WorkItemRepositoryByAddressApiTests
{
    private const string OwnersAddress = SharedBoardHost.OwnersAddress;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<JsonElement> ReadAsync(HttpResponseMessage response) => SharedBoardHost.ReadAsync(response);

    private static string? BlockKind(JsonElement item) => SharedBoardHost.Block(item).Kind;

    [Fact]
    public async Task An_item_belongs_to_the_repository_with_its_address_and_never_to_the_one_with_its_id()
    {
        await using var host = await new SharedBoardHost().StartAsync();
        var item = await host.WrittenElsewhereAsync("theirs", host.SharedId, OwnersAddress);

        var read = await host.GetAsync(item);
        Assert.Equal((host.OwnersId, OwnersAddress), (read.GetProperty("repositoryId").GetGuid(), read.GetProperty("repositoryAddress").GetString()));
        Assert.Equal(JsonValueKind.Null, read.GetProperty("startBlock").ValueKind);
        Assert.Equal(host.OwnersId, Assert.Single((await host.SchedulerPassAsync()).Claimed).RepositoryId);
    }

    [Fact]
    public async Task An_item_whose_address_is_not_here_stays_ready_untouched_and_holds_nothing_back()
    {
        await using var host = await new SharedBoardHost().StartAsync();
        var startable = await host.WrittenElsewhereAsync("startable", host.SharedId, OwnersAddress);
        var missing = await host.WrittenElsewhereAsync("missing", host.SharedId, "example.com/not/here");
        var aboutNone = await host.WrittenElsewhereAsync("about no repository", repositoryId: null, address: null);
        Assert.Equal("noRepositorySet", BlockKind(await host.GetAsync(aboutNone)));
        var before = await host.GetAsync(missing);

        Assert.Equal([startable], (await host.SchedulerPassAsync()).Claimed.Select(w => w.Id));
        var refused = await host.StartItemAsync(missing);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("no repository with the address", (await ReadAsync(refused)).GetProperty("error").GetString());
        var after = await host.GetAsync(missing);
        Assert.Equal(before.GetRawText(), after.GetRawText());
        Assert.Equal(("Ready", "missingRepository"), (after.GetProperty("status").GetString(), BlockKind(after)));
        Assert.Equal(JsonValueKind.Null, after.GetProperty("repositoryId").ValueKind);
        var page = await ReadAsync(await host.Human.GetAsync("/api/v1/workitems/page?status=Ready", Ct));
        var card = Assert.Single(page.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetString() == missing);
        Assert.Equal(("missingRepository", "example.com/not/here"), SharedBoardHost.Block(card));
        Assert.Equal(JsonValueKind.Null, card.GetProperty("repositoryId").ValueKind);
        host.Engine.Verify(e => e.StartRunAsync(missing, It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static string QuestionOf(string item) => $"/api/v1/workitems/{item}/repository-question";

    private static Task<HttpResponseMessage> ConfirmAsync(HttpClient client, string item, Guid repository, string? replaced = null)
        => client.PostAsJsonAsync(QuestionOf(item), new { repositoryId = repository, replacedAddress = replaced }, Ct);

    private static async Task<string?> AddressAsync(SharedBoardHost host, string item)
        => (await host.GetAsync(item)).GetProperty("repositoryAddress").GetString();

    [Fact]
    public async Task Confirming_the_repository_of_one_item_answers_for_every_item_with_its_id_and_no_other()
    {
        await using var host = await new SharedBoardHost().StartAsync();
        var legacy = await host.WrittenElsewhereAsync("legacy", host.OwnersId, address: null);
        var finished = await host.WrittenElsewhereAsync("finished", host.OwnersId, address: null, status: WorkItemStatus.Done);
        var waiting = await host.WrittenElsewhereAsync("not queued", host.OwnersId, address: null, status: WorkItemStatus.Backlog);
        var addressed = await host.WrittenElsewhereAsync("addressed", host.OwnersId, "example.com/not/here");
        var another = await host.WrittenElsewhereAsync("another repository's", host.SharedId, address: null);

        Assert.Empty((await host.SchedulerPassAsync()).Claimed);
        Assert.Equal(HttpStatusCode.Conflict, (await host.StartItemAsync(legacy)).StatusCode);
        Assert.Equal("noRepositoryAddress", BlockKind(await host.GetAsync(legacy)));

        var question = await ReadAsync(await host.Human.GetAsync(QuestionOf(legacy), Ct));
        Assert.Equal((host.OwnersId, 2), (question.GetProperty("suggestedRepositoryId").GetGuid(), question.GetProperty("otherItems").GetInt32()));
        Assert.Equal([("owners", OwnersAddress), ("unrelated", "example.com/other/unrelated")],
            question.GetProperty("repositories").EnumerateArray().Select(r => (r.GetProperty("name").GetString(), r.GetProperty("address").GetString())));

        Assert.Equal(host.OwnersId, (await host.GetAsync(legacy)).GetProperty("unconfirmedRepositoryId").GetGuid());
        var listed = await ReadAsync(await host.Human.GetAsync($"/api/v1/workitems/page?repositoryId={host.OwnersId}", Ct));
        Assert.Contains(legacy, listed.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()));

        using (var scope = host.Ild.Services.CreateScope())
            Assert.Equal(3, (await scope.ServiceProvider.GetRequiredService<IWorkItemManager>().GetBacklogSummaryAsync(host.OwnersId)).Total);

        var written = await ReadAsync(await ConfirmAsync(host.Human, legacy, host.OwnersId));

        Assert.Equal(3, written.GetProperty("written").GetInt32());
        foreach (var item in new[] { legacy, finished, waiting })
            Assert.Equal(OwnersAddress, await AddressAsync(host, item));
        Assert.Equal(("example.com/not/here", null), (await AddressAsync(host, addressed), await AddressAsync(host, another)));
        host.Notifier.Verify(n => n.WorkItemBoardReorderedAsync(null), Times.Once);
        host.Scheduler.Verify(s => s.Pulse(), Times.AtLeastOnce);
        Assert.Equal([legacy], (await host.SchedulerPassAsync()).Claimed.Select(w => w.Id));
        Assert.Equal(HttpStatusCode.Conflict, (await host.Human.GetAsync(QuestionOf(legacy), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await ConfirmAsync(host.Human, legacy, host.SharedId)).StatusCode);
        Assert.Equal(OwnersAddress, await AddressAsync(host, legacy));
    }

    [Fact]
    public async Task An_item_whose_id_is_not_here_suggests_nothing_and_can_be_given_a_repository_that_has_an_address()
    {
        await using var host = await new SharedBoardHost().StartAsync();
        var local = Guid.NewGuid();
        using (var scope = host.Ild.Services.CreateScope())
        {
            var provider = scope.ServiceProvider.GetRequiredService<AppDbContext>().Repositories.Select(r => r.RemoteProviderId).First();
            await host.AddAsync(new Repository { Id = local, Name = "local", CloneUrl = "/srv/git/local", RemoteProviderId = provider });
        }
        var lost = await host.WrittenElsewhereAsync("lost", Guid.NewGuid(), address: null, status: WorkItemStatus.Backlog);

        var question = await ReadAsync(await host.Human.GetAsync(QuestionOf(lost), Ct));
        Assert.Equal((JsonValueKind.Null, 0), (question.GetProperty("suggestedRepositoryId").ValueKind, question.GetProperty("otherItems").GetInt32()));
        Assert.Equal(JsonValueKind.Null, question.GetProperty("repositories").EnumerateArray().First().GetProperty("address").ValueKind);

        foreach (var refused in new[] { local, Guid.NewGuid() })
            Assert.Equal(HttpStatusCode.BadRequest, (await ConfirmAsync(host.Human, lost, refused)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ConfirmAsync(host.Human, "no-such-item", host.OwnersId)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(host.Human, lost, host.OwnersId)).StatusCode);
        Assert.Equal(OwnersAddress, await AddressAsync(host, lost));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Of_two_entries_with_one_address_the_one_confirmed_is_the_items(bool storesTheOtherEntry)
    {
        await using var host = await new SharedBoardHost().StartAsync();
        var second = Guid.NewGuid();
        using (var scope = host.Ild.Services.CreateScope())
        {
            var provider = scope.ServiceProvider.GetRequiredService<AppDbContext>().Repositories.Select(r => r.RemoteProviderId).First();
            await host.AddAsync(new Repository { Id = second, Name = "owners again", CloneUrl = "https://example.com/owner/repo.git", RemoteProviderId = provider });
        }
        var lost = await host.WrittenElsewhereAsync("lost", storesTheOtherEntry ? host.OwnersId : Guid.NewGuid(), address: null);

        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(host.Human, lost, second)).StatusCode);

        var item = await host.GetAsync(lost);
        Assert.Equal((second, OwnersAddress), (item.GetProperty("repositoryId").GetGuid(), item.GetProperty("repositoryAddress").GetString()));
    }

    [Fact]
    public async Task Choosing_a_repository_for_an_address_not_here_gives_it_to_every_item_that_names_it()
    {
        await using var host = await new SharedBoardHost().StartAsync();
        var first = await host.WrittenElsewhereAsync("first", host.OwnersId, "example.com/owner/old");
        var second = await host.WrittenElsewhereAsync("second", Guid.NewGuid(), "example.com/owner/old", status: WorkItemStatus.Done);
        var another = await host.WrittenElsewhereAsync("another", host.OwnersId, "example.com/not/here");

        var question = await ReadAsync(await host.Human.GetAsync(QuestionOf(first), Ct));
        Assert.Equal(("example.com/owner/old", JsonValueKind.Null, 1),
            (question.GetProperty("address").GetString(), question.GetProperty("suggestedRepositoryId").ValueKind, question.GetProperty("otherItems").GetInt32()));

        foreach (var stale in new[] { null, "example.com/owner/older" })
            Assert.Equal(HttpStatusCode.Conflict, (await ConfirmAsync(host.Human, first, host.OwnersId, stale)).StatusCode);
        var written = await ReadAsync(await ConfirmAsync(host.Human, first, host.OwnersId, "example.com/owner/old"));

        Assert.Equal(2, written.GetProperty("written").GetInt32());
        Assert.Equal((OwnersAddress, OwnersAddress, "example.com/not/here"),
            (await AddressAsync(host, first), await AddressAsync(host, second), await AddressAsync(host, another)));

        var unreadable = await host.WrittenElsewhereAsync("unreadable", host.OwnersId, "widgets");
        var alsoUnreadable = await host.WrittenElsewhereAsync("also unreadable", host.OwnersId, "gadgets");
        Assert.Equal(HttpStatusCode.OK, (await ConfirmAsync(host.Human, unreadable, host.OwnersId, "widgets")).StatusCode);
        Assert.Equal((OwnersAddress, "gadgets"), (await AddressAsync(host, unreadable), await AddressAsync(host, alsoUnreadable)));
    }

    private static HttpClient AgentOf(ApiFactory ild)
    {
        var client = ild.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ild.Services.IssueAgentToken());
        return client;
    }

    [Fact]
    public async Task Only_a_signed_in_person_is_asked_or_confirms_a_repository()
    {
        await using var host = await new SharedBoardHost().StartAsync();
        var legacy = await host.WrittenElsewhereAsync("legacy", host.OwnersId, address: null);

        foreach (var (client, refusal) in new[]
                 {
                     (host.Ild.CreateClient(), HttpStatusCode.Unauthorized), (AgentOf(host.Ild), HttpStatusCode.Forbidden),
                 })
        {
            Assert.Equal(refusal, (await client.GetAsync(QuestionOf(legacy), Ct)).StatusCode);
            Assert.Equal(refusal, (await ConfirmAsync(client, legacy, host.OwnersId)).StatusCode);
        }
    }
}
