using ILD.Tests.Fakes;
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
using System.Text.Json;

namespace ILD.Tests;

/// <summary>
/// POST /api/v1/workitems/{id}/transition is the single endpoint behind every
/// board-driven status move — drag-and-drop, the arrow keys and the work item
/// dialog's moves all post to it. Backlog is a legal destination for
/// an item that has not started: CONTEXT.md describes moving back to "Backlog"
/// as the full reset for re-planning, and the work-item server accepts the
/// target without complaint.
///
/// These tests drive the endpoint through a real <see cref="WorkItemManager"/>
/// against the fake work-item server, so they pin the whole ILD-side path
/// rather than a mock's say-so.
///
/// Reproduction as the board sees it — an item in Ready with no run behind it:
/// <code>
///   POST /api/v1/workitems/{id}/transition
///   {"targetStatus":"Backlog"}
///
///   HTTP 400 Bad Request
///   {"error":"Transition not allowed"}
/// </code>
/// The item stays in Ready and the card snaps back to its column.
///
/// An item whose run is still going is cleaned up by such a move, once the person agreed to abandon that run.
/// </summary>
public class WorkItemsControllerTransitionTests
{
    private static (WorkItemsController controller, WorkItemManager mgr, TestDb db, Guid repoId) Setup()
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

        var mgr = new WorkItemManagerBuilder(db)
        {
            EventLog = eventLog.Object,
        }.Build();

        var controller = TestActors.SignedIn(new WorkItemsController(
            mgr,
            new Mock<ILoopEngine>().Object,
            new Mock<IWorkItemPreview>().Object,
            new Mock<IRepositoryManager>().Object,
            db.LoopRuns,
            db.Providers,
            new Mock<IBranchNameOverrideService>().Object,
            ILD.Core.Services.Attachments.AttachmentLimits.FromEnvironment(),
            NullLogger<WorkItemsController>.Instance));

