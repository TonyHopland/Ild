using ILD.Core.Services.RunHosts.Local;
using ILD.Api.Controllers;
using ILD.Api.Services;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Container;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using Moq;
using System.Text;

namespace ILD.Tests;

public class LoopRunsControllerTests
{
    [Theory]
    [InlineData(RunDeletion.Deleted, typeof(NoContentResult))]
    [InlineData(RunDeletion.FilesLeft, typeof(ConflictObjectResult))]
    [InlineData(RunDeletion.NotFound, typeof(NotFoundResult))]
    public async Task Delete_answers_with_what_became_of_the_run(RunDeletion deletion, Type answer)
    {
        var run = new LoopRun { Id = Guid.NewGuid(), WorkItemId = "wi-1", Status = LoopRunStatus.Completed };
        var store = new Mock<ILoopRunStore>();
        store.Setup(s => s.GetByIdAsync(run.Id)).ReturnsAsync(run);
        var deleter = new Mock<IRunDeleter>();
        deleter.Setup(d => d.DeleteAsync(run, It.IsAny<CancellationToken>())).ReturnsAsync(deletion);

        var controller = BuildController(store, new Mock<IRunReclaimer>(), deleter: deleter.Object);
        var result = await controller.Delete(run.Id.ToString(), new AgentTerminalHolds(), TestContext.Current.CancellationToken);

        Assert.IsType(answer, result);
    }

    [Theory]
    [InlineData(RunDeletion.Deleted)]
    [InlineData(RunDeletion.FilesLeft)]
    public async Task Deleting_a_parked_run_holds_back_what_waited_for_its_terminal_until_the_removal_is_over(RunDeletion deletion)
    {
        var run = new LoopRun { Id = Guid.NewGuid(), WorkItemId = "wi-1", Status = LoopRunStatus.WaitingHuman, WorktreePath = "/tmp/wt/run-a" };
        var holds = new AgentTerminalHolds();
        var terminal = holds.TryOpen(run.Id)!;
        terminal.Ending.Register(terminal.Dispose);
        var waited = 0;
        holds.WhenClosed(run.Id, () => waited++);
        void StillHeld()
        {
            Assert.False(holds.IsOpen(run.Id));
            Assert.Null(holds.TryAdvance(run.Id));
            // Not the refusal of an open terminal: the run is going away, so an answer to it has nowhere to go.
            Assert.Throws<RunBeingRemovedException>(() => holds.AdvanceOrRefuse(run.Id));
            Assert.Null(holds.TryOpen(run.Id));
            Assert.Equal(0, waited);
        }
        var store = new Mock<ILoopRunStore>();
        store.Setup(s => s.GetByIdAsync(run.Id)).ReturnsAsync(run);
        var deleter = new Mock<IRunDeleter>();
        deleter.Setup(d => d.DeleteAsync(run, It.IsAny<CancellationToken>())).Callback(StillHeld).ReturnsAsync(deletion);

        await BuildController(store, new Mock<IRunReclaimer>(), deleter: deleter.Object).Delete(run.Id.ToString(), holds, TestContext.Current.CancellationToken);

        Assert.Equal(1, waited);
        using var advancing = holds.TryAdvance(run.Id);
        Assert.NotNull(advancing);
    }

    [Theory]
    [InlineData(LoopRunStatus.Running)]
    [InlineData(LoopRunStatus.WaitingHuman)]
    public async Task Cleanup_refuses_a_run_that_can_still_be_resumed(LoopRunStatus status)
    {
        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = "wi-1",
            Status = status,
            WorktreePath = "/tmp/wt/run-a",
            BranchName = "ild/wi-1-run-a",
        };
        var store = new Mock<ILoopRunStore>();
        store.Setup(s => s.GetByIdAsync(run.Id)).ReturnsAsync(run);
        var reclaimer = new Mock<IRunReclaimer>();

        var result = await BuildController(store, reclaimer).Cleanup(run.Id.ToString(), new AgentTerminalHolds());

