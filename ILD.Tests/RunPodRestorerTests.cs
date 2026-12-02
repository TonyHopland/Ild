using ILD.Api.Controllers;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>A person's request to make a run's lost pod again (ADR-0040): it restores the pod and nothing else.</summary>
public class RunPodRestorerTests
{
    private const string Worktree = "/ild-run/x/repo";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Harness : IDisposable
    {
        public TestDb Db { get; } = new();
        public Mock<IRunHost> Host { get; } = new();
        public Mock<IEventLogService> Events { get; } = new();
        public LoopRun Run { get; }
        public RunPodRestorer Restorer { get; }

        public Harness(LoopRunStatus status = LoopRunStatus.WaitingHuman)
        {
            var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
            var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
            Run = new LoopRun
            {
                Id = Guid.NewGuid(), WorkItemId = "1", LoopTemplateVersionId = version.Id, Status = status,
                WorktreePath = Worktree, StartedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow,
            };
            Db.Context.LoopTemplates.Add(template);
            Db.Context.LoopTemplateVersions.Add(version);
            Db.Context.LoopRuns.Add(Run);
            Db.Context.SaveChanges();
            Host.SetupGet(x => x.Kind).Returns(RunHostKind.Kubernetes);
            Restorer = new RunPodRestorer(Db.LoopRuns, Host.Object, Events.Object, NullLogger<RunPodRestorer>.Instance);
        }

        public void PodGone(string? recovered)
        {
            Host.Setup(h => h.RecoverAsync(Run.Id, It.IsAny<CancellationToken>())).ReturnsAsync(recovered);
            Host.Setup(h => h.GetTerminationAsync(Run.Id, It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(recovered is null ? new RunTermination(RunTerminationKind.PodLost) : null);
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task A_lost_pod_is_made_again_the_event_is_recorded_and_the_run_status_is_unchanged()
    {
        using var h = new Harness();
        h.PodGone("The run pod no longer existed and was made again: all of it is back.");

        var result = await h.Restorer.RestoreAsync(Worktree, Ct);

        Assert.Equal(RunPodRestoreOutcome.Restored, result.Outcome);
        Assert.Contains("all of it is back", result.Message);
        h.Events.Verify(e => e.AppendAsync(h.Run.Id, EventType.RunRecovered, result.Message, null, null, null), Times.Once);
        h.Db.Context.ChangeTracker.Clear();
        Assert.Equal(LoopRunStatus.WaitingHuman, h.Db.Context.LoopRuns.Single(r => r.Id == h.Run.Id).Status);
    }

    [Fact]
    public async Task A_live_pod_is_a_no_op()
    {
        using var h = new Harness();
        h.Host.Setup(h2 => h2.RecoverAsync(h.Run.Id, It.IsAny<CancellationToken>())).ReturnsAsync((string?)null);

        var result = await h.Restorer.RestoreAsync(Worktree, Ct);

        Assert.Equal(RunPodRestoreOutcome.AlreadyPresent, result.Outcome);
        h.Events.Verify(e => e.AppendAsync(It.IsAny<Guid>(), It.IsAny<EventType>(), It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task A_lost_pod_the_host_has_no_record_of_cannot_be_restored()
    {
        using var h = new Harness();
        h.PodGone(null);

        Assert.Equal(RunPodRestoreOutcome.CannotRestore, (await h.Restorer.RestoreAsync(Worktree, Ct)).Outcome);
    }

    [Fact]
    public async Task A_worktree_no_run_holds_is_no_run()
    {
        using var h = new Harness();

        Assert.Equal(RunPodRestoreOutcome.NoRun, (await h.Restorer.RestoreAsync("/elsewhere", Ct)).Outcome);
        Assert.False(await h.Restorer.IsLostAsync("/elsewhere", Ct));
    }

    [Fact]
    public async Task IsLost_reports_a_gone_pod_and_not_a_live_one()
    {
        using var h = new Harness();
        h.PodGone(null);
        Assert.True(await h.Restorer.IsLostAsync(Worktree, Ct));

        h.Host.Setup(x => x.GetTerminationAsync(h.Run.Id, It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>())).ReturnsAsync((RunTermination?)null);
        Assert.False(await h.Restorer.IsLostAsync(Worktree, Ct));
    }

    [Fact]
    public async Task A_lost_container_on_a_host_that_cannot_make_it_again_is_not_reported_lost()
    {
        using var h = new Harness();
        h.Host.SetupGet(x => x.Kind).Returns(RunHostKind.Container);
        h.PodGone(null);

        Assert.False(await h.Restorer.IsLostAsync(Worktree, Ct));
    }

    [Theory]
    [InlineData(RunPodRestoreOutcome.Restored, 200)]
    [InlineData(RunPodRestoreOutcome.AlreadyPresent, 200)]
    [InlineData(RunPodRestoreOutcome.CannotRestore, 409)]
    [InlineData(RunPodRestoreOutcome.NoRun, 404)]
    public async Task The_endpoint_maps_each_outcome(RunPodRestoreOutcome outcome, int status)
    {
        using var db = new TestDb();
        var items = new Mock<IWorkItemManager>();
        items.Setup(m => m.GetWorkItemAsync("1")).ReturnsAsync(new WorkItemView { Id = "1", WorktreePath = Worktree });
        var pods = new Mock<IRunPodRestorer>();
        pods.Setup(p => p.RestoreAsync(Worktree, It.IsAny<CancellationToken>())).ReturnsAsync(new RunPodRestoreResult(outcome, "text"));
        var controller = TestActors.SignedIn(new WorkItemsController(
            items.Object, new Mock<ILoopEngine>().Object, new Mock<IWorkItemPreview>().Object, new Mock<IRepositoryManager>().Object,
            db.LoopRuns, db.Providers, new Mock<IBranchNameOverrideService>().Object,
            ILD.Core.Services.Attachments.AttachmentLimits.FromEnvironment(), NullLogger<WorkItemsController>.Instance));

        var result = await controller.RestorePod("1", pods.Object, Ct);

        Assert.Equal(status, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public async Task The_endpoint_is_not_found_for_an_unknown_work_item_and_bad_request_without_a_worktree()
    {
        using var db = new TestDb();
        var items = new Mock<IWorkItemManager>();
        items.Setup(m => m.GetWorkItemAsync("2")).ReturnsAsync(new WorkItemView { Id = "2", WorktreePath = null });
        var controller = TestActors.SignedIn(new WorkItemsController(
            items.Object, new Mock<ILoopEngine>().Object, new Mock<IWorkItemPreview>().Object, new Mock<IRepositoryManager>().Object,
            db.LoopRuns, db.Providers, new Mock<IBranchNameOverrideService>().Object,
            ILD.Core.Services.Attachments.AttachmentLimits.FromEnvironment(), NullLogger<WorkItemsController>.Instance));
        var pods = new Mock<IRunPodRestorer>();

        Assert.IsType<NotFoundResult>(await controller.RestorePod("1", pods.Object, Ct));
        Assert.IsType<BadRequestObjectResult>(await controller.RestorePod("2", pods.Object, Ct));
        pods.VerifyNoOtherCalls();
    }
}
