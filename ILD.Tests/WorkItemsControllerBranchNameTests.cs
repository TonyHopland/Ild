using ILD.Tests.Fakes;
using ILD.Core.Services.RunHosts.Local;
using ILD.Api.Contracts;
using ILD.Api.Controllers;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>
/// The custom branch name reaches git verbatim — as a branch and, through the
/// worktree root, as a directory — so an illegal one is refused at the API on
/// both the way in and every edit after. Editing is how a human clears a branch
/// conflict, which makes the edit path a first-class way to introduce a bad
/// name, not an afterthought.
///
/// A name that is merely <em>taken</em> is a different matter and deliberately
/// not tested here: it never blocks a save. See
/// <see cref="BranchNameOverrideServiceTests"/>.
///
/// The base branch — the ref a run is built from — goes through the same rules
/// on the same two paths, so it is covered here too. Whether it actually exists
/// on origin is not an API question: that is settled at run start, where it
/// fails the Start node (see <see cref="StartNodeExecutorTests"/>).
/// </summary>
public class WorkItemsControllerBranchNameTests
{
    public static TheoryData<string, string, string?> IllegalNames => new()
    {
        { "branch", "feature foo", null },
        { "base", "release 1.0", "Base branch" },
    };

    public static TheoryData<string, string, string> LegalNames => new()
    {
        { "branch", "  feature/foo  ", "feature/foo" },
        { "base", "  release/1.0  ", "release/1.0" },
    };

    public static TheoryData<string> FieldNames => new() { "branch", "base" };

    [Theory]
    [MemberData(nameof(IllegalNames))]
    public async Task Create_rejects_an_illegal_name(string field, string illegal, string? errorNames)
    {
        var (controller, _, db, repoId) = Setup();
        using var _db = db;

        var result = await controller.Create(Request(field, repoId, illegal));

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        // Reporting a base branch as "Branch name cannot contain spaces." would point the
        // human at the wrong one of the two fields.
        if (errorNames is not null) Assert.Contains(errorNames, Read(bad.Value!, "error"));
    }

    [Theory]
    [MemberData(nameof(LegalNames))]
    public async Task Create_accepts_and_persists_a_legal_name(string field, string legalInput, string legalStored)
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _db = db;

        var result = await controller.Create(Request(field, repoId, legalInput));

