using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Entities;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using System.Text.Json;

namespace ILD.Tests;

public class WorkItemManagerTests
{
    private static Guid SeedLoopRun(TestDb db, string workItemId)
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t", RecoveryPolicy = RecoveryPolicy.AutoResume };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        db.Context.LoopTemplates.Add(template);
        db.Context.LoopTemplateVersions.Add(version);
        var runId = Guid.NewGuid();
        db.Context.LoopRuns.Add(new LoopRun
        {
            Id = runId,
            WorkItemId = workItemId,
            LoopTemplateVersionId = version.Id,
            RecoveryPolicy = RecoveryPolicy.AutoResume,
            Status = LoopRunStatus.Running,
        });
        db.Context.SaveChanges();
        return runId;
    }

    private static (Guid runId, Guid versionId) SeedRunWithVersion(TestDb db, string workItemId)
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t", RecoveryPolicy = RecoveryPolicy.AutoResume };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        db.Context.LoopTemplates.Add(template);
        db.Context.LoopTemplateVersions.Add(version);
        var runId = Guid.NewGuid();
        db.Context.LoopRuns.Add(new LoopRun
        {
            Id = runId,
            WorkItemId = workItemId,
            LoopTemplateVersionId = version.Id,
            RecoveryPolicy = RecoveryPolicy.AutoResume,
            Status = LoopRunStatus.Running,
            StartedAt = DateTime.UtcNow,
        });
        db.Context.SaveChanges();
        return (runId, version.Id);
    }

    /// <param name="server">
    /// A WorkItemServer harness to attach to instead of standing up a fresh
    /// one — for tests that outlive the ILD-local database.
    /// </param>
    private static (WorkItemManager mgr, TestDb db, Guid repoId, Mock<IRepositoryManager> repoMgr, Mock<IEventLogService> eventLog) Setup(
        FakeWorkItemServerHarness? server = null)
        => SetupCore(out _, server: server);

    private static (WorkItemManager mgr, TestDb db, Guid repoId, Mock<IRepositoryManager> repoMgr, Mock<IEventLogService> eventLog) SetupWithEngine(out Mock<ILoopEngine> engine)
        => SetupCore(out engine);

    private static (WorkItemManager mgr, TestDb db, Guid repoId, Mock<IRepositoryManager> repoMgr, Mock<IEventLogService> eventLog) SetupCore(out Mock<ILoopEngine> engine, Mock<IRemoteProvider>? remoteProvider = null, FakeWorkItemServerHarness? server = null, RunPreparations? runPreparations = null, Func<TestDb, IRequestEvents>? requestEvents = null, AgentTerminalHolds? terminals = null, IWorkItemClaims? claims = null)
    {
        var db = new TestDb(server);
        var remote = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        var repo = new Repository { Id = Guid.NewGuid(), Name = "repo", RemoteProviderId = remote.Id, CloneUrl = "https://example/repo.git" };
        db.Context.RemoteProviders.Add(remote);
        db.Context.Repositories.Add(repo);
        db.Context.SaveChanges();
        var repoMgr = new Mock<IRepositoryManager>();
        var eventLog = new Mock<IEventLogService>();
        eventLog.Setup(e => e.AppendAsync(It.IsAny<Guid>(), It.IsAny<EventType>(), It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .ReturnsAsync(1L);
        engine = new Mock<ILoopEngine>();
        return (new WorkItemManagerBuilder(db)
        {
            RepoManager = repoMgr.Object,
            EventLog = eventLog.Object,
            Engine = engine.Object,
            RemoteProvider = remoteProvider?.Object,
            RunPreparations = runPreparations,
            RequestEvents = requestEvents?.Invoke(db),
            TerminalHolds = terminals,
            Claims = claims,
        }.Build(), db, repo.Id, repoMgr, eventLog);
    }

    // Park a work item at a PR node awaiting merge: a run waiting on a person,
    // carrying the PR URL + branch, plus a WaitingHuman run node so the OnSuccess
    // continuation has a node to answer. The CloneUrl is fixed by SetupCore.
    private const string MergeRepoCloneUrl = "https://example/repo.git";

    private static (string workItemId, Guid runId, Guid runNodeId) SeedPrAwaitingMerge(
        WorkItemManager mgr, TestDb db, Guid repoId, string prUrl, string branchName,
        LoopRunStatus status = LoopRunStatus.WaitingHuman, params string[] wiredEdges)
    {
        var lt = new LoopTemplate { Id = Guid.NewGuid(), Name = "pr" };
        var ltv = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = lt.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        db.Context.LoopTemplates.Add(lt);
        db.Context.LoopTemplateVersions.Add(ltv);
        db.Context.SaveChanges();

        var id = mgr.CreateWorkItemAsync(TestActors.Human, "merge me", "", repoId).GetAwaiter().GetResult();
        var runId = Guid.NewGuid();
        var prNodeId = Guid.NewGuid();
        db.Context.LoopRuns.Add(new LoopRun
        {
            Id = runId,
            WorkItemId = id,
            LoopTemplateVersionId = ltv.Id,
            Status = status,
            StartedAt = DateTime.UtcNow,
            CurrentNodeId = prNodeId,
            PrUrl = prUrl,
            BranchName = branchName,
        });
        db.Context.LoopNodes.Add(new LoopNode
        {
            Id = prNodeId,
            LoopTemplateVersionId = ltv.Id,
            NodeType = NodeType.PR,
            Label = "pr",
        });
        var runNodeId = Guid.NewGuid();
        db.Context.LoopRunNodes.Add(new LoopRunNode
        {
            Id = runNodeId,
            LoopRunId = runId,
            LoopNodeId = prNodeId,
            Status = LoopRunNodeStatus.WaitingHuman,
        });
        foreach (var edge in wiredEdges)
        {
            var targetId = Guid.NewGuid();
            db.Context.LoopNodes.Add(new LoopNode { Id = targetId, LoopTemplateVersionId = ltv.Id, NodeType = NodeType.AI, Label = "next" });
            var standard = edge == nameof(EdgeType.OnSuccess);
            db.Context.LoopNodeEdges.Add(new LoopNodeEdge
            {
                Id = Guid.NewGuid(), SourceNodeId = prNodeId, TargetNodeId = targetId,
                EdgeType = standard ? EdgeType.OnSuccess : EdgeType.Custom, Name = standard ? null : edge,
            });
        }
        db.Context.SaveChanges();
        db.Server.PutFromBeforeClaimsAsync(id, RemoteWorkItemStatus.Running).GetAwaiter().GetResult();
        mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.HumanFeedback, HumanFeedbackReasons.PrAwaitingMerge,
            currentLoopRunId: runId).GetAwaiter().GetResult();
        return (id, runId, runNodeId);
    }

    [Fact]
    public async Task PreparingContainer_shows_only_while_the_item_is_running_and_its_container_is_being_made()
    {
        var preparations = new RunPreparations();
        var (mgr, db, repoId, _, _) = SetupCore(out _, runPreparations: preparations);
        using var dbScope = db;
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        await mgr.MoveAsync(TestActors.Human, id, RemoteWorkItemStatus.Ready);
        SeedLoopRun(db, id);
        await db.Server.PutFromBeforeClaimsAsync(id, RemoteWorkItemStatus.Ready);

        preparations.Begin(id);
        Assert.False((await mgr.GetWorkItemAsync(id))!.PreparingContainer, "a Ready item is not preparing");

        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.Running);
        Assert.True((await mgr.GetWorkItemAsync(id))!.PreparingContainer);

        preparations.End(id);
        Assert.False((await mgr.GetWorkItemAsync(id))!.PreparingContainer);
    }

    [Fact]
    public async Task CreateWorkItem_lands_in_WorkQueue_when_repo_default_is_WorkQueue()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var repo = await db.Context.Repositories.FindAsync([repoId], TestContext.Current.CancellationToken);
        repo!.DefaultIntakeStatus = WorkItemStatus.WorkQueue;
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "title", "desc", repoId);

        var wi = await mgr.GetWorkItemAsync(id);
        Assert.Equal(RemoteWorkItemStatus.WorkQueue, wi!.Status);
    }

    [Fact]
    public async Task CreateWorkItem_lands_in_Backlog_when_repo_default_is_Backlog()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var repo = await db.Context.Repositories.FindAsync([repoId], TestContext.Current.CancellationToken);
        repo!.DefaultIntakeStatus = WorkItemStatus.Backlog;
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "title", "desc", repoId);

        var wi = await mgr.GetWorkItemAsync(id);
        Assert.Equal(RemoteWorkItemStatus.Backlog, wi!.Status);
    }

    [Fact]
    public async Task UpdateAsync_persists_title_and_description_and_touches_UpdatedAt()
    {
        var clock = new TestClock(new DateTime(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc));
        using var server = new FakeWorkItemServerHarness(clock);
        var (mgr, db, repoId, _, _) = Setup(server);
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "orig", "origdesc", repoId);
        var before = (await mgr.GetWorkItemAsync(id))!.UpdatedAt;
        clock.Now = clock.Now.AddMinutes(1);

        var ok = await mgr.UpdateAsync(TestActors.Human, id, "new title", "new desc");
        Assert.True(ok);

        var reloaded = await mgr.GetWorkItemAsync(id);
        Assert.Equal("new title", reloaded!.Title);
        Assert.Equal("new desc", reloaded.Description);
        Assert.NotEqual(before, reloaded.UpdatedAt);
    }

    [Fact]
    public async Task UpdateAsync_returns_false_for_unknown_id()
    {
        var (mgr, db, _, _, _) = Setup();
        using var _ = db;

        Assert.False((await mgr.UpdateAsync(TestActors.Human, Guid.NewGuid().ToString(), "t", "d")));
    }

    [Fact]
    public async Task UpdateAsync_notifies_state_change_so_clients_refresh_the_card_live()
    {
        var db = new TestDb();
        using var _ = db;
        var remote = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        var repo = new Repository { Id = Guid.NewGuid(), Name = "repo", RemoteProviderId = remote.Id, CloneUrl = "https://example/repo.git", DefaultIntakeStatus = WorkItemStatus.WorkQueue };
        db.Context.RemoteProviders.Add(remote);
        db.Context.Repositories.Add(repo);
        db.Context.SaveChanges();
        var repoMgr = new Mock<IRepositoryManager>();
        var eventLog = new Mock<IEventLogService>();
        var notifier = new Mock<IWorkItemNotifier>();
        var mgr = new WorkItemManagerBuilder(db)
        {
            RepoManager = repoMgr.Object,
            EventLog = eventLog.Object,
            Notifier = notifier.Object,
        }.Build();

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "orig", "origdesc", repo.Id);
        notifier.Invocations.Clear();

        var ok = await mgr.UpdateAsync(TestActors.Human, id, "new title", "new desc");
        Assert.True(ok);

        // An edit keeps the status, so old and new are both the current status.
        // The Taskboard's WorkItemStateChanged handler re-fetches the item, which
        // is what surfaces the new title/description without a page refresh. This
        // is the AI/MCP edit path the bug report was about.
        notifier.Verify(n => n.WorkItemStateChangedAsync(id, RemoteWorkItemStatus.WorkQueue, RemoteWorkItemStatus.WorkQueue), Times.Once);
    }

    [Fact]
    public async Task UpdateAsync_does_not_notify_for_unknown_id()
    {
        var db = new TestDb();
        using var _ = db;
        var remote = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        var repo = new Repository { Id = Guid.NewGuid(), Name = "repo", RemoteProviderId = remote.Id, CloneUrl = "https://example/repo.git" };
        db.Context.RemoteProviders.Add(remote);
        db.Context.Repositories.Add(repo);
        db.Context.SaveChanges();
        var repoMgr = new Mock<IRepositoryManager>();
        var eventLog = new Mock<IEventLogService>();
        var notifier = new Mock<IWorkItemNotifier>();
        var mgr = new WorkItemManagerBuilder(db)
        {
            RepoManager = repoMgr.Object,
            EventLog = eventLog.Object,
            Notifier = notifier.Object,
        }.Build();

        var ok = await mgr.UpdateAsync(TestActors.Human, Guid.NewGuid().ToString(), "t", "d");
        Assert.False(ok);

        // A no-op update (item gone) must not broadcast — a phantom refresh would
        // make clients re-fetch an item that does not exist.
        notifier.Verify(n => n.WorkItemStateChangedAsync(It.IsAny<string>(), It.IsAny<RemoteWorkItemStatus>(), It.IsAny<RemoteWorkItemStatus>()), Times.Never);
    }

    [Fact]
    public async Task Moving_to_Ready_succeeds_after_the_dependency_is_marked_done()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var dep = await mgr.CreateWorkItemAsync(TestActors.Human, "dep", "", repoId);
        var child = await mgr.CreateWorkItemAsync(TestActors.Human, "child", "", repoId);
        await mgr.AddDependencyAsync(TestActors.Human, child, dep);

        var depRunId = SeedLoopRun(db, dep);
        var depRun = await db.Context.LoopRuns.FindAsync([depRunId], TestContext.Current.CancellationToken);
        depRun!.Status = LoopRunStatus.Failed;
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        await mgr.CleanupToDoneAsync(TestActors.Human, dep);

        Assert.True(await mgr.MoveAsync(TestActors.Human, child, RemoteWorkItemStatus.Ready));
    }

    [Fact]
    public async Task A_dependency_going_Done_announces_the_Work_queue_items_it_made_Ready()
    {
        var db = new TestDb();
        using var _ = db;
        var remote = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        var repo = new Repository { Id = Guid.NewGuid(), Name = "repo", RemoteProviderId = remote.Id, CloneUrl = "https://example/repo.git" };
        db.Context.RemoteProviders.Add(remote);
        db.Context.Repositories.Add(repo);
        db.Context.SaveChanges();
        var notifier = new Mock<IWorkItemNotifier>();
        var mgr = new WorkItemManagerBuilder(db)
        {
            Notifier = notifier.Object,
        }.Build();

        var dep = await mgr.CreateWorkItemAsync(TestActors.Human, "dep", "", repo.Id);
        var otherDep = await mgr.CreateWorkItemAsync(TestActors.Human, "other dep", "", repo.Id);
        var freed = await mgr.CreateWorkItemAsync(TestActors.Human, "freed", "", repo.Id);
        var stillWaiting = await mgr.CreateWorkItemAsync(TestActors.Human, "still waiting", "", repo.Id);
        await mgr.AddDependencyAsync(TestActors.Human, freed, dep);
        await mgr.AddDependencyAsync(TestActors.Human, stillWaiting, dep);
        await mgr.AddDependencyAsync(TestActors.Human, stillWaiting, otherDep);
        await mgr.MoveAsync(TestActors.Human, freed, RemoteWorkItemStatus.WorkQueue);
        await mgr.MoveAsync(TestActors.Human, stillWaiting, RemoteWorkItemStatus.WorkQueue);
        await mgr.TransitionAsync(TestActors.Human, dep, RemoteWorkItemStatus.HumanFeedback);
        notifier.Invocations.Clear();

        await mgr.CleanupToDoneAsync(TestActors.Human, dep);

        Assert.Equal(RemoteWorkItemStatus.Ready, (await mgr.GetWorkItemAsync(freed))!.Status);
        notifier.Verify(n => n.WorkItemStateChangedAsync(freed, RemoteWorkItemStatus.WorkQueue, RemoteWorkItemStatus.Ready), Times.Once);
        notifier.Verify(n => n.WorkItemStateChangedAsync(stillWaiting, It.IsAny<RemoteWorkItemStatus>(), It.IsAny<RemoteWorkItemStatus>()), Times.Never);
    }

    public static TheoryData<string> AnnouncementFailures => new() { "list read", "notifier" };

    [Theory]
    [MemberData(nameof(AnnouncementFailures))]
    public async Task A_Done_transition_succeeds_and_pulses_the_scheduler_when_announcing_its_dependents_fails(string failing)
    {
        var db = new TestDb();
        using var _ = db;
        var remote = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        var repo = new Repository { Id = Guid.NewGuid(), Name = "repo", RemoteProviderId = remote.Id, CloneUrl = "https://example/repo.git" };
        db.Context.RemoteProviders.Add(remote);
        db.Context.Repositories.Add(repo);
        db.Context.SaveChanges();
        var notifier = new Mock<IWorkItemNotifier>();
        var scheduler = new Mock<IWorkItemScheduler>();
        var mgr = new WorkItemManagerBuilder(db)
        {
            Notifier = notifier.Object,
            Scheduler = scheduler.Object,
        }.Build();

        var dep = await mgr.CreateWorkItemAsync(TestActors.Human, "dep", "", repo.Id);
        var freed = await mgr.CreateWorkItemAsync(TestActors.Human, "freed", "", repo.Id);
        await mgr.AddDependencyAsync(TestActors.Human, freed, dep);
        await mgr.MoveAsync(TestActors.Human, freed, RemoteWorkItemStatus.WorkQueue);
        await mgr.TransitionAsync(TestActors.Human, dep, RemoteWorkItemStatus.HumanFeedback);
        var readFailed = false;
        if (failing == "list read")
            ((FakeWorkItemServerClient)db.ServerClient).OnList = status =>
            {
                if (status != RemoteWorkItemStatus.Ready) return;
                readFailed = true;
                throw new TaskCanceledException("The read timed out.");
            };
        else
            notifier.Setup(n => n.WorkItemStateChangedAsync(freed, RemoteWorkItemStatus.WorkQueue, RemoteWorkItemStatus.Ready))
                .ThrowsAsync(new TimeoutException("The hub did not answer."));
        scheduler.Invocations.Clear();

        Assert.True(await mgr.TransitionAsync(TestActors.Human, dep, RemoteWorkItemStatus.Done));

        Assert.Equal(RemoteWorkItemStatus.Done, (await mgr.GetWorkItemAsync(dep))!.Status);
        scheduler.Verify(s => s.Pulse(), Times.AtLeastOnce);
        if (failing == "list read") Assert.True(readFailed);
        else notifier.Verify(n => n.WorkItemStateChangedAsync(freed, RemoteWorkItemStatus.WorkQueue, RemoteWorkItemStatus.Ready), Times.Once);
    }

    [Fact]
    public async Task A_page_of_several_statuses_reads_only_those_statuses_and_pages_them_in_one_board_order()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var blocker = await mgr.CreateWorkItemAsync(TestActors.Human, "blocker", "", repoId);
        var waiting = await mgr.CreateWorkItemAsync(TestActors.Human, "waiting", "", repoId);
        var readyOne = await mgr.CreateWorkItemAsync(TestActors.Human, "ready one", "", repoId);
        var readyTwo = await mgr.CreateWorkItemAsync(TestActors.Human, "ready two", "", repoId);
        await mgr.AddDependencyAsync(TestActors.Human, waiting, blocker);
        foreach (var id in new[] { readyOne, waiting, readyTwo })
            await mgr.MoveAsync(TestActors.Human, id, RemoteWorkItemStatus.WorkQueue);
        await mgr.ReorderAsync(TestActors.Human, readyTwo, aboveId: readyOne, belowId: waiting);
        var reads = new List<RemoteWorkItemStatus?>();
        ((FakeWorkItemServerClient)db.ServerClient).OnList = reads.Add;

        var page = await mgr.ListPageAsync(new WorkItemListQuery
        {
            Statuses = [RemoteWorkItemStatus.WorkQueue, RemoteWorkItemStatus.Ready],
            OrderBy = WorkItemOrderBy.Priority,
            Take = 2,
        });

        Assert.Equal(new RemoteWorkItemStatus?[] { RemoteWorkItemStatus.WorkQueue, RemoteWorkItemStatus.Ready }, reads.Order());
        Assert.Equal(3, page.Total);
        Assert.Equal(new[] { readyOne, readyTwo }, page.Items.Select(v => v.Id));
        var rest = await mgr.ListPageAsync(new WorkItemListQuery
        {
            Statuses = [RemoteWorkItemStatus.WorkQueue, RemoteWorkItemStatus.Ready],
            OrderBy = WorkItemOrderBy.Priority,
            Skip = 2,
            Take = 2,
        });
        Assert.Equal(new[] { waiting }, rest.Items.Select(v => v.Id));
        Assert.Equal(RemoteWorkItemStatus.WorkQueue, rest.Items.Single().Status);
    }

    [Fact]
    public async Task AddDependency_rejects_self_loop()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);

        var act = async () => await mgr.AddDependencyAsync(TestActors.Human, id, id);
        await Assert.ThrowsAsync<InvalidOperationException>(act);
    }

    [Fact]
    public async Task AddDependency_rejects_cycle()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var a = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var b = await mgr.CreateWorkItemAsync(TestActors.Human, "b", "", repoId);
        var c = await mgr.CreateWorkItemAsync(TestActors.Human, "c", "", repoId);

        await mgr.AddDependencyAsync(TestActors.Human, b, a);
        await mgr.AddDependencyAsync(TestActors.Human, c, b);

        var act = async () => await mgr.AddDependencyAsync(TestActors.Human, a, c);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(act);
        Assert.Contains("cycle", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Moving_to_Ready_fails_when_a_dependency_is_not_done()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var dep = await mgr.CreateWorkItemAsync(TestActors.Human, "dep", "", repoId);
        var child = await mgr.CreateWorkItemAsync(TestActors.Human, "child", "", repoId);
        await mgr.AddDependencyAsync(TestActors.Human, child, dep);
        await mgr.MoveAsync(TestActors.Human, child, RemoteWorkItemStatus.WorkQueue);
        await mgr.LinkPullRequestAsync(TestActors.Human, dep, "https://forgejo/pr/1");
        await mgr.TransitionAsync(TestActors.Human, dep, RemoteWorkItemStatus.HumanFeedback);

        var transitioned = await mgr.MoveAsync(TestActors.Human, child, RemoteWorkItemStatus.Ready);
        Assert.False(transitioned);
        var wi = await mgr.GetWorkItemAsync(child);
        Assert.Equal(RemoteWorkItemStatus.WorkQueue, wi!.Status);
    }

    [Fact]
    public async Task LinkPullRequest_persists_pr_url()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        SeedLoopRun(db, id);

        var result = await mgr.LinkPullRequestAsync(TestActors.Human, id, "https://forgejo/pr/42");

        Assert.True(result);
        var wi = await mgr.GetWorkItemAsync(id);
        Assert.Equal("https://forgejo/pr/42", wi!.PrUrl);
    }

    [Fact]
    public async Task GetWorkItemAsync_leaves_StartedAt_and_CompletedAt_null_when_no_run()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);

        var wi = await mgr.GetWorkItemAsync(id);
        Assert.Null(wi!.StartedAt);
        Assert.Null(wi.CompletedAt);
    }

    [Fact]
    public async Task GetWorkItemAsync_leaves_CurrentNodeLabel_null_when_no_run()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);

        var wi = await mgr.GetWorkItemAsync(id);
        Assert.Null(wi!.CurrentNodeLabel);
    }

    [Fact]
    public async Task GetWorkItemAsync_surfaces_CurrentNodeLabel_from_running_run_current_node()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var (runId, versionId) = SeedRunWithVersion(db, id);
        var nodeId = Guid.NewGuid();
        db.Context.LoopNodes.Add(new LoopNode
        {
            Id = nodeId,
            LoopTemplateVersionId = versionId,
            NodeType = NodeType.AI,
            Label = "template-label",
        });
        db.Context.LoopRunNodes.Add(new LoopRunNode
        {
            Id = Guid.NewGuid(),
            LoopRunId = runId,
            LoopNodeId = nodeId,
            NodeLabel = "implement-change",
            Status = LoopRunNodeStatus.Running,
        });
        var run = await db.Context.LoopRuns.FindAsync([runId], TestContext.Current.CancellationToken);
        run!.CurrentNodeId = nodeId;
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var wi = await mgr.GetWorkItemAsync(id);
        Assert.Equal("implement-change", wi!.CurrentNodeLabel);
    }

    [Fact]
    public async Task GetWorkItemAsync_CurrentNodeLabel_falls_back_to_template_node_label()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var (runId, versionId) = SeedRunWithVersion(db, id);
        var nodeId = Guid.NewGuid();
        db.Context.LoopNodes.Add(new LoopNode
        {
            Id = nodeId,
            LoopTemplateVersionId = versionId,
            NodeType = NodeType.AI,
            Label = "review",
        });
        // No NodeLabel on the run node — resolution must fall back to the
        // template node's label, mirroring how run nodes surface elsewhere.
        db.Context.LoopRunNodes.Add(new LoopRunNode
        {
            Id = Guid.NewGuid(),
            LoopRunId = runId,
            LoopNodeId = nodeId,
            NodeLabel = null,
            Status = LoopRunNodeStatus.Running,
        });
        var run = await db.Context.LoopRuns.FindAsync([runId], TestContext.Current.CancellationToken);
        run!.CurrentNodeId = nodeId;
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var wi = await mgr.GetWorkItemAsync(id);
        Assert.Equal("review", wi!.CurrentNodeLabel);
    }

    [Fact]
    public async Task GetWorkItemAsync_surfaces_StartedAt_from_running_run_with_no_CompletedAt()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var runId = SeedLoopRun(db, id);
        var started = DateTime.UtcNow;
        var run = await db.Context.LoopRuns.FindAsync([runId], TestContext.Current.CancellationToken);
        run!.Status = LoopRunStatus.Running;
        run.StartedAt = started;
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var wi = await mgr.GetWorkItemAsync(id);
        Assert.Equal(started, wi!.StartedAt);
        Assert.Null(wi.CompletedAt);
    }

    [Fact]
    public async Task GetWorkItemAsync_surfaces_StartedAt_and_CompletedAt_from_completed_run()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var runId = SeedLoopRun(db, id);
        var started = DateTime.UtcNow.AddMinutes(-5);
        var completed = DateTime.UtcNow;
        // A successfully finished run is Completed, which the current-run
        // selection deliberately excludes — its timestamps must still surface.
        var run = await db.Context.LoopRuns.FindAsync([runId], TestContext.Current.CancellationToken);
        run!.Status = LoopRunStatus.Completed;
        run.StartedAt = started;
        run.CompletedAt = completed;
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var wi = await mgr.GetWorkItemAsync(id);
        Assert.Equal(started, wi!.StartedAt);
        Assert.Equal(completed, wi.CompletedAt);
    }

    [Fact]
    public async Task The_view_names_the_latest_run_in_any_status_and_none_when_there_is_no_run()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        Assert.Null((await mgr.GetWorkItemAsync(id))!.LatestLoopRunId);
        Assert.Null((await mgr.ListAsync(null, null, null, 0, 100)).Single(v => v.Id == id).LatestLoopRunId);

        var (older, versionId) = SeedRunWithVersion(db, id);
        var now = DateTime.UtcNow;
        var run = await db.Context.LoopRuns.FindAsync([older], TestContext.Current.CancellationToken);
        run!.Status = LoopRunStatus.Failed;
        run.StartedAt = now.AddMinutes(-10);
        run.CompletedAt = now.AddMinutes(-9);
        var newer = Guid.NewGuid();
        db.Context.LoopRuns.Add(new LoopRun
        {
            Id = newer,
            WorkItemId = id,
            LoopTemplateVersionId = versionId,
            RecoveryPolicy = RecoveryPolicy.AutoResume,
            Status = LoopRunStatus.Completed,
            StartedAt = now.AddMinutes(-5),
            CompletedAt = now.AddMinutes(-1),
        });
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(newer, (await mgr.GetWorkItemAsync(id))!.LatestLoopRunId);
        Assert.Equal(newer, (await mgr.ListAsync(null, null, null, 0, 100)).Single(v => v.Id == id).LatestLoopRunId);
    }

    [Theory]
    [InlineData(LoopRunStatus.Cancelled, true)]
    [InlineData(LoopRunStatus.Failed, true)]
    [InlineData(LoopRunStatus.Completed, false)]
    public async Task The_views_current_run_is_never_older_than_its_latest(LoopRunStatus latestStatus, bool latestIsCurrent)
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var versionId = RunTimeline.SeedVersion(db);
        var now = DateTime.UtcNow;
        RunTimeline.SeedRun(db, id, versionId, LoopRunStatus.Failed,
            humanFeedbackReason: "Run failed", startedAt: now.AddMinutes(-10));
        var latest = RunTimeline.SeedRun(db, id, versionId, latestStatus,
            humanFeedbackReason: latestIsCurrent ? "Run stopped" : null, startedAt: now.AddMinutes(-5));

        foreach (var view in new[]
                 {
                     (await mgr.GetWorkItemAsync(id))!,
                     (await mgr.ListAsync(null, null, null, 0, 100)).Single(v => v.Id == id),
                 })
        {
            Assert.Equal(latest.Id, view.LatestLoopRunId);
            Assert.Equal(latestIsCurrent ? latest.Id : null, view.CurrentLoopRunId);
            Assert.Equal(latestIsCurrent ? "Run stopped" : null, view.HumanFeedbackReason);
        }
    }

    [Fact]
    public async Task CleanupToDone_of_a_Failed_run_marks_workitem_Done_and_leaves_its_worktree_to_the_sweeper()
    {
        var (mgr, db, repoId, repoMgr, _) = Setup();
        using var _ = db;

        var lt = new LoopTemplate { Id = Guid.NewGuid(), Name = "test" };
        db.Context.LoopTemplates.Add(lt);
        var ltv = new LoopTemplateVersion
        {
            Id = Guid.NewGuid(),
            LoopTemplateId = lt.Id,
            VersionNumber = 1,
            CreatedAt = DateTime.UtcNow,
        };
        db.Context.LoopTemplateVersions.Add(ltv);
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.HumanFeedback);

        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = id,
            LoopTemplateVersionId = ltv.Id,
            Status = LoopRunStatus.Failed,
            StartedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow,
            WorktreePath = "/tmp/worktrees/test-wi",
            BranchName = "ild/wi-x-run-1",
            HumanFeedbackReason = "Node Failed",
        };
        db.Context.LoopRuns.Add(run);
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        await mgr.CleanupToDoneAsync(TestActors.Human, id);

        // A Failed run is not ended by the Done transition; the sweeper's
        // backstop removes its local state now that its item is Done.
        repoMgr.Verify(r => r.DestroyWorktreeAsync(It.IsAny<string>()), Times.Never);
        var after = await mgr.GetWorkItemAsync(id);
        Assert.Equal(RemoteWorkItemStatus.Done, after!.Status);
        Assert.True(string.IsNullOrEmpty(after.HumanFeedbackReason));
        var freshRun = db.Fresh().LoopRuns.Single(r => r.Id == run.Id);
        Assert.Equal("/tmp/worktrees/test-wi", freshRun.WorktreePath);
        Assert.Equal("ild/wi-x-run-1", freshRun.BranchName);
        Assert.NotNull(freshRun.CompletedAt);
    }

    [Fact]
    public async Task CleanupToBacklog_resets_to_Backlog_and_finishes_run()
    {
        var (mgr, db, repoId, repoMgr, _) = Setup();
        using var _ = db;

        var lt = new LoopTemplate { Id = Guid.NewGuid(), Name = "test" };
        db.Context.LoopTemplates.Add(lt);
        var ltv = new LoopTemplateVersion
        {
            Id = Guid.NewGuid(),
            LoopTemplateId = lt.Id,
            VersionNumber = 1,
            CreatedAt = DateTime.UtcNow,
        };
        db.Context.LoopTemplateVersions.Add(ltv);
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);

        var runId = Guid.NewGuid();
        var run = new LoopRun
        {
            Id = runId,
            WorkItemId = id,
            LoopTemplateVersionId = ltv.Id,
            Status = LoopRunStatus.Cancelled,
            StartedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow,
        };
        db.Context.LoopRuns.Add(run);

        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.HumanFeedback);
        run.WorktreePath = "/tmp/worktrees/test-wi";
        run.BranchName = "ild/wi-x-run-1";
        run.HumanFeedbackReason = "Node Failed";
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        await mgr.CleanupToBacklogAsync(TestActors.Human, id);

        var after = await mgr.GetWorkItemAsync(id);
        Assert.Equal(RemoteWorkItemStatus.Backlog, after!.Status);
        Assert.True(string.IsNullOrEmpty(after.HumanFeedbackReason));
        // The Completed run is no longer the work item's current run.
        Assert.Null(after.CurrentLoopRunId);
        var freshRun = db.Fresh().LoopRuns.Single(r => r.Id == runId);
        Assert.Equal(LoopRunStatus.Completed, freshRun.Status);
        Assert.NotNull(freshRun.CompletedAt);
    }

    [Fact]
    public async Task CleanupToBacklog_tells_the_change_feed_of_the_move_once()
    {
        var db = new TestDb();
        using var _ = db;
        var remote = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        var repo = new Repository { Id = Guid.NewGuid(), Name = "repo", RemoteProviderId = remote.Id, CloneUrl = "https://example/repo.git", DefaultIntakeStatus = WorkItemStatus.WorkQueue };
        db.Context.RemoteProviders.Add(remote);
        db.Context.Repositories.Add(repo);
        db.Context.SaveChanges();
        var feed = new WorkItemChangeFeed();
        var seen = new List<WorkItemChange>();
        feed.Subscribe(change => { seen.Add(change); return Task.CompletedTask; });
        var mgr = new WorkItemManagerBuilder(db)
        {
            ChangeFeed = feed,
        }.Build();
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repo.Id);
        var chat = Guid.NewGuid();

        await mgr.CleanupToBacklogAsync(WorkItemActor.Chat("alice", chat), id);
        await mgr.CleanupToBacklogAsync(TestActors.Human, id);

        var change = Assert.Single(seen);
        Assert.Equal((id, WorkItemChangeKind.StatusChanged, RemoteWorkItemStatus.Backlog, chat),
            (change.WorkItemId, change.Kind, change.Status, change.ActorChatSessionId));
    }

    public enum HandEnd { DragToDone, CleanupToDone, CleanupToBacklog }

    private static Task<bool> EndByHandAsync(WorkItemManager mgr, HandEnd route, string workItemId) => route switch
    {
        HandEnd.DragToDone => mgr.MoveAsync(TestActors.Human, workItemId, RemoteWorkItemStatus.Done),
        HandEnd.CleanupToDone => mgr.CleanupToDoneAsync(TestActors.Human, workItemId),
        _ => mgr.CleanupToBacklogAsync(TestActors.Human, workItemId),
    };

    /// <summary>
    /// A manager wired with the real end-of-run cleaner, whose scopes see the same
    /// database and the same engine as the manager does.
    /// </summary>
    private static (WorkItemManager mgr, TestDb db, Guid repoId, Mock<ILoopEngine> engine, HashSet<Guid> owned, IFinishedRunCleaner cleaner) SetupWithCleaner()
    {
        var db = new TestDb();
        var remote = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        var repo = new Repository { Id = Guid.NewGuid(), Name = "repo", RemoteProviderId = remote.Id, CloneUrl = "https://example/repo.git" };
        db.Context.RemoteProviders.Add(remote);
        db.Context.Repositories.Add(repo);
        db.Context.SaveChanges();
        var owned = new HashSet<Guid>();
        var engine = new Mock<ILoopEngine>();
        engine.Setup(e => e.GetActiveRunIdsAsync()).ReturnsAsync(() => owned.ToArray());
        var reclaimer = new Mock<IRunReclaimer>();
        reclaimer.Setup(r => r.ReclaimLocalStateAsync(It.IsAny<LoopRun>())).ReturnsAsync(true);
        var services = new ServiceCollection();
        services.AddScopedRunStores(db);
        services.AddSingleton(reclaimer.Object);
        services.AddSingleton(engine.Object);
        services.AddRealFinishedRunCleaner();
        var cleaner = services.BuildServiceProvider().GetRequiredService<IFinishedRunCleaner>();
        var eventLog = new Mock<IEventLogService>();
        var mgr = new WorkItemManagerBuilder(db)
        {
            EventLog = eventLog.Object,
            Engine = engine.Object,
            RunReclaimer = reclaimer.Object,
            FinishedRunCleaner = cleaner,
        }.Build();
        return (mgr, db, repo.Id, engine, owned, cleaner);
    }

    private static async Task<Guid> SeedRunWithLocalStateAsync(TestDb db, string workItemId, LoopRunStatus status)
    {
        var (runId, _) = SeedRunWithVersion(db, workItemId);
        var run = await db.Context.LoopRuns.FindAsync([runId], TestContext.Current.CancellationToken);
        run!.Status = status;
        run.WorktreePath = "/tmp/worktrees/hand-ended";
        run.BranchName = "ild/wi-x-run-hand";
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        await FinishedRunCleanerWiring.SeedSnapshotAsync(db, runId);
        return runId;
    }

    [Theory]
    [InlineData(HandEnd.DragToDone)]
    [InlineData(HandEnd.CleanupToDone)]
    [InlineData(HandEnd.CleanupToBacklog)]
    public async Task Ending_a_parked_run_by_hand_removes_its_local_state_and_keeps_the_run(HandEnd route)
    {
        var (mgr, db, repoId, _, _, _) = SetupWithCleaner();
        using var _ = db;
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var runId = await SeedRunWithLocalStateAsync(db, id, LoopRunStatus.WaitingHuman);

        Assert.True(await EndByHandAsync(mgr, route, id));

        var run = db.Fresh().LoopRuns.Single(r => r.Id == runId);
        Assert.True(run.Status is LoopRunStatus.Completed or LoopRunStatus.Cancelled);
        Assert.NotNull(run.CompletedAt);
        Assert.Null(run.WorktreePath);
        Assert.Null(run.BranchName);
        Assert.Equal(0, FinishedRunCleanerWiring.SnapshotCount(db, runId));
        Assert.Equal(route == HandEnd.CleanupToBacklog ? RemoteWorkItemStatus.Backlog : RemoteWorkItemStatus.Done,
            (await mgr.GetWorkItemAsync(id))!.Status);
    }

    [Theory]
    [InlineData(HandEnd.CleanupToDone)]
    [InlineData(HandEnd.CleanupToBacklog)]
    public async Task What_a_run_that_lost_its_item_left_goes_when_a_person_cleans_up(HandEnd route)
    {
        var (mgr, db, repoId, _, _, _) = SetupWithCleaner();
        using var _ = db;
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var runId = await SeedRunWithLocalStateAsync(db, id, LoopRunStatus.Cancelled);
        (await db.Context.LoopRuns.FindAsync([runId], TestContext.Current.CancellationToken))!.WorkKept = true;
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        await EndByHandAsync(mgr, route, id);

        Assert.Null(db.Fresh().LoopRuns.Single(r => r.Id == runId).WorktreePath);
    }

    [Theory]
    [InlineData(HandEnd.DragToDone)]
    [InlineData(HandEnd.CleanupToDone)]
    [InlineData(HandEnd.CleanupToBacklog)]
    public async Task Ending_a_run_the_engine_still_drives_removes_nothing_until_its_loop_lets_go(HandEnd route)
    {
        var (mgr, db, repoId, engine, owned, cleaner) = SetupWithCleaner();
        using var _ = db;
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var runId = await SeedRunWithLocalStateAsync(db, id, LoopRunStatus.Running);
        owned.Add(runId);
        // As the engine does: the row is ended at once, the loop unwinds later.
        engine.Setup(e => e.StopRunAsync(runId, It.IsAny<string>(), It.IsAny<Guid?>())).Returns(async () =>
        {
            await using var ctx = db.Fresh();
            var row = await ctx.LoopRuns.SingleAsync(r => r.Id == runId);
            row.Status = LoopRunStatus.Cancelled;
            row.CompletedAt = DateTime.UtcNow;
            await ctx.SaveChangesAsync();
            return id;
        });

        await EndByHandAsync(mgr, route, id);

        var during = db.Fresh().LoopRuns.Single(r => r.Id == runId);
        Assert.Equal("/tmp/worktrees/hand-ended", during.WorktreePath);
        Assert.Equal("ild/wi-x-run-hand", during.BranchName);
        Assert.Equal(1, FinishedRunCleanerWiring.SnapshotCount(db, runId));

        // The loop exits and hands the run to the cleaner.
        owned.Remove(runId);
        await cleaner.RemoveLocalStateAsync(runId);

        var after = db.Fresh().LoopRuns.Single(r => r.Id == runId);
        Assert.Null(after.WorktreePath);
        Assert.Null(after.BranchName);
        Assert.Equal(0, FinishedRunCleanerWiring.SnapshotCount(db, runId));
    }

    [Theory]
    [InlineData(HandEnd.CleanupToDone)]
    [InlineData(HandEnd.CleanupToBacklog)]
    public async Task Ending_a_run_by_hand_never_writes_back_pointers_the_engines_cleaner_already_cleared(HandEnd route)
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        // The manager holds the run as it read it, worktree and all.
        var runId = await SeedRunWithLocalStateAsync(db, id, LoopRunStatus.Cancelled);
        Assert.NotNull(await db.LoopRuns.GetLatestByWorkItemAsync(id));

        // Meanwhile the engine's loop unwinds and its cleaner clears the pointers.
        await new ILD.Data.Stores.LoopRunStore(db.Fresh()).ClearLocalGitStateAsync(runId);

        await EndByHandAsync(mgr, route, id);

        var after = db.Fresh().LoopRuns.Single(r => r.Id == runId);
        Assert.Null(after.WorktreePath);
        Assert.Null(after.BranchName);
        Assert.NotNull(after.CompletedAt);
    }

    [Fact]
    public async Task CommitAndPushBranch_commits_uncommitted_changes_and_pushes_branch()
    {
        var (mgr, db, repoId, repoMgr, _) = Setup();
        using var _ = db;

        var worktree = Path.Combine(Path.GetTempPath(), "ild-push-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(worktree);
        try
        {
            var id = await mgr.CreateWorkItemAsync(TestActors.Human, "Keep my work", "", repoId);
            var runId = SeedLoopRun(db, id);
            var run = await db.Context.LoopRuns.FindAsync([runId], TestContext.Current.CancellationToken);
            run!.WorktreePath = worktree;
            run.BranchName = "ild/wi-x-run-1";
            run.RepositoryId = repoId;
            await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

            repoMgr.Setup(r => r.HasUncommittedChangesAsync(worktree)).ReturnsAsync(true);
            repoMgr.Setup(r => r.CommitAsync(worktree, "Keep my work")).ReturnsAsync(true);
            repoMgr.Setup(r => r.PushAsync(worktree, "ild/wi-x-run-1", It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
                .ReturnsAsync((true, (string?)null));

            var result = await mgr.CommitAndPushBranchAsync(id);

            Assert.True(result.Success);
            Assert.Equal("ild/wi-x-run-1", result.Branch);
            Assert.Null(result.Error);
            repoMgr.Verify(r => r.CommitAsync(worktree, "Keep my work"), Times.Once);
            repoMgr.Verify(r => r.PushAsync(worktree, "ild/wi-x-run-1", It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()), Times.Once);
        }
        finally
        {
            Directory.Delete(worktree, recursive: true);
        }
    }

    [Fact]
    public async Task CommitAndPushBranch_pushes_to_the_runs_repository_after_the_item_was_repointed()
    {
        var (mgr, db, repoId, repoMgr, _) = Setup();
        using var _ = db;
        var otherRepo = new Repository
        {
            Id = Guid.NewGuid(), Name = "other", CloneUrl = "https://example/other.git",
            RemoteProviderId = db.Context.RemoteProviders.Select(p => p.Id).Single(),
        };
        db.Context.Repositories.Add(otherRepo);
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var worktree = Path.Combine(Path.GetTempPath(), "ild-push-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(worktree);
        try
        {
            var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
            var runId = SeedLoopRun(db, id);
            var run = await db.Context.LoopRuns.FindAsync([runId], TestContext.Current.CancellationToken);
            run!.WorktreePath = worktree;
            run.BranchName = "ild/wi-x-run-1";
            run.RepositoryId = repoId;
            await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
            Assert.True(await mgr.UpdateAsync(TestActors.Human, id, "a", "", repositoryId: otherRepo.Id));
            Assert.Equal(otherRepo.Id, (await mgr.GetWorkItemAsync(id))!.RepositoryId);

            GitAuthOptions? pushedWith = null;
            repoMgr.Setup(r => r.HasUncommittedChangesAsync(worktree)).ReturnsAsync(false);
            repoMgr.Setup(r => r.PushAsync(worktree, "ild/wi-x-run-1", It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
                .Callback<string, string, CancellationToken, GitAuthOptions?>((_, _, _, auth) => pushedWith = auth)
                .ReturnsAsync((true, (string?)null));

            var result = await mgr.CommitAndPushBranchAsync(id);

            Assert.True(result.Success);
            Assert.Equal(MergeRepoCloneUrl, pushedWith!.RemoteUrl);
        }
        finally
        {
            Directory.Delete(worktree, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_the_claim_a_push_by_hand_commits_nothing_and_one_whose_hook_outlived_the_claim_stays_here(bool refused)
    {
        var claims = new FakeClaims { Answer = FakeClaims.Not(refused) };
        var (mgr, db, repoId, repoMgr, _) = SetupCore(out var _, claims: claims);
        using var _ = db;
        var worktree = Directory.CreateTempSubdirectory("ild-push-").FullName;
        try
        {
            var id = await mgr.CreateWorkItemAsync(TestActors.Human, "Keep my work", "", repoId);
            var run = await db.Context.LoopRuns.FindAsync([SeedLoopRun(db, id)], TestContext.Current.CancellationToken);
            (run!.WorktreePath, run.BranchName, run.RepositoryId) = (worktree, "ild/wi-x-run-1", repoId);
            await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
            repoMgr.Setup(r => r.HasUncommittedChangesAsync(worktree)).ReturnsAsync(true);
            repoMgr.Setup(r => r.CommitAsync(worktree, It.IsAny<string>())).ReturnsAsync(true);
            var pushed = false;
            repoMgr.Setup(r => r.PushAsync(worktree, It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
                .Returns(async (string _, string _, CancellationToken ct, GitAuthOptions? auth) =>
                {
                    claims.Answer = FakeClaims.Not(refused);
                    await auth!.BeforePush!(ct);
                    pushed = true;
                    return (true, null);
                });

            await Assert.ThrowsAsync(FakeClaims.ThrownFor(refused), () => mgr.CommitAndPushBranchAsync(id));
            repoMgr.Verify(r => r.CommitAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);

            claims.Answer = FakeClaims.Held;
            await Assert.ThrowsAsync(FakeClaims.ThrownFor(refused), () => mgr.CommitAndPushBranchAsync(id));
            Assert.False(pushed);
        }
        finally
        {
            Directory.Delete(worktree, recursive: true);
        }
    }

    [Fact]
    public async Task CommitAndPushBranch_skips_commit_when_worktree_is_clean()
    {
        var (mgr, db, repoId, repoMgr, _) = Setup();
        using var _ = db;

        var worktree = Path.Combine(Path.GetTempPath(), "ild-push-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(worktree);
        try
        {
            var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
            var runId = SeedLoopRun(db, id);
            var run = await db.Context.LoopRuns.FindAsync([runId], TestContext.Current.CancellationToken);
            run!.WorktreePath = worktree;
            run.BranchName = "ild/wi-x-run-1";
            run.RepositoryId = repoId;
            await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

            // No diff — nothing to commit, but the branch should still be pushed.
            repoMgr.Setup(r => r.HasUncommittedChangesAsync(worktree)).ReturnsAsync(false);
            repoMgr.Setup(r => r.PushAsync(worktree, "ild/wi-x-run-1", It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
                .ReturnsAsync((true, (string?)null));

            var result = await mgr.CommitAndPushBranchAsync(id);

            Assert.True(result.Success);
            repoMgr.Verify(r => r.CommitAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            repoMgr.Verify(r => r.PushAsync(worktree, "ild/wi-x-run-1", It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()), Times.Once);
        }
        finally
        {
            Directory.Delete(worktree, recursive: true);
        }
    }

    [Fact]
    public async Task CommitAndPushBranch_returns_error_when_no_worktree()
    {
        var (mgr, db, repoId, repoMgr, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        SeedLoopRun(db, id); // run has no WorktreePath

        var result = await mgr.CommitAndPushBranchAsync(id);

        Assert.False(result.Success);
        Assert.Null(result.Branch);
        Assert.NotNull(result.Error);
        repoMgr.Verify(r => r.PushAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()), Times.Never);
    }

    [Fact]
    public async Task CommitAndPushBranch_returns_error_when_push_fails()
    {
        var (mgr, db, repoId, repoMgr, _) = Setup();
        using var _ = db;

        var worktree = Path.Combine(Path.GetTempPath(), "ild-push-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(worktree);
        try
        {
            var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
            var runId = SeedLoopRun(db, id);
            var run = await db.Context.LoopRuns.FindAsync([runId], TestContext.Current.CancellationToken);
            run!.WorktreePath = worktree;
            run.BranchName = "ild/wi-x-run-1";
            run.RepositoryId = repoId;
            await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

            repoMgr.Setup(r => r.HasUncommittedChangesAsync(worktree)).ReturnsAsync(false);
            repoMgr.Setup(r => r.PushAsync(worktree, "ild/wi-x-run-1", It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
                .ReturnsAsync((false, "no upstream"));

            var result = await mgr.CommitAndPushBranchAsync(id);

            Assert.False(result.Success);
            Assert.Null(result.Branch);
            Assert.Contains("no upstream", result.Error);
        }
        finally
        {
            Directory.Delete(worktree, recursive: true);
        }
    }

    // ── PullBranchAsync ────────────────────────────────────────────────────
    //
    // The inverse of the push path: an orchestrator-credentialed fetch plus a
    // local rebase of the run branch onto its OWN remote counterpart, so an agent
    // (which under ADR-0014 has neither the token nor the askpass helper) can pick
    // up commits pushed to its branch after the run started.

    private const string PullBranchName = "ild/wi-x-run-1";
    private const string PullUpstream = "origin/" + PullBranchName;

    /// <summary>
    /// A work item whose current run owns a real (empty) worktree directory on
    /// <see cref="PullBranchName"/> — the state every pull path starts from. The
    /// directory is returned so the test can delete it.
    /// </summary>
    private static async Task<(string Id, string Worktree)> SeedWorktreeWorkItemAsync(
        WorkItemManager mgr, TestDb db, Guid repoId)
    {
        var worktree = Path.Combine(Path.GetTempPath(), "ild-pull-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(worktree);
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "Pull me", "", repoId);
        var runId = SeedLoopRun(db, id);
        var run = await db.Context.LoopRuns.FindAsync(runId);
        run!.WorktreePath = worktree;
        run.BranchName = PullBranchName;
        run.RepositoryId = repoId;
        await db.Context.SaveChangesAsync();
        return (id, worktree);
    }

    /// <summary>Clean worktree, reachable origin, remote counterpart present.</summary>
    private static void SetupPullable(Mock<IRepositoryManager> repoMgr, string worktree, int behind)
    {
        repoMgr.Setup(r => r.GetUncommittedFilesAsync(worktree)).ReturnsAsync(Array.Empty<string>());
        repoMgr.Setup(r => r.FetchAsync(worktree, It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
            .ReturnsAsync(true);
        repoMgr.Setup(r => r.RemoteBranchExistsAsync(worktree, PullBranchName)).ReturnsAsync(true);
        repoMgr.Setup(r => r.GetCommitsBehindCountAsync(worktree, PullUpstream)).ReturnsAsync(behind);
    }

    [Fact]
    public async Task PullBranch_rebases_onto_the_remote_counterpart_with_the_repository_credentials()
    {
        var (mgr, db, repoId, repoMgr, _) = Setup();
        using var _ = db;
        var (id, worktree) = await SeedWorktreeWorkItemAsync(mgr, db, repoId);
        try
        {
            SetupPullable(repoMgr, worktree, behind: 2);
            GitAuthOptions? fetchAuth = null;
            repoMgr.Setup(r => r.FetchAsync(worktree, It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
                .Callback<string, CancellationToken, GitAuthOptions?>((_, _, auth) => fetchAuth = auth)
                .ReturnsAsync(true);
            repoMgr.Setup(r => r.RebaseAsync(worktree, PullUpstream, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RebaseResult(true, Array.Empty<string>(), null));

            var result = await mgr.PullBranchAsync(id, TestContext.Current.CancellationToken);

            Assert.Equal(PullBranchOutcome.Updated, result.Outcome);
            Assert.True(result.Success);
            Assert.Equal(PullBranchName, result.Branch);
            Assert.Contains("2 new commits", result.Message);
            Assert.Empty(result.Files);

            // The fetch is the only step that talks to the remote, so it is the
            // only one that may carry the repository's credentials.
            Assert.NotNull(fetchAuth);
            Assert.Equal("https://example/repo.git", fetchAuth!.RemoteUrl);
            Assert.Equal("Forgejo", fetchAuth.ProviderType);
            repoMgr.Verify(r => r.RebaseAsync(worktree, PullUpstream, It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            Directory.Delete(worktree, recursive: true);
        }
    }

    [Fact]
    public async Task PullBranch_reports_already_up_to_date_without_rebasing()
    {
        var (mgr, db, repoId, repoMgr, _) = Setup();
        using var _ = db;
        var (id, worktree) = await SeedWorktreeWorkItemAsync(mgr, db, repoId);
        try
        {
            SetupPullable(repoMgr, worktree, behind: 0);

            var result = await mgr.PullBranchAsync(id, TestContext.Current.CancellationToken);

            Assert.Equal(PullBranchOutcome.AlreadyUpToDate, result.Outcome);
            Assert.True(result.Success);
            repoMgr.Verify(r => r.RebaseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            Directory.Delete(worktree, recursive: true);
        }
    }

    [Fact]
    public async Task PullBranch_is_an_explicit_no_op_when_the_branch_was_never_pushed()
    {
        var (mgr, db, repoId, repoMgr, _) = Setup();
        using var _ = db;
        var (id, worktree) = await SeedWorktreeWorkItemAsync(mgr, db, repoId);
        try
        {
            SetupPullable(repoMgr, worktree, behind: 0);
            repoMgr.Setup(r => r.RemoteBranchExistsAsync(worktree, PullBranchName)).ReturnsAsync(false);

            var result = await mgr.PullBranchAsync(id, TestContext.Current.CancellationToken);

            // Nothing to pull is not a failure — the branch simply has no remote
            // counterpart yet.
            Assert.Equal(PullBranchOutcome.NoRemoteBranch, result.Outcome);
            Assert.True(result.Success);
            Assert.Contains("not been pushed", result.Message);
            repoMgr.Verify(r => r.RebaseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            Directory.Delete(worktree, recursive: true);
        }
    }

    [Fact]
    public async Task PullBranch_refuses_a_dirty_worktree_naming_the_files_and_never_touches_the_remote()
    {
        var (mgr, db, repoId, repoMgr, _) = Setup();
        using var _ = db;
        var (id, worktree) = await SeedWorktreeWorkItemAsync(mgr, db, repoId);
        try
        {
            SetupPullable(repoMgr, worktree, behind: 3);
            repoMgr.Setup(r => r.GetUncommittedFilesAsync(worktree))
                .ReturnsAsync(new[] { "src/App.tsx", "README.md" });

            var result = await mgr.PullBranchAsync(id, TestContext.Current.CancellationToken);

            Assert.Equal(PullBranchOutcome.DirtyWorktree, result.Outcome);
            Assert.False(result.Success);
            Assert.Equal(new[] { "src/App.tsx", "README.md" }, result.Files);
            Assert.Contains("src/App.tsx", result.Message);
            Assert.Contains("README.md", result.Message);
            // Fails fast: no network call, and above all no stash — silently
            // stashing would swallow the agent's in-flight work.
            repoMgr.Verify(r => r.FetchAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()), Times.Never);
            repoMgr.Verify(r => r.RebaseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            Directory.Delete(worktree, recursive: true);
        }
    }

    [Fact]
    public async Task PullBranch_returns_the_conflicted_files_when_the_rebase_fails()
    {
        var (mgr, db, repoId, repoMgr, _) = Setup();
        using var _ = db;
        var (id, worktree) = await SeedWorktreeWorkItemAsync(mgr, db, repoId);
        try
        {
            SetupPullable(repoMgr, worktree, behind: 1);
            repoMgr.Setup(r => r.RebaseAsync(worktree, PullUpstream, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RebaseResult(false, new[] { "src/App.tsx" }, "CONFLICT (content)"));

            var result = await mgr.PullBranchAsync(id, TestContext.Current.CancellationToken);

            Assert.Equal(PullBranchOutcome.Conflict, result.Outcome);
            Assert.False(result.Success);
            Assert.Equal(new[] { "src/App.tsx" }, result.Files);
            Assert.Contains("src/App.tsx", result.Message);
        }
        finally
        {
            Directory.Delete(worktree, recursive: true);
        }
    }

    [Fact]
    public async Task PullBranch_separates_a_refused_rebase_from_a_conflicted_one()
    {
        var (mgr, db, repoId, repoMgr, _) = Setup();
        using var _ = db;
        var (id, worktree) = await SeedWorktreeWorkItemAsync(mgr, db, repoId);
        try
        {
            SetupPullable(repoMgr, worktree, behind: 1);
            // Git refused before it started — there are no conflicted files, so
            // reporting a conflict would send the caller hunting for markers that
            // do not exist.
            repoMgr.Setup(r => r.RebaseAsync(worktree, PullUpstream, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RebaseResult(false, Array.Empty<string>(),
                    "error: untracked working tree files would be overwritten"));

            var result = await mgr.PullBranchAsync(id, TestContext.Current.CancellationToken);

            Assert.Equal(PullBranchOutcome.RebaseRefused, result.Outcome);
            Assert.False(result.Success);
            Assert.Empty(result.Files);
            Assert.Contains("untracked working tree files would be overwritten", result.Message);
        }
        finally
        {
            Directory.Delete(worktree, recursive: true);
        }
    }

    [Fact]
    public async Task PullBranch_fails_when_the_fetch_fails_and_never_rebases()
    {
        var (mgr, db, repoId, repoMgr, _) = Setup();
        using var _ = db;
        var (id, worktree) = await SeedWorktreeWorkItemAsync(mgr, db, repoId);
        try
        {
            SetupPullable(repoMgr, worktree, behind: 1);
            repoMgr.Setup(r => r.FetchAsync(worktree, It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
                .ReturnsAsync(false);

            var result = await mgr.PullBranchAsync(id, TestContext.Current.CancellationToken);

            Assert.Equal(PullBranchOutcome.Failed, result.Outcome);
            Assert.False(result.Success);
            // The fetch cannot say why it failed; the repository's Test button can.
            Assert.Contains("Failed to fetch origin", result.Message);
            Assert.Contains("Test", result.Message);
            Assert.Contains("Repositories", result.Message);
            // A stale remote-tracking ref must not be rebased onto as if it were
            // current — the same invariant the Start node enforces.
            repoMgr.Verify(r => r.RebaseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            Directory.Delete(worktree, recursive: true);
        }
    }

    [Fact]
    public async Task PullBranch_fails_when_the_work_item_has_no_worktree()
    {
        var (mgr, db, repoId, repoMgr, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        SeedLoopRun(db, id); // run has no WorktreePath

        var result = await mgr.PullBranchAsync(id, TestContext.Current.CancellationToken);

        Assert.Equal(PullBranchOutcome.Failed, result.Outcome);
        Assert.Null(result.Branch);
        Assert.Empty(result.Files);
        repoMgr.Verify(r => r.FetchAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()), Times.Never);
    }

    public enum HumanAnswer { Input, Respond, Edge, RejectWithText, RejectWithoutText }

    private static async Task<(string id, Guid runId, Guid runNodeId)> SeedWaitingOnHumanAsync(WorkItemManager mgr, TestDb db, Guid repoId)
    {
        var lt = new LoopTemplate { Id = Guid.NewGuid(), Name = "test" };
        var ltv = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = lt.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        db.Context.LoopTemplates.Add(lt);
        db.Context.LoopTemplateVersions.Add(ltv);
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var nodeId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        db.Context.LoopNodes.Add(new LoopNode { Id = nodeId, LoopTemplateVersionId = ltv.Id, NodeType = NodeType.Human, Label = "human-review" });
        var developId = Guid.NewGuid();
        db.Context.LoopNodes.Add(new LoopNode { Id = developId, LoopTemplateVersionId = ltv.Id, NodeType = NodeType.Cleanup, Label = "Develop" });
        db.Context.LoopNodeEdges.Add(new LoopNodeEdge { Id = Guid.NewGuid(), SourceNodeId = nodeId, TargetNodeId = developId, EdgeType = EdgeType.OnSuccess });
        db.Context.LoopNodeEdges.Add(new LoopNodeEdge { Id = Guid.NewGuid(), SourceNodeId = nodeId, TargetNodeId = developId, EdgeType = EdgeType.Custom, Name = "send_back" });
        db.Context.LoopRuns.Add(new LoopRun
        {
            Id = runId,
            WorkItemId = id,
            LoopTemplateVersionId = ltv.Id,
            Status = LoopRunStatus.WaitingHuman,
            StartedAt = DateTime.UtcNow,
            CurrentNodeId = nodeId,
        });
        var runNode = new LoopRunNode { Id = Guid.NewGuid(), LoopRunId = runId, LoopNodeId = nodeId, Status = LoopRunNodeStatus.WaitingHuman };
        db.Context.LoopRunNodes.Add(runNode);
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.HumanFeedback, HumanFeedbackReasons.HumanInputNeeded,
            currentLoopRunId: runId);
        return (id, runId, runNode.Id);
    }

    [Fact]
    public async Task A_chat_or_grant_answering_with_an_output_the_node_does_not_wire_is_refused_listing_the_connected_ones()
    {
        var (mgr, db, repoId, _, _) = SetupWithEngine(out var engine);
        using var _ = db;
        var (id, runId, runNodeId) = await SeedWaitingOnHumanAsync(mgr, db, repoId);
        var chat = WorkItemActor.Chat("alice", Guid.NewGuid());

        var rejected = await Assert.ThrowsAsync<HumanFeedbackRefusedException>(() => mgr.RejectHumanFeedbackAsync(id, runId, "fix it", chat));
        await Assert.ThrowsAsync<HumanFeedbackRefusedException>(() => mgr.SubmitHumanFeedbackEdgeAsync(id, runId, "OnFailure", "fix it", chat));

        Assert.StartsWith("Node 'human-review' has no 'OnFailure' connection. Connected outputs: ", rejected.Message);
        Assert.Contains("OnSuccess → Develop", rejected.Message);
        Assert.Contains("send_back → Develop", rejected.Message);
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Never);
        Assert.True(await mgr.SubmitHumanFeedbackEdgeAsync(id, runId, "send_back", "fix it", chat));
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(runId, runNodeId, It.IsAny<NodeSignal>(), "fix it", "send_back", chat), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_chat_sending_back_the_ask_to_open_a_pull_request_needs_on_rejected_wired_and_a_yes_never_does(bool wired)
    {
        var (mgr, db, repoId, _, _) = SetupWithEngine(out var engine);
        using var _ = db;
        var (id, runId, runNodeId) = await SeedWaitingOnHumanAsync(mgr, db, repoId);
        var run = db.Context.LoopRuns.Single(r => r.Id == runId);
        run.HumanFeedbackReason = HumanFeedbackReasons.OpenPrAwaitingApproval;
        var node = db.Context.LoopNodes.Single(n => n.Id == run.CurrentNodeId);
        node.NodeType = NodeType.PR;
        db.Context.LoopNodeEdges.RemoveRange(db.Context.LoopNodeEdges.Where(e => e.SourceNodeId == node.Id));
        if (wired)
            db.Context.LoopNodeEdges.Add(new LoopNodeEdge
            {
                Id = Guid.NewGuid(), SourceNodeId = node.Id, TargetNodeId = db.Context.LoopNodes.Single(n => n.Label == "Develop").Id,
                EdgeType = EdgeType.Custom, Name = LoopOutputs.OnRejected,
            });
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        var chat = WorkItemActor.Chat("alice", Guid.NewGuid());

        Assert.True(await mgr.SubmitHumanFeedbackAnswerAsync(id, runId, runNodeId, "OnSuccess", "go", chat, decidesOpenPrRequest: true));
        if (wired)
            Assert.True(await mgr.SubmitHumanFeedbackAnswerAsync(id, runId, runNodeId, "OnFailure", "no", chat, decidesOpenPrRequest: true));
        else
            Assert.Equal("Node 'human-review' has no 'OnFailure' connection. Connected outputs: OnSuccess → opens the pull request.",
                (await Assert.ThrowsAsync<HumanFeedbackRefusedException>(
                    () => mgr.SubmitHumanFeedbackAnswerAsync(id, runId, runNodeId, "OnFailure", "no", chat, decidesOpenPrRequest: true))).Message);

        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(runId, runNodeId, It.IsAny<NodeSignal>(), "rejected by user: no", null, chat), wired ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task An_answer_given_for_someone_else_is_handed_to_the_engine_with_who_gave_it()
    {
        var (mgr, db, repoId, _, _) = SetupWithEngine(out var engine);
        using var _ = db;
        var (id, runId, runNodeId) = await SeedWaitingOnHumanAsync(mgr, db, repoId);
        var grant = WorkItemActor.External("admin", "driver", Guid.NewGuid());

        Assert.True(await mgr.SubmitHumanFeedbackInputAsync(id, runId, "ok", grant));

        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(runId, runNodeId, It.IsAny<NodeSignal>(), "ok", null, grant), Times.Once);
    }

    [Theory]
    [InlineData(HumanAnswer.Input)]
    [InlineData(HumanAnswer.Respond)]
    [InlineData(HumanAnswer.Edge)]
    [InlineData(HumanAnswer.RejectWithText)]
    [InlineData(HumanAnswer.RejectWithoutText)]
    public async Task An_answer_is_delivered_to_the_waiting_node_of_the_run_it_names(HumanAnswer answer)
    {
        var (mgr, db, repoId, _, eventLog) = SetupWithEngine(out var engine);
        using var _ = db;
        var (id, runId, runNodeId) = await SeedWaitingOnHumanAsync(mgr, db, repoId);

        var (accepted, signal, feedback, edge) = answer switch
        {
            HumanAnswer.Input => (await mgr.SubmitHumanFeedbackInputAsync(id, runId, "ship it"),
                NodeSignal.Success("ship it"), "ship it", (string?)null),
            HumanAnswer.Respond => (await mgr.SubmitHumanFeedbackRespondAsync(id, runId, "please revise the approach"),
                NodeSignal.Custom("Respond", "please revise the approach"), "please revise the approach", (string?)"Respond"),
            HumanAnswer.Edge => (await mgr.SubmitHumanFeedbackEdgeAsync(id, runId, "Rework", "split it up"),
                NodeSignal.Custom("Rework", "split it up"), "split it up", (string?)"Rework"),
            HumanAnswer.RejectWithText => (await mgr.RejectHumanFeedbackAsync(id, runId, "looks wrong, try again with smaller scope"),
                NodeSignal.Reject("Rejected by user", "looks wrong, try again with smaller scope"),
                "rejected by user: looks wrong, try again with smaller scope", (string?)null),
            _ => (await mgr.RejectHumanFeedbackAsync(id, runId),
                NodeSignal.Reject("Rejected by user"), "rejected by user", (string?)null),
        };

        Assert.True(accepted);
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(runId, runNodeId, signal, feedback, edge, It.IsAny<WorkItemActor?>()), Times.Once);
        engine.Verify(eng => eng.SignalNodeResultAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>()), Times.Never);
        eventLog.Verify(e => e.AppendAsync(It.IsAny<Guid>(), EventType.HumanFeedbackReceived, It.IsAny<string>(),
            It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()), Times.Never);
    }

    [Theory]
    [InlineData("Respond", "")]
    [InlineData("Respond", "   \t\n")]
    [InlineData("respond", "")]
    [InlineData("Escalate", "")]
    public async Task An_empty_or_whitespace_answer_on_the_edge_route_is_delivered_so_the_run_resumes(string edge, string blank)
    {
        var (mgr, db, repoId, _, _) = SetupWithEngine(out var engine);
        using var _ = db;
        var (id, runId, runNodeId) = await SeedWaitingOnHumanAsync(mgr, db, repoId);

        Assert.True(await mgr.SubmitHumanFeedbackEdgeAsync(id, runId, edge, blank));

        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(runId, runNodeId, NodeSignal.Custom(edge, blank), blank, edge, It.IsAny<WorkItemActor?>()), Times.Once);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \t\n")]
    public async Task An_empty_or_whitespace_Respond_is_delivered_so_the_run_resumes(string blank)
    {
        var (mgr, db, repoId, _, _) = SetupWithEngine(out var engine);
        using var _ = db;
        var (id, runId, runNodeId) = await SeedWaitingOnHumanAsync(mgr, db, repoId);

        Assert.True(await mgr.SubmitHumanFeedbackRespondAsync(id, runId, blank));

        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(runId, runNodeId, NodeSignal.Custom("Respond", blank), blank, "Respond", It.IsAny<WorkItemActor?>()), Times.Once);
    }

    [Fact]
    public async Task An_answer_to_an_earlier_visit_of_the_node_on_the_same_run_is_refused()
    {
        var (mgr, db, repoId, _, _) = SetupWithEngine(out var engine);
        using var _ = db;
        var (id, runId, _) = await SeedWaitingOnHumanAsync(mgr, db, repoId);

        await Assert.ThrowsAsync<HumanFeedbackRefusedException>(
            () => mgr.SubmitHumanFeedbackAnswerAsync(id, runId, Guid.NewGuid(), "Respond", "late answer"));

        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Never);
    }

    [Fact]
    public async Task Every_answer_naming_an_earlier_visit_is_refused()
    {
        var (mgr, db, repoId, _, _) = SetupWithEngine(out var engine);
        using var _ = db;
        var (id, runId, runNodeId) = await SeedWaitingOnHumanAsync(mgr, db, repoId);
        var old = Guid.NewGuid();

        await Assert.ThrowsAsync<HumanFeedbackRefusedException>(() => mgr.SubmitHumanFeedbackInputAsync(id, runId, "ok", expectedRunNodeId: old));
        await Assert.ThrowsAsync<HumanFeedbackRefusedException>(() => mgr.RejectHumanFeedbackAsync(id, runId, "no", expectedRunNodeId: old));
        await Assert.ThrowsAsync<HumanFeedbackRefusedException>(() => mgr.SubmitHumanFeedbackRespondAsync(id, runId, "again", expectedRunNodeId: old));
        await Assert.ThrowsAsync<HumanFeedbackRefusedException>(() => mgr.SubmitHumanFeedbackEdgeAsync(id, runId, "send_back", "fix", expectedRunNodeId: old));

        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Never);
        Assert.True(await mgr.SubmitHumanFeedbackInputAsync(id, runId, "ok", expectedRunNodeId: runNodeId));
    }

    [Fact]
    public async Task A_second_answer_to_a_question_already_answered_is_refused()
    {
        var (mgr, db, repoId, _, _) = SetupWithEngine(out var engine);
        using var _ = db;
        var (id, runId, _) = await SeedWaitingOnHumanAsync(mgr, db, repoId);
        var run = db.Context.LoopRuns.Single(r => r.Id == runId);
        run.Status = LoopRunStatus.Running;
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<HumanFeedbackRefusedException>(() => mgr.SubmitHumanFeedbackRespondAsync(id, runId, "again"));

        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Never);
    }

    [Fact]
    public async Task The_ask_to_open_a_pull_request_takes_only_a_persons_approval_or_rejection()
    {
        var (mgr, db, repoId, _, _) = SetupWithEngine(out var engine);
        using var _ = db;
        var (id, runId, runNodeId) = await SeedWaitingOnHumanAsync(mgr, db, repoId);
        db.Context.LoopRuns.Single(r => r.Id == runId).HumanFeedbackReason = HumanFeedbackReasons.OpenPrAwaitingApproval;
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // A chat or a grant may ask, never answer; and nothing but yes or no is an answer.
        await Assert.ThrowsAsync<HumanFeedbackRefusedException>(
            () => mgr.SubmitHumanFeedbackInputAsync(id, runId, "ok", WorkItemActor.Chat("alice", Guid.NewGuid())));
        await Assert.ThrowsAsync<HumanFeedbackRefusedException>(
            () => mgr.RejectHumanFeedbackAsync(id, runId, "no", WorkItemActor.External("admin", "driver", Guid.NewGuid())));
        await Assert.ThrowsAsync<HumanFeedbackRefusedException>(
            () => mgr.SubmitHumanFeedbackRespondAsync(id, runId, "what about"));
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Never);

        Assert.True(await mgr.SubmitHumanFeedbackInputAsync(id, runId, "go ahead"));
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(runId, runNodeId, NodeSignal.Success("go ahead"), "go ahead", null, It.IsAny<WorkItemActor?>()), Times.Once);
    }

    [Fact]
    public async Task DeleteAsync_removes_workitem_with_no_dependencies()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);

        var ok = await mgr.DeleteAsync(TestActors.Human, id);

        Assert.True(ok);
        Assert.Null((await mgr.GetWorkItemAsync(id)));
    }

    [Fact]
    public async Task DeleteAsync_makes_pending_pr_comment_and_merge_requests_of_the_item_stale()
    {
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, requestEvents: d => new RequestEvents(new RequestStore(d.Context), new Mock<IWorkItemNotifier>().Object));
        using var _ = db;
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var store = new RequestStore(db.Context);
        var ct = TestContext.Current.CancellationToken;
        var comment = (await store.CreateAsync(new Request
        {
            Kind = RequestKinds.PrComment, WorkItemId = id, TargetKey = "prComment:w1", Payload = "{}",
            RequesterKind = RequesterKinds.Chat, RequesterId = Guid.NewGuid(),
        }, ct)).Request!;
        var merge = (await store.CreateAsync(new Request
        {
            Kind = RequestKinds.Merge, WorkItemId = id, TargetKey = $"merge:{id}", Payload = "{}",
            RequesterKind = RequesterKinds.Chat, RequesterId = Guid.NewGuid(),
        }, ct)).Request!;

        Assert.True(await mgr.DeleteAsync(TestActors.Human, id));

        Assert.Equal(RequestStates.Stale, (await store.GetAsync(comment.Id, ct))!.State);
        Assert.Equal(RequestStates.Stale, (await store.GetAsync(merge.Id, ct))!.State);
    }

    [Fact]
    public async Task A_delete_the_server_fails_is_reported_and_leaves_the_items_runs()
    {
        var (_, db, repoId, _, _) = Setup();
        using var _ = db;
        var id = await new WorkItemManagerBuilder(db).Build().CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var runId = await SeedRunWithLocalStateAsync(db, id, LoopRunStatus.WaitingHuman);
        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.GetAsync(It.IsAny<WorkItemServerOptions>(), id, It.IsAny<CancellationToken>()))
            .Returns((WorkItemServerOptions o, string i, CancellationToken ct) => db.ServerClient.GetAsync(o, i, ct));
        client.Setup(c => c.DeleteAsync(It.IsAny<WorkItemServerOptions>(), id, It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("500"));
        var mgr = new WorkItemManagerBuilder(db) { Server = client.Object }.Build();

        await Assert.ThrowsAsync<HttpRequestException>(() => mgr.DeleteAsync(TestActors.Human, id));

        Assert.Equal("/tmp/worktrees/hand-ended", db.Fresh().LoopRuns.Single(r => r.Id == runId).WorktreePath);
    }

    [Fact]
    public async Task DeleteAsync_returns_false_for_unknown_id()
    {
        var (mgr, db, _, _, _) = Setup();
        using var _ = db;

        Assert.False((await mgr.DeleteAsync(TestActors.Human, Guid.NewGuid().ToString())));
    }

    [Fact]
    public async Task DeleteAsync_notifies_the_deleted_id_with_its_dependency_and_dependent_neighbours()
    {
        var db = new TestDb();
        using var _ = db;
        var remote = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        var repo = new Repository { Id = Guid.NewGuid(), Name = "repo", RemoteProviderId = remote.Id, CloneUrl = "https://example/repo.git" };
        db.Context.RemoteProviders.Add(remote);
        db.Context.Repositories.Add(repo);
        db.Context.SaveChanges();
        var notifier = new Mock<IWorkItemNotifier>();
        var mgr = new WorkItemManagerBuilder(db)
        {
            Notifier = notifier.Object,
        }.Build();

        var dependency = await mgr.CreateWorkItemAsync(TestActors.Human, "dep", "", repo.Id);
        var middle = await mgr.CreateWorkItemAsync(TestActors.Human, "mid", "", repo.Id);
        var dependent = await mgr.CreateWorkItemAsync(TestActors.Human, "child", "", repo.Id);
        await mgr.AddDependencyAsync(TestActors.Human, middle, dependency);
        await mgr.AddDependencyAsync(TestActors.Human, dependent, middle);
        notifier.Invocations.Clear();

        Assert.True(await mgr.DeleteAsync(TestActors.Human, middle));

        notifier.Verify(n => n.WorkItemDeletedAsync(middle,
            It.Is<IReadOnlyList<string>>(ids => ids.OrderBy(i => i).SequenceEqual(new[] { dependency, dependent }.OrderBy(i => i)))), Times.Once);
    }

    [Fact]
    public async Task DeleteAsync_still_deletes_and_notifies_with_no_neighbours_when_the_neighbour_lookup_fails()
    {
        var db = new TestDb();
        using var _ = db;
        var remote = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        var repo = new Repository { Id = Guid.NewGuid(), Name = "repo", RemoteProviderId = remote.Id, CloneUrl = "https://example/repo.git" };
        db.Context.RemoteProviders.Add(remote);
        db.Context.Repositories.Add(repo);
        db.Context.SaveChanges();
        var notifier = new Mock<IWorkItemNotifier>();
        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.GetAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((WorkItemServerOptions o, string id, CancellationToken ct) => db.ServerClient.GetAsync(o, id, ct));
        client.Setup(c => c.DeleteAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<string>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .Returns((WorkItemServerOptions o, string id, WorkItemActor a, CancellationToken ct) => db.ServerClient.DeleteAsync(o, id, a, ct));
        client.Setup(c => c.ListAsync(It.IsAny<WorkItemServerOptions>(), It.IsAny<RemoteWorkItemStatus?>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));
        var creator = new WorkItemManagerBuilder(db)
        {
            Notifier = notifier.Object,
        }.Build();
        var id = await creator.CreateWorkItemAsync(TestActors.Human, "a", "", repo.Id);
        var mgr = new WorkItemManagerBuilder(db)
        {
            Server = client.Object,
            Notifier = notifier.Object,
        }.Build();
        notifier.Invocations.Clear();

        Assert.True(await mgr.DeleteAsync(TestActors.Human, id));

        Assert.Null(await creator.GetWorkItemAsync(id));
        notifier.Verify(n => n.WorkItemDeletedAsync(id, It.Is<IReadOnlyList<string>>(ids => ids.Count == 0)), Times.Once);
    }

    [Fact]
    public async Task DeleteAsync_does_not_notify_for_unknown_id()
    {
        var db = new TestDb();
        using var _ = db;
        var notifier = new Mock<IWorkItemNotifier>();
        var mgr = new WorkItemManagerBuilder(db)
        {
            Notifier = notifier.Object,
        }.Build();

        Assert.False(await mgr.DeleteAsync(TestActors.Human, Guid.NewGuid().ToString()));

        notifier.Verify(n => n.WorkItemDeletedAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()), Times.Never);
    }

    // ---- MergePullRequestAsync -------------------------------------------

    [Fact]
    public async Task An_open_agent_terminal_refuses_a_merge_before_anything_reaches_the_forge()
    {
        var remote = new Mock<IRemoteProvider>(MockBehavior.Strict);
        var holds = new AgentTerminalHolds();
        var (mgr, db, repoId, _, eventLog) = SetupCore(out var engine, remote, terminals: holds);
        using var _ = db;
        var (id, runId, _) = SeedPrAwaitingMerge(
            mgr, db, repoId, "https://example/repo/pulls/42", "ild/wi-x-run-1", wiredEdges: LoopOutputs.OnMerged);
        using var terminal = holds.TryOpen(runId);
        // Setting the item Running, off the wait, does not take the run out of the pull request heartbeat.
        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.Running);
        Assert.Contains(await db.LoopRuns.GetPrAwaitingMergeRunsAsync(), r => r.Id == runId);

        await Assert.ThrowsAsync<AgentTerminalOpenException>(() => mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: true));

        remote.VerifyNoOtherCalls();
        engine.VerifyNoOtherCalls();
        Assert.Null(db.Fresh().LoopRuns.Single(r => r.Id == runId).PrSnapshot);
    }

    // The run is stopped by another scope while this one still holds it as waiting, as a merge webhook does.
    private static void StopElsewhere(TestDb db, Guid runId)
    {
        using var other = db.Fresh();
        var run = other.LoopRuns.Single(r => r.Id == runId);
        run.Status = LoopRunStatus.Cancelled;
        run.HumanFeedbackReason = "PR merged";
        other.SaveChanges();
    }

    [Fact]
    public async Task A_move_to_Done_clears_the_reason_of_a_run_stopped_by_another_scope()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var (id, runId, _) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/42", "ild/wi-x-run-1");
        StopElsewhere(db, runId);

        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.Done, currentLoopRunId: runId);

        Assert.Null(db.Fresh().LoopRuns.Single(r => r.Id == runId).HumanFeedbackReason);
    }

    [Fact]
    public async Task Linking_a_pull_request_does_not_undo_a_stop()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var (id, runId, _) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/42", "ild/wi-x-run-1");
        StopElsewhere(db, runId);

        await mgr.LinkPullRequestAsync(TestActors.Human, id, "https://example/repo/pulls/43");

        var run = db.Fresh().LoopRuns.Single(r => r.Id == runId);
        Assert.Equal(LoopRunStatus.Cancelled, run.Status);
        Assert.Equal("https://example/repo/pulls/43", run.PrUrl);
    }

    [Fact]
    public async Task Ending_a_failed_run_by_hand_ends_its_agent_terminal()
    {
        var holds = new AgentTerminalHolds();
        var (mgr, db, repoId, _, _) = SetupCore(out var _, terminals: holds);
        using var _ = db;
        var (id, runId, _) = SeedPrAwaitingMerge(
            mgr, db, repoId, "https://example/repo/pulls/42", "ild/wi-x-run-1", status: LoopRunStatus.Failed);
        var terminal = holds.TryOpen(runId)!;
        terminal.Ending.Register(terminal.Dispose);

        Assert.True(await mgr.CleanupToDoneAsync(TestActors.Human, id));

        Assert.False(holds.IsOpen(runId));
    }

    [Fact]
    public async Task Ending_an_active_run_by_hand_leaves_its_agent_terminal_for_the_engine_to_end()
    {
        var holds = new AgentTerminalHolds();
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, terminals: holds);
        using var _ = db;
        var (id, runId, _) = SeedPrAwaitingMerge(
            mgr, db, repoId, "https://example/repo/pulls/42", "ild/wi-x-run-1");
        using var terminal = holds.TryOpen(runId)!;
        // Ended before the run is Cancelled, the terminal's release would let held progress advance it.
        bool? endedEarly = null;
        engine.Setup(e => e.StopRunAsync(runId, It.IsAny<string>(), It.IsAny<Guid?>()))
            .Callback(() => endedEarly = terminal.Ending.IsCancellationRequested)
            .ReturnsAsync(id);

        Assert.True(await mgr.CleanupToDoneAsync(TestActors.Human, id));

        Assert.False(endedEarly);
    }

    [Fact]
    public async Task MergePullRequest_merges_deletes_branch_and_fires_on_merged()
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "42", It.IsAny<string?>())).ReturnsAsync(true);
        ExpectGateThenSnapshot(remote, "42");
        remote.Setup(r => r.DeleteBranchAsync(MergeRepoCloneUrl, "ild/wi-x-run-1")).ReturnsAsync(true);
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;

        var (id, runId, runNodeId) = SeedPrAwaitingMerge(
            mgr, db, repoId, "https://example/repo/pulls/42", "ild/wi-x-run-1", wiredEdges: LoopOutputs.OnMerged);

        var result = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: true);

        Assert.NotNull(result);
        Assert.True(result!.Merged);
        Assert.True(result.BranchDeleted);
        Assert.Null(result.BranchWarning);
        remote.Verify(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "42", It.IsAny<string?>()), Times.Once);
        remote.Verify(r => r.DeleteBranchAsync(MergeRepoCloneUrl, "ild/wi-x-run-1"), Times.Once);
        VerifyFiredOnly(engine, runId, runNodeId, LoopOutputs.OnMerged);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_the_claim_a_merge_does_not_reach_the_forge(bool refused)
    {
        var remote = new Mock<IRemoteProvider>();
        ExpectGateThenSnapshot(remote, "42");
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote, claims: new FakeClaims { Answer = FakeClaims.Not(refused) });
        using var _ = db;
        var (id, _, _) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/42", "ild/wi-x-run-1", wiredEdges: LoopOutputs.OnMerged);

        await Assert.ThrowsAsync(FakeClaims.ThrownFor(refused), () => mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: true));

        remote.Verify(r => r.MergePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
        engine.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true, "Claimed by Laptop")]
    [InlineData(false, "the WorkItem Server did not answer")]
    public async Task A_merge_that_happened_is_recorded_though_the_claim_was_lost_after_it_and_the_branch_stays(bool refused, string why)
    {
        var claims = new FakeClaims();
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "42", It.IsAny<string?>()))
            .Callback(() => claims.Answer = FakeClaims.Not(refused)).ReturnsAsync(true);
        ExpectGateThenSnapshot(remote, "42");
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote, claims: claims);
        using var _ = db;
        var (id, runId, _) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/42", "ild/wi-x-run-1", wiredEdges: LoopOutputs.OnMerged);
        engine.Setup(e => e.DeliverHumanFeedbackAsync(runId, It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()))
            .ThrowsAsync((Exception)Activator.CreateInstance(FakeClaims.ThrownFor(refused), refused ? ["Laptop"] : [])!);

        var result = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: true);

        Assert.True(result!.Merged);
        Assert.Contains(why, result.BranchWarning);
        Assert.EndsWith(WorkItemMerges.MergedButNotContinued, result.BranchWarning);
        remote.Verify(r => r.DeleteBranchAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        Assert.True(db.Fresh().LoopRuns.Single(r => r.Id == runId).IsPrMerged);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_merge_that_happened_is_never_an_outage_to_try_again_though_the_forge_may_report_it_as_failed(bool reported)
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "42", It.IsAny<string?>())).ReturnsAsync(reported);
        ExpectGateThenSnapshot(remote, "42", MergeSnapshot(state: "closed", merged: true));
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;
        var (id, runId, _) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/42", "ild/wi-x-run-1", wiredEdges: LoopOutputs.OnMerged);
        engine.Setup(e => e.DeliverHumanFeedbackAsync(runId, It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()))
            .ThrowsAsync(new HttpRequestException("away"));

        var result = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: false);

        Assert.Equal((reported, !reported), (result!.Merged, result.NoLongerHolds));
        Assert.Equal(WorkItemMerges.MergedButNotContinued, reported ? result.BranchWarning : result.Error);
    }

    [Fact]
    public async Task MergePullRequest_does_not_delete_branch_when_not_requested()
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "7", It.IsAny<string?>())).ReturnsAsync(true);
        ExpectGateThenSnapshot(remote, "7");
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;

        var (id, runId, runNodeId) = SeedPrAwaitingMerge(
            mgr, db, repoId, "https://example/repo/pulls/7", "ild/wi-x-run-2", wiredEdges: LoopOutputs.OnMerged);

        var result = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: false);

        Assert.True(result!.Merged);
        Assert.False(result.BranchDeleted);
        remote.Verify(r => r.DeleteBranchAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        VerifyFiredOnly(engine, runId, runNodeId, LoopOutputs.OnMerged);
    }

    [Fact]
    public async Task MergePullRequest_merges_on_the_runs_repository_after_the_item_was_repointed()
    {
        // The PR belongs to the run, and the run keeps the repository it was
        // created on: re-pointing the item only affects its next run.
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "42", It.IsAny<string?>())).ReturnsAsync(true);
        ExpectGateThenSnapshot(remote, "42");
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;
        var otherRepo = new Repository
        {
            Id = Guid.NewGuid(), Name = "other", CloneUrl = "https://example/other.git",
            RemoteProviderId = db.Context.RemoteProviders.Select(p => p.Id).Single(),
        };
        db.Context.Repositories.Add(otherRepo);
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var (id, runId, _) = SeedPrAwaitingMerge(
            mgr, db, repoId, "https://example/repo/pulls/42", "ild/wi-x-run-4");
        db.Context.LoopRuns.Single(r => r.Id == runId).RepositoryId = repoId;
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        Assert.True(await mgr.UpdateAsync(TestActors.Human, id, "merge me", "", repositoryId: otherRepo.Id));
        Assert.Equal(otherRepo.Id, (await mgr.GetWorkItemAsync(id))!.RepositoryId);

        var result = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: false);

        Assert.True(result!.Merged);
        remote.Verify(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "42", It.IsAny<string?>()), Times.Once);
        remote.Verify(r => r.MergePullRequestAsync(otherRepo.CloneUrl, It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task MergePullRequest_failed_merge_leaves_item_parked_and_does_not_advance()
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "9", It.IsAny<string?>())).ReturnsAsync(false);
        ExpectGateThenSnapshot(remote, "9");
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;

        var (id, _, _) = SeedPrAwaitingMerge(
            mgr, db, repoId, "https://example/repo/pulls/9", "ild/wi-x-run-3");

        var result = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: true);

        Assert.NotNull(result);
        Assert.False(result!.Merged);
        Assert.NotNull(result.Error);
        // No branch delete and no loop continuation when the merge fails.
        remote.Verify(r => r.DeleteBranchAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Never);
    }

    [Fact]
    public async Task MergePullRequest_refused_by_the_provider_in_its_own_words_shows_them()
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "9", It.IsAny<string?>()))
            .ThrowsAsync(new RemoteMergeRefusedException("Required status check \"build\" is expected."));
        ExpectGateThenSnapshot(remote, "9");
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;

        var (id, _, _) = SeedPrAwaitingMerge(
            mgr, db, repoId, "https://example/repo/pulls/9", "ild/wi-x-run-3");

        var result = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: true);

        Assert.False(result!.Merged);
        Assert.Equal("The provider refused the merge: Required status check \"build\" is expected.", result.Error);
        remote.Verify(r => r.DeleteBranchAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Never);
    }

    private static void VerifyFiredOnly(Mock<ILoopEngine> engine, Guid runId, Guid runNodeId, string edge)
    {
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(runId, runNodeId,
            It.Is<NodeSignal>(s => s.EdgeName == edge),
            It.IsAny<string>(), edge, It.IsAny<WorkItemActor?>()), Times.Once);
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(),
            It.Is<NodeSignal>(s => s.EdgeName == null), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Never);
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Once);
    }

    private static void VerifyFallback(Mock<ILoopEngine> engine, Guid runId, Guid runNodeId, string edge, string output, string inputContains)
    {
        // The node's standard output carries the run; the event names both the edge the state chose and the output that fired.
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(runId, runNodeId,
            It.Is<NodeSignal>(s => s.EdgeName == null
                && (output == "OnSuccess" ? s.Type == ExternalActionResultType.Success : s.Type == ExternalActionResultType.Reject)),
            It.Is<string>(f => f.Contains(inputContains)), $"{edge} (not wired) → {output}", It.IsAny<WorkItemActor?>()), Times.Once);
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Once);
    }

    [Theory]
    [InlineData(LoopOutputs.OnMerged, "OnSuccess", "was merged")]
    [InlineData(LoopOutputs.OnMergeConflict, "OnFailure", "conflicts")]
    [InlineData(LoopOutputs.OnCiFailed, "OnFailure", "tsc: 3 errors")]
    public async Task MergePullRequest_falls_back_to_the_standard_output_when_the_edge_is_not_wired(string edge, string output, string inputContains)
    {
        var snapshot = edge switch
        {
            LoopOutputs.OnMergeConflict => MergeSnapshot(mergeable: false),
            LoopOutputs.OnCiFailed => MergeSnapshot(ci: RemotePrCiStatus.Failed) with
            {
                FailedChecks = new[] { new RemotePrCheck("build", "failure", "https://ci/build", "tsc: 3 errors", "991") },
            },
            _ => MergeSnapshot(state: "closed", merged: true),
        };
        var merged = edge == LoopOutputs.OnMerged;
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "31", It.IsAny<string?>())).ReturnsAsync(merged);
        ExpectGateThenSnapshot(remote, "31", snapshot);
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;
        // Another edge is wired, so only the chosen one is missing.
        var (id, runId, runNodeId) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/31", "ild/wi-x-run-31",
            wiredEdges: LoopOutputs.OnApproved);

        var result = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: false);

        Assert.Equal(merged, result!.Merged);
        if (!merged) Assert.Equal(output, result.FiredOutput);
        if (!merged) Assert.Equal(edge, result.FiredEdge);
        VerifyFallback(engine, runId, runNodeId, edge, output, inputContains);
        var run = await db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, TestContext.Current.CancellationToken);
        Assert.NotNull(PrSnapshotJson.TryParse(run.PrSnapshot));
    }

    [Fact]
    public async Task MergeGreenPullRequest_by_a_chat_goes_on_along_the_standard_output_when_on_merged_is_not_wired()
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "33", It.IsAny<string?>())).ReturnsAsync(true);
        ExpectGateThenSnapshot(remote, "33", MergeSnapshot(state: "closed", merged: true));
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;
        var (id, runId, runNodeId) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/33", "ild/wi-x-run-33",
            wiredEdges: nameof(EdgeType.OnSuccess));

        var result = await mgr.MergeGreenPullRequestAsync(WorkItemActor.Chat("alice", Guid.NewGuid()), id, deleteBranch: false);

        Assert.True(result!.Merged);
        VerifyFallback(engine, runId, runNodeId, LoopOutputs.OnMerged, "OnSuccess", "was merged");
    }

    [Fact]
    public async Task MergePullRequest_already_merged_elsewhere_is_not_logged_as_a_failed_merge()
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "32", It.IsAny<string?>())).ReturnsAsync(false);
        ExpectGateThenSnapshot(remote, "32", MergeSnapshot(state: "closed", merged: true));
        var (mgr, db, repoId, _, eventLog) = SetupCore(out var engine1, remote);
        using var _ = db;
        var (id, runId, _) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/32", "ild/wi-x-run-32", wiredEdges: LoopOutputs.OnMerged);

        await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: false);

        Assert.True((await db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, TestContext.Current.CancellationToken)).IsPrMerged);

        eventLog.Verify(e => e.AppendAsync(It.IsAny<Guid>(), EventType.PrMergeFailed, It.IsAny<string>(),
            It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()), Times.Never);
    }

    /// <summary>
    /// The pull request as the operator's merge meets it: green on the gate's read, then <paramref name="afterMerge"/>
    /// (green again when not given) on the read that follows the merge.
    /// </summary>
    private static void ExpectGateThenSnapshot(Mock<IRemoteProvider> remote, string prNumber, RemotePrSnapshot? afterMerge = null)
        => remote.SetupSequence(r => r.GetPullRequestSnapshotAsync(MergeRepoCloneUrl, prNumber))
            .ReturnsAsync(MergeSnapshot())
            .ReturnsAsync(afterMerge ?? MergeSnapshot());

    private static RemotePrSnapshot MergeSnapshot(
        string state = "open", bool merged = false, bool? mergeable = true, RemotePrCiStatus ci = RemotePrCiStatus.Passed,
        bool approved = false, bool changesRequested = false)
        => new RemotePrSnapshot("t", "b", state, merged, mergeable, mergeable == false ? "dirty" : "clean", ci, Array.Empty<RemotePrCheck>(),
            approved, changesRequested, Array.Empty<RemotePrConversationEntry>(), DateTime.UtcNow) with { HeadSha = "head-1" };

    private static readonly WorkItemActor GrantActor = WorkItemActor.External("instance-user", "Claude", Guid.NewGuid());

    [Fact]
    public async Task GrantMerge_merges_a_green_pull_request_parked_on_its_node_naming_the_head_and_the_grant()
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "51", "abc123")).ReturnsAsync(true);
        remote.Setup(r => r.GetPullRequestSnapshotAsync(MergeRepoCloneUrl, "51")).ReturnsAsync(MergeSnapshot() with { HeadSha = "abc123" });
        using var server = new FakeWorkItemServerHarness();
        var (mgr, db, repoId, _, eventLog) = SetupCore(out var engine, remote, server);
        using var _ = db;
        var (id, runId, runNodeId) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/51", "ild/wi-x-run-51", wiredEdges: LoopOutputs.OnMerged);

        var result = await mgr.MergeGreenPullRequestAsync(GrantActor, id, deleteBranch: false);

        Assert.True(result!.Merged);
        remote.Verify(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "51", "abc123"), Times.Once);
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(runId, runNodeId, It.Is<NodeSignal>(s => s.EdgeName == LoopOutputs.OnMerged),
            It.IsAny<string>(), LoopOutputs.OnMerged, GrantActor), Times.Once);

        eventLog.Verify(e => e.AppendAsync(runId, EventType.PrMerged, It.Is<string>(m => m.Contains("merged by Claude")), It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()), Times.Once);
        var merged = Assert.Single(await mgr.GetHistoryAsync(id, TestContext.Current.CancellationToken) ?? [], h => h.Field == "pullRequest.merged");
        Assert.Equal(RemoteWorkItemActorKind.ExternalAgent, merged.ActorKind);
        Assert.Equal(GrantActor.Detail, merged.ActorDetail);
        Assert.Equal("https://example/repo/pulls/51", merged.NewValue);
    }

    [Fact]
    public async Task GrantMerge_history_names_the_grant_even_when_the_webhook_reports_the_merge_straight_after()
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "55", "abc123")).ReturnsAsync(true);
        using var server = new FakeWorkItemServerHarness();
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote, server);
        using var _ = db;
        var (id, runId, _) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/55", "ild/wi-x-run-55", wiredEdges: LoopOutputs.OnMerged);
        // The forge's merge webhook lands while the merge call is still working: the first thing after the merge is the snapshot read.
        var reads = 0;
        remote.Setup(r => r.GetPullRequestSnapshotAsync(MergeRepoCloneUrl, "55")).ReturnsAsync(() =>
        {
            if (reads++ > 0)
                mgr.RecordPullRequestAsync(WorkItemActor.System("instance-user", "pr webhook"), id, "https://example/repo/pulls/55", runId, merged: true).GetAwaiter().GetResult();
            return MergeSnapshot() with { HeadSha = "abc123" };
        });

        var result = await mgr.MergeGreenPullRequestAsync(GrantActor, id, deleteBranch: false);

        Assert.True(result!.Merged);
        var merged = Assert.Single(await mgr.GetHistoryAsync(id, TestContext.Current.CancellationToken) ?? [], h => h.Field == "pullRequest.merged");
        Assert.Equal(RemoteWorkItemActorKind.ExternalAgent, merged.ActorKind);
        Assert.Equal(GrantActor.Detail, merged.ActorDetail);
    }

    public static TheoryData<string> GrantRefusals => new() { "pending", "failed", "none", "changes", "conflict", "draft", "closed", "blocked", "unknown", "nohead" };

    [Theory]
    [MemberData(nameof(GrantRefusals))]
    public async Task GrantMerge_refuses_a_pull_request_that_is_not_green_and_changes_nothing(string problem)
    {
        var snapshot = problem switch
        {
            "pending" => MergeSnapshot(ci: RemotePrCiStatus.Pending),
            "failed" => MergeSnapshot(ci: RemotePrCiStatus.Failed),
            "none" => MergeSnapshot(ci: RemotePrCiStatus.None),
            "changes" => MergeSnapshot(changesRequested: true),
            "conflict" => MergeSnapshot(mergeable: false),
            "draft" => MergeSnapshot() with { Draft = true },
            "closed" => MergeSnapshot(state: "closed"),
            "blocked" => MergeSnapshot() with { MergeBlocked = true },
            "unknown" => MergeSnapshot(mergeable: null),
            _ => MergeSnapshot(),
        };
        snapshot = snapshot with { HeadSha = problem == "nohead" ? null : "abc123" };
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.GetPullRequestSnapshotAsync(MergeRepoCloneUrl, "52")).ReturnsAsync(snapshot);
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;
        var (id, runId, _) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/52", "ild/wi-x-run-52", wiredEdges: LoopOutputs.OnMerged);

        var result = await mgr.MergeGreenPullRequestAsync(GrantActor, id, deleteBranch: true);

        Assert.False(result!.Merged);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Null(result.FiredEdge);
        remote.Verify(r => r.MergePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Never);
        var run = await db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, TestContext.Current.CancellationToken);
        Assert.Equal(LoopRunStatus.WaitingHuman, run.Status);
    }

    [Theory]
    [MemberData(nameof(GrantRefusals))]
    public async Task OperatorMerge_refuses_a_pull_request_that_is_not_green_with_the_reason_and_never_merges(string problem)
    {
        var snapshot = problem switch
        {
            "pending" => MergeSnapshot(ci: RemotePrCiStatus.Pending),
            "failed" => MergeSnapshot(ci: RemotePrCiStatus.Failed),
            "none" => MergeSnapshot(ci: RemotePrCiStatus.None),
            "changes" => MergeSnapshot(changesRequested: true),
            "conflict" => MergeSnapshot(mergeable: false),
            "draft" => MergeSnapshot() with { Draft = true },
            "closed" => MergeSnapshot(state: "closed"),
            "blocked" => MergeSnapshot() with { MergeBlocked = true },
            "unknown" => MergeSnapshot(mergeable: null),
            _ => MergeSnapshot() with { HeadSha = null },
        };
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.GetPullRequestSnapshotAsync(MergeRepoCloneUrl, "60")).ReturnsAsync(snapshot);
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;
        var (id, runId, _) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/60", "ild/wi-x-run-60", wiredEdges: LoopOutputs.OnMerged);

        var result = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: true);

        Assert.False(result!.Merged);
        Assert.Equal(PrMergeGate.Refusal(snapshot), result.Error);
        Assert.Null(result.FiredEdge);
        remote.Verify(r => r.MergePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Never);
        var run = await db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, TestContext.Current.CancellationToken);
        Assert.Equal(LoopRunStatus.WaitingHuman, run.Status);
    }

    [Fact]
    public async Task OperatorMerge_pins_the_head_it_read_and_records_the_merge_under_the_person()
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "61", "head-1")).ReturnsAsync(true);
        ExpectGateThenSnapshot(remote, "61", MergeSnapshot(state: "closed", merged: true));
        using var server = new FakeWorkItemServerHarness();
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote, server);
        using var _ = db;
        var (id, runId, runNodeId) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/61", "ild/wi-x-run-61", wiredEdges: LoopOutputs.OnMerged);

        var result = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: false);

        Assert.True(result!.Merged);
        remote.Verify(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "61", "head-1"), Times.Once);
        var merged = Assert.Single(await mgr.GetHistoryAsync(id, TestContext.Current.CancellationToken) ?? [], h => h.Field == "pullRequest.merged");
        Assert.Equal(RemoteWorkItemActorKind.Human, merged.ActorKind);
        Assert.Equal(TestActors.Human.Username, merged.Username);
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(runId, runNodeId, It.Is<NodeSignal>(s => s.EdgeName == LoopOutputs.OnMerged),
            It.IsAny<string>(), LoopOutputs.OnMerged, TestActors.Human), Times.Once);
    }

    [Fact]
    public async Task OperatorMerge_reports_a_head_that_moved_as_a_refusal()
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.GetPullRequestSnapshotAsync(MergeRepoCloneUrl, "62")).ReturnsAsync(MergeSnapshot());
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "62", "head-1")).ThrowsAsync(new RemoteHeadMovedException("head-1", "def456"));
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;
        var (id, _, _) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/62", "ild/wi-x-run-62", wiredEdges: LoopOutputs.OnMerged);

        var result = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: true);

        Assert.False(result!.Merged);
        Assert.Contains("head moved", result.Error);
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Never);
    }

    [Fact]
    public async Task GrantMerge_refuses_a_run_that_is_not_parked_on_its_pr_node()
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.GetPullRequestSnapshotAsync(MergeRepoCloneUrl, "53")).ReturnsAsync(MergeSnapshot() with { HeadSha = "abc123" });
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;
        var (id, _, _) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/53", "ild/wi-x-run-53", LoopRunStatus.Running, LoopOutputs.OnMerged);

        var result = await mgr.MergeGreenPullRequestAsync(GrantActor, id, deleteBranch: true);

        Assert.False(result!.Merged);
        Assert.Contains("not parked", result.Error);
        remote.Verify(r => r.MergePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task GrantMerge_reports_a_head_that_moved_as_a_refusal()
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.GetPullRequestSnapshotAsync(MergeRepoCloneUrl, "54")).ReturnsAsync(MergeSnapshot() with { HeadSha = "abc123" });
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "54", "abc123")).ThrowsAsync(new RemoteHeadMovedException("abc123", "def456"));
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;
        var (id, _, _) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/54", "ild/wi-x-run-54", wiredEdges: LoopOutputs.OnMerged);

        var result = await mgr.MergeGreenPullRequestAsync(GrantActor, id, deleteBranch: true);

        Assert.False(result!.Merged);
        Assert.Contains("CI must pass again", result.Error);
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Never);
    }

    [Theory]
    [InlineData(LoopOutputs.OnMergeConflict)]
    [InlineData(LoopOutputs.OnCiFailed)]
    [InlineData(LoopOutputs.OnMerged)]
    public async Task MergePullRequest_refused_fires_the_edge_the_fresh_snapshot_names(string edge)
    {
        var snapshot = edge switch
        {
            LoopOutputs.OnMergeConflict => MergeSnapshot(mergeable: false),
            LoopOutputs.OnCiFailed => MergeSnapshot(ci: RemotePrCiStatus.Failed),
            _ => MergeSnapshot(state: "closed", merged: true),
        };
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "21", It.IsAny<string?>())).ReturnsAsync(false);
        ExpectGateThenSnapshot(remote, "21", snapshot);
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;
        var (id, runId, runNodeId) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/21", "ild/wi-x-run-21", wiredEdges: edge);

        var result = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: true);

        Assert.False(result!.Merged);
        Assert.Equal(edge, result.FiredEdge);
        Assert.Null(result.Error);
        VerifyFiredOnly(engine, runId, runNodeId, edge);
        remote.Verify(r => r.DeleteBranchAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task MergePullRequest_marks_the_run_merged_and_leaves_the_fired_edge_for_a_poll_to_deliver_if_it_cannot()
    {
        var snapshot = MergeSnapshot(state: "closed", merged: true);
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "22", It.IsAny<string?>())).ReturnsAsync(true);
        ExpectGateThenSnapshot(remote, "22", snapshot);
        var (mgr, db, repoId, _, _) = SetupCore(out var engine0, remote);
        using var _ = db;
        var (_, runId, _) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/22", "ild/wi-x-run-22", wiredEdges: LoopOutputs.OnMerged);

        await mgr.MergePullRequestAsync(TestActors.Human, (await db.Context.LoopRuns.SingleAsync(r => r.Id == runId, TestContext.Current.CancellationToken)).WorkItemId, deleteBranch: false);

        var run = await db.Context.LoopRuns.AsNoTracking().SingleAsync(r => r.Id == runId, TestContext.Current.CancellationToken);
        Assert.True(run.IsPrMerged);
        Assert.DoesNotContain(LoopOutputs.OnMerged, PrNodeEdges.ParseStates(run.PrPolledEdgeStates));
        Assert.NotNull(PrSnapshotJson.TryParse(run.PrSnapshot));
    }

    [Fact]
    public async Task MergePullRequest_the_forge_refusing_a_pull_request_that_passed_the_gate_fires_nothing_and_says_why()
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "23", It.IsAny<string?>())).ReturnsAsync(false);
        ExpectGateThenSnapshot(remote, "23", MergeSnapshot(ci: RemotePrCiStatus.Pending));
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;
        var (id, runId, _) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/23", "ild/wi-x-run-23");

        var result = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: true);

        Assert.False(result!.Merged);
        Assert.Null(result.FiredEdge);
        Assert.Contains("checks", result.Error);
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Never);
        Assert.Equal(LoopRunStatus.WaitingHuman, db.Context.LoopRuns.AsNoTracking().Single(r => r.Id == runId).Status);
    }

    [Fact]
    public async Task MergePullRequest_refused_with_changes_requested_suggests_on_rejected_only_when_wired()
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.GetPullRequestSnapshotAsync(MergeRepoCloneUrl, "24")).ReturnsAsync(MergeSnapshot(changesRequested: true));
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;
        var (id, runId, _) = SeedPrAwaitingMerge(mgr, db, repoId, "https://example/repo/pulls/24", "ild/wi-x-run-24");

        var unwired = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: true);
        Assert.Null(unwired!.SuggestedEdge);

        var prNodeId = db.Context.LoopRuns.Single(r => r.Id == runId).CurrentNodeId!.Value;
        var targetId = Guid.NewGuid();
        var versionId = db.Context.LoopNodes.Single(n => n.Id == prNodeId).LoopTemplateVersionId;
        db.Context.LoopNodes.Add(new LoopNode { Id = targetId, LoopTemplateVersionId = versionId, NodeType = NodeType.AI, Label = "fix" });
        db.Context.LoopNodeEdges.Add(new LoopNodeEdge
        {
            Id = Guid.NewGuid(), SourceNodeId = prNodeId, TargetNodeId = targetId,
            EdgeType = EdgeType.Custom, Name = LoopOutputs.OnRejected,
        });
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var wired = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: true);

        Assert.False(wired!.Merged);
        Assert.Equal(LoopOutputs.OnRejected, wired.SuggestedEdge);
        Assert.NotNull(wired.Error);
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Never);
    }

    [Fact]
    public async Task MergePullRequest_branch_delete_failure_is_reported_but_does_not_block_continuation()
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "11", It.IsAny<string?>())).ReturnsAsync(true);
        ExpectGateThenSnapshot(remote, "11");
        remote.Setup(r => r.DeleteBranchAsync(MergeRepoCloneUrl, "ild/wi-x-run-4")).ReturnsAsync(false);
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;

        var (id, runId, runNodeId) = SeedPrAwaitingMerge(
            mgr, db, repoId, "https://example/repo/pulls/11", "ild/wi-x-run-4", wiredEdges: LoopOutputs.OnMerged);

        var result = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: true);

        Assert.True(result!.Merged);
        Assert.False(result.BranchDeleted);
        Assert.NotNull(result.BranchWarning);
        // The merge succeeded, so the loop still advances along on_merged.
        VerifyFiredOnly(engine, runId, runNodeId, LoopOutputs.OnMerged);
    }

    [Fact]
    public async Task MergePullRequest_with_a_run_that_is_not_waiting_still_reports_the_merge()
    {
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.MergePullRequestAsync(MergeRepoCloneUrl, "13", It.IsAny<string?>())).ReturnsAsync(true);
        ExpectGateThenSnapshot(remote, "13");
        var (mgr, db, repoId, _, _) = SetupCore(out var engine, remote);
        using var _ = db;

        var (id, _, _) = SeedPrAwaitingMerge(
            mgr, db, repoId, "https://example/repo/pulls/13", "ild/wi-x-run-5", LoopRunStatus.Running);

        var result = await mgr.MergePullRequestAsync(TestActors.Human, id, deleteBranch: false);

        Assert.NotNull(result);
        Assert.True(result!.Merged);
        Assert.Null(result.Error);
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Never);
    }

    [Fact]
    public async Task MergePullRequest_returns_null_for_unknown_workitem()
    {
        var remote = new Mock<IRemoteProvider>();
        var (mgr, db, _, _, _) = SetupCore(out var engine, remote);
        using var dispose = db;

        Assert.Null(await mgr.MergePullRequestAsync(TestActors.Human, Guid.NewGuid().ToString(), deleteBranch: true));
        engine.Verify(eng => eng.DeliverHumanFeedbackAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>()), Times.Never);
    }

    // ---- TransitionAsync (canonical generic transition) ------------------

    [Fact]
    public async Task TransitionAsync_returns_false_for_unknown_workitem()
    {
        var (mgr, db, _, _, _) = Setup();
        using var _ = db;

        Assert.False((await mgr.TransitionAsync(TestActors.Human, Guid.NewGuid().ToString(), RemoteWorkItemStatus.Done)));
    }

    [Fact]
    public async Task TransitionAsync_to_HumanFeedback_stores_reason_and_actions()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "t", "", repoId);
        var runId = SeedLoopRun(db, id);
        await db.Server.PutFromBeforeClaimsAsync(id, RemoteWorkItemStatus.Running);
        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.HumanFeedback, "Need approval", "[\"approve\",\"reject\"]",
            currentLoopRunId: runId);

        var wi = await mgr.GetWorkItemAsync(id);
        Assert.Equal(RemoteWorkItemStatus.HumanFeedback, wi!.Status);
        Assert.Equal("Need approval", wi.HumanFeedbackReason);
        Assert.Equal("[\"approve\",\"reject\"]", wi.HumanFeedbackActions);
    }

    [Fact]
    public async Task A_transition_never_writes_back_a_run_status_another_writer_changed_since_it_was_read()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "t", "", repoId);
        // Seeded through the shared context, so the store hands back this copy.
        var run = RunTimeline.SeedRun(db, id, RunTimeline.SeedVersion(db), LoopRunStatus.Running);
        await using (var other = db.Fresh())
            await other.LoopRuns.Where(r => r.Id == run.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, LoopRunStatus.Cancelled), cancellationToken: TestContext.Current.CancellationToken);

        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.Running, currentLoopRunId: run.Id);

        await using var read = db.Fresh();
        Assert.Equal(LoopRunStatus.Cancelled, (await read.LoopRuns.SingleAsync(r => r.Id == run.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task A_transitions_feedback_reason_reaches_the_runs_row_and_the_copy_its_caller_holds()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "t", "", repoId);
        var run = RunTimeline.SeedRun(db, id, RunTimeline.SeedVersion(db), LoopRunStatus.WaitingHuman);

        await db.Server.PutFromBeforeClaimsAsync(id, RemoteWorkItemStatus.Running);
        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.HumanFeedback, "Need approval", currentLoopRunId: run.Id);

        await using (var read = db.Fresh())
            Assert.Equal("Need approval", (await read.LoopRuns.SingleAsync(r => r.Id == run.Id, TestContext.Current.CancellationToken)).HumanFeedbackReason);
        // A later save of the caller's copy must not put the old reason back.
        Assert.Equal("Need approval", run.HumanFeedbackReason);
        await db.LoopRuns.UpdateRunAsync(run);
        await using (var read = db.Fresh())
            Assert.Equal("Need approval", (await read.LoopRuns.SingleAsync(r => r.Id == run.Id, TestContext.Current.CancellationToken)).HumanFeedbackReason);
    }

    [Fact]
    public async Task TransitionAsync_to_non_HumanFeedback_clears_feedback_fields()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "t", "", repoId);
        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.HumanFeedback, "reason", "actions");
        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.Backlog);

        var wi = await mgr.GetWorkItemAsync(id);
        Assert.Equal(RemoteWorkItemStatus.Backlog, wi!.Status);
        Assert.Null(wi.HumanFeedbackReason);
        Assert.Null(wi.HumanFeedbackActions);
    }

    [Fact]
    public async Task TransitionAsync_currentLoopRunId_null_leaves_existing_value()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "t", "", repoId);
        var runId = SeedLoopRun(db, id);
        db.Context.LoopRuns.Single(r => r.Id == runId).HumanFeedbackReason = "earlier-label";
        db.Context.SaveChanges();

        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.HumanFeedback, "needs a look", null,
            currentLoopRunId: null, humanFeedbackReason: "another-label");

        Assert.Equal("earlier-label", db.Fresh().LoopRuns.AsNoTracking().Single(r => r.Id == runId).HumanFeedbackReason);
    }

    [Fact]
    public async Task TransitionAsync_currentLoopRunId_GuidEmpty_clears_value()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "t", "", repoId);
        var runId = SeedLoopRun(db, id);
        db.Context.LoopRuns.Single(r => r.Id == runId).HumanFeedbackReason = "stale-label";
        db.Context.SaveChanges();

        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.Done, currentLoopRunId: Guid.Empty);

        Assert.Null(db.Fresh().LoopRuns.AsNoTracking().Single(r => r.Id == runId).HumanFeedbackReason);
    }

    [Fact]
    public async Task TransitionAsync_currentLoopRunId_value_sets_field()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "t", "", repoId);
        var newRunId = SeedLoopRun(db, id);

        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.Running, currentLoopRunId: newRunId);

        var after = await mgr.GetWorkItemAsync(id);
        Assert.Equal(newRunId, after!.CurrentLoopRunId);
    }

    [Fact]
    public async Task TransitionAsync_notifies_state_change_only_when_status_actually_changes()
    {
        var db = new TestDb();
        using var _ = db;
        var remote = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        var repo = new Repository { Id = Guid.NewGuid(), Name = "repo", RemoteProviderId = remote.Id, CloneUrl = "https://example/repo.git" };
        db.Context.RemoteProviders.Add(remote);
        db.Context.Repositories.Add(repo);
        db.Context.SaveChanges();
        var repoMgr = new Mock<IRepositoryManager>();
        var eventLog = new Mock<IEventLogService>();
        eventLog.Setup(e => e.AppendAsync(It.IsAny<Guid>(), It.IsAny<EventType>(), It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .ReturnsAsync(1L);
        var notifier = new Mock<IWorkItemNotifier>();
        var mgr = new WorkItemManagerBuilder(db)
        {
            RepoManager = repoMgr.Object,
            EventLog = eventLog.Object,
            Notifier = notifier.Object,
        }.Build();

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "t", "", repo.Id);
        notifier.Invocations.Clear();

        // Same-status transition: no state-change notification, but HumanFeedback
        // notification still fires when transitioning to HumanFeedback with a reason.
        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.HumanFeedback, "first");
        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.HumanFeedback, "second");

        notifier.Verify(n => n.WorkItemStateChangedAsync(id, It.IsAny<RemoteWorkItemStatus>(), RemoteWorkItemStatus.HumanFeedback), Times.Once);
        notifier.Verify(n => n.HumanFeedbackRequiredAsync(id, "first"), Times.Once);
        notifier.Verify(n => n.HumanFeedbackRequiredAsync(id, "second"), Times.Once);
    }

    // Creation has no prior status, so old and new are both the landing status.
    // The Taskboard's WorkItemStateChanged handler loads any item it doesn't yet
    // know about, so this single broadcast is what makes a freshly created item
    // appear without a manual refresh. The AI/MCP path forces Backlog regardless
    // of the repo's intake default (WorkQueue here) and must broadcast too.
    [Theory]
    [InlineData(false, RemoteWorkItemStatus.WorkQueue)]
    [InlineData(true, RemoteWorkItemStatus.Backlog)]
    public async Task CreateWorkItemAsync_notifies_state_change_so_clients_add_the_item_live(bool agentCreated, RemoteWorkItemStatus landing)
    {
        var db = new TestDb();
        using var _ = db;
        var remote = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        var repo = new Repository { Id = Guid.NewGuid(), Name = "repo", RemoteProviderId = remote.Id, CloneUrl = "https://example/repo.git", DefaultIntakeStatus = WorkItemStatus.WorkQueue };
        db.Context.RemoteProviders.Add(remote);
        db.Context.Repositories.Add(repo);
        db.Context.SaveChanges();
        var repoMgr = new Mock<IRepositoryManager>();
        var eventLog = new Mock<IEventLogService>();
        var notifier = new Mock<IWorkItemNotifier>();
        var mgr = new WorkItemManagerBuilder(db)
        {
            RepoManager = repoMgr.Object,
            EventLog = eventLog.Object,
            Notifier = notifier.Object,
        }.Build();

        var id = agentCreated
            ? await mgr.CreateWorkItemAsync(TestActors.Human, "t", "", repo.Id, Guid.NewGuid(), forceBacklog: true)
            : await mgr.CreateWorkItemAsync(TestActors.Human, "t", "", repo.Id);

        notifier.Verify(n => n.WorkItemStateChangedAsync(id, landing, landing), Times.Once);
    }

    // ---- Preview teardown on Done ----------------------------------------

    private static (WorkItemManager mgr, TestDb db, Guid repoId, Mock<IWorktreePreviewService> preview, Mock<IWorkItemNotifier> notifier, Mock<ILoopEngine> engine) SetupWithPreview()
    {
        var db = new TestDb();
        var remote = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        var repo = new Repository { Id = Guid.NewGuid(), Name = "repo", RemoteProviderId = remote.Id, CloneUrl = "https://example/repo.git" };
        db.Context.RemoteProviders.Add(remote);
        db.Context.Repositories.Add(repo);
        db.Context.SaveChanges();
        var repoMgr = new Mock<IRepositoryManager>();
        var eventLog = new Mock<IEventLogService>();
        var notifier = new Mock<IWorkItemNotifier>();
        var preview = new Mock<IWorktreePreviewService>();
        var engine = new Mock<ILoopEngine>();
        var mgr = new WorkItemManagerBuilder(db)
        {
            RepoManager = repoMgr.Object,
            EventLog = eventLog.Object,
            Notifier = notifier.Object,
            Preview = preview.Object,
            Engine = engine.Object,
        }.Build();
        return (mgr, db, repo.Id, preview, notifier, engine);
    }

    [Fact]
    public async Task Moving_to_Done_ends_the_run_parked_behind_the_item()
    {
        // Moving an item to Done says the work is over. The run has to end with
        // it: the
        // scheduler's Active Work Item Set is derived from live runs, so a run
        // left parked at a human gate under a Done card would be heartbeated
        // and hold a concurrency slot for the lifetime of the process.
        var (mgr, db, repoId, _, notifier, engine) = SetupWithPreview();
        using var _d = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var runId = SeedLoopRun(db, id);
        var parked = await db.Context.LoopRuns.FindAsync([runId], TestContext.Current.CancellationToken);
        parked!.Status = LoopRunStatus.WaitingHuman;
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        await mgr.MoveAsync(TestActors.Human, id, RemoteWorkItemStatus.Done);

        var after = db.Fresh().LoopRuns.First(r => r.Id == runId);
        Assert.NotEqual(LoopRunStatus.WaitingHuman, after.Status);
        Assert.NotNull(after.CompletedAt);
        // And so it no longer holds a slot or a heartbeat.
        Assert.DoesNotContain(id, await db.LoopRuns.GetActiveWorkItemIdsAsync());

        // Stopped, not cancelled: CancelRunAsync parks the work item in
        // HumanFeedback on the way past, which would leave a "Run cancelled"
        // message in the conversation of an item the human just finished and
        // pop a needs-attention toast on its card.
        engine.Verify(e => e.StopRunAsync(runId, It.IsAny<string>(), It.IsAny<Guid?>()), Times.Once);
        engine.Verify(e => e.CancelRunAsync(It.IsAny<Guid>()), Times.Never);
        notifier.Verify(n => n.WorkItemStateChangedAsync(
            id, It.IsAny<RemoteWorkItemStatus>(), RemoteWorkItemStatus.HumanFeedback), Times.Never);
    }

    [Fact]
    public async Task TransitionAsync_to_Done_stops_running_preview_and_notifies()
    {
        var (mgr, db, repoId, preview, notifier, _) = SetupWithPreview();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var runId = SeedLoopRun(db, id);
        var run = await db.Context.LoopRuns.FindAsync([runId], TestContext.Current.CancellationToken);
        run!.WorktreePath = "/tmp/worktrees/done-wi";
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        preview.Setup(p => p.IsPreviewRunning("/tmp/worktrees/done-wi")).Returns(true);

        await mgr.MoveAsync(TestActors.Human, id, RemoteWorkItemStatus.Done);

        preview.Verify(p => p.StopAsync("/tmp/worktrees/done-wi", It.IsAny<CancellationToken>()), Times.Once);
        notifier.Verify(n => n.PreviewStateChangedAsync(id), Times.Once);
    }

    [Fact]
    public async Task TransitionAsync_to_Done_does_not_stop_when_no_preview_running()
    {
        var (mgr, db, repoId, preview, notifier, _) = SetupWithPreview();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var runId = SeedLoopRun(db, id);
        var run = await db.Context.LoopRuns.FindAsync([runId], TestContext.Current.CancellationToken);
        run!.WorktreePath = "/tmp/worktrees/done-wi";
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        preview.Setup(p => p.IsPreviewRunning(It.IsAny<string>())).Returns(false);

        await mgr.MoveAsync(TestActors.Human, id, RemoteWorkItemStatus.Done);

        preview.Verify(p => p.StopAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        notifier.Verify(n => n.PreviewStateChangedAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task TransitionAsync_to_non_Done_leaves_running_preview_alone()
    {
        var (mgr, db, repoId, preview, _, _) = SetupWithPreview();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var runId = SeedLoopRun(db, id);
        var run = await db.Context.LoopRuns.FindAsync([runId], TestContext.Current.CancellationToken);
        run!.WorktreePath = "/tmp/worktrees/running-wi";
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        preview.Setup(p => p.IsPreviewRunning(It.IsAny<string>())).Returns(true);

        // Moving to Running (e.g. resuming) must not tear down the preview.
        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.Running);

        preview.Verify(p => p.StopAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CleanupToDoneAsync_stops_running_preview()
    {
        var (mgr, db, repoId, preview, notifier, _) = SetupWithPreview();
        using var _ = db;

        var lt = new LoopTemplate { Id = Guid.NewGuid(), Name = "test" };
        db.Context.LoopTemplates.Add(lt);
        var ltv = new LoopTemplateVersion
        {
            Id = Guid.NewGuid(),
            LoopTemplateId = lt.Id,
            VersionNumber = 1,
            CreatedAt = DateTime.UtcNow,
        };
        db.Context.LoopTemplateVersions.Add(ltv);
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = id,
            LoopTemplateVersionId = ltv.Id,
            Status = LoopRunStatus.Failed,
            StartedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow,
            WorktreePath = "/tmp/worktrees/cleanup-wi",
        };
        db.Context.LoopRuns.Add(run);
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        preview.Setup(p => p.IsPreviewRunning("/tmp/worktrees/cleanup-wi")).Returns(true);

        await mgr.CleanupToDoneAsync(TestActors.Human, id);

        preview.Verify(p => p.StopAsync("/tmp/worktrees/cleanup-wi", It.IsAny<CancellationToken>()), Times.Once);
        notifier.Verify(n => n.PreviewStateChangedAsync(id), Times.Once);
    }

    // Through the same contract the poller writes with, so a test cannot pass
    // on a blob the production reader would reject.
    private static string SerializePrSnapshot(RemotePrSnapshot snapshot)
        => PrSnapshotJson.Serialize(snapshot);

    [Fact]
    public async Task GetWorkItemAsync_leaves_PrStatus_null_when_run_has_no_snapshot()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        SeedRunWithVersion(db, id);

        var wi = await mgr.GetWorkItemAsync(id);
        Assert.Null(wi!.PrStatus);
    }

    [Fact]
    public async Task GetWorkItemAsync_projects_PrStatus_from_run_snapshot()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var (runId, _) = SeedRunWithVersion(db, id);
        var run = await db.Context.LoopRuns.FindAsync([runId], TestContext.Current.CancellationToken);
        run!.PrSnapshot = SerializePrSnapshot(new RemotePrSnapshot(
            Title: "Add feature",
            Body: "body",
            State: "open",
            Merged: false,
            Mergeable: false,
            MergeableState: "dirty",
            Ci: RemotePrCiStatus.Passed,
            FailedChecks: Array.Empty<RemotePrCheck>(),
            Approved: true,
            ChangesRequested: true,
            Conversation: Array.Empty<RemotePrConversationEntry>(),
            FetchedAt: DateTime.UtcNow));
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Only the badge-relevant fields are projected — title/body/conversation
        // are intentionally dropped so the board card stays lightweight.
        var status = (await mgr.GetWorkItemAsync(id))!.PrStatus;
        Assert.NotNull(status);
        Assert.Equal("open", status!.State);
        Assert.False(status.Merged);
        Assert.False(status.Mergeable);
        Assert.Equal("dirty", status.MergeableState);
        Assert.Equal(RemotePrCiStatus.Passed, status.Ci);
        Assert.True(status.Approved);
        Assert.True(status.ChangesRequested);
    }

    [Fact]
    public async Task GetWorkItemAsync_degrades_corrupt_PrSnapshot_to_null_PrStatus()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        var (runId, _) = SeedRunWithVersion(db, id);
        var run = await db.Context.LoopRuns.FindAsync([runId], TestContext.Current.CancellationToken);
        run!.PrSnapshot = "{ not valid json";
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var wi = await mgr.GetWorkItemAsync(id);
        Assert.Null(wi!.PrStatus);
    }

    // ──────────────────────────────────────────────────────────────────
    // PR history — WI-203 "PR disappears"
    //
    // A work item has no PR field of its own: WorkItemView.PrUrl is projected
    // from the *current* run, and "current" excludes Completed runs. So the
    // moment the engine finishes a run (CompleteRunAsync marks it Completed and
    // moves the item to Done) the PR link, branch and badges vanish from the
    // view even though the LoopRun row still carries the URL. Later the
    // retention sweeper deletes that row outright and the link is gone for good.
    //
    // The contract these tests pin: WorkItemView.PullRequests carries every PR
    // ever opened against the item — newest run first, deduplicated by URL —
    // and survives both the run going terminal and the run row being deleted.
    // PrUrl is left alone (ADR-0002: /api/v1 is add-only).
    // ──────────────────────────────────────────────────────────────────

    private static Guid SeedTemplateVersion(TestDb db)
    {
        var lt = new LoopTemplate { Id = Guid.NewGuid(), Name = "pr-history" };
        var ltv = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = lt.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        db.Context.LoopTemplates.Add(lt);
        db.Context.LoopTemplateVersions.Add(ltv);
        db.Context.SaveChanges();
        return ltv.Id;
    }

    /// <summary>
    /// One run of <paramref name="workItemId"/> carrying <paramref name="prUrl"/>.
    /// <paramref name="startedAt"/> is explicit because it is what orders PR
    /// history — pass distinct values to pin an order deterministically. A
    /// Running run is left without a completion timestamp: AppDbContext refuses
    /// to persist "running yet completed".
    /// </summary>
    private static Guid SeedRunWithPr(
        TestDb db,
        Guid ltvId,
        string workItemId,
        string prUrl,
        LoopRunStatus status,
        DateTime startedAt,
        bool merged = false,
        string? prSnapshot = null)
    {
        var runId = Guid.NewGuid();
        db.Context.LoopRuns.Add(new LoopRun
        {
            Id = runId,
            WorkItemId = workItemId,
            LoopTemplateVersionId = ltvId,
            Status = status,
            StartedAt = startedAt,
            CompletedAt = status == LoopRunStatus.Running ? null : startedAt.AddMinutes(5),
            PrUrl = prUrl,
            IsPrMerged = merged,
            PrSnapshot = prSnapshot,
            BranchName = $"ild/{workItemId}-run-{runId}",
        });
        db.Context.SaveChanges();
        return runId;
    }

    /// <summary>
    /// Finish a run the way <c>LoopEngine.CompleteRunAsync</c> does — the run
    /// goes Completed and the work item goes Done — which is the exact sequence
    /// that makes the PR disappear today.
    /// </summary>
    private static async Task CompleteRunAndFinishItemAsync(WorkItemManager mgr, TestDb db, Guid runId, string workItemId)
    {
        var run = await db.Context.LoopRuns.FindAsync(runId);
        run!.Status = LoopRunStatus.Completed;
        run.CompletedAt = DateTime.UtcNow;
        await db.Context.SaveChangesAsync();
        await mgr.TransitionAsync(TestActors.Human, workItemId, RemoteWorkItemStatus.Done, currentLoopRunId: runId);
    }

    [Fact]
    public async Task PrHistory_survives_the_run_completing_and_the_item_going_Done()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var ltvId = SeedTemplateVersion(db);

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "ship it", "", repoId);
        var runId = SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/1", LoopRunStatus.Running, DateTime.UtcNow.AddHours(-1));

        await db.Server.PutFromBeforeClaimsAsync(id, RemoteWorkItemStatus.Running);

        // While the run is alive the PR is visible both ways.
        var before = await mgr.GetWorkItemAsync(id);
        Assert.Equal("https://forgejo/repo/pulls/1", before!.PrUrl);
        Assert.Equal(new[] { "https://forgejo/repo/pulls/1" }, before.PullRequests.Select(p => p.Url));

        await CompleteRunAndFinishItemAsync(mgr, db, runId, id);

        var after = await mgr.GetWorkItemAsync(id);
        Assert.Equal(RemoteWorkItemStatus.Done, after!.Status);
        Assert.Equal(new[] { "https://forgejo/repo/pulls/1" }, after.PullRequests.Select(p => p.Url));
    }

    [Fact]
    public async Task PrHistory_survives_CleanupToDoneAsync()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var ltvId = SeedTemplateVersion(db);

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "clean me up", "", repoId);
        SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/7", LoopRunStatus.Running, DateTime.UtcNow.AddHours(-1));

        Assert.True(await mgr.CleanupToDoneAsync(TestActors.Human, id));

        var after = await mgr.GetWorkItemAsync(id);
        Assert.Equal(RemoteWorkItemStatus.Done, after!.Status);
        Assert.Equal(new[] { "https://forgejo/repo/pulls/7" }, after.PullRequests.Select(p => p.Url));
    }

    [Fact]
    public async Task PrHistory_lists_every_PR_across_sequential_runs_newest_first()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var ltvId = SeedTemplateVersion(db);

        // Three attempts at the same item, each (per ADR-0008) with its own run,
        // branch and PR. All three PRs belong to the item's history.
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "third time lucky", "", repoId);
        SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/10", LoopRunStatus.Completed, DateTime.UtcNow.AddHours(-3));
        SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/11", LoopRunStatus.Failed, DateTime.UtcNow.AddHours(-2));
        var newest = SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/12", LoopRunStatus.Running, DateTime.UtcNow.AddHours(-1));

        await CompleteRunAndFinishItemAsync(mgr, db, newest, id);

        // Newest run first — the order the detail view renders, so the PR a
        // human most likely wants is at the top.
        var after = await mgr.GetWorkItemAsync(id);
        Assert.Equal(
            new[]
            {
                "https://forgejo/repo/pulls/12",
                "https://forgejo/repo/pulls/11",
                "https://forgejo/repo/pulls/10",
            },
            after!.PullRequests.Select(p => p.Url));
    }

    [Fact]
    public async Task PrHistory_dedupes_a_PR_url_carried_by_more_than_one_run()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var ltvId = SeedTemplateVersion(db);

        // A retried run can be pointed back at the PR its predecessor opened
        // (PrSyncService and the manual Link PR action both write the URL onto
        // whatever run is current). The same URL is one PR, listed once.
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "retried", "", repoId);
        SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/5", LoopRunStatus.Failed, DateTime.UtcNow.AddHours(-3));
        SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/9", LoopRunStatus.Completed, DateTime.UtcNow.AddHours(-2));
        var newest = SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/5", LoopRunStatus.Running, DateTime.UtcNow.AddHours(-1));

        await CompleteRunAndFinishItemAsync(mgr, db, newest, id);

        var history = (await mgr.GetWorkItemAsync(id))!.PullRequests;
        Assert.Equal(
            new[] { "https://forgejo/repo/pulls/5", "https://forgejo/repo/pulls/9" },
            history.Select(p => p.Url));
        // The surviving entry is the newest sighting of that URL.
        Assert.Equal(newest, history[0].RunId);
    }

    [Fact]
    public async Task ListAsync_exposes_the_same_PR_history_as_GetWorkItemAsync()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var ltvId = SeedTemplateVersion(db);

        // The taskboard reads ListAsync, the detail dialog reads
        // GetWorkItemAsync — both project the current run and both drop the PR
        // the same way, so both have to be pinned.
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "board and dialog agree", "", repoId);
        SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/20", LoopRunStatus.Completed, DateTime.UtcNow.AddHours(-2));
        var newest = SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/21", LoopRunStatus.Running, DateTime.UtcNow.AddHours(-1));

        await CompleteRunAndFinishItemAsync(mgr, db, newest, id);

        var listed = (await mgr.ListAsync(null, null, null, 0, 100)).Single(v => v.Id == id);
        var fetched = (await mgr.GetWorkItemAsync(id))!;
        Assert.Equal(
            new[] { "https://forgejo/repo/pulls/21", "https://forgejo/repo/pulls/20" },
            listed.PullRequests.Select(p => p.Url));
        Assert.Equal(fetched.PullRequests.Select(p => p.Url), listed.PullRequests.Select(p => p.Url));
    }

    [Fact]
    public async Task PrHistory_survives_deletion_of_the_LoopRun_row()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var ltvId = SeedTemplateVersion(db);

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "swept", "", repoId);
        var runId = SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/33", LoopRunStatus.Running, DateTime.UtcNow.AddHours(-1));
        await CompleteRunAndFinishItemAsync(mgr, db, runId, id);

        // Reading the item before the sweep is deliberate, not incidental: in
        // production a Done item is viewed many times over the days before
        // RunRetentionDays elapses, so recording PR history lazily on read is a
        // legitimate implementation. What is *not* legitimate is aggregating
        // over live LoopRun rows — WorktreeRetentionSweeper hard-deletes
        // non-Retain terminal runs past the retention window, and "forever" has
        // to outlive that.
        Assert.Equal(new[] { "https://forgejo/repo/pulls/33" }, (await mgr.GetWorkItemAsync(id))!.PullRequests.Select(p => p.Url));

        Assert.True(await db.LoopRuns.DeleteAsync(runId));
        Assert.Empty(db.Fresh().LoopRuns.Where(r => r.WorkItemId == id));

        var after = await mgr.GetWorkItemAsync(id);
        Assert.Equal(new[] { "https://forgejo/repo/pulls/33" }, after!.PullRequests.Select(p => p.Url));
    }

    [Fact]
    public async Task PrHistory_entries_carry_the_run_merged_flag_and_badge_status()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var ltvId = SeedTemplateVersion(db);

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "merged one", "", repoId);
        var startedAt = DateTime.UtcNow.AddHours(-1);
        var runId = SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/44", LoopRunStatus.Running, startedAt,
            merged: true,
            prSnapshot: SerializePrSnapshot(new RemotePrSnapshot(
                Title: "Add feature",
                Body: "body",
                State: "closed",
                Merged: true,
                Mergeable: null,
                MergeableState: "clean",
                Ci: RemotePrCiStatus.Passed,
                FailedChecks: Array.Empty<RemotePrCheck>(),
                Approved: true,
                ChangesRequested: false,
                Conversation: Array.Empty<RemotePrConversationEntry>(),
                FetchedAt: DateTime.UtcNow)));

        await CompleteRunAndFinishItemAsync(mgr, db, runId, id);

        // A history entry has to stand on its own: the run it came from is on
        // its way to being reclaimed, so the link, who opened it, whether it
        // landed and its last known badge state all live on the entry.
        var pr = Assert.Single((await mgr.GetWorkItemAsync(id))!.PullRequests);
        Assert.Equal("https://forgejo/repo/pulls/44", pr.Url);
        Assert.Equal(runId, pr.RunId);
        Assert.True(pr.Merged);
        Assert.NotNull(pr.Status);
        Assert.Equal("closed", pr.Status!.State);
        Assert.Equal(RemotePrCiStatus.Passed, pr.Status.Ci);
        Assert.NotNull(pr.CreatedAt);
    }

    [Fact]
    public async Task PrUrl_keeps_meaning_the_current_runs_PR_once_history_exists()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var ltvId = SeedTemplateVersion(db);

        // /api/v1 is add-only (ADR-0002): PR history is a new collection, and
        // prUrl must keep pointing at the current run's PR — never at the
        // newest history entry — so existing clients see no behaviour change.
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "add only", "", repoId);
        SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/60", LoopRunStatus.Completed, DateTime.UtcNow.AddHours(-2));
        var current = SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/61", LoopRunStatus.Running, DateTime.UtcNow.AddHours(-1));

        Assert.Equal("https://forgejo/repo/pulls/61", (await mgr.GetWorkItemAsync(id))!.PrUrl);

        await CompleteRunAndFinishItemAsync(mgr, db, current, id);

        var after = await mgr.GetWorkItemAsync(id);
        Assert.Null(after!.PrUrl);
        Assert.Equal(
            new[] { "https://forgejo/repo/pulls/61", "https://forgejo/repo/pulls/60" },
            after.PullRequests.Select(p => p.Url));
    }

    // ──────────────────────────────────────────────────────────────────
    // PR history lives on the work item, i.e. on the WorkItem server — not in
    // this ILD instance's database. A worktree, a branch and a PR snapshot are
    // throwaway; the PR touches the repository and is part of the work item.
    // ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task PrHistory_survives_the_ILD_instance_being_reset()
    {
        using var server = new FakeWorkItemServerHarness();
        var (mgr, db, repoId, _, _) = Setup(server);
        var ltvId = SeedTemplateVersion(db);

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "outlives its instance", "", repoId);
        var runId = SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/77", LoopRunStatus.Running, DateTime.UtcNow.AddHours(-1));
        await CompleteRunAndFinishItemAsync(mgr, db, runId, id);
        Assert.Equal(new[] { "https://forgejo/repo/pulls/77" }, (await mgr.GetWorkItemAsync(id))!.PullRequests.Select(p => p.Url));

        // Wipe the ILD instance: its database goes, taking every LoopRun,
        // worktree and branch with it. The work-item server keeps running.
        db.Dispose();
        using var restarted = new TestDb(server);
        var freshMgr = new WorkItemManagerBuilder(restarted).Build();

        Assert.Empty(restarted.Context.LoopRuns);
        var view = (await freshMgr.GetWorkItemAsync(id))!;
        Assert.Equal(new[] { "https://forgejo/repo/pulls/77" }, view.PullRequests.Select(p => p.Url));
        // Nothing local is left to attribute it to, and the run-scoped fields
        // are gone with the instance — the PR link is not.
        Assert.Null(view.PullRequests[0].RunId);
        Assert.Null(view.PrUrl);
        Assert.Null(view.WorktreePath);
    }

    [Fact]
    public async Task Linking_a_PR_by_hand_works_on_a_Done_item_with_no_current_run()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;

        // No run at all: the item is finished, and a human is recording the PR
        // that came out of it. The link belongs to the item, so it does not
        // need a run to hang on.
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "link it after the fact", "", repoId);
        await mgr.TransitionAsync(TestActors.Human, id, RemoteWorkItemStatus.Done);

        Assert.True(await mgr.LinkPullRequestAsync(TestActors.Human, id, "https://forgejo/repo/pulls/88"));

        var after = await mgr.GetWorkItemAsync(id);
        Assert.Equal(new[] { "https://forgejo/repo/pulls/88" }, after!.PullRequests.Select(p => p.Url));
        // prUrl is the current run's PR and there is no run — unchanged (ADR-0002).
        Assert.Null(after.PrUrl);
    }

    [Fact]
    public async Task A_work_item_carrying_the_same_PR_twice_still_reads()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var ltvId = SeedTemplateVersion(db);

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "duplicated", "", repoId);
        SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/5", LoopRunStatus.Running, DateTime.UtcNow.AddHours(-1));

        // The upsert never writes a URL twice, but data that predates it — or
        // that someone edited by hand — can. Reading the work item is not the
        // place to find out: it would take the whole taskboard down with it.
        var row = await db.Server.ServerDb.WorkItems.FirstAsync(w => w.Id == id, TestContext.Current.CancellationToken);
        row.PullRequestsJson =
            """
            [{"url":"https://forgejo/repo/pulls/5","loopRunId":null,"merged":false,"createdAt":"2026-04-01T00:00:00Z"},
             {"url":"https://forgejo/repo/pulls/5","loopRunId":null,"merged":true,"createdAt":"2026-04-01T00:00:00Z"}]
            """;
        await db.Server.ServerDb.SaveChangesAsync(TestContext.Current.CancellationToken);

        var pr = Assert.Single((await mgr.GetWorkItemAsync(id))!.PullRequests);
        Assert.Equal("https://forgejo/repo/pulls/5", pr.Url);
        // Collapsed to one entry, keeping what the duplicates knew between them.
        Assert.True(pr.Merged);
        Assert.Single((await mgr.ListAsync(null, null, null, 0, 100)).Single(v => v.Id == id).PullRequests);
    }

    [Fact]
    public async Task A_PR_the_server_already_holds_is_not_re_reported_on_every_read()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var ltvId = SeedTemplateVersion(db);

        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "read me twice", "", repoId);
        SeedRunWithPr(db, ltvId, id, "https://forgejo/repo/pulls/99", LoopRunStatus.Running, DateTime.UtcNow.AddHours(-1));

        await mgr.GetWorkItemAsync(id);
        var afterFirstRead = (await db.Server.Service.GetAsync(id, TestContext.Current.CancellationToken))!.UpdatedAt;
        await mgr.GetWorkItemAsync(id);
        await mgr.ListAsync(null, null, null, 0, 100);

        // Reads reconcile what the runs still carry, but a PR the item already
        // records is left alone — the taskboard polls this path continuously.
        var pr = Assert.Single((await db.Server.Service.GetAsync(id, TestContext.Current.CancellationToken))!.PullRequests);
        Assert.Equal("https://forgejo/repo/pulls/99", pr.Url);
        Assert.Equal(afterFirstRead, (await db.Server.Service.GetAsync(id, TestContext.Current.CancellationToken))!.UpdatedAt);
    }

    // ── Branch web link ──
    //
    // Read off local git only: the worktree's remote-tracking ref says the
    // branch is on origin, and the repository's clone URL plus its forge type
    // say where. Every missing piece yields no link rather than a guess.

    [Fact]
    public async Task GetBranchUrl_links_a_pushed_branch_on_its_forge_without_touching_the_network()
    {
        var remote = new Mock<IRemoteProvider>(MockBehavior.Strict);
        var (mgr, db, repoId, repoMgr, _) = SetupCore(out var engine, remote);
        using var _ = db;
        var (id, worktree) = await SeedWorktreeWorkItemAsync(mgr, db, repoId);
        try
        {
            repoMgr.Setup(r => r.RemoteBranchExistsAsync(worktree, PullBranchName)).ReturnsAsync(true);

            var url = await mgr.GetBranchUrlAsync((await mgr.GetWorkItemAsync(id))!);

            Assert.Equal("https://example/repo/src/branch/" + PullBranchName, url);
            repoMgr.Verify(r => r.FetchAsync(It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()), Times.Never);
            repoMgr.Verify(r => r.RemoteHasBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()), Times.Never);
        }
        finally
        {
            Directory.Delete(worktree, recursive: true);
        }
    }

    public static TheoryData<string> UnlinkableBranches() => new()
    {
        "not pushed",
        "no branch name",
        "no worktree path",
        "worktree gone",
        "repository gone",
        "provider gone",
        "unknown provider type",
        "ssh clone url",
        "git fails",
        "run pod lost",
    };

    [Theory]
    [MemberData(nameof(UnlinkableBranches))]
    public async Task GetBranchUrl_is_null_unless_every_piece_is_there(string scenario)
    {
        var (mgr, db, repoId, repoMgr, _) = Setup();
        using var _ = db;
        var (id, worktree) = await SeedWorktreeWorkItemAsync(mgr, db, repoId);
        try
        {
            repoMgr.Setup(r => r.RemoteBranchExistsAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
            var view = (await mgr.GetWorkItemAsync(id))!;
            Assert.NotNull(await mgr.GetBranchUrlAsync(view));

            switch (scenario)
            {
                case "not pushed":
                    repoMgr.Setup(r => r.RemoteBranchExistsAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(false);
                    break;
                case "no branch name":
                    // The link must match the name the Overview shows, so a
                    // missing name is not filled in from the run id.
                    view.BranchName = null;
                    break;
                case "no worktree path":
                    view.WorktreePath = "  ";
                    break;
                case "worktree gone":
                    Directory.Delete(worktree, recursive: true);
                    break;
                case "repository gone":
                    view.RunRepositoryId = Guid.NewGuid();
                    break;
                case "provider gone":
                    await db.Context.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF", TestContext.Current.CancellationToken);
                    var orphan = new Repository { Id = Guid.NewGuid(), Name = "orphan", RemoteProviderId = Guid.NewGuid(), CloneUrl = "https://example/orphan.git" };
                    db.Context.Repositories.Add(orphan);
                    await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
                    view.RunRepositoryId = orphan.Id;
                    break;
                case "unknown provider type":
                    var provider = await db.Context.RemoteProviders.SingleAsync(TestContext.Current.CancellationToken);
                    provider.Type = "GitLab";
                    await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
                    break;
                case "ssh clone url":
                    var repo = await db.Context.Repositories.SingleAsync(r => r.Id == repoId, TestContext.Current.CancellationToken);
                    repo.CloneUrl = "git@example:acme/repo.git";
                    await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
                    break;
                case "git fails":
                    repoMgr.Setup(r => r.RemoteBranchExistsAsync(It.IsAny<string>(), It.IsAny<string>()))
                        .ThrowsAsync(new InvalidOperationException("git exploded"));
                    break;
                case "run pod lost":
                    repoMgr.Setup(r => r.RemoteBranchExistsAsync(It.IsAny<string>(), It.IsAny<string>()))
                        .ThrowsAsync(new ILD.Core.Services.RunHosts.RunPodLostException(Guid.NewGuid(), "The run pod no longer exists and could not be made again."));
                    break;
            }

            Assert.Null(await mgr.GetBranchUrlAsync(view));
            // The item still opens, and says why its worktree cannot be read.
            Assert.Equal(scenario == "run pod lost", view.WorktreeProblem is not null);
        }
        finally
        {
            if (Directory.Exists(worktree))
                Directory.Delete(worktree, recursive: true);
        }
    }

    private sealed class CountingOptionsResolver(IWorkItemServerOptionsResolver inner) : IWorkItemServerOptionsResolver
    {
        public int Calls;

        public Task<WorkItemServerOptions> ResolveForRepositoryAsync(Guid? repositoryId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            return inner.ResolveForRepositoryAsync(repositoryId, ct);
        }

        public Task<WorkItemServerOptions> ResolveForWorkItemAsync(string workItemId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            return inner.ResolveForWorkItemAsync(workItemId, ct);
        }
    }

    private static Guid SeedRun(TestDb db, string workItemId, LoopRunStatus status, DateTime startedAt, string worktreePath)
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        db.Context.LoopTemplates.Add(template);
        db.Context.LoopTemplateVersions.Add(version);
        var runId = Guid.NewGuid();
        db.Context.LoopRuns.Add(new LoopRun
        {
            Id = runId,
            WorkItemId = workItemId,
            LoopTemplateVersionId = version.Id,
            Status = status,
            CreatedAt = startedAt,
            StartedAt = startedAt,
            WorktreePath = worktreePath,
        });
        db.Context.SaveChanges();
        return runId;
    }

    [Fact]
    public async Task Dependency_and_dependent_views_cost_the_same_queries_however_many_items_they_list()
    {
        using var db = new TestDb();
        var remote = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        var repo = new Repository { Id = Guid.NewGuid(), Name = "repo", RemoteProviderId = remote.Id, CloneUrl = "https://example/repo.git" };
        db.Context.RemoteProviders.Add(remote);
        db.Context.Repositories.Add(repo);
        db.Context.SaveChanges();
        var eventLog = new Mock<IEventLogService>();
        eventLog.Setup(e => e.AppendAsync(It.IsAny<Guid>(), It.IsAny<EventType>(), It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .ReturnsAsync(1L);
        var preview = new Mock<IWorktreePreviewService>();
        preview.Setup(p => p.IsPreviewRunning(It.IsAny<string>())).Returns((string path) => path == "/worktrees/a");
        var sql = new ILD.Tests.Integration.SqlCapture();
        await using var runsContext = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(db.Context.Database.GetDbConnection())
            .WithPostgresSemantics()
            .AddInterceptors(sql)
            .Options);
        var resolver = new CountingOptionsResolver(db.ServerOptions);
        var mgr = new WorkItemManagerBuilder(db)
        {
            EventLog = eventLog.Object,
            LoopRuns = new ILD.Data.Stores.LoopRunStore(runsContext),
            ServerOptions = resolver,
            Preview = preview.Object,
        }.Build();

        var target = await mgr.CreateWorkItemAsync(TestActors.Human, "target", "", repo.Id);
        var a = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repo.Id);
        var b = await mgr.CreateWorkItemAsync(TestActors.Human, "b", "", repo.Id);
        var c = await mgr.CreateWorkItemAsync(TestActors.Human, "c", "", repo.Id);
        var now = DateTime.UtcNow;
        // a: a live run beats a later failed one. b: the latest run speaks for it even
        // though it completed. c: no run at all.
        var aLive = SeedRun(db, a, LoopRunStatus.Running, now.AddHours(-3), "/worktrees/a");
        SeedRun(db, a, LoopRunStatus.Failed, now.AddHours(-1), "/worktrees/a-retry");
        SeedRun(db, b, LoopRunStatus.Completed, now.AddHours(-2), "/worktrees/b-old");
        var bLatest = SeedRun(db, b, LoopRunStatus.Completed, now.AddHours(-1), "/worktrees/b");
        foreach (var (id, reason) in new[] { (a, "waiting on review"), (c, "blocked upstream") })
            await mgr.ParkWithoutRunAsync(TestActors.Human, id, reason);
        var expected = new Dictionary<string, (Guid? Run, bool Preview, string? Reason)>
        {
            [target] = (null, false, null),
            [a] = (aLive, true, "waiting on review"),
            [b] = (bLatest, false, null),
            [c] = (null, false, "blocked upstream"),
        };

        async Task<(int Queries, int Resolves, IReadOnlyList<WorkItemView> Views)> Measure(Func<Task<IReadOnlyList<WorkItemView>>> read)
        {
            var queries = sql.Commands.Count();
            var resolves = resolver.Calls;
            var views = await read();
            return (sql.Commands.Count() - queries, resolver.Calls - resolves, views);
        }

        void AssertViews(IEnumerable<string> order, IReadOnlyList<WorkItemView> views)
        {
            Assert.Equal(order, views.Select(v => v.Id));
            foreach (var view in views)
                Assert.Equal(expected[view.Id], (view.CurrentLoopRunId, view.IsPreviewRunning, view.StatusReason));
        }

        var opts = await db.ServerOptions.ResolveForWorkItemAsync(target, TestContext.Current.CancellationToken);

        await mgr.AddDependencyAsync(TestActors.Human, target, a);
        var oneDependency = await Measure(() => mgr.GetDependenciesAsync(target));
        var oneDependent = await Measure(() => mgr.GetDependentsAsync(a));
        AssertViews([a], oneDependency.Views);
        AssertViews([target], oneDependent.Views);

        await mgr.AddDependencyAsync(TestActors.Human, target, c);
        await mgr.AddDependencyAsync(TestActors.Human, target, b);
        await mgr.AddDependencyAsync(TestActors.Human, b, a);
        var threeDependencies = await Measure(() => mgr.GetDependenciesAsync(target));
        var twoDependents = await Measure(() => mgr.GetDependentsAsync(a));

        var dependencyOrder = (await db.ServerClient.GetAsync(opts, target, TestContext.Current.CancellationToken))!.Dependencies;
        Assert.Equal(3, dependencyOrder.Count);
        AssertViews(dependencyOrder, threeDependencies.Views);
        var dependentOrder = (await db.ServerClient.ListAsync(opts, status: null, tags: null, ct: TestContext.Current.CancellationToken))
            .Where(w => w.Dependencies.Contains(a)).Select(w => w.Id).ToList();
        Assert.Equal(2, dependentOrder.Count);
        AssertViews(dependentOrder, twoDependents.Views);

        Assert.Equal(oneDependency.Queries, threeDependencies.Queries);
        Assert.Equal(oneDependent.Queries, twoDependents.Queries);
        Assert.All(new[] { oneDependency, threeDependencies, oneDependent, twoDependents }, m => Assert.Equal(1, m.Resolves));
    }

    [Fact]
    public async Task After_an_unanswered_write_an_edit_whose_item_holds_what_it_asks_for_as_stored_is_applied_and_one_that_differs_is_a_conflict()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var ct = TestContext.Current.CancellationToken;
        var asked = TestActors.Human with { Detail = "edit request 1 by chat 2" };
        var dependency = await mgr.CreateWorkItemAsync(TestActors.Human, "Dependency", "", repoId);
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "Old title", "", repoId);
        // What the unanswered write of this request did.
        await mgr.UpdateAsync(asked, id, "New title", "New description", ["b", "a"], branchNameOverride: "feature/x");
        await mgr.AddDependencyAsync(asked, id, dependency);
        var snapshot = new RequestPayloads.WorkItemEditSnapshot("Old title", "", [], null, null, null, null);
        RequestPayloads.WorkItemEdit Edit(string title = "New title", List<string>? tags = null, string description = "New description") =>
            new(title, description, tags ?? ["b", "a"], "  feature/x ", null, null, [dependency], null, null);

        Assert.Equal(WorkItemEditOutcome.Conflict, (await mgr.ApplyEditAsync(asked, id, Edit(), snapshot, earlierWriteUnanswered: false, ct)).Outcome);
        Assert.Equal(WorkItemEditOutcome.Applied, (await mgr.ApplyEditAsync(asked, id, Edit(), snapshot, earlierWriteUnanswered: true, ct)).Outcome);
        Assert.Equal(WorkItemEditOutcome.Conflict, (await mgr.ApplyEditAsync(TestActors.Human with { Detail = "edit request 3 by chat 2" }, id, Edit(), snapshot, true, ct)).Outcome);
        Assert.Equal(WorkItemEditOutcome.Conflict, (await mgr.ApplyEditAsync(asked, id, Edit(title: "Another title"), snapshot, true, ct)).Outcome);
        Assert.Equal(WorkItemEditOutcome.Conflict, (await mgr.ApplyEditAsync(asked, id, Edit(tags: ["a", "b"]), snapshot, true, ct)).Outcome);
        Assert.Equal(WorkItemEditOutcome.Conflict, (await mgr.ApplyEditAsync(asked, id, Edit(description: "Other"), snapshot, true, ct)).Outcome);
    }

    [Fact]
    public async Task Updating_only_the_branch_name_sets_and_clears_it_leaving_the_rest_alone()
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "Title", "Description", repoId, null, false, tags: ["t"]);

        Assert.True(await mgr.UpdateAsync(TestActors.Human, id, branchNameOverride: "feature/x"));
        var set = (await mgr.GetWorkItemAsync(id))!;
        Assert.Equal("feature/x", set.BranchNameOverride);
        Assert.Equal("Title", set.Title);
        Assert.Equal("Description", set.Description);
        Assert.Equal(["t"], set.Tags.ToArray());

        Assert.True(await mgr.UpdateAsync(TestActors.Human, id, branchNameOverride: ""));
        Assert.Null((await mgr.GetWorkItemAsync(id))!.BranchNameOverride);
    }

    [Fact]
    public async Task Updating_only_the_branch_name_of_an_unknown_work_item_is_false()
    {
        var (mgr, db, _, _, _) = Setup();
        using var _ = db;

        Assert.False(await mgr.UpdateAsync(TestActors.Human, "no-such-item", branchNameOverride: "feature/x"));
    }

    // The board checks its rules on one read, so a run that started after it must not be ended or left under a relabelled card.
    [Theory]
    [InlineData(RemoteWorkItemStatus.Done, false)]
    [InlineData(RemoteWorkItemStatus.Done, true)]
    [InlineData(RemoteWorkItemStatus.Backlog, true)]
    public async Task A_board_move_does_nothing_to_a_run_the_person_did_not_agree_to_abandon(
        RemoteWorkItemStatus column, bool agreedToAnotherRun)
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        SeedLoopRun(db, id);
        var before = (await mgr.GetWorkItemAsync(id))!.Status;

        var outcome = await mgr.MoveCardAsync(
            TestActors.Human, id, column, agreedToAnotherRun ? Guid.NewGuid() : null, aboveId: null, belowId: null);

        Assert.Equal(ReorderOutcome.RunChanged, outcome);
        Assert.Equal(before, (await mgr.GetWorkItemAsync(id))!.Status);
        Assert.NotNull(await db.LoopRuns.GetActiveByWorkItemAsync(id));
    }

    [Theory]
    [InlineData(RemoteWorkItemStatus.Backlog, RemoteWorkItemStatus.Backlog)]
    [InlineData(RemoteWorkItemStatus.WorkQueue, RemoteWorkItemStatus.Ready)]
    public async Task Only_a_board_move_takes_a_Done_item_back(RemoteWorkItemStatus column, RemoteWorkItemStatus lands)
    {
        var (mgr, db, repoId, _, _) = Setup();
        using var _ = db;
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "a", "", repoId);
        await mgr.MoveAsync(TestActors.Human, id, RemoteWorkItemStatus.Done);
        Assert.False(await mgr.MoveAsync(TestActors.Human, id, column));

        var outcome = await mgr.MoveCardAsync(TestActors.Human, id, column, abandonRunId: null, aboveId: null, belowId: null);

        Assert.Equal(ReorderOutcome.Moved, outcome);
        Assert.Equal(lands, (await mgr.GetWorkItemAsync(id))!.Status);
    }
}