        Assert.IsType<BadRequestObjectResult>(result);
        reclaimer.Verify(r => r.ReclaimLocalStateAsync(It.IsAny<LoopRun>()), Times.Never);
        Assert.Equal("ild/wi-1-run-a", run.BranchName);
    }

    private static LoopRunsController EditorController(LoopRun? run, Mock<IRunHost> host)
    {
        var store = new Mock<ILoopRunStore>();
        if (run is not null)
        {
            store.Setup(s => s.GetByIdAsync(run.Id)).ReturnsAsync(run);
            store.Setup(s => s.GetRunNodesWithNodeAsync(run.Id)).ReturnsAsync([]);
            store.Setup(s => s.GetSessionBindingsAsync(run.Id)).ReturnsAsync([]);
            store.Setup(s => s.GetVariablesAsync(run.Id)).ReturnsAsync([]);
        }
        var snapshots = new Mock<IAdapterSessionSnapshotStore>();
        snapshots.Setup(s => s.ListMetadataForRunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var controller = BuildController(store, new Mock<IRunReclaimer>(), snapshots.Object);
        controller.HttpContext.RequestServices = new ServiceCollection().AddSingleton(host.Object).AddSingleton(host.As<IRunHostOperator>().Object).BuildServiceProvider();
        return controller;
    }

    private static async Task<bool> CanOpenInEditor(LoopRunsController controller, LoopRun run)
    {
        var payload = Assert.IsType<OkObjectResult>(await controller.GetById(run.Id.ToString())).Value!;
        return (bool)payload.GetType().GetProperty("canOpenInEditor")!.GetValue(payload)!;
    }

    private static Mock<IRunHost> EditorHost(RunHostKind kind, bool worktreeExists = true)
    {
        var host = new Mock<IRunHost> { CallBase = true };
        host.SetupGet(h => h.Kind).Returns(kind);
        host.As<IRunHostOperator>().SetupGet(h => h.Kind).Returns(kind);
        host.As<IRunHostOperator>().Setup(h => h.AttachTargetFor(It.IsAny<string?>()))
            .Returns((string? path) => kind == RunHostKind.Container && RunPaths.OwnerOf(path) is { } run ? RunNames.Run(run) : null);
        host.Setup(h => h.DirectoryExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(worktreeExists);
        return host;
    }

    private static LoopRun ContainerRun(LoopRunStatus status = LoopRunStatus.WaitingHuman)
    {
        var id = Guid.NewGuid();
        return new LoopRun { Id = id, WorkItemId = "wi-1", Status = status, WorktreePath = RunPaths.WorkingDirectory(id) };
    }

    private static IRunPodRestorer NotLost => Mock.Of<IRunPodRestorer>();

    [Fact]
    public async Task AgentTerminalOptions_of_an_executing_run_succeed_with_the_reason_and_no_agents()
    {
        var run = ContainerRun(LoopRunStatus.Running);

        var result = await EditorController(run, EditorHost(RunHostKind.Container)).AgentTerminalOptions(run.Id.ToString(), null!);

        var options = Assert.IsType<AgentTerminalOptions>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Empty(options.Agents);
        Assert.Null(options.PreselectedAgentId);
        Assert.Contains("waiting for you or has failed", options.UnavailableReason);
    }

    [Fact]
    public async Task ContainerStats_without_figures_answer_run_pod_lost_when_the_runs_pod_no_longer_exists()
    {
        var run = ContainerRun();
        var pods = new Mock<IRunPodRestorer>();
        pods.Setup(p => p.LostRunAsync(run.WorktreePath!, It.IsAny<CancellationToken>())).ReturnsAsync(run.Id);

        var result = await EditorController(run, EditorHost(RunHostKind.Container)).GetContainerStats(run.Id.ToString(), pods.Object, NullLogger<LoopRunsController>.Instance);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(new RunPodLostResponse(RunTermination.InTab(RunTermination.LostText("pod")), RunPodLostException.Code), conflict.Value);
    }

    [Fact]
    public async Task ContainerStats_on_Kubernetes_look_for_the_lost_pod_once_per_request()
    {
        var run = ContainerRun();
        var host = EditorHost(RunHostKind.Kubernetes);
        var pods = new Mock<IRunPodRestorer>();
        pods.Setup(p => p.LostRunAsync(run.WorktreePath!, It.IsAny<CancellationToken>())).ReturnsAsync(run.Id);

        var result = await EditorController(run, host).GetContainerStats(run.Id.ToString(), pods.Object, NullLogger<LoopRunsController>.Instance);

        Assert.Equal(new RunPodLostResponse(RunTermination.InTab(RunTermination.LostText("pod")), RunPodLostException.Code), Assert.IsType<ConflictObjectResult>(result).Value);
        pods.Verify(p => p.LostRunAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        host.As<IRunHostOperator>().Verify(h => h.GetStatsAsync(run.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ContainerStats_on_Kubernetes_with_the_pod_there_look_for_the_lost_pod_once_and_answer_ok()
    {
        var run = ContainerRun();
        var pods = new Mock<IRunPodRestorer>();

        var result = await EditorController(run, EditorHost(RunHostKind.Kubernetes)).GetContainerStats(run.Id.ToString(), pods.Object, NullLogger<LoopRunsController>.Instance);

        Assert.IsType<OkObjectResult>(result);
        pods.Verify(p => p.LostRunAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ContainerStats_with_figures_never_look_for_a_lost_pod()
    {
        var run = ContainerRun();
        var host = EditorHost(RunHostKind.Container);
        host.As<IRunHostOperator>().Setup(h => h.GetStatsAsync(run.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new ContainerStats(true, CpuCores: 1));
        var pods = new Mock<IRunPodRestorer>();

        var result = await EditorController(run, host).GetContainerStats(run.Id.ToString(), pods.Object, NullLogger<LoopRunsController>.Instance);

        Assert.IsType<OkObjectResult>(result);
        pods.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ContainerStats_report_the_figures_of_a_running_container()
    {
        var run = ContainerRun();
        var host = EditorHost(RunHostKind.Container);
        host.As<IRunHostOperator>().Setup(h => h.GetStatsAsync(run.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContainerStats(true, CpuCores: 1.2, CpuLimitCores: 4, MemoryBytes: 100, MemoryLimitBytes: 200, NetworkRxBytes: 5));

        var result = await EditorController(run, host).GetContainerStats(run.Id.ToString(), NotLost, NullLogger<LoopRunsController>.Instance);

        var payload = Assert.IsType<OkObjectResult>(result).Value!;
        object? Field(string name) => payload.GetType().GetProperty(name)!.GetValue(payload);
        Assert.Equal("running", Field("state"));
        Assert.Equal(1.2, Field("cpuCores"));
        Assert.Equal(4.0, Field("cpuLimitCores"));
        Assert.Equal(100L, Field("memoryBytes"));
        Assert.Equal(5L, Field("networkRxBytes"));
        Assert.Null(Field("diskReadBytes"));
    }

    [Fact]
    public async Task ContainerStats_say_stopped_for_a_container_that_is_not_running()
    {
        var run = ContainerRun();
        var host = EditorHost(RunHostKind.Container);
        host.As<IRunHostOperator>().Setup(h => h.GetStatsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(ContainerStats.NotRunning);

        var result = await EditorController(run, host).GetContainerStats(run.Id.ToString(), NotLost, NullLogger<LoopRunsController>.Instance);

        var payload = Assert.IsType<OkObjectResult>(result).Value!;
        Assert.Equal("stopped", payload.GetType().GetProperty("state")!.GetValue(payload));
    }

    [Theory]
    [InlineData(RunHostKind.Local)]
    [InlineData(RunHostKind.Container)]
    public async Task ContainerStats_are_unsupported_where_the_host_gives_none(RunHostKind kind)
    {
        var run = ContainerRun();
        var host = EditorHost(kind);
        host.As<IRunHostOperator>().Setup(h => h.GetStatsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync((ContainerStats?)null);

        var result = await EditorController(run, host).GetContainerStats(run.Id.ToString(), NotLost, NullLogger<LoopRunsController>.Instance);

        var payload = Assert.IsType<OkObjectResult>(result).Value!;
        Assert.Equal("unsupported", payload.GetType().GetProperty("state")!.GetValue(payload));
    }

    [Fact]
    public async Task ContainerStats_on_Kubernetes_report_the_pods_figures()
    {
        var run = ContainerRun();
        var host = EditorHost(RunHostKind.Kubernetes);
        host.As<IRunHostOperator>().Setup(h => h.GetStatsAsync(run.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new ContainerStats(true, CpuCores: 0.5, MemoryBytes: 100));

        var result = await EditorController(run, host).GetContainerStats(run.Id.ToString(), NotLost, NullLogger<LoopRunsController>.Instance);

        var payload = Assert.IsType<OkObjectResult>(result).Value!;
        Assert.Equal("running", payload.GetType().GetProperty("state")!.GetValue(payload));
        Assert.Equal(0.5, payload.GetType().GetProperty("cpuCores")!.GetValue(payload));
    }

    [Fact]
    public async Task ContainerStats_are_unavailable_when_the_engine_fails()
    {
        var run = ContainerRun();
        var host = EditorHost(RunHostKind.Container);
        host.As<IRunHostOperator>().Setup(h => h.GetStatsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("socket gone"));

        var result = await EditorController(run, host).GetContainerStats(run.Id.ToString(), NotLost, NullLogger<LoopRunsController>.Instance);

        var payload = Assert.IsType<OkObjectResult>(result).Value!;
        Assert.Equal("unavailable", payload.GetType().GetProperty("state")!.GetValue(payload));
    }

    [Fact]
    public async Task ContainerStats_is_not_found_for_an_unknown_run()
    {
        var result = await EditorController(null, EditorHost(RunHostKind.Container)).GetContainerStats(Guid.NewGuid().ToString(), NotLost, NullLogger<LoopRunsController>.Instance);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task OpenInEditor_names_the_run_container_and_its_worktree_after_checking_the_worktree_there()
    {
        var run = ContainerRun();
        var host = EditorHost(RunHostKind.Container);

        var controller = EditorController(run, host);
        Assert.True(await CanOpenInEditor(controller, run));
        var result = await controller.OpenInEditor(run.Id.ToString());

        var payload = Assert.IsType<OkObjectResult>(result).Value!;
        Assert.Equal($"ild-run-{run.Id:N}", payload.GetType().GetProperty("containerName")!.GetValue(payload));
        Assert.Equal($"/ild-run/{run.Id:N}/repo", payload.GetType().GetProperty("folder")!.GetValue(payload));
        host.Verify(h => h.DirectoryExistsAsync(run.WorktreePath!, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OpenInEditor_is_not_found_for_an_unknown_run()
    {
        var result = await EditorController(null, EditorHost(RunHostKind.Container)).OpenInEditor(Guid.NewGuid().ToString());

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task OpenInEditor_refuses_a_run_that_is_still_executing()
    {
        var run = ContainerRun(LoopRunStatus.Running);
        var host = EditorHost(RunHostKind.Container);

        var result = await EditorController(run, host).OpenInEditor(run.Id.ToString());

        Assert.IsType<BadRequestObjectResult>(result);
        host.Verify(h => h.DirectoryExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OpenInEditor_refuses_a_run_whose_worktree_is_gone()
    {
        var run = ContainerRun();

        var result = await EditorController(run, EditorHost(RunHostKind.Container, worktreeExists: false)).OpenInEditor(run.Id.ToString());

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Theory]
    [InlineData(RunHostKind.Local)]
    [InlineData(RunHostKind.Kubernetes)]
    public async Task OpenInEditor_conflicts_on_a_host_without_Docker_or_Podman_containers(RunHostKind kind)
    {
        var run = ContainerRun();
        var host = EditorHost(kind);

        var controller = EditorController(run, host);
        Assert.False(await CanOpenInEditor(controller, run));
        var result = await controller.OpenInEditor(run.Id.ToString());

        Assert.IsType<ConflictObjectResult>(result);
        host.Verify(h => h.DirectoryExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OpenInEditor_conflicts_for_a_worktree_kept_on_this_disk_from_before_the_host_was_switched()
    {
        var run = ContainerRun();
        run.WorktreePath = "/tmp/wt/run-a";

        var result = await EditorController(run, EditorHost(RunHostKind.Container)).OpenInEditor(run.Id.ToString());

        Assert.IsType<ConflictObjectResult>(result);
    }

    private static LoopRunsController BuildController(
        Mock<ILoopRunStore> store, Mock<IRunReclaimer> reclaimer, IAdapterSessionSnapshotStore? snapshots = null, IRequestStore? requests = null,
        IRunDeleter? deleter = null)
    {
        var workItems = new Mock<IWorkItemManager>();
        store.Setup(s => s.GetAgentTerminalUsageAsync(It.IsAny<Guid>())).ReturnsAsync([]);
        var controller = TestActors.SignedIn(new LoopRunsController(new Mock<ILoopEngine>().Object, new Mock<IEventLogService>().Object, store.Object,
            snapshots ?? new Mock<IAdapterSessionSnapshotStore>().Object,
            new InteractiveShellSessionService(NullLogger<InteractiveShellSessionService>.Instance, host: LocalRunHost.Shared),
            reclaimer.Object, deleter ?? Mock.Of<IRunDeleter>(), workItems.Object, NoPackageFeeds.Resolver, new Mock<IRunConversationService>().Object, Mock.Of<ILoopTemplateStore>(), Mock.Of<IGlobalVariableStore>(),
            Mock.Of<ISchedulerSettingsService>(), claudeProjects: TestClaudeProjectFolders.Instance, requests: requests));
        controller.HttpContext.RequestServices = new ServiceCollection().BuildServiceProvider();
        return controller;
    }

    [Fact]
    public async Task A_queued_write_with_no_request_yet_is_reported_held_without_a_request_state()
    {
        var pending = Guid.NewGuid();
        var run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = "wi-1", Status = LoopRunStatus.Running,
            PrCommentQueue = PrCommentQueueJson.Serialize(
            [
                new PrQueuedWrite("w1", PrQueuedWrite.Reply, "1", "a", null, null, DateTime.UtcNow, RequestId: PrQueuedWrite.RequestPending),
                new PrQueuedWrite("w2", PrQueuedWrite.Reply, "2", "b", null, null, DateTime.UtcNow, RequestId: pending),
                new PrQueuedWrite("w3", PrQueuedWrite.Reply, "3", "c", null, null, DateTime.UtcNow, RequestId: Guid.NewGuid()),
                new PrQueuedWrite("w4", PrQueuedWrite.Reply, "4", "d", null, null, DateTime.UtcNow),
            ]),
        };
        var store = new Mock<ILoopRunStore>();
        store.Setup(s => s.GetByIdAsync(run.Id)).ReturnsAsync(run);
        store.Setup(s => s.GetRunNodesWithNodeAsync(run.Id)).ReturnsAsync(Array.Empty<LoopRunNode>());
        store.Setup(s => s.GetSessionBindingsAsync(run.Id)).ReturnsAsync(Array.Empty<LoopRunSessionBinding>());
        store.Setup(s => s.GetVariablesAsync(run.Id)).ReturnsAsync(Array.Empty<LoopRunVariable>());
        var snapshots = new Mock<IAdapterSessionSnapshotStore>();
        snapshots.Setup(s => s.ListMetadataForRunAsync(run.Id, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var requests = new Mock<IRequestStore>();
        requests.Setup(r => r.GetAsync(pending, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Request { Id = pending, State = RequestStates.Pending });

        var result = await BuildController(store, new Mock<IRunReclaimer>(), snapshots.Object, requests.Object).GetById(run.Id.ToString());

        var payload = Assert.IsType<OkObjectResult>(result).Value!;
        var writes = ((System.Collections.IEnumerable)payload.GetType().GetProperty("prQueuedWrites")!.GetValue(payload)!).Cast<object>().ToList();
        object? Field(object item, string name) => item.GetType().GetProperty(name)!.GetValue(item);
        Assert.All([writes[0], writes[2], writes[3]], w => Assert.Null(Field(w, "requestState")));
        Assert.All([writes[0], writes[3]], w => Assert.Null(Field(w, "requestId")));
        Assert.Equal(pending, Field(writes[1], "requestId"));
        Assert.Equal(RequestStates.Pending, Field(writes[1], "requestState"));
        Assert.All([writes[0], writes[1], writes[2]], w => Assert.Equal(true, Field(w, "held")));
        Assert.Equal(false, Field(writes[3], "held"));
    }

    [Fact]
    public async Task Resume_resume_steer_and_retry_of_a_run_whose_worktree_is_on_ilds_disk_say_it_predates_containers_and_start_nothing()
    {
        var run = new LoopRun { Id = Guid.NewGuid(), WorkItemId = "wi-1", Status = LoopRunStatus.Failed, WorktreePath = "/worktrees/ild/old-run" };
        var store = new Mock<ILoopRunStore>();
        store.Setup(s => s.GetByIdAsync(run.Id)).ReturnsAsync(run);
        var engine = new Mock<ILoopEngine>(MockBehavior.Strict);
        using var container = new ContainerRunHost(
            ContainerRunHostOptions.From(name => name switch
            {
                "ILD_API_URL" => "http://ild.example:8080",
                "ILD_CONTAINER_SOCKET" => "/nonexistent.sock",
                "ILD_CONTAINER_RUNNER_IMAGE" => "registry.example/ild-runner:1",
                _ => null,
            }), new ProcessRunner(), NullLogger<ContainerRunHost>.Instance);
        var controller = TestActors.SignedIn(new LoopRunsController(engine.Object, new Mock<IEventLogService>().Object, store.Object,
            new Mock<IAdapterSessionSnapshotStore>().Object,
            new InteractiveShellSessionService(NullLogger<InteractiveShellSessionService>.Instance, host: LocalRunHost.Shared),
            new Mock<IRunReclaimer>().Object, Mock.Of<IRunDeleter>(), new Mock<IWorkItemManager>().Object, NoPackageFeeds.Resolver, new Mock<IRunConversationService>().Object,
            Mock.Of<ILoopTemplateStore>(), Mock.Of<IGlobalVariableStore>(), Mock.Of<ISchedulerSettingsService>(), claudeProjects: TestClaudeProjectFolders.Instance));
        controller.HttpContext.RequestServices = new ServiceCollection().AddSingleton<IRunHost>(new RoutingRunHost(Mock.Of<IRunHost>(), container)).BuildServiceProvider();
        var id = run.Id.ToString();

        foreach (var result in new[]
        {
            await controller.Resume(id),
            await controller.ResumeSteer(id, null),
            await controller.RetryFromNode(id, Guid.NewGuid().ToString()),
        })
        {
            var bad = Assert.IsType<BadRequestObjectResult>(result);
            Assert.Contains(PredatesContainersException.Text, bad.Value!.ToString());
        }

        engine.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetById_includes_available_sessions_for_run()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = new TestDb();
        var run = await SeedRunAsync(db);
        var runId = run.Id;
        var snapshots = new AdapterSessionSnapshotStore(db.Context);
        const string current = "{\"id\":\"ses_current\"}\n{\"n\":1}\n";
        await SessionSnapshotTestSupport.SeedAsync(snapshots, SessionSnapshotKey.ForRun(runId, "OpenCode", "ses_current"), "opencode-json", current, ct);
        await SessionSnapshotTestSupport.SeedAsync(snapshots, SessionSnapshotKey.ForRun(runId, "OpenCode", "ses_old"), "opencode-json", "{\"id\":\"ses_old\"}\n", ct);
        await SetUpdatedAtAsync(db, runId, "ses_current", DateTime.UtcNow.AddMinutes(-5));
        await SetUpdatedAtAsync(db, runId, "ses_old", DateTime.UtcNow.AddMinutes(-20));
        var legacyId = await SessionSnapshotTestSupport.SeedLegacyAsync(
            db.Context, runId, null, "ClaudeCode", "ses_legacy",
            SessionSnapshotTestSupport.LegacyClaudeWrapper("ses_legacy", "{\"type\":\"user\"}"), ct);

        var store = new Mock<ILoopRunStore>();
        store.Setup(s => s.GetByIdAsync(runId)).ReturnsAsync(run);
        store.Setup(s => s.GetRunNodesWithNodeAsync(runId)).ReturnsAsync(Array.Empty<LoopRunNode>());
        store.Setup(s => s.GetSessionBindingsAsync(runId)).ReturnsAsync(new[]
        {
            new LoopRunSessionBinding
            {
                LoopRunId = runId,
                // A binding stores the node type, a snapshot the CLI's adapter name.
                AdapterName = "AI",
                PlaceholderId = "research",
                SessionId = "ses_current",
            },
        });
        store.Setup(s => s.GetVariablesAsync(runId)).ReturnsAsync(Array.Empty<LoopRunVariable>());

        var result = await BuildController(store, new Mock<IRunReclaimer>(), snapshots).GetById(runId.ToString());

        var payload = Assert.IsType<OkObjectResult>(result).Value!;
        var sessions = (System.Collections.IEnumerable)payload.GetType().GetProperty("availableSessions")!.GetValue(payload)!;
        var items = sessions.Cast<object>().ToList();
        object? Field(object item, string name) => item.GetType().GetProperty(name)!.GetValue(item);
        // Newest first by UpdatedAt, falling back to CreatedAt for a row never updated.
        Assert.Equal(new[] { "ses_legacy", "ses_current", "ses_old" }, items.Select(i => (string)Field(i, "sessionId")!));

        var currentItem = items[1];
        Assert.Equal("OpenCode", Field(currentItem, "adapterName"));
        Assert.Equal(true, Field(currentItem, "isCurrent"));
        Assert.Equal("research", Field(currentItem, "name"));
        Assert.NotNull(Field(currentItem, "createdAt"));
        Assert.NotNull(Field(currentItem, "updatedAt"));
        Assert.Equal("opencode-json", Field(currentItem, "format"));
        Assert.Equal((long)Encoding.UTF8.GetByteCount(current), Convert.ToInt64(Field(currentItem, "byteLength")));
        Assert.Equal(2, Convert.ToInt32(Field(currentItem, "eventCount")));
        Assert.Equal(false, Field(items[2], "isCurrent"));

        var legacy = items[0];
        Assert.Equal("ClaudeCode", Field(legacy, "adapterName"));
        Assert.Null(Field(legacy, "format"));
        Assert.Null(Field(legacy, "byteLength"));
        Assert.Null(Field(legacy, "eventCount"));
        Assert.NotNull(await SessionSnapshotTestSupport.ReadLegacySessionJsonAsync(db.Fresh(), legacyId, ct));
    }

    private static async Task<LoopRun> SeedRunAsync(TestDb db)
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = $"template-{Guid.NewGuid():N}" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = Guid.NewGuid().ToString(),
            LoopTemplateVersionId = version.Id,
            Status = LoopRunStatus.Running,
            RecoveryPolicy = RecoveryPolicy.AutoResume,
            CreatedAt = DateTime.UtcNow,
            StartedAt = DateTime.UtcNow,
        };
        db.Context.LoopTemplates.Add(template);
        db.Context.LoopTemplateVersions.Add(version);
        db.Context.LoopRuns.Add(run);
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        return run;
    }

    private static Task SetUpdatedAtAsync(TestDb db, Guid runId, string sessionId, DateTime updatedAt)
        => db.Context.AdapterSessionSnapshots
            .Where(s => s.LoopRunId == runId && s.SessionId == sessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.UpdatedAt, updatedAt), TestContext.Current.CancellationToken);

    [Theory]
    // The UI has to say WHY a run is parked — a provider interruption offers a
    // different Resume than a human's Halt — and the only place that is recorded
    // is the run's own halt reason. Inferring it from the node rows cannot work:
    // a human's Halt also ends its node Interrupted with an error.
    [InlineData(HaltReason.Throttled, "Throttled")]
    [InlineData(HaltReason.Shutdown, "Shutdown")]
    [InlineData(null, null)]
    public async Task GetById_projects_the_halt_reason(HaltReason? haltReason, string? expected)
    {
        var runId = Guid.NewGuid();
        var run = new LoopRun
        {
            Id = runId,
            WorkItemId = "wi-1",
            Status = LoopRunStatus.WaitingHuman,
            IsHalted = true,
            HaltReason = haltReason,
        };

        var store = new Mock<ILoopRunStore>();
        store.Setup(s => s.GetByIdAsync(runId)).ReturnsAsync(run);
        store.Setup(s => s.GetRunNodesWithNodeAsync(runId)).ReturnsAsync(Array.Empty<LoopRunNode>());
        store.Setup(s => s.GetSessionBindingsAsync(runId)).ReturnsAsync(Array.Empty<LoopRunSessionBinding>());
        store.Setup(s => s.GetVariablesAsync(runId)).ReturnsAsync(Array.Empty<LoopRunVariable>());

        using var db = new TestDb();

        var result = await BuildController(store, new Mock<IRunReclaimer>(), new AdapterSessionSnapshotStore(db.Context)).GetById(runId.ToString());

        var payload = Assert.IsType<OkObjectResult>(result).Value!;
        Assert.Equal(expected, payload.GetType().GetProperty("haltReason")!.GetValue(payload));
    }

    [Fact]
    public async Task GetById_counts_what_Open_agent_used_in_the_totals_and_says_that_part()
    {
        var run = new LoopRun { Id = Guid.NewGuid(), WorkItemId = "wi-1", Status = LoopRunStatus.WaitingHuman };
        var store = new Mock<ILoopRunStore>();
        store.Setup(s => s.GetByIdAsync(run.Id)).ReturnsAsync(run);
        store.Setup(s => s.GetRunNodesWithNodeAsync(run.Id))
            .ReturnsAsync([new LoopRunNode { Id = Guid.NewGuid(), LoopRunId = run.Id, InputTokens = 100, OutputTokens = 10, CostUsd = 1m }]);
        store.Setup(s => s.GetSessionBindingsAsync(run.Id)).ReturnsAsync(Array.Empty<LoopRunSessionBinding>());
        store.Setup(s => s.GetVariablesAsync(run.Id)).ReturnsAsync(Array.Empty<LoopRunVariable>());
        using var db = new TestDb();
        var controller = BuildController(store, new Mock<IRunReclaimer>(), new AdapterSessionSnapshotStore(db.Context));
        // After the controller, whose setup says no terminal used anything.
        store.Setup(s => s.GetAgentTerminalUsageAsync(run.Id))
            .ReturnsAsync([new AgentTerminalUsage { AgentName = "a", InputTokens = 5, OutputTokens = 7, CostUsd = 0.5m }]);

        var payload = Assert.IsType<OkObjectResult>(await controller.GetById(run.Id.ToString())).Value!;

        object? Value(string name) => payload.GetType().GetProperty(name)!.GetValue(payload);
        Assert.Equal((105L, 17L, 1.5m), ((long)Value("totalInputTokens")!, (long)Value("totalOutputTokens")!, (decimal)Value("totalCostUsd")!));
        Assert.Equal(
            [new AgentTerminalUsageTotals("a", 5, 7, 0.5m)],
            (IReadOnlyList<AgentTerminalUsageTotals>)Value("agentTerminalUsage")!);
    }

    [Fact]
    public async Task GetAll_projects_the_halt_reason()
    {
        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = "wi-1",
            Status = LoopRunStatus.WaitingHuman,
            IsHalted = true,
            HaltReason = HaltReason.Throttled,
            RunNodes = new List<LoopRunNode>(),
        };
        var store = new Mock<ILoopRunStore>();
        store.Setup(s => s.GetAllAsync(0, 100)).ReturnsAsync(new[] { run });

        var result = await BuildController(store, new Mock<IRunReclaimer>()).GetAll();

        var payload = (System.Collections.IEnumerable)Assert.IsType<OkObjectResult>(result).Value!;
        var item = Assert.Single(payload.Cast<object>());
        Assert.Equal("Throttled", item.GetType().GetProperty("haltReason")!.GetValue(item));
    }
}
