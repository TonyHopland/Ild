using ILD.Core.Services;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>What this ILD writes about a work item's repository and loop (ADR-0057, ADR-0058): their address and name, and never at the cost of what the block holds.</summary>
public sealed class WorkItemRepositoryAddressTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly Repository _first;
    private readonly Repository _second;
    private readonly Mock<IWorkItemServerClient> _server = new();
    private readonly List<RemoteUpdateWorkItemRequest> _updates = [];
    private readonly WorkItemManager _manager;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public WorkItemRepositoryAddressTests()
    {
        var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example.com" };
        _db.Context.RemoteProviders.Add(provider);
        _first = Add("first", "https://example.com/owner/first.git");
        _second = Add("second", "https://example.com/owner/second.git");
        _db.Context.SaveChanges();
        _server.Setup(s => s.GetAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((WorkItemServerOptions o, string id, CancellationToken ct) => _db.ServerClient.GetAsync(o, id, ct));
        _server.Setup(s => s.UpdateAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<string>(), It.IsAny<RemoteUpdateWorkItemRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .Returns((WorkItemServerOptions o, string id, RemoteUpdateWorkItemRequest r, WorkItemActor a, CancellationToken ct) =>
            {
                _updates.Add(r);
                return _db.ServerClient.UpdateAsync(o, id, r, a, ct);
            });
        _manager = new WorkItemManagerBuilder(_db) { Server = _server.Object, Addresses = new RepositoryAddressBook(_db.Context) }.Build();

        Repository Add(string name, string cloneUrl)
        {
            var repository = new Repository { Id = Guid.NewGuid(), Name = name, RemoteProviderId = provider.Id, CloneUrl = cloneUrl };
            _db.Context.Repositories.Add(repository);
            return repository;
        }
    }

    public void Dispose() => _db.Dispose();

    private static RemoteWorkItemPermissions All(RemoteWorkItemPermissionState state)
        => new() { OpenPr = state, Merge = state, PrComments = state, IssueComments = state, CreateWorkItems = state };

    private Task<string> CreateAsync(Guid repositoryId)
        => new WorkItemManagerBuilder(_db) { Addresses = new RepositoryAddressBook(_db.Context) }.Build()
            .CreateWorkItemAsync(TestActors.Human, "item", "", repositoryId);

    private async Task<RemoteWorkItem> StoredAsync(string id)
        => (await _db.ServerClient.GetAsync(await _db.ServerOptions.ResolveForWorkItemAsync(id, Ct), id, Ct))!;

    [Fact]
    public async Task A_new_item_carries_the_address_and_is_refused_when_the_repository_has_none_of_its_own()
    {
        Assert.Equal("example.com/owner/first", (await StoredAsync(await CreateAsync(_first.Id))).Ild!.RepositoryAddress);

        _second.CloneUrl = "git@example.com:owner/first.git";
        _db.Context.SaveChanges();
        var shared = await StoredAsync(await CreateAsync(_second.Id));
        Assert.Equal((_second.Id, "example.com/owner/first"), (shared.RepositoryId, shared.Ild!.RepositoryAddress));
        _second.CloneUrl = "/srv/git/second";
        _db.Context.SaveChanges();
        Assert.Contains("has no address", (await Assert.ThrowsAsync<RepositoryAddressException>(() => CreateAsync(_second.Id))).Message);
    }

    [Fact]
    public async Task Moving_an_item_keeps_permissions_a_person_sets_at_the_same_moment()
    {
        var id = await CreateAsync(_first.Id);
        await SetPermissionsRightAfterTheNextReadAsync(id);

        Assert.True(await _manager.UpdateAsync(TestActors.Human, id, "moved", "", tags: ["any"], repositoryId: _second.Id));

        var stored = await StoredAsync(id);
        // One refused and one that holds: the repository and the tags are one write, not one each.
        Assert.Equal(2, _updates.Count);
        Assert.Equal(("moved", _second.Id, "example.com/owner/second"), (stored.Title, stored.RepositoryId, stored.Ild!.RepositoryAddress));
        Assert.Equal((EveryItemHasALoop.Loop.Name, RemoteWorkItemPermissionState.Allow), (stored.Ild.LoopName, stored.Ild.Permissions!.Merge));
    }

    [Fact]
    public async Task An_approved_edit_of_the_tags_chooses_the_loop_and_is_no_conflict_with_permissions_set_meanwhile()
    {
        var id = await CreateAsync(_first.Id);
        await SetPermissionsRightAfterTheNextReadAsync(id);

        var result = await _manager.ApplyEditAsync(TestActors.Human, id,
            new RequestPayloads.WorkItemEdit(null, null, ["any"], null, null, null, null, null, null),
            new RequestPayloads.WorkItemEditSnapshot("item", "", [], null, null, null, null), ct: Ct);

        Assert.Equal(WorkItemEditOutcome.Applied, result.Outcome);
        var stored = (await StoredAsync(id)).Ild!;
        Assert.Equal((EveryItemHasALoop.Loop.Name, RemoteWorkItemPermissionState.Allow), (stored.LoopName, stored.Permissions!.Merge));
    }

    private async Task SetPermissionsRightAfterTheNextReadAsync(string id)
    {
        var opts = await _db.ServerOptions.ResolveForWorkItemAsync(id, Ct);
        var pending = true;
        _server.Setup(s => s.GetAsync(It.IsAny<WorkItemServerOptions>(), id, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                var read = await StoredAsync(id);
                if (!pending) return read;
                pending = false;
                var theirs = RemoteIldBlock.ToReplace(read.Ild);
                theirs.Permissions = All(RemoteWorkItemPermissionState.Allow);
                await _db.ServerClient.UpdateAsync(opts, id, new RemoteUpdateWorkItemRequest { Ild = theirs }, TestActors.Human, Ct);
                return read;
            });
    }

    [Fact]
    public async Task An_edit_that_keeps_the_repository_sends_neither_its_id_nor_a_block()
    {
        var id = await CreateAsync(_first.Id);

        Assert.True(await _manager.UpdateAsync(TestActors.Human, id, "retitled", "", repositoryId: _first.Id));

        var sent = Assert.Single(_updates);
        Assert.Null(sent.RepositoryId);
        Assert.Null(sent.Ild);
    }

    [Fact]
    public async Task Changing_the_permissions_keeps_the_address()
    {
        var id = await CreateAsync(_first.Id);

        await _manager.SetPermissionsAsync(TestActors.Human, id, All(RemoteWorkItemPermissionState.Allow));

        var block = (await StoredAsync(id)).Ild!;
        Assert.Equal((RemoteWorkItemPermissionState.Allow, "example.com/owner/first"), (block.Permissions!.Merge, block.RepositoryAddress));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Default_permissions_are_written_beside_an_address_but_not_when_this_ILD_lacks_the_repository(bool here)
    {
        _server.Setup(s => s.GetAsync(It.IsAny<WorkItemServerOptions>(), "w", It.IsAny<CancellationToken>())).ReturnsAsync(new RemoteWorkItem
        {
            Id = "w", Title = "filled in, no permissions yet", Status = RemoteWorkItemStatus.Backlog,
            RepositoryId = here ? _first.Id : null, StartBlock = here ? null : new WorkItemStartBlock(WorkItemStartBlockKind.MissingRepository),
            Ild = new RemoteIldBlock { Version = 3, RepositoryAddress = "example.com/owner/first" },
        });
        var writer = new WorkItemDefaultsWriter(_server.Object, NullLogger<WorkItemDefaultsWriter>.Instance);

        var view = await new WorkItemManagerBuilder(_db) { Server = _server.Object, DefaultsWriter = writer }.Build().GetWorkItemAsync("w");
        await writer.FlushAsync(Ct);

        Assert.NotNull(view!.Permissions);
        _server.Verify(s => s.WriteIldDefaultsAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<IReadOnlyList<RemoteIldDefault>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()),
            here ? Times.Once : Times.Never);
    }
}