        return (controller, mgr, db, repo.Id);
    }

    private static IBoardMoves Board(WorkItemManager mgr, IRunControl? runControl = null)
        => new BoardMoves(mgr, runControl ?? new Mock<IRunControl>().Object, NullLogger<BoardMoves>.Instance);

    /// <summary>
    /// Stand an item up in <paramref name="from"/> with no run behind it — the
    /// "has not started yet" case from the bug report.
    /// </summary>
    private static async Task<string> SeedIdleItemAsync(WorkItemManager mgr, Guid repoId, RemoteWorkItemStatus from)
    {
        var id = await mgr.CreateWorkItemAsync(TestActors.Human, "move me back", "", repoId);
        await mgr.TransitionAsync(TestActors.Human, id, from);
        var seeded = await mgr.GetWorkItemAsync(id);
        Assert.Equal(from, seeded!.Status);
        Assert.Null(seeded.CurrentLoopRunId);
        return id;
    }

    // The reported bug: an item sitting in Ready that never started cannot be
    // dragged back to Backlog — the endpoint answers 400 "Transition not allowed".
    // Nothing about the rejection is specific to Ready, so the other pre-run
    // columns were broken too.
    [Theory]
    [InlineData(RemoteWorkItemStatus.Ready)]
    [InlineData(RemoteWorkItemStatus.WorkQueue)]
    [InlineData(RemoteWorkItemStatus.HumanFeedback)]
    public async Task Transition_to_Backlog_is_allowed_for_an_item_that_has_not_started(RemoteWorkItemStatus from)
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _ = db;

        var id = await SeedIdleItemAsync(mgr, repoId, from);

        var result = await controller.Transition(id, new WorkItemTransitionRequest { TargetStatus = "Backlog" }, Board(mgr), TestContext.Current.CancellationToken);

        // Surface the rejection body verbatim — it is what the board shows the
        // user and what identifies the endpoint as the thing refusing.
        if (result is BadRequestObjectResult bad)
            Assert.Fail($"{from} -> Backlog was rejected: 400 {JsonSerializer.Serialize(bad.Value)}");
        Assert.IsType<OkResult>(result);
        var after = await mgr.GetWorkItemAsync(id);
        Assert.Equal(RemoteWorkItemStatus.Backlog, after!.Status);
    }

    // A second lap round the board: the item ran, its run ended, and it is
    // sitting in Ready again. Nothing is alive underneath it, so it moves back
    // like any unstarted item — the refusal below keys on a live run, not on
    // the item ever having had one.
    [Fact]
    public async Task Transition_to_Backlog_is_allowed_when_the_items_earlier_run_has_finished()
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _ = db;

        var id = await SeedIdleItemAsync(mgr, repoId, RemoteWorkItemStatus.Ready);
        SeedRun(db, id, LoopRunStatus.Completed, completed: true);

        var result = await controller.Transition(id, new WorkItemTransitionRequest { TargetStatus = "Backlog" }, Board(mgr), TestContext.Current.CancellationToken);

        if (result is ObjectResult bad)
            Assert.Fail($"Ready -> Backlog with a finished run was rejected: 400 {JsonSerializer.Serialize(bad.Value)}");
        Assert.Equal(RemoteWorkItemStatus.Backlog, (await mgr.GetWorkItemAsync(id))!.Status);
    }

    /// <summary>
    /// Give the item a run the engine still considers alive — the case the
    /// board move deliberately does not cover.
    /// </summary>
    private static void SeedLiveRun(TestDb db, string workItemId)
        => SeedRun(db, workItemId, LoopRunStatus.WaitingHuman, completed: false);

    private static void SeedRun(TestDb db, string workItemId, LoopRunStatus status, bool completed)
    {
        var lt = new LoopTemplate { Id = Guid.NewGuid(), Name = "test" };
        var ltv = new LoopTemplateVersion
        {
            Id = Guid.NewGuid(),
            LoopTemplateId = lt.Id,
            VersionNumber = 1,
            CreatedAt = DateTime.UtcNow,
        };
        db.Context.LoopTemplates.Add(lt);
        db.Context.LoopTemplateVersions.Add(ltv);
        db.Context.LoopRuns.Add(new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = workItemId,
            LoopTemplateVersionId = ltv.Id,
            Status = status,
            StartedAt = DateTime.UtcNow,
            CompletedAt = completed ? DateTime.UtcNow : null,
        });
        db.Context.SaveChanges();
    }

    // Relabelling the card would leave the run heartbeating underneath it, so the move abandons the run, and only
    // once the person agreed to abandon the one that is live now: a confirmation for another one changes nothing.
    [Fact]
    public async Task Transition_to_Backlog_with_a_live_run_ends_it_only_when_that_run_was_confirmed()
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _ = db;

        var id = await SeedIdleItemAsync(mgr, repoId, RemoteWorkItemStatus.HumanFeedback);
        SeedLiveRun(db, id);
        var runId = (await db.LoopRuns.GetActiveByWorkItemAsync(id))!.Id;

        var stale = await controller.Transition(
            id, new WorkItemTransitionRequest { TargetStatus = "Backlog", ConfirmRunId = Guid.NewGuid() }, Board(mgr), TestContext.Current.CancellationToken);

        var asked = Assert.IsType<ConflictObjectResult>(stale);
        Assert.Contains(runId.ToString(), JsonSerializer.Serialize(asked.Value));
        Assert.Equal(RemoteWorkItemStatus.HumanFeedback, (await mgr.GetWorkItemAsync(id))!.Status);
        Assert.NotNull(await db.LoopRuns.GetActiveByWorkItemAsync(id));

        var confirmed = await controller.Transition(
            id, new WorkItemTransitionRequest { TargetStatus = "Backlog", ConfirmRunId = runId }, Board(mgr), TestContext.Current.CancellationToken);

        Assert.IsType<OkResult>(confirmed);
        Assert.Equal(RemoteWorkItemStatus.Backlog, (await mgr.GetWorkItemAsync(id))!.Status);
        Assert.Null(await db.LoopRuns.GetActiveByWorkItemAsync(id));
    }

    // The other half of the refusal, and the one the live-run check cannot
    // stand in for: a finished item has no run left alive, so only the source
    // whitelist keeps it out. Re-opening something already declared Done is a
    // decision the board does not get to make silently — it goes back through
    // WorkQueue like anything else entering the queue.
    [Fact]
    public async Task Transition_to_Backlog_is_refused_from_Done_even_with_no_run_alive()
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _ = db;

        var id = await SeedIdleItemAsync(mgr, repoId, RemoteWorkItemStatus.Done);
        Assert.Null(await db.LoopRuns.GetActiveByWorkItemAsync(id));

        var result = await controller.Transition(id, new WorkItemTransitionRequest { TargetStatus = "Backlog" }, Board(mgr), TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(RemoteWorkItemStatus.Done, (await mgr.GetWorkItemAsync(id))!.Status);
    }

    // Guard on the fix: widening the endpoint must not turn a typo into a
    // silent no-op transition.
    [Fact]
    public async Task Transition_to_an_unparseable_status_still_returns_400()
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _ = db;

        var id = await SeedIdleItemAsync(mgr, repoId, RemoteWorkItemStatus.Ready);

        var result = await controller.Transition(id, new WorkItemTransitionRequest { TargetStatus = "NotAStatus" }, Board(mgr), TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(RemoteWorkItemStatus.Ready, (await mgr.GetWorkItemAsync(id))!.Status);
    }

    [Theory]
    [InlineData(RemoteWorkItemStatus.HumanFeedback, true)]
    [InlineData(RemoteWorkItemStatus.Running, false)]
    public async Task A_card_dropped_in_Backlog_lands_at_the_drop_spot(RemoteWorkItemStatus from, bool liveRun)
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _ = db;
        var first = await mgr.CreateWorkItemAsync(TestActors.Human, "first", "", repoId);
        var second = await mgr.CreateWorkItemAsync(TestActors.Human, "second", "", repoId);
        var id = await SeedIdleItemAsync(mgr, repoId, RemoteWorkItemStatus.HumanFeedback);
        if (liveRun) SeedLiveRun(db, id);
        if (from == RemoteWorkItemStatus.Running) await db.Server.PutFromBeforeClaimsAsync(id, from);

        // The newest item is on top, so "second" is above "first".
        var result = await controller.Reorder(id, new WorkItemReorderRequest
        {
            TargetStatus = "Backlog", AboveId = second, BelowId = first,
            ConfirmRunId = (await db.LoopRuns.GetActiveByWorkItemAsync(id))?.Id,
        }, Board(mgr), TestContext.Current.CancellationToken);

        var moved = Assert.IsType<WorkItemView>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(RemoteWorkItemStatus.Backlog, moved.Status);
        Assert.InRange(moved.Priority, (await mgr.GetWorkItemAsync(second))!.Priority, (await mgr.GetWorkItemAsync(first))!.Priority);
        Assert.Null(await db.LoopRuns.GetActiveByWorkItemAsync(id));
    }

    // Running is where a start puts a queued item. A run that waits goes on when it is answered, not when its card
    // is moved, and relabelling an item with no run would leave it in Running undriven.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Transition_to_Running_is_refused_from_Needs_you(bool liveRun)
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _ = db;

        var id = await SeedIdleItemAsync(mgr, repoId, RemoteWorkItemStatus.HumanFeedback);
        if (liveRun) SeedLiveRun(db, id);

        var result = await controller.Transition(id, new WorkItemTransitionRequest { TargetStatus = "Running" }, Board(mgr), TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(RemoteWorkItemStatus.HumanFeedback, (await mgr.GetWorkItemAsync(id))!.Status);
    }

    [Fact]
    public async Task Transition_of_a_Ready_item_to_Running_starts_it_within_its_repository_limit()
    {
        var (controller, mgr, db, repoId) = Setup();
        using var _ = db;
        var runControl = new Mock<IRunControl>();
        var id = await SeedIdleItemAsync(mgr, repoId, RemoteWorkItemStatus.Ready);
        runControl.Setup(r => r.StartWithinRepositoryLimitAsync(TestActors.Human, id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(RunControlOutcome.Done);

        var result = await controller.Transition(
            id, new WorkItemTransitionRequest { TargetStatus = "Running" }, Board(mgr, runControl.Object), TestContext.Current.CancellationToken);

        Assert.IsType<OkResult>(result);
        runControl.VerifyAll();
    }
}
