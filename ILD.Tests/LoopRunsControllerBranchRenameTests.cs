using System.Security.Claims;
using ILD.Api.Contracts;
using ILD.Api.Controllers;
using ILD.Api.Services;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>The branch endpoint of a run: 400 for a bad name, 409 with the reason, 202 when the rename waits and 200 when it is done.</summary>
public class LoopRunsControllerBranchRenameTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly Mock<IRunBranchRenameService> _rename = new();
    private readonly Mock<IWorkItemManager> _workItems = new();
    private readonly LoopRunsController _controller;
    private readonly LoopRun _run;

    public LoopRunsControllerBranchRenameTests()
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        _db.Context.LoopTemplates.Add(template);
        _db.Context.LoopTemplateVersions.Add(version);
        _run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = "WI-1", LoopTemplateVersionId = version.Id, Status = LoopRunStatus.Running,
            RecoveryPolicy = RecoveryPolicy.AutoResume, BranchName = "old", StartedAt = DateTime.UtcNow,
        };
        _db.Context.LoopRuns.Add(_run);
        _db.Context.SaveChanges();

        _workItems.Setup(w => w.GetWorkItemAsync("WI-1")).ReturnsAsync(new WorkItemView { Id = "WI-1", Title = "T", Description = "D", BranchNameOverride = "old" });
        _controller = new LoopRunsController(Mock.Of<ILoopEngine>(), Mock.Of<IEventLogService>(), _db.LoopRuns,
            new AdapterSessionSnapshotStore(_db.Context), new InteractiveShellSessionService(NullLogger<InteractiveShellSessionService>.Instance, host: LocalRunHost.Shared),
            Mock.Of<IRunReclaimer>(), _workItems.Object, NoPackageFeeds.Resolver, Mock.Of<IRunConversationService>(),
            Mock.Of<ILoopTemplateStore>(), Mock.Of<IGlobalVariableStore>(), Mock.Of<ISchedulerSettingsService>(), null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "tony")], "test")) },
            },
        };
    }

    public void Dispose() => _db.Dispose();

    private void Answer(BranchRenameResult result)
        => _rename.Setup(r => r.RequestAsync(_run.Id, It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(result);

    private Task<IActionResult> Post(string? name) => _controller.RenameBranch(_run.Id.ToString(), new RunBranchRenameRequest { BranchName = name }, _rename.Object);

    [Fact]
    public async Task An_invalid_name_is_a_400()
    {
        Answer(new(BranchRenameOutcome.Invalid, "Branch name cannot contain spaces."));

        Assert.IsType<BadRequestObjectResult>(await Post("a b"));
    }

    [Theory]
    [InlineData(BranchRenameOutcome.NotEligible)]
    [InlineData(BranchRenameOutcome.Taken)]
    [InlineData(BranchRenameOutcome.Dropped)]
    public async Task A_refusal_is_a_409_with_the_reason_and_leaves_the_work_item_alone(BranchRenameOutcome outcome)
    {
        Answer(new(outcome, "because"));

        var conflict = Assert.IsType<ConflictObjectResult>(await Post("new"));

        Assert.Contains("because", conflict.Value!.ToString());
        _workItems.Verify(w => w.UpdateAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>?>(),
            It.IsAny<RemoteAiProviderOverrideMode?>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<bool?>(), It.IsAny<string?>()), Times.Never);
        _workItems.Verify(w => w.SetBranchNameOverrideAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task A_missing_run_is_a_404()
    {
        Answer(new(BranchRenameOutcome.NotFound, "Run not found."));

        Assert.IsType<NotFoundObjectResult>(await Post("new"));
    }

    [Fact]
    public async Task A_rename_that_waits_is_a_202_and_sets_the_work_items_branch_name_too()
    {
        Answer(new(BranchRenameOutcome.Pending, null, "new"));

        var result = Assert.IsType<AcceptedResult>(await Post("new"));

        Assert.NotNull(result.Value);
        _workItems.Verify(w => w.SetBranchNameOverrideAsync(It.IsAny<WorkItemActor>(), "WI-1", "new"), Times.Once);
        // Title and description are not written back: an edit to them made meanwhile would be lost.
        _workItems.Verify(w => w.UpdateAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>?>(),
            It.IsAny<RemoteAiProviderOverrideMode?>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<bool?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task A_rename_that_was_applied_is_a_200()
    {
        Answer(new(BranchRenameOutcome.Applied, "Branch renamed", "new"));

        Assert.IsType<OkObjectResult>(await Post("new"));
    }

    [Fact]
    public async Task A_blank_name_clears_the_work_items_branch_name_back_to_the_generated_one()
    {
        Answer(new(BranchRenameOutcome.Pending, null, "ild/wi-WI-1-run-x"));

        await Post("");

        _workItems.Verify(w => w.SetBranchNameOverrideAsync(It.IsAny<WorkItemActor>(), "WI-1", ""), Times.Once);
    }

    [Fact]
    public async Task The_get_says_whether_the_branch_can_be_renamed_and_why_not()
    {
        _rename.Setup(r => r.StateAsync(_run.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BranchRenameState(new BranchRenameLock(BranchRenameLock.Pushed, "pushed"), "next", "Dropped: x"));

        var ok = Assert.IsType<OkObjectResult>(await _controller.GetBranchRename(_run.Id.ToString(), _rename.Object));

        var text = ok.Value!.ToString()!;
        Assert.Contains("eligible = False", text);
        Assert.Contains("lockedReason = pushed", text);
        Assert.Contains("pendingBranchName = next", text);
        Assert.Contains("lastRenameNote = Dropped: x", text);
        Assert.Contains("lastRenameDropped = True", text);
    }
}
