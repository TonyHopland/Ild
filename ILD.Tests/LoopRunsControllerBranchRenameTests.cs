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

        _controller = new LoopRunsController(Mock.Of<ILoopEngine>(), Mock.Of<IEventLogService>(), _db.LoopRuns,
            new AdapterSessionSnapshotStore(_db.Context), new InteractiveShellSessionService(NullLogger<InteractiveShellSessionService>.Instance, host: LocalRunHost.Shared),
            Mock.Of<IRunReclaimer>(), Mock.Of<IRunDeleter>(), Mock.Of<IWorkItemManager>(), NoPackageFeeds.Resolver, Mock.Of<IRunConversationService>(),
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
        => _rename.Setup(r => r.RequestAsync(_run.Id, It.IsAny<string?>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>())).ReturnsAsync(result);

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
    public async Task A_refusal_is_a_409_with_the_reason(BranchRenameOutcome outcome)
    {
        Answer(new(outcome, "because"));

        var conflict = Assert.IsType<ConflictObjectResult>(await Post("new"));

        Assert.Contains("because", conflict.Value!.ToString());
    }

    [Fact]
    public async Task A_missing_run_is_a_404()
    {
        Answer(new(BranchRenameOutcome.NotFound, "Run not found."));

        Assert.IsType<NotFoundObjectResult>(await Post("new"));
    }

    [Fact]
    public async Task A_rename_that_waits_is_a_202()
    {
        Answer(new(BranchRenameOutcome.Pending, null, "new"));

        Assert.NotNull(Assert.IsType<AcceptedResult>(await Post("new")).Value);
    }

    [Fact]
    public async Task A_rename_that_was_applied_is_a_200()
    {
        Answer(new(BranchRenameOutcome.Applied, "Branch renamed", "new"));

        Assert.IsType<OkObjectResult>(await Post("new"));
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