        var created = Assert.IsType<CreatedAtActionResult>(result);
        var id = Assert.IsType<WorkItemView>(created.Value).Id;
        Assert.Equal(legalStored, Stored(field, (await mgr.GetWorkItemAsync(id))!));
    }

    [Fact]
    public async Task Create_persists_use_existing_branch_with_a_branch_name()
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _db = db;
        var request = Request("branch", repoId, "Planning");
        request.UseExistingBranch = true;

        var result = await controller.Create(request);

        var id = Assert.IsType<WorkItemView>(Assert.IsType<CreatedAtActionResult>(result).Value).Id;
        var stored = (await mgr.GetWorkItemAsync(id))!;
        Assert.Equal("Planning", stored.BranchNameOverride);
        Assert.True(stored.UseExistingBranch);
    }

    [Fact]
    public async Task Create_rejects_use_existing_branch_without_a_branch_name()
    {
        var (controller, _, db, repoId) = Setup();
        using var _db = db;
        var request = Request("base", repoId, "release/1.0");
        request.UseExistingBranch = true;

        var bad = Assert.IsType<BadRequestObjectResult>(await controller.Create(request));

        Assert.Contains("useExistingBranch needs a branchNameOverride", Read(bad.Value!, "error"));
    }

    [Fact]
    public async Task Update_accepts_use_existing_branch_when_the_item_already_has_a_branch_name()
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _db = db;
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "t", "", repoId, null, false, branchNameOverride: "Planning");

        var result = await controller.Update(id, new WorkItemCreateRequest { Title = "t", UseExistingBranch = true });

        Assert.IsType<OkObjectResult>(result);
        Assert.True((await mgr.GetWorkItemAsync(id))!.UseExistingBranch);
    }

    [Fact]
    public async Task Update_rejects_use_existing_branch_when_there_is_no_branch_name_at_all()
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _db = db;
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "t", "", repoId);

        var result = await controller.Update(id, new WorkItemCreateRequest { Title = "t", UseExistingBranch = true });

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.False((await mgr.GetWorkItemAsync(id))!.UseExistingBranch);
    }

    [Fact]
    public async Task Create_keeps_the_ai_provider_override_it_is_sent()
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _db = db;
        var provider = Guid.NewGuid();
        db.Context.AiProviders.Add(new AiProvider { Id = provider, Name = "p", Type = "claude-code", Model = "m" });
        db.Context.SaveChanges();

        var result = await controller.Create(new WorkItemCreateBody
        {
            Title = "t",
            RepositoryId = repoId.ToString(),
            AiProviderOverride = "OverrideAll",
            AiProviderOverrideId = provider.ToString(),
        });

        var id = Assert.IsType<WorkItemView>(Assert.IsType<CreatedAtActionResult>(result).Value).Id;
        var stored = (await mgr.GetWorkItemAsync(id))!;
        Assert.Equal(provider, stored.AiProviderOverrideId);
    }


    [Fact]
    public async Task Create_gives_the_item_the_permissions_it_is_sent()
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _db = db;
        var request = Request("branch", repoId, "feature/foo");
        request.BranchNameOverride = null;
        request.Permissions = new WorkItemPermissionsRequest
        {
            OpenPr = RemoteWorkItemPermissionState.Ask,
            Merge = RemoteWorkItemPermissionState.Allow,
            PrComments = RemoteWorkItemPermissionState.Ask,
            IssueComments = RemoteWorkItemPermissionState.Allow,
            CreateWorkItems = RemoteWorkItemPermissionState.Allow,
        };

        var result = await controller.Create(request);

        var id = Assert.IsType<WorkItemView>(Assert.IsType<CreatedAtActionResult>(result).Value).Id;
        var stored = (await mgr.GetWorkItemAsync(id))!.Permissions!;
        Assert.Equal(RemoteWorkItemPermissionState.Ask, stored.OpenPr);
        Assert.Equal(RemoteWorkItemPermissionState.Allow, stored.Merge);
        Assert.Equal(RemoteWorkItemPermissionState.Ask, stored.PrComments);
        Assert.Equal(RemoteWorkItemPermissionState.Allow, stored.IssueComments);
        Assert.Equal(RemoteWorkItemPermissionState.Allow, stored.CreateWorkItems);
    }

    [Fact]
    public async Task Create_without_permissions_gives_the_item_the_repository_defaults()
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _db = db;
        var request = Request("branch", repoId, "feature/foo");
        request.BranchNameOverride = null;

        var result = await controller.Create(request);

        var id = Assert.IsType<WorkItemView>(Assert.IsType<CreatedAtActionResult>(result).Value).Id;
        var stored = (await mgr.GetWorkItemAsync(id))!.Permissions!;
        Assert.Equal(RemoteWorkItemPermissionState.Allow, stored.OpenPr);
        Assert.Equal(RemoteWorkItemPermissionState.Ask, stored.Merge);
    }

    [Fact]
    public async Task Create_refuses_incomplete_permissions()
    {
        var (controller, _, db, repoId) = Setup();
        using var _db = db;
        var request = Request("branch", repoId, "feature/foo");
        request.BranchNameOverride = null;
        request.Permissions = new WorkItemPermissionsRequest { Merge = RemoteWorkItemPermissionState.Allow };

        var bad = Assert.IsType<BadRequestObjectResult>(await controller.Create(request));

        Assert.Contains("all required", Read(bad.Value!, "error"));
    }
    [Theory]
    [MemberData(nameof(FieldNames))]
    public async Task Update_rejects_an_illegal_name(string field)
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _db = db;
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "t", "", repoId);

        var result = await controller.Update(id, Request(field, repoId, "../escape"));

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null(Stored(field, (await mgr.GetWorkItemAsync(id))!));
    }

    [Theory]
    [MemberData(nameof(FieldNames))]
    public async Task Update_clears_the_name_when_sent_blank(string field)
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _db = db;
        var id = field == "branch"
            ? await mgr.CreateWorkItemAsync(TestActors.Human, "t", "", repoId, null, false, branchNameOverride: "feature/foo")
            : await mgr.CreateWorkItemAsync(TestActors.Human, "t", "", repoId, null, false, baseBranchOverride: "release/1.0");

        var result = await controller.Update(id, Request(field, repoId, ""));

        Assert.IsType<OkObjectResult>(result);
        Assert.Null(Stored(field, (await mgr.GetWorkItemAsync(id))!));
    }

    [Fact]
    public async Task Branch_name_check_reports_a_conflict_as_a_warning_not_an_error()
    {
        var (controller, _, db, repoId) = Setup(
            new BranchNameVerdict(null, "Branch `feature/foo` already exists on origin."));
        using var _db = db;

        var result = Assert.IsType<OkObjectResult>(
            await controller.CheckBranchName("feature/foo", repoId.ToString(), null, false, CancellationToken.None));
        var payload = result.Value!;
        Assert.Null(Read(payload, "error"));
        Assert.Contains("already exists on origin", Read(payload, "warning"));
    }

    private static WorkItemCreateBody Request(string field, Guid repoId, string value) => new()
    {
        Title = "t",
        RepositoryId = repoId.ToString(),
        BranchNameOverride = field == "branch" ? value : null,
        BaseBranchOverride = field == "base" ? value : null,
    };

    private static string? Stored(string field, WorkItemView view)
        => field == "branch" ? view.BranchNameOverride : view.BaseBranchOverride;

    private static string? Read(object payload, string property)
        => payload.GetType().GetProperty(property)!.GetValue(payload) as string;

    private static (WorkItemsController controller, WorkItemManager mgr, TestDb db, Guid repoId) Setup(
        BranchNameVerdict? verdict = null)
    {
        var db = new TestDb();
        var remote = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        var repo = new Repository { Id = Guid.NewGuid(), Name = "repo", RemoteProviderId = remote.Id, CloneUrl = "https://example/repo.git" };
        db.Context.RemoteProviders.Add(remote);
        db.Context.Repositories.Add(repo);
        db.Context.SaveChanges();

        var eventLog = new Mock<IEventLogService>();
        eventLog.Setup(e => e.AppendAsync(It.IsAny<Guid>(), It.IsAny<EventType>(), It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .ReturnsAsync(1L);

        var mgr = new WorkItemManager(
            new Mock<IRepositoryManager>().Object,
            db.Providers,
            eventLog.Object,
            db.LoopRuns,
            db.ServerClient,
            db.ServerOptions, TestActors.Instance,
            engine: new Mock<ILoopEngine>().Object, runHost: LocalRunHost.Shared, issueLinks: NoIssueLinks.Instance);

        var branchNames = new Mock<IBranchNameOverrideService>();
        branchNames.Setup(b => b.InspectAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(verdict ?? BranchNameVerdict.Usable);

        var controller = TestActors.SignedIn(new WorkItemsController(
            mgr,
            new Mock<ILoopEngine>().Object,
            new Mock<IWorkItemPreview>().Object,
            new Mock<IRepositoryManager>().Object,
            db.LoopRuns,
            db.Providers,
            branchNames.Object,
            ILD.Core.Services.Attachments.AttachmentLimits.FromEnvironment(),
            NullLogger<WorkItemsController>.Instance));

        return (controller, mgr, db, repo.Id);
    }
}
