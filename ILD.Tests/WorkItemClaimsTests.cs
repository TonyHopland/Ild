using System.Net;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace ILD.Tests;

public sealed class WorkItemClaimsTests : IDisposable
{
    private static readonly WorkItemServerOptions Opts = new() { BaseUrl = "http://server.test", ApiKey = "key" };

    private readonly TestDb _db = new();
    private readonly Mock<IWorkItemServerClient> _client = new();
    private readonly Mock<ILoopEngine> _engine = new();
    private readonly Mock<IRecoveryManager> _recovery = new();
    private readonly Mock<IWorkItemNotifier> _notifier = new();
    private readonly RecordingLogger<WorkItemClaims> _log = new();
    private readonly FakeTimeProvider _clock = new();
    private readonly ServiceProvider _services;
    private readonly WorkItemClaims _claims;

    public WorkItemClaimsTests()
    {
        var options = new Mock<IWorkItemServerOptionsResolver>();
        options.Setup(o => o.ResolveForWorkItemAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Opts);
        _engine.Setup(e => e.GetActiveRunIdsAsync()).ReturnsAsync([]);
        _services = new ServiceCollection()
            .AddSingleton<ILoopRunStore>(_db.LoopRuns)
            .AddSingleton<IAppSettingStore>(new AppSettingStore(_db.Context))
            .AddSingleton(_recovery.Object)
            .AddSingleton(_client.Object)
            .AddSingleton(_engine.Object)
            .AddSingleton(_notifier.Object)
            .AddSingleton(options.Object)
            .BuildServiceProvider();
        _claims = new WorkItemClaims(_services.GetRequiredService<IServiceScopeFactory>(), TestActors.Instance, _log, _clock);
    }

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
    }

    [Fact]
    public async Task What_was_recorded_before_the_server_said_which_it_is_is_named_at_its_first_answer_and_still_counts()
    {
        var server = Guid.NewGuid();
        var variable = new Request { Id = Guid.NewGuid(), Kind = RequestKinds.GlobalVariable, TargetKey = "v" };
        _db.Context.Requests.Add(variable);
        await _db.LoopRuns.SetWorkItemStatusReasonAsync("166", "why");
        _client.Setup(c => c.HeartbeatAsync(Opts, It.IsAny<IReadOnlyList<RemoteHeldItem>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteHeartbeatResponse { ServerId = server });

        await _claims.SettleAllAsync(Opts, TestContext.Current.CancellationToken);

        Assert.Equal(server, (await _db.LoopRuns.GetWorkItemStatusReasonAsync("166"))!.ServerId);
        Assert.Null(_db.Fresh().Requests.Single(r => r.Id == variable.Id).ServerId);
    }

    [Theory]
    [InlineData("driven", RemoteWorkItemStatus.Running)]
    [InlineData("waiting for a person", RemoteWorkItemStatus.HumanFeedback)]
    [InlineData("parked by a shutdown", RemoteWorkItemStatus.Running)]
    [InlineData("parked for review", RemoteWorkItemStatus.HumanFeedback)]
    [InlineData("waiting for capacity", RemoteWorkItemStatus.WaitingForIld)]
    public async Task A_lapsed_item_is_taken_back_where_its_run_is(string run, RemoteWorkItemStatus place)
    {
        var live = Seed(claimNumber: 4);
        live.BranchName = "feature/x";
        switch (run)
        {
            case "driven":
                _engine.Setup(e => e.GetActiveRunIdsAsync()).ReturnsAsync([live.Id]);
                break;
            case "waiting for a person":
                AskAtHumanNode(live, "approve");
                break;
            case "parked by a shutdown":
                (live.Status, live.IsHalted, live.HaltReason) = (LoopRunStatus.WaitingHuman, true, HaltReason.Shutdown);
                break;
            case "parked for review":
                live.HumanFeedbackReason = HumanFeedbackReasons.RecoveryRequiresReview;
                break;
        }
        _db.Context.SaveChanges();
        Answers(live, RemoteClaimStates.Lapsed, RemoteWorkItemStatus.Ready);
        RemoteResumeClaimRequest? sent = null;
        _client.Setup(c => c.ResumeClaimAsync(Opts, live.WorkItemId, It.IsAny<RemoteResumeClaimRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .Callback((WorkItemServerOptions _, string _, RemoteResumeClaimRequest r, WorkItemActor _, CancellationToken _) => sent = r)
            .ReturnsAsync(new RemoteTransitionResponse { Success = true, ActualStatus = place });

        var sweep = await _claims.SettleAllAsync(Opts, TestContext.Current.CancellationToken);

        Assert.Empty(sweep.Ended);
        Assert.Equal([live.Id], _claims.DrainTakenBack());
        Assert.Equal((4L, place, run == "waiting for a person" ? "approve" : null, "feature/x"), (sent!.Number, sent.Status, sent.Actions, sent.Branch));
        _notifier.Verify(n => n.HumanFeedbackRequiredAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _engine.Verify(e => e.EndLostRunAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<RemoteWorkItemStatus?>()), Times.Never);
    }

    [Theory]
    [InlineData(RemoteClaimStates.Lost, "Claimed by Gaming PC")]
    [InlineData(RemoteClaimStates.Moved, WorkItemClaims.MovedOn)]
    [InlineData(RemoteClaimStates.Gone, WorkItemClaims.Deleted)]
    public async Task A_run_that_lost_its_item_ends_and_leaves_the_item_alone(string state, string reason)
    {
        var live = Seed(claimNumber: null);
        Answers(live, state, RemoteWorkItemStatus.Running, claimedBy: state == RemoteClaimStates.Lost ? "Gaming PC" : null);

        var check = await _claims.ConfirmAsync(live.WorkItemId, null, TestContext.Current.CancellationToken);

        Assert.Equal(reason, Assert.IsType<ClaimCheck.Refused>(check).Reason);
        _engine.Verify(e => e.EndLostRunAsync(live.Id, reason, It.IsAny<RemoteWorkItemStatus?>()), Times.Once);
        _client.Verify(c => c.HeartbeatAsync(Opts, It.Is<IReadOnlyList<RemoteHeldItem>>(h => h.Single() == new RemoteHeldItem(live.WorkItemId, 0)),
            It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()), Times.Once);
        _client.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_run_is_logged_as_lost_only_when_it_is_ended_for_it(bool ended)
    {
        var live = Seed(claimNumber: null);
        Answers(live, RemoteClaimStates.Moved, RemoteWorkItemStatus.Done);
        _engine.Setup(e => e.EndLostRunAsync(live.Id, WorkItemClaims.MovedOn, RemoteWorkItemStatus.Done)).ReturnsAsync(ended);

        await _claims.ConfirmAsync(live.WorkItemId, null, TestContext.Current.CancellationToken);

        Assert.Equal(ended, _log.At(LogLevel.Information).Contains($"Run {live.Id} lost work item {live.WorkItemId} and is ended: {WorkItemClaims.MovedOn}"));
    }

    [Theory]
    [InlineData(RemoteClaimStates.Lost, "Claimed by Gaming PC")]
    [InlineData(RemoteClaimStates.Lapsed, "The branch x is in use by #12")]
    public async Task A_refused_take_back_ends_the_run(string stateAfter, string reason)
    {
        var live = Seed(claimNumber: 4);
        _client.SetupSequence(c => c.HeartbeatAsync(Opts, It.IsAny<IReadOnlyList<RemoteHeldItem>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(State(live, RemoteClaimStates.Lapsed, RemoteWorkItemStatus.Ready, null))
            .ReturnsAsync(State(live, stateAfter, RemoteWorkItemStatus.Running, stateAfter == RemoteClaimStates.Lost ? "Gaming PC" : null));
        _client.Setup(c => c.ResumeClaimAsync(Opts, live.WorkItemId, It.IsAny<RemoteResumeClaimRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteTransitionResponse { Success = false, Reason = "The branch x is in use by #12" });

        var sweep = await _claims.SettleAllAsync(Opts, TestContext.Current.CancellationToken);

        Assert.Empty(_claims.DrainTakenBack());
        Assert.Equal([live.Id], sweep.Ended);
        _engine.Verify(e => e.EndLostRunAsync(live.Id, reason, It.IsAny<RemoteWorkItemStatus?>()), Times.Once);
    }

    [Fact]
    public async Task No_answer_changes_nothing()
    {
        var live = Seed(claimNumber: 4);
        _client.Setup(c => c.HeartbeatAsync(Opts, It.IsAny<IReadOnlyList<RemoteHeldItem>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("down"));

        Assert.IsType<ClaimCheck.NoAnswer>(await _claims.ConfirmAsync(live.WorkItemId, live.Id, TestContext.Current.CancellationToken));
        _engine.Verify(e => e.EndLostRunAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<RemoteWorkItemStatus?>()), Times.Never);
    }

    [Fact]
    public async Task A_run_whose_item_is_on_another_server_is_refused_and_never_ended()
    {
        var live = Seed(claimNumber: 4);
        Answers(live, RemoteClaimStates.Elsewhere, RemoteWorkItemStatus.Running);

        var check = await _claims.ConfirmAsync(live.WorkItemId, live.Id, TestContext.Current.CancellationToken);
        await _claims.SettleAllAsync(Opts, TestContext.Current.CancellationToken);

        Assert.Equal(WorkItemClaims.OnAnotherServer, Assert.IsType<ClaimCheck.Refused>(check).Reason);
        _engine.Verify(e => e.EndLostRunAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<RemoteWorkItemStatus?>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task A_server_that_answered_before_is_neither_older_nor_silent_about_why(HttpStatusCode? refusal)
    {
        var live = Seed(claimNumber: 4);
        Answers(live, RemoteClaimStates.Held, RemoteWorkItemStatus.Running);
        await _claims.SettleAllAsync(Opts, TestContext.Current.CancellationToken);
        var next = _client.Setup(c => c.HeartbeatAsync(Opts, It.IsAny<IReadOnlyList<RemoteHeldItem>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()));
        // No status is what the client gives for a 404 or 405.
        if (refusal is null) next.ReturnsAsync((RemoteHeartbeatResponse?)null);
        else next.ThrowsAsync(new HttpRequestException("refused", null, refusal));

        var check = await _claims.ConfirmAsync(live.WorkItemId, live.Id, TestContext.Current.CancellationToken);

        Assert.Equal(refusal is null ? null : WorkItemClaims.KeyRefused, Assert.IsType<ClaimCheck.NoAnswer>(check).Problem);
        Assert.Equal(refusal is null ? null : WorkItemClaims.KeyRefused, _claims.ServerProblem);
    }

    [Fact]
    public async Task A_run_that_was_answered_while_the_server_was_away_takes_its_item_out_of_Needs_you_and_goes_on()
    {
        var live = Seed(claimNumber: 4);
        Answers(live, RemoteClaimStates.Held, RemoteWorkItemStatus.HumanFeedback);
        RemoteTransitionRequest? sent = null;
        _client.Setup(c => c.TransitionAsync(Opts, live.WorkItemId, It.IsAny<RemoteTransitionRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .Callback((WorkItemServerOptions _, string _, RemoteTransitionRequest r, WorkItemActor _, CancellationToken _) => sent = r)
            .ReturnsAsync(new RemoteTransitionResponse { Success = true, ActualStatus = RemoteWorkItemStatus.Running });

        for (var pass = 0; pass < 2; pass++)
            await _claims.SettleAllAsync(Opts, TestContext.Current.CancellationToken);

        Assert.Equal((RemoteWorkItemStatus.Running, 4L), (sent!.TargetStatus, sent.ClaimNumber));
        _recovery.Verify(r => r.RecoverRunAsync(live.Id), Times.Once);
    }

    [Fact]
    public async Task The_item_of_a_cancelled_run_moves_to_Needs_you_once_the_server_answers_also_after_a_restart()
    {
        var cancelled = Seed(claimNumber: 4);
        (cancelled.Status, cancelled.ItemToMove, cancelled.CompletedAt) = (LoopRunStatus.Cancelled, true, DateTime.UtcNow);
        _db.Context.SaveChanges();
        _client.Setup(c => c.HeartbeatAsync(Opts, It.IsAny<IReadOnlyList<RemoteHeldItem>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("down"));
        await Assert.ThrowsAsync<HttpRequestException>(() => _claims.SettleAllAsync(Opts, TestContext.Current.CancellationToken));
        Answers(cancelled, RemoteClaimStates.Held, RemoteWorkItemStatus.Running);
        RemoteTransitionRequest? sent = null;
        _client.Setup(c => c.TransitionAsync(Opts, cancelled.WorkItemId, It.IsAny<RemoteTransitionRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .Callback((WorkItemServerOptions _, string _, RemoteTransitionRequest r, WorkItemActor _, CancellationToken _) => sent = r)
            .ReturnsAsync(new RemoteTransitionResponse { Success = true, ActualStatus = RemoteWorkItemStatus.HumanFeedback });
        var restarted = new WorkItemClaims(_services.GetRequiredService<IServiceScopeFactory>(), TestActors.Instance, _log, _clock);

        await restarted.SettleAllAsync(Opts, TestContext.Current.CancellationToken);

        Assert.Equal((RemoteWorkItemStatus.HumanFeedback, true, 4L), (sent!.TargetStatus, sent.Release, sent.ClaimNumber));
        Assert.Empty(await _db.LoopRuns.GetRunsWithItemToMoveAsync());
    }

    [Fact]
    public async Task A_run_whose_item_a_person_dragged_to_Needs_you_leaves_it_there()
    {
        var live = Seed(claimNumber: 4);
        live.HumanFeedbackReason = "manual";
        _db.Context.SaveChanges();
        Answers(live, RemoteClaimStates.Held, RemoteWorkItemStatus.HumanFeedback);

        for (var pass = 0; pass < 2; pass++)
            await _claims.SettleAllAsync(Opts, TestContext.Current.CancellationToken);

        _client.Verify(c => c.TransitionAsync(Opts, It.IsAny<string>(), It.IsAny<RemoteTransitionRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_run_of_another_server_is_not_the_run_of_the_item_with_its_number_here()
    {
        var (theirs, here) = (Seed(claimNumber: 4), Guid.NewGuid());
        theirs.ServerId = Guid.NewGuid();
        (theirs.Status, theirs.PrUrl, theirs.HumanFeedbackReason) = (LoopRunStatus.WaitingHuman, "https://git.test/pulls/1", HumanFeedbackReasons.PrAwaitingMerge);
        _db.Context.AppSettings.Add(new AppSetting { Key = LoopRun.ServerIdSetting, Value = here.ToString() });
        _db.Context.SaveChanges();

        Assert.Null(await _db.LoopRuns.GetActiveByWorkItemAsync(theirs.WorkItemId));
        Assert.Empty(await _db.LoopRuns.GetPrAwaitingMergeRunsAsync());
        Assert.True(await _claims.IsOfAnotherServerAsync(theirs, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_item_without_a_live_run_here_is_refused_only_while_another_ild_holds_it(bool held)
    {
        _client.Setup(c => c.GetAsync(Opts, "WI-1", It.IsAny<CancellationToken>())).ReturnsAsync(new RemoteWorkItem
        {
            Id = "WI-1",
            Claim = new RemoteWorkItemClaim { Holder = held ? new RemoteClaimHolder("Gaming PC", null, false, DateTime.UtcNow, DateTime.UtcNow) : null },
        });

        var check = await _claims.ConfirmAsync("WI-1", null, TestContext.Current.CancellationToken);

        Assert.Equal(held ? new ClaimCheck.Refused("Claimed by Gaming PC", "Gaming PC") : new ClaimCheck.Held(), check);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task A_question_that_never_reached_the_board_is_put_there_once_two_passes_have_found_it_missing(bool drivenOn, int moves)
    {
        var live = Seed(claimNumber: 4);
        AskAtHumanNode(live, "approve");
        _db.Context.SaveChanges();
        if (drivenOn) _engine.Setup(e => e.GetActiveRunIdsAsync()).ReturnsAsync([live.Id]);
        Answers(live, RemoteClaimStates.Held, RemoteWorkItemStatus.Running);
        RemoteTransitionRequest? sent = null;
        _client.Setup(c => c.TransitionAsync(Opts, live.WorkItemId, It.IsAny<RemoteTransitionRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .Callback((WorkItemServerOptions _, string _, RemoteTransitionRequest r, WorkItemActor _, CancellationToken _) =>
            {
                sent = r;
                Answers(live, RemoteClaimStates.Held, RemoteWorkItemStatus.HumanFeedback);
            })
            .ReturnsAsync(new RemoteTransitionResponse { Success = true, ActualStatus = RemoteWorkItemStatus.HumanFeedback });

        await _claims.SettleAllAsync(Opts, TestContext.Current.CancellationToken);
        Assert.Null(sent);
        for (var pass = 0; pass < 2; pass++)
            await _claims.SettleAllAsync(Opts, TestContext.Current.CancellationToken);

        if (!drivenOn)
            Assert.Equal((RemoteWorkItemStatus.HumanFeedback, "approve", 4L), (sent!.TargetStatus, sent.Actions, sent.ClaimNumber));
        _notifier.Verify(n => n.WorkItemStateChangedAsync(live.WorkItemId, RemoteWorkItemStatus.Running, RemoteWorkItemStatus.HumanFeedback), Times.Exactly(moves));
    }

    [Fact]
    public async Task A_server_that_hangs_costs_everyone_who_waits_one_question_and_the_heartbeat_still_asks_for_itself()
    {
        var live = Seed(claimNumber: 4);
        var asked = 0;
        _client.Setup(c => c.HeartbeatAsync(Opts, It.IsAny<IReadOnlyList<RemoteHeldItem>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .Returns(async (WorkItemServerOptions _, IReadOnlyList<RemoteHeldItem> _, WorkItemActor _, CancellationToken ct) =>
            {
                if (++asked == 1) await Task.Delay(Timeout.Infinite, ct);
                return State(live, RemoteClaimStates.Held, RemoteWorkItemStatus.Running, null);
            });
        Task<ClaimCheck> Ask() => _claims.ConfirmAsync(live.WorkItemId, live.Id, TestContext.Current.CancellationToken);

        var first = Ask();
        _clock.Advance(TimeSpan.FromSeconds(5));
        Task<ClaimCheck>[] waiting = [Ask(), Ask()];
        var heartbeat = _claims.SettleAllAsync(Opts, TestContext.Current.CancellationToken);
        _clock.Advance(TimeSpan.FromSeconds(15));

        Assert.All(await Task.WhenAll([first, .. waiting]).WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken), check => Assert.IsType<ClaimCheck.NoAnswer>(check));
        Assert.True((await heartbeat.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken)).ServerKnowsClaims);
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task What_a_pass_took_back_before_its_time_ran_out_is_still_told()
    {
        LoopRun[] live = [Seed(claimNumber: 4), Seed(claimNumber: 5)];
        _client.Setup(c => c.HeartbeatAsync(Opts, It.IsAny<IReadOnlyList<RemoteHeldItem>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteHeartbeatResponse { Items = [.. live.Select(r => new RemoteHeldItemState(r.WorkItemId, RemoteClaimStates.Lapsed, RemoteWorkItemStatus.Ready))] });
        List<string> asked = [];
        _client.Setup(c => c.ResumeClaimAsync(Opts, It.IsAny<string>(), It.IsAny<RemoteResumeClaimRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .Returns(async (WorkItemServerOptions _, string id, RemoteResumeClaimRequest _, WorkItemActor _, CancellationToken ct) =>
            {
                asked.Add(id);
                if (asked.Count == 2) await Task.Delay(Timeout.Infinite, ct);
                return new RemoteTransitionResponse { Success = true, ActualStatus = RemoteWorkItemStatus.Running };
            });

        var pass = _claims.SettleAllAsync(Opts, TestContext.Current.CancellationToken);
        _clock.Advance(TimeSpan.FromSeconds(20));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pass.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken));
        Assert.Equal([live.Single(r => r.WorkItemId == asked[0]).Id], _claims.DrainTakenBack());
        Assert.Empty(_claims.DrainTakenBack());
    }

    [Fact]
    public async Task A_branch_a_run_is_being_given_is_claimed_until_git_has_failed_whoever_asks_meanwhile()
    {
        var live = Seed(claimNumber: 4);
        live.BranchName = "feature/old";
        _db.Context.SaveChanges();
        List<string?> sent = [];
        _client.Setup(c => c.HeartbeatAsync(Opts, It.IsAny<IReadOnlyList<RemoteHeldItem>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .Callback((WorkItemServerOptions _, IReadOnlyList<RemoteHeldItem> held, WorkItemActor _, CancellationToken _) => sent.Add(held.Single().Branch))
            .ReturnsAsync(State(live, RemoteClaimStates.Held, RemoteWorkItemStatus.Running, null));

        await _claims.RenameBranchAsync(live, "feature/new", async () =>
        {
            await _claims.SettleAllAsync(Opts, TestContext.Current.CancellationToken);
            return false;
        }, TestContext.Current.CancellationToken);

        Assert.Equal(["feature/new", "feature/new", "feature/old"], sent);
    }

    [Fact]
    public async Task A_branch_is_asked_for_again_once_a_lapsed_item_is_back()
    {
        var live = Seed(claimNumber: 4);
        var inUse = new RemoteHeldItemState(live.WorkItemId, RemoteClaimStates.Held, RemoteWorkItemStatus.Running, BranchInUse: true);
        _client.SetupSequence(c => c.HeartbeatAsync(Opts, It.IsAny<IReadOnlyList<RemoteHeldItem>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(State(live, RemoteClaimStates.Lapsed, RemoteWorkItemStatus.Ready, null))
            .ReturnsAsync(new RemoteHeartbeatResponse { Items = [inUse] });
        _client.Setup(c => c.ResumeClaimAsync(Opts, live.WorkItemId, It.IsAny<RemoteResumeClaimRequest>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteTransitionResponse { Success = true, ActualStatus = RemoteWorkItemStatus.Running });

        var check = await _claims.RenameBranchAsync(live, "feature/new", () => throw new InvalidOperationException("renamed"), TestContext.Current.CancellationToken);

        Assert.Equal(new ClaimCheck.Held(BranchInUse: true), check);
        Assert.Empty(_log.Warnings);
    }

    [Fact]
    public async Task An_answer_that_leaves_the_item_out_is_no_answer()
    {
        var live = Seed(claimNumber: 4);
        _client.Setup(c => c.HeartbeatAsync(Opts, It.IsAny<IReadOnlyList<RemoteHeldItem>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteHeartbeatResponse());

        Assert.IsType<ClaimCheck.NoAnswer>(await _claims.ConfirmAsync(live.WorkItemId, live.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_run_on_a_branch_of_its_own_choosing_says_so_and_is_warned_once_that_another_item_has_it()
    {
        var live = Seed(claimNumber: 4);
        live.BranchName = "feature/x";
        _db.Context.SaveChanges();
        IReadOnlyList<RemoteHeldItem>? sent = null;
        _client.Setup(c => c.HeartbeatAsync(Opts, It.IsAny<IReadOnlyList<RemoteHeldItem>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .Callback((WorkItemServerOptions _, IReadOnlyList<RemoteHeldItem> held, WorkItemActor _, CancellationToken _) => sent = held)
            .ReturnsAsync(new RemoteHeartbeatResponse { Items = [new RemoteHeldItemState(live.WorkItemId, RemoteClaimStates.Held, RemoteWorkItemStatus.Running, BranchInUse: true)] });

        await _claims.SettleAllAsync(Opts, TestContext.Current.CancellationToken);
        await _claims.SettleAllAsync(Opts, TestContext.Current.CancellationToken);

        Assert.Equal([new RemoteHeldItem(live.WorkItemId, 4, "feature/x", Guid.Empty)], sent);
        Assert.Contains("feature/x", Assert.Single(_log.Warnings));
    }

    private LoopRun Seed(long? claimNumber)
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = $"WI-{Guid.NewGuid():N}", LoopTemplateVersionId = version.Id,
            Status = LoopRunStatus.Running, StartedAt = DateTime.UtcNow, ClaimNumber = claimNumber,
        };
        _db.Context.AddRange(template, version, run);
        _db.Context.SaveChanges();
        return run;
    }

    private void AskAtHumanNode(LoopRun run, string answer)
    {
        var ask = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = run.LoopTemplateVersionId, Label = "ask", NodeType = NodeType.Human };
        var next = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = run.LoopTemplateVersionId, Label = "next", NodeType = NodeType.Cleanup };
        _db.Context.AddRange(ask, next,
            new LoopNodeEdge { Id = Guid.NewGuid(), SourceNodeId = ask.Id, TargetNodeId = next.Id, EdgeType = EdgeType.Custom, Name = answer },
            new LoopRunNode { Id = Guid.NewGuid(), LoopRunId = run.Id, LoopNodeId = ask.Id, Status = LoopRunNodeStatus.WaitingHuman, StartedAt = DateTime.UtcNow });
        (run.Status, run.CurrentNodeId, run.HumanFeedbackReason) = (LoopRunStatus.WaitingHuman, ask.Id, HumanFeedbackReasons.HumanInputNeeded);
    }

    private void Answers(LoopRun run, string state, RemoteWorkItemStatus status, string? claimedBy = null)
        => _client.Setup(c => c.HeartbeatAsync(Opts, It.IsAny<IReadOnlyList<RemoteHeldItem>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(State(run, state, status, claimedBy));

    private static RemoteHeartbeatResponse State(LoopRun run, string state, RemoteWorkItemStatus status, string? claimedBy)
        => new() { Items = [new RemoteHeldItemState(run.WorkItemId, state, status, claimedBy)] };
}
