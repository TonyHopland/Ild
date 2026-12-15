using System.Text.Json;
using ILD.Api.Contracts;
using ILD.Api.Controllers;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ILD.Tests.Integration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>
/// Work item permissions (ADR-0047): the repository's defaults reach every item, the two old tags are
/// carried over once, a person changes both levels, and no agent call changes either.
/// </summary>
public sealed class WorkItemPermissionsTests : IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly TestDb _db = new();
    private readonly WorkItemManager _manager;
    private readonly WorkItemDefaultsWriter _writer;
    private readonly Repository _repository;
    private readonly Guid _runId = Guid.NewGuid();

    public WorkItemPermissionsTests()
    {
        var provider = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        _repository = new Repository { Id = Guid.NewGuid(), Name = "repo", RemoteProviderId = provider.Id, CloneUrl = "https://example/repo.git" };
        _db.Context.RemoteProviders.Add(provider);
        _db.Context.Repositories.Add(_repository);
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        _db.Context.LoopTemplates.Add(template);
        _db.Context.LoopTemplateVersions.Add(version);
        _db.Context.LoopRuns.Add(new LoopRun
        {
            Id = _runId, WorkItemId = "pending", LoopTemplateVersionId = version.Id, Status = LoopRunStatus.Running, RecoveryPolicy = RecoveryPolicy.AutoResume,
        });
        _db.Context.SaveChanges();
        _writer = new WorkItemDefaultsWriter(_db.ServerClient, NullLogger<WorkItemDefaultsWriter>.Instance);
        // Every item the fake server makes in a test is older than this: it was there before the permissions arrived.
        _manager = ManagerWith(_writer, DateTime.UtcNow.AddDays(1));
        // A run works on an item that exists: a run whose item cannot be read asks before it creates.
        _db.Context.LoopRuns.Single(r => r.Id == _runId).WorkItemId =
            _manager.CreateWorkItemAsync(TestActors.Human, "The run's own", "", _repository.Id).GetAwaiter().GetResult();
        _db.Context.SaveChanges();
    }

    private WorkItemManager ManagerWith(IWorkItemDefaultsWriter writer, DateTime cutoff)
        => new(new Mock<IRepositoryManager>().Object, _db.Providers, new Mock<IEventLogService>().Object, _db.LoopRuns,
            _db.ServerClient, _db.ServerOptions, TestActors.Instance, runHost: LocalRunHost.Shared, issueLinks: NoIssueLinks.Instance,
            defaultsWriter: writer, carryOverCutoff: TestPermissionCutoff.At(_db.Settings, cutoff));

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void AssertDefaults(RemoteWorkItemPermissions? p)
    {
        Assert.NotNull(p);
        Assert.Equal(RemoteWorkItemPermissionState.Allow, p.OpenPr);
        Assert.Equal(RemoteWorkItemPermissionState.Ask, p.Merge);
        Assert.Equal(RemoteWorkItemPermissionState.Allow, p.PrComments);
        Assert.Equal(RemoteWorkItemPermissionState.Ask, p.IssueComments);
        Assert.Equal(RemoteWorkItemPermissionState.Allow, p.CreateWorkItems);
    }

    [Fact]
    public void A_stored_block_without_createWorkItems_reads_as_Allow_and_an_old_edit_key_is_ignored()
    {
        var stored = JsonSerializer.Deserialize<RemoteWorkItemPermissions>(
            "{\"openPr\":\"ask\",\"merge\":\"ask\",\"prComments\":\"ask\",\"issueComments\":\"ask\",\"edit\":\"ask\"}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        Assert.Equal(RemoteWorkItemPermissionState.Allow, stored.CreateWorkItems);
        Assert.Equal(RemoteWorkItemPermissionState.Ask, stored.OpenPr);
    }

    private static RemoteWorkItemPermissions AllAllow() => new()
    {
        OpenPr = RemoteWorkItemPermissionState.Allow, Merge = RemoteWorkItemPermissionState.Allow, PrComments = RemoteWorkItemPermissionState.Allow,
        IssueComments = RemoteWorkItemPermissionState.Allow, CreateWorkItems = RemoteWorkItemPermissionState.Allow,
    };

    private static void AssertSame(RemoteWorkItemPermissions? expected, RemoteWorkItemPermissions? actual)
    {
        Assert.NotNull(expected);
        Assert.NotNull(actual);
        Assert.Equal(expected.OpenPr, actual.OpenPr);
        Assert.Equal(expected.Merge, actual.Merge);
        Assert.Equal(expected.PrComments, actual.PrComments);
        Assert.Equal(expected.IssueComments, actual.IssueComments);
        Assert.Equal(expected.CreateWorkItems, actual.CreateWorkItems);
    }

    /// <summary>An item as one made before permissions existed: on the server, with no Ild block.</summary>
    private async Task<string> OldItemAsync(params string[] tags)
    {
        var opts = await _db.ServerOptions.ResolveForRepositoryAsync(_repository.Id);
        var created = await _db.ServerClient.CreateAsync(opts,
            new RemoteCreateWorkItemRequest { Title = "old", Tags = tags, RepositoryId = _repository.Id }, TestActors.Human, Ct);
        Assert.Null(created.Ild);
        return created.Id;
    }

    private async Task<RemoteWorkItem> ServerItemAsync(string id)
    {
        var opts = await _db.ServerOptions.ResolveForRepositoryAsync(_repository.Id);
        return (await _db.ServerClient.GetAsync(opts, id, Ct))!;
    }

    private async Task SetRepositoryDefaultsAsync(Action<WorkItemPermissions> change)
    {
        var repo = _db.Context.Repositories.Single(r => r.Id == _repository.Id);
        change(repo.DefaultWorkItemPermissions);
        await _db.Context.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task A_repository_starts_with_the_documented_defaults_and_stores_them_as_words()
    {
        using var fresh = _db.Fresh();
        var stored = fresh.Repositories.Single(r => r.Id == _repository.Id).DefaultWorkItemPermissions;
        Assert.Equal(WorkItemPermissionState.Allow, stored.OpenPr);
        Assert.Equal(WorkItemPermissionState.Ask, stored.Merge);

        await SetRepositoryDefaultsAsync(p => p.OpenPr = WorkItemPermissionState.Ask);
        await using var conn = _db.Fresh();
        var raw = conn.Database.SqlQueryRaw<string>("SELECT \"DefaultWorkItemPermissions_OpenPr\" AS \"Value\" FROM \"Repositories\"").Single();
        Assert.Equal("ask", raw);
    }

    [Fact]
    public async Task A_new_item_gets_its_repositorys_defaults()
    {
        await SetRepositoryDefaultsAsync(p => { p.Merge = WorkItemPermissionState.Allow; p.OpenPr = WorkItemPermissionState.Ask; });

        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "new", "", _repository.Id);

        var block = (await ServerItemAsync(id)).Ild;
        Assert.Equal(RemoteIldBlock.CurrentVersion, block!.Version);
        Assert.Equal(RemoteWorkItemPermissionState.Ask, block.Permissions!.OpenPr);
        Assert.Equal(RemoteWorkItemPermissionState.Allow, block.Permissions.Merge);
        Assert.Equal(RemoteWorkItemPermissionState.Allow, block.Permissions.PrComments);
        Assert.Equal(RemoteWorkItemPermissionState.Ask, (await _manager.GetWorkItemAsync(id))!.Permissions!.IssueComments);
    }

    [Fact]
    public async Task A_new_item_without_a_repository_gets_the_tables_defaults()
    {
        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "loose", "", null);

        AssertDefaults((await ServerItemAsync(id)).Ild!.Permissions);
    }

    [Fact]
    public async Task An_old_item_reads_as_the_defaults_and_is_written_in_the_background_without_a_new_UpdatedAt()
    {
        var id = await OldItemAsync();
        var before = await ServerItemAsync(id);

        AssertDefaults((await _manager.GetWorkItemAsync(id))!.Permissions);
        Assert.Null((await ServerItemAsync(id)).Ild);

        await _writer.FlushAsync(Ct);
        var written = await ServerItemAsync(id);
        AssertDefaults(written.Ild!.Permissions);
        Assert.Equal(before.UpdatedAt, written.UpdatedAt);
    }

    [Fact]
    public async Task A_list_read_shows_an_old_item_as_the_defaults_and_the_writer_gives_it_them_later()
    {
        var id = await OldItemAsync();

        var page = await _manager.ListPageAsync(new WorkItemListQuery { RepositoryId = _repository.Id });

        AssertDefaults(page.Items.Single(i => i.Id == id).Permissions);
        Assert.Null((await ServerItemAsync(id)).Ild);
        await _writer.FlushAsync(Ct);
        AssertDefaults((await ServerItemAsync(id)).Ild!.Permissions);
    }

    [Fact]
    public async Task An_old_item_tagged_AutoMerge_gets_Merge_allow_and_keeps_its_tag()
    {
        var id = await OldItemAsync("automerge");

        var view = (await _manager.GetWorkItemAsync(id))!;

        Assert.Equal(RemoteWorkItemPermissionState.Allow, view.Permissions!.Merge);
        Assert.Equal(RemoteWorkItemPermissionState.Allow, view.Permissions.OpenPr);
        Assert.Equal(RemoteWorkItemPermissionState.Allow, view.Permissions.CreateWorkItems);
        Assert.Contains("automerge", view.Tags);
    }

    [Fact]
    public async Task An_item_made_after_the_cutoff_gets_nothing_from_its_AutoMerge_and_HIL_tags()
    {
        var id = await OldItemAsync("AutoMerge", "HIL");
        var afterUpgrade = ManagerWith(_writer, DateTime.UtcNow.AddDays(-1));

        var view = (await afterUpgrade.GetWorkItemAsync(id))!;

        AssertDefaults(view.Permissions);
        Assert.Contains("AutoMerge", view.Tags);
        await _writer.FlushAsync(Ct);
        AssertDefaults((await ServerItemAsync(id)).Ild!.Permissions);
    }

    [Fact]
    public async Task An_old_item_tagged_HIL_gets_OpenPr_ask_and_keeps_its_tag()
    {
        var id = await OldItemAsync("HIL");

        var view = (await _manager.GetWorkItemAsync(id))!;

        Assert.Equal(RemoteWorkItemPermissionState.Ask, view.Permissions!.OpenPr);
        Assert.Equal(RemoteWorkItemPermissionState.Ask, view.Permissions.Merge);
        Assert.Contains("HIL", view.Tags);
    }

    [Fact]
    public async Task Changing_the_repositorys_defaults_later_leaves_existing_items_as_they_are()
    {
        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "kept", "", _repository.Id);
        var old = await OldItemAsync();
        await _manager.GetWorkItemAsync(old);
        await _writer.FlushAsync(Ct);

        await SetRepositoryDefaultsAsync(p => { p.CreateWorkItems = WorkItemPermissionState.Allow; p.OpenPr = WorkItemPermissionState.Ask; });

        AssertDefaults((await _manager.GetWorkItemAsync(id))!.Permissions);
        AssertDefaults((await _manager.GetWorkItemAsync(old))!.Permissions);
    }

    [Fact]
    public async Task An_item_that_already_has_permissions_is_not_given_the_tag_rules()
    {
        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "tagged", "", _repository.Id, null, false, tags: ["AutoMerge", "HIL"]);

        AssertDefaults((await _manager.GetWorkItemAsync(id))!.Permissions);
    }

    private WorkItemsController Humans() => TestActors.SignedIn(new WorkItemsController(
        _manager, new Mock<ILoopEngine>().Object, new Mock<IWorkItemPreview>().Object, new Mock<IRepositoryManager>().Object,
        _db.LoopRuns, _db.Providers, new Mock<IBranchNameOverrideService>().Object,
        ILD.Core.Services.Attachments.AttachmentLimits.FromEnvironment(), NullLogger<WorkItemsController>.Instance));

    private static WorkItemPermissionsRequest Request(string json) => JsonSerializer.Deserialize<WorkItemPermissionsRequest>(json, Web)!;

    private const string AllAllowJson = """{"openPr":"allow","merge":"allow","prComments":"allow","issueComments":"allow","createWorkItems":"allow"}""";

    private WorkItemsController HumansWith(IRequestService requests) => TestActors.SignedIn(new WorkItemsController(
        _manager, new Mock<ILoopEngine>().Object, new Mock<IWorkItemPreview>().Object, new Mock<IRepositoryManager>().Object,
        _db.LoopRuns, _db.Providers, new Mock<IBranchNameOverrideService>().Object,
        ILD.Core.Services.Attachments.AttachmentLimits.FromEnvironment(), NullLogger<WorkItemsController>.Instance, requests));

    private static string PrCommentsJson(string state) => AllAllowJson.Replace("\"prComments\":\"allow\"", $"\"prComments\":\"{state}\"");

    [Fact]
    public async Task Changing_pr_comments_to_ask_holds_the_writes_already_queued()
    {
        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "mine", "", _repository.Id);
        var requests = new Mock<IRequestService>();

        Assert.IsType<OkObjectResult>(await HumansWith(requests.Object).SetPermissions(id, Request(PrCommentsJson("ask"))));

        requests.Verify(r => r.HoldQueuedPrWritesAsync(id, It.IsAny<CancellationToken>()), Times.Once);
        requests.Verify(r => r.ReleasePendingPrWritesAsync(It.IsAny<string>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Changing_pr_comments_to_allow_releases_the_pending_requests_as_the_signed_in_person()
    {
        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "mine", "", _repository.Id);
        Assert.IsType<OkObjectResult>(await Humans().SetPermissions(id, Request(PrCommentsJson("ask"))));
        var requests = new Mock<IRequestService>();

        Assert.IsType<OkObjectResult>(await HumansWith(requests.Object).SetPermissions(id, Request(PrCommentsJson("allow"))));

        requests.Verify(r => r.ReleasePendingPrWritesAsync(id, It.Is<WorkItemActor>(a => a.Username == "tester" && a.Kind == RemoteWorkItemActorKind.Human), It.IsAny<CancellationToken>()), Times.Once);
        requests.Verify(r => r.HoldQueuedPrWritesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_change_that_leaves_pr_comments_alone_neither_holds_nor_releases()
    {
        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "mine", "", _repository.Id);
        var requests = new Mock<IRequestService>();

        // prComments stays at its default, allow; only the others change.
        Assert.IsType<OkObjectResult>(await HumansWith(requests.Object).SetPermissions(id, Request(AllAllowJson)));

        requests.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_person_changes_an_items_permissions()
    {
        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "mine", "", _repository.Id);

        var set = Assert.IsType<OkObjectResult>(await Humans().SetPermissions(id, Request(AllAllowJson)));

        AssertSame(AllAllow(), Assert.IsType<RemoteWorkItemPermissions>(set.Value));
        var read = Assert.IsType<OkObjectResult>(await Humans().GetPermissions(id));
        AssertSame(AllAllow(), Assert.IsType<RemoteWorkItemPermissions>(read.Value));
        AssertSame(AllAllow(), (await _manager.GetWorkItemAsync(id))!.Permissions);
    }

    [Fact]
    public async Task A_person_can_set_the_permissions_of_an_old_item_without_a_block()
    {
        var id = await OldItemAsync();

        Assert.IsType<OkObjectResult>(await Humans().SetPermissions(id, Request(AllAllowJson)));

        AssertSame(AllAllow(), (await ServerItemAsync(id)).Ild!.Permissions);
    }

    [Fact]
    public async Task Setting_permissions_refuses_a_missing_value_and_changes_nothing()
    {
        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "mine", "", _repository.Id);

        var result = await Humans().SetPermissions(id, Request("""{"openPr":"allow","merge":"allow"}"""));

        Assert.IsType<BadRequestObjectResult>(result);
        AssertDefaults((await _manager.GetWorkItemAsync(id))!.Permissions);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("sometimes")]
    [InlineData("1")]
    public void A_value_other_than_ask_or_allow_does_not_bind(string value)
    {
        var json = $$"""{"openPr":"{{value}}","merge":"ask","prComments":"ask","issueComments":"ask","createWorkItems":"ask"}""";

        Assert.ThrowsAny<JsonException>(() => Request(json));
    }

    [Fact]
    public async Task Setting_permissions_of_an_unknown_item_is_not_found()
    {
        Assert.IsType<NotFoundResult>(await Humans().SetPermissions("no-such-item", Request(AllAllowJson)));
        Assert.IsType<NotFoundResult>(await Humans().GetPermissions("no-such-item"));
    }

    // ── Races and an unreachable server ─────────────────────────────────

    private WorkItemManager ManagerWith(Mock<IWorkItemServerClient> server, IWorkItemDefaultsWriter writer)
        => new(new Mock<IRepositoryManager>().Object, _db.Providers, new Mock<IEventLogService>().Object, _db.LoopRuns,
            server.Object, _db.ServerOptions, TestActors.Instance, runHost: LocalRunHost.Shared, issueLinks: NoIssueLinks.Instance,
            defaultsWriter: writer, carryOverCutoff: TestPermissionCutoff.At(_db.Settings, DateTime.UtcNow.AddDays(1)));

    private WorkItemManager ManagerOver(Mock<IWorkItemServerClient> server)
        => new(new Mock<IRepositoryManager>().Object, _db.Providers, new Mock<IEventLogService>().Object, _db.LoopRuns,
            server.Object, _db.ServerOptions, TestActors.Instance, runHost: LocalRunHost.Shared, issueLinks: NoIssueLinks.Instance);

    private static RemoteWorkItem ItemWithoutBlock(string id, Guid repositoryId, params string[] tags)
        => new() { Id = id, Title = "old", Tags = tags, RepositoryId = repositoryId, Status = RemoteWorkItemStatus.Backlog };

    [Fact]
    public async Task An_item_whose_defaults_cannot_be_written_still_reads_as_the_defaults_with_the_tag_rules_and_is_not_written_again_on_every_read()
    {
        var server = new Mock<IWorkItemServerClient>();
        server.Setup(s => s.GetAsync(It.IsAny<WorkItemServerOptions>(), "w", It.IsAny<CancellationToken>()))
            .ReturnsAsync(ItemWithoutBlock("w", _repository.Id, "AutoMerge"));
        server.Setup(s => s.WriteIldDefaultsAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<IReadOnlyList<RemoteIldDefault>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("down"));
        var writer = new WorkItemDefaultsWriter(server.Object, NullLogger<WorkItemDefaultsWriter>.Instance);
        var manager = ManagerWith(server, writer);

        var view = (await manager.GetWorkItemAsync("w"))!;
        await writer.FlushAsync(Ct);
        await manager.GetWorkItemAsync("w");
        await writer.FlushAsync(Ct);

        Assert.Equal(RemoteWorkItemPermissionState.Allow, view.Permissions!.Merge);
        Assert.Equal(RemoteWorkItemPermissionState.Allow, view.Permissions.OpenPr);
        server.Verify(s => s.WriteIldDefaultsAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<IReadOnlyList<RemoteIldDefault>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()), Times.Once);
        server.Verify(s => s.UpdateAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<string>(), It.IsAny<RemoteUpdateWorkItemRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()), Times.Never);

        var humans = TestActors.SignedIn(new WorkItemsController(
            manager, new Mock<ILoopEngine>().Object, new Mock<IWorkItemPreview>().Object, new Mock<IRepositoryManager>().Object,
            _db.LoopRuns, _db.Providers, new Mock<IBranchNameOverrideService>().Object,
            ILD.Core.Services.Attachments.AttachmentLimits.FromEnvironment(), NullLogger<WorkItemsController>.Instance));
        Assert.IsType<OkObjectResult>(await humans.GetPermissions("w"));
    }

    [Fact]
    public async Task A_page_of_items_without_permissions_makes_one_write_call_and_no_update()
    {
        var items = Enumerable.Range(0, 50).Select(i => ItemWithoutBlock($"w{i}", _repository.Id)).ToList();
        var server = new Mock<IWorkItemServerClient>();
        server.Setup(s => s.ListAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<RemoteWorkItemStatus?>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(items);
        var written = new List<IReadOnlyList<RemoteIldDefault>>();
        server.Setup(s => s.WriteIldDefaultsAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<IReadOnlyList<RemoteIldDefault>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .Callback((WorkItemServerOptions _, IReadOnlyList<RemoteIldDefault> d, WorkItemActor _, CancellationToken _) => written.Add(d))
            .ReturnsAsync(50);
        var writer = new WorkItemDefaultsWriter(server.Object, NullLogger<WorkItemDefaultsWriter>.Instance);

        var page = await ManagerWith(server, writer).ListPageAsync(new WorkItemListQuery { RepositoryId = _repository.Id, Take = 50 });
        await writer.FlushAsync(Ct);

        Assert.Equal(50, page.Items.Count);
        Assert.All(page.Items, i => AssertDefaults(i.Permissions));
        Assert.Equal(50, Assert.Single(written).Count);
        server.Verify(s => s.UpdateAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<string>(), It.IsAny<RemoteUpdateWorkItemRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_person_changing_permissions_keeps_the_keys_the_stored_block_has_that_this_version_does_not_know()
    {
        var future = JsonDocument.Parse("\"later\"").RootElement;
        var stored = new RemoteIldBlock
        {
            Version = 1,
            Permissions = new RemoteWorkItemPermissions { Extra = new() { ["future"] = future } },
            Extra = new() { ["other"] = future },
        };
        var server = new Mock<IWorkItemServerClient>();
        server.Setup(s => s.GetAsync(It.IsAny<WorkItemServerOptions>(), "w", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteWorkItem { Id = "w", RepositoryId = _repository.Id, Ild = stored });
        RemoteUpdateWorkItemRequest? sent = null;
        server.Setup(s => s.UpdateAsync(It.IsAny<WorkItemServerOptions>(), "w", It.IsAny<RemoteUpdateWorkItemRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .Callback((WorkItemServerOptions _, string _, RemoteUpdateWorkItemRequest r, WorkItemActor _, CancellationToken _) => sent = r)
            .ReturnsAsync(new RemoteWorkItem { Id = "w", Ild = new RemoteIldBlock { Version = 1, Permissions = AllAllow() } });

        await ManagerOver(server).SetPermissionsAsync(TestActors.Human, "w", AllAllow());

        Assert.NotNull(sent);
        Assert.True(sent.Ild!.Permissions!.Extra!.ContainsKey("future"));
        Assert.True(sent.Ild.Extra!.ContainsKey("other"));
        Assert.Equal(RemoteWorkItemPermissionState.Allow, sent.Ild.Permissions.Merge);
    }

    [Fact]
    public async Task A_person_whose_write_loses_the_race_gets_409_and_nothing_is_announced()
    {
        var server = new Mock<IWorkItemServerClient>();
        server.Setup(s => s.GetAsync(It.IsAny<WorkItemServerOptions>(), "w", It.IsAny<CancellationToken>()))
            .ReturnsAsync(ItemWithoutBlock("w", _repository.Id));
        server.Setup(s => s.UpdateAsync(It.IsAny<WorkItemServerOptions>(), "w", It.IsAny<RemoteUpdateWorkItemRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new WorkItemIldConflictException("w"));
        var notifier = new Mock<IWorkItemNotifier>();
        var manager = new WorkItemManager(new Mock<IRepositoryManager>().Object, _db.Providers, new Mock<IEventLogService>().Object, _db.LoopRuns,
            server.Object, _db.ServerOptions, TestActors.Instance, runHost: LocalRunHost.Shared, issueLinks: NoIssueLinks.Instance, notifier: notifier.Object);
        var humans = TestActors.SignedIn(new WorkItemsController(
            manager, new Mock<ILoopEngine>().Object, new Mock<IWorkItemPreview>().Object, new Mock<IRepositoryManager>().Object,
            _db.LoopRuns, _db.Providers, new Mock<IBranchNameOverrideService>().Object,
            ILD.Core.Services.Attachments.AttachmentLimits.FromEnvironment(), NullLogger<WorkItemsController>.Instance));

        Assert.IsType<ConflictObjectResult>(await humans.SetPermissions("w", Request(AllAllowJson)));
        notifier.Verify(n => n.WorkItemStateChangedAsync(It.IsAny<string>(), It.IsAny<RemoteWorkItemStatus>(), It.IsAny<RemoteWorkItemStatus>()), Times.Never);
    }

    [Fact]
    public async Task Changing_an_items_permissions_is_announced_to_connected_clients()
    {
        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "mine", "", _repository.Id);
        var notifier = new Mock<IWorkItemNotifier>();
        var manager = new WorkItemManager(new Mock<IRepositoryManager>().Object, _db.Providers, new Mock<IEventLogService>().Object, _db.LoopRuns,
            _db.ServerClient, _db.ServerOptions, TestActors.Instance, runHost: LocalRunHost.Shared, issueLinks: NoIssueLinks.Instance, notifier: notifier.Object);

        await manager.SetPermissionsAsync(TestActors.Human, id, AllAllow());

        notifier.Verify(n => n.WorkItemStateChangedAsync(id, It.IsAny<RemoteWorkItemStatus>(), It.IsAny<RemoteWorkItemStatus>()), Times.Once);
    }

    [Fact]
    public async Task The_dependency_lists_carry_permissions_too()
    {
        var dependency = await OldItemAsync("HIL");
        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "needs", "", _repository.Id);
        Assert.True(await _manager.AddDependencyAsync(TestActors.Human, id, dependency));

        var listed = Assert.Single(await _manager.GetDependenciesAsync(id));

        Assert.Equal(RemoteWorkItemPermissionState.Ask, listed.Permissions!.OpenPr);
        Assert.Equal(RemoteWorkItemPermissionState.Allow, Assert.Single(await _manager.GetDependentsAsync(dependency)).Permissions!.OpenPr);
    }

    // ── Merge from Allow to Ask ─────────────────────────────────────────

    private async Task<(WorkItemManager Manager, string Id, Guid RunId, Mock<IRemoteProvider> Remote, Mock<IEventLogService> Events)> ArmedItemAsync(PrAutoMerge? state, string? reason = HumanFeedbackReasons.PrAwaitingMerge)
    {
        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "armed", "", _repository.Id);
        await _manager.SetPermissionsAsync(TestActors.Human, id, AllAllow());
        var runId = Guid.NewGuid();
        _db.Context.LoopRuns.Add(new LoopRun
        {
            Id = runId, WorkItemId = id, LoopTemplateVersionId = _db.Context.LoopTemplateVersions.Select(v => v.Id).First(),
            Status = LoopRunStatus.WaitingHuman, HumanFeedbackReason = reason, RecoveryPolicy = RecoveryPolicy.AutoResume, RepositoryId = _repository.Id,
            PrUrl = "https://example/repo/pulls/5", PrAutoMerge = state, CreatedAt = DateTime.UtcNow,
        });
        await _db.Context.SaveChangesAsync(Ct);
        var remote = new Mock<IRemoteProvider>();
        var events = new Mock<IEventLogService>();
        var manager = new WorkItemManager(new Mock<IRepositoryManager>().Object, _db.Providers, events.Object, _db.LoopRuns,
            _db.ServerClient, _db.ServerOptions, TestActors.Instance, runHost: LocalRunHost.Shared, issueLinks: NoIssueLinks.Instance,
            remoteProvider: remote.Object);
        return (manager, id, runId, remote, events);
    }

    private static RemoteWorkItemPermissions WithMerge(RemoteWorkItemPermissionState merge)
    {
        var permissions = AllAllow();
        permissions.Merge = merge;
        return permissions;
    }

    [Fact]
    public async Task Switching_Merge_to_Ask_cancels_the_providers_auto_merge_and_records_it()
    {
        var (manager, id, runId, remote, _) = await ArmedItemAsync(PrAutoMerge.Native);
        remote.Setup(r => r.DisablePullRequestAutoMergeAsync("https://example/repo.git", "5")).ReturnsAsync(true);

        await manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Ask));

        remote.Verify(r => r.DisablePullRequestAutoMergeAsync("https://example/repo.git", "5"), Times.Once);
        var run = await _db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, Ct);
        Assert.Equal(PrAutoMerge.Disarmed, run.PrAutoMerge);
    }

    [Fact]
    public async Task A_cancel_the_provider_refuses_asks_a_human_and_leaves_the_state_armed()
    {
        var (manager, id, runId, remote, events) = await ArmedItemAsync(PrAutoMerge.Native);
        remote.Setup(r => r.DisablePullRequestAutoMergeAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(false);

        await manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Ask));

        var run = await _db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, Ct);
        Assert.Equal(PrAutoMerge.Native, run.PrAutoMerge);
        events.Verify(e => e.AppendAsync(runId, EventType.PrMergeFailed, It.Is<string>(m => m.Contains("cancel it at the provider")),
            It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task A_cancel_the_provider_refuses_is_shown_on_the_run_until_the_merge_is_allowed_again()
    {
        var (manager, id, runId, remote, _) = await ArmedItemAsync(PrAutoMerge.Native);
        remote.Setup(r => r.DisablePullRequestAutoMergeAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(false);

        await manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Ask));
        var refused = await _db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, Ct);
        await manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Allow));
        var allowed = await _db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, Ct);

        Assert.Equal((PrAutoMerge.Native, "The provider did not cancel it."), (refused.PrAutoMerge, refused.PrAutoMergeError));
        Assert.Equal((PrAutoMerge.Native, null), (allowed.PrAutoMerge, allowed.PrAutoMergeError));
    }

    [Theory]
    [InlineData(true, PrAutoMerge.Native)]
    [InlineData(false, PrAutoMerge.IldPending)]
    public async Task Switching_Merge_to_Allow_on_a_run_parked_for_the_merge_arms_it(bool providerCan, PrAutoMerge expected)
    {
        var (manager, id, runId, remote, _) = await ArmedItemAsync(null);
        await manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Ask));
        remote.Setup(r => r.EnablePullRequestAutoMergeAsync("https://example/repo.git", "5")).ReturnsAsync(providerCan);

        await manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Allow));

        var run = await _db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, Ct);
        Assert.Equal(expected, run.PrAutoMerge);
    }

    [Fact]
    public async Task Merge_set_to_Allow_then_Ask_then_Allow_arms_the_merge_again()
    {
        var (manager, id, runId, remote, _) = await ArmedItemAsync(PrAutoMerge.Native);
        remote.Setup(r => r.DisablePullRequestAutoMergeAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        remote.Setup(r => r.EnablePullRequestAutoMergeAsync("https://example/repo.git", "5")).ReturnsAsync(true);

        await manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Ask));
        Assert.Equal(PrAutoMerge.Disarmed, (await _db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, Ct)).PrAutoMerge);
        _db.Context.ChangeTracker.Clear();
        await manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Allow));

        Assert.Equal(PrAutoMerge.Native, (await _db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, Ct)).PrAutoMerge);
        remote.Verify(r => r.EnablePullRequestAutoMergeAsync("https://example/repo.git", "5"), Times.Once);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(HumanFeedbackReasons.OpenPrAwaitingApproval)]
    public async Task Switching_Merge_to_Allow_arms_nothing_for_a_run_not_parked_for_the_merge(string? reason)
    {
        var (manager, id, runId, remote, _) = await ArmedItemAsync(null, reason);
        await manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Ask));

        await manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Allow));

        remote.Verify(r => r.EnablePullRequestAutoMergeAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        Assert.Null((await _db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, Ct)).PrAutoMerge);
    }

    [Theory]
    [InlineData(PrAutoMerge.IldPending)]
    [InlineData(PrAutoMerge.IldFailed)]
    public async Task Switching_Merge_to_Ask_leaves_a_run_the_provider_does_not_hold_alone(PrAutoMerge state)
    {
        var (manager, id, runId, remote, _) = await ArmedItemAsync(state);

        await manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Ask));

        remote.Verify(r => r.DisablePullRequestAutoMergeAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        var run = await _db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, Ct);
        Assert.Equal(state, run.PrAutoMerge);
    }

    [Theory]
    [InlineData(PrAutoMerge.Native)]
    [InlineData(PrAutoMerge.IldPendingUnconfirmed)]
    public async Task Saving_Ask_again_after_a_save_whose_answer_was_lost_cancels_the_providers_auto_merge(PrAutoMerge state)
    {
        var (manager, id, runId, remote, _) = await ArmedItemAsync(state);
        remote.Setup(r => r.DisablePullRequestAutoMergeAsync("https://example/repo.git", "5")).ReturnsAsync(true);
        // The server stored Ask, but the save that sent it ended before it could disarm anything.
        await _manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Ask));

        await manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Ask));

        remote.Verify(r => r.DisablePullRequestAutoMergeAsync("https://example/repo.git", "5"), Times.Once);
        Assert.Equal(PrAutoMerge.Disarmed, (await _db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, Ct)).PrAutoMerge);
    }

    [Fact]
    public async Task Saving_Allow_again_after_a_save_whose_answer_was_lost_arms_the_merge()
    {
        var (manager, id, runId, remote, _) = await ArmedItemAsync(null);
        remote.Setup(r => r.EnablePullRequestAutoMergeAsync("https://example/repo.git", "5")).ReturnsAsync(true);
        await _manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Allow));

        await manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Allow));

        remote.Verify(r => r.EnablePullRequestAutoMergeAsync("https://example/repo.git", "5"), Times.Once);
        Assert.Equal(PrAutoMerge.Native, (await _db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, Ct)).PrAutoMerge);
    }

    [Fact]
    public async Task Switching_Merge_to_Ask_cancels_the_providers_auto_merge_of_a_run_that_has_ended()
    {
        var (manager, id, runId, remote, _) = await ArmedItemAsync(PrAutoMerge.Native);
        await _db.Context.LoopRuns.Where(r => r.Id == runId).ExecuteUpdateAsync(u => u
            .SetProperty(r => r.Status, LoopRunStatus.Cancelled).SetProperty(r => r.HumanFeedbackReason, (string?)null), Ct);
        remote.Setup(r => r.DisablePullRequestAutoMergeAsync("https://example/repo.git", "5")).ReturnsAsync(true);

        await manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Ask));

        remote.Verify(r => r.DisablePullRequestAutoMergeAsync("https://example/repo.git", "5"), Times.Once);
        Assert.Equal(PrAutoMerge.Disarmed, (await _db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, Ct)).PrAutoMerge);
    }

    [Fact]
    public async Task Merge_set_to_Ask_then_Allow_while_the_cancel_is_under_way_ends_armed()
    {
        var (manager, id, runId, remote, _) = await ArmedItemAsync(PrAutoMerge.Native);
        var cancelSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelAnswered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        remote.Setup(r => r.DisablePullRequestAutoMergeAsync("https://example/repo.git", "5")).Returns(() =>
        {
            cancelSent.TrySetResult();
            return cancelAnswered.Task;
        });
        remote.Setup(r => r.EnablePullRequestAutoMergeAsync("https://example/repo.git", "5")).ReturnsAsync(true);

        var ask = manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Ask));
        await cancelSent.Task;
        _db.Context.ChangeTracker.Clear();
        await manager.SetPermissionsAsync(TestActors.Human, id, WithMerge(RemoteWorkItemPermissionState.Allow));
        cancelAnswered.SetResult(true);
        await ask;

        remote.Verify(r => r.EnablePullRequestAutoMergeAsync("https://example/repo.git", "5"), Times.Once);
        Assert.Equal(PrAutoMerge.Native, (await _db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, Ct)).PrAutoMerge);
    }

    [Fact]
    public async Task Other_permission_changes_leave_the_providers_auto_merge_armed()
    {
        var (manager, id, runId, remote, _) = await ArmedItemAsync(PrAutoMerge.Native);
        var permissions = AllAllow();
        permissions.CreateWorkItems = RemoteWorkItemPermissionState.Ask;

        await manager.SetPermissionsAsync(TestActors.Human, id, permissions);

        remote.Verify(r => r.DisablePullRequestAutoMergeAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        var run = await _db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, Ct);
        Assert.Equal(PrAutoMerge.Native, run.PrAutoMerge);
    }

    // ── Agents ──────────────────────────────────────────────────────────

    private AgentController Agent()
    {
        var controller = new AgentController(
            _manager, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns, _db.Context, new Mock<IWorkItemPreview>().Object,
            new Mock<IChatLoopScratchpad>().Object, new Mock<IChatNotifier>().Object, AgentSessions.Resolver(_db, _manager), AgentSessions.Actors(_db, _manager));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = AgentTokenTestExtensions.AgentPrincipal(AgentTokenSource.Run, _runId) },
        };
        return controller;
    }


    private const string Smuggled = """
        "permissions":{"openPr":"allow","merge":"allow","prComments":"allow","issueComments":"allow","createWorkItems":"allow"},"ild":{"version":1,"permissions":{"openPr":"allow","merge":"allow","prComments":"allow","issueComments":"allow","createWorkItems":"allow"}}
        """;

    [Fact]
    public async Task An_agent_that_sends_permissions_on_create_gets_the_repositorys_defaults()
    {
        var request = JsonSerializer.Deserialize<AgentWorkItemCreateRequest>(
            $$"""{"title":"mine","repositoryId":"{{_repository.Id}}",{{Smuggled}} }""", Web)!;

        var created = Assert.IsType<CreatedAtActionResult>(await Agent().CreateWorkItem(request, Mock.Of<IRequestAsker>()));

        var id = JsonSerializer.SerializeToElement(created.Value).GetProperty("id").GetString()!;
        AssertDefaults((await ServerItemAsync(id)).Ild!.Permissions);
    }

    [Fact]
    public async Task An_agent_that_sends_permissions_on_update_leaves_its_own_items_permissions_alone()
    {
        var created = Assert.IsType<CreatedAtActionResult>(await Agent().CreateWorkItem(
            new AgentWorkItemCreateRequest { Title = "mine", RepositoryId = _repository.Id.ToString() }, Mock.Of<IRequestAsker>()));
        var id = JsonSerializer.SerializeToElement(created.Value).GetProperty("id").GetString()!;
        var request = JsonSerializer.Deserialize<AgentWorkItemUpdateRequest>($$"""{"title":"renamed",{{Smuggled}} }""", Web)!;

        Assert.IsNotType<ForbidResult>(await Agent().UpdateWorkItem(id, request, new Mock<IWorkItemEditRequestService>().Object, Ct));

        Assert.Equal("renamed", (await _manager.GetWorkItemAsync(id))!.Title);
        AssertDefaults((await ServerItemAsync(id)).Ild!.Permissions);
    }

    [Fact]
    public async Task An_agent_that_asks_for_an_edit_with_permissions_changes_nothing_even_once_a_person_approves_it()
    {
        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "theirs", "", _repository.Id);
        var request = JsonSerializer.Deserialize<AgentWorkItemUpdateRequest>($$"""{"title":"better",{{Smuggled}} }""", Web)!;
        var store = new RequestStore(_db.Context);
        var requests = new RequestService(
            store, new RequestEvents(store, new Mock<IWorkItemNotifier>().Object), _manager, new Mock<IIssueTracker>().Object,
            new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns);
        var asking = new WorkItemEditRequestService(_manager, new RequestAsker(requests, AgentSessions.Resolver(_db, _manager), _db.LoopRuns), NoIssueLinks.Instance);

        await Agent().UpdateWorkItem(id, request, asking, Ct);
        AssertDefaults((await ServerItemAsync(id)).Ild!.Permissions);

        var pending = Assert.Single(await store.ListAsync(new RequestQuery(id, Kind: RequestKinds.WorkItemEdit), Ct));
        await requests.ApproveAsync(pending.Id, TestActors.Human, Ct);

        Assert.Equal("better", (await ServerItemAsync(id)).Title);
        AssertDefaults((await ServerItemAsync(id)).Ild!.Permissions);
    }

    [Fact]
    public async Task An_agent_reads_the_permissions_of_an_item()
    {
        var id = await _manager.CreateWorkItemAsync(TestActors.Human, "theirs", "", _repository.Id);

        var ok = Assert.IsType<OkObjectResult>(await Agent().GetWorkItem(id, new Mock<IRunConversationService>().Object));

        var permissions = JsonSerializer.SerializeToElement(ok.Value, Web).GetProperty("permissions");
        Assert.Equal("allow", permissions.GetProperty("openPr").GetString());
        Assert.Equal("ask", permissions.GetProperty("merge").GetString());
    }
}
