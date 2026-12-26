using ILD.Tests.Fakes;
using ILD.WorkItemServer;
using ILD.WorkItemServer.Domain;
using ILD.WorkItemServer.Dtos;
using ILD.WorkItemServer.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ILD.Tests.WorkItemServer;

/// <summary>Two ILDs on one board: who may do what with an item one of them holds, and how a claim ends, lapses and comes back.</summary>
public sealed class WorkItemClaimTests : IAsyncLifetime
{
    private const string PullRequest = "https://example.com/owner/repo/pull/12";
    private const string Address = "example.com/owner/repo";
    private const string Moved = "The work item was moved since this ILD claimed it";

    private static readonly Guid Gaming = Guid.NewGuid();
    private static readonly Guid Cluster = Guid.NewGuid();

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestClock _clock = new(new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc));
    private readonly List<WorkItemServerDbContext> _contexts = [];
    private WorkItemServerDbContext _db = null!;
    private WorkItemService _gaming = null!;
    private WorkItemService _cluster = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = Context(null);
        await _db.Database.EnsureCreatedAsync();
        _gaming = Service(Gaming);
        _cluster = Service(Cluster);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var context in _contexts) await context.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private WorkItemServerDbContext Context(Guid? ild)
    {
        var context = new WorkItemServerDbContext(new DbContextOptionsBuilder<WorkItemServerDbContext>().UseSqlite(_connection).Options, _clock)
        {
            HistoryActor = TestActors.ServerHuman,
            CallerInstanceId = ild,
        };
        _contexts.Add(context);
        return context;
    }

    private WorkItemService Service(Guid? ild) => new(Context(ild), _clock);

    private async Task BothSeenAsync()
    {
        _db.Instances.Add(new IldInstance { Id = Gaming, Name = "Gaming PC", Url = "https://gaming.example.test", LastSeenAt = _clock.Now });
        _db.Instances.Add(new IldInstance { Id = Cluster, Name = "Cluster", LastSeenAt = _clock.Now });
        await _db.SaveChangesAsync(Ct);
    }

    private async Task<string> ItemAsync(WorkItemStatus status = WorkItemStatus.Ready, string? branch = null, string? address = null)
        => (await _cluster.CreateAsync(new CreateWorkItemRequest
        {
            Title = "x",
            ForceStatus = status,
            BranchNameOverride = branch,
            Ild = address == null ? null : new IldBlockDto { Version = 4, RepositoryAddress = address },
        }, Ct)).Id;

    private async Task<string> HeldByGamingAsync(WorkItemStatus status = WorkItemStatus.Running, string? reason = null)
    {
        if (!await _db.Instances.AnyAsync(Ct)) await BothSeenAsync();
        var id = await ItemAsync();
        await OkAsync(MoveAsync(_gaming, id, WorkItemStatus.Running));
        if (status != WorkItemStatus.Running) await OkAsync(MoveAsync(_gaming, id, status, reason: reason));
        return id;
    }

    private static Task<TransitionResponse> MoveAsync(IWorkItemService ild, string id, WorkItemStatus target, bool release = false, string? reason = null, long? claim = null, DateTime? since = null)
        => ild.TransitionAsync(id, new TransitionRequest { TargetStatus = target, Release = release, Reason = reason, ClaimNumber = claim, Since = since }, Ct);

    private static async Task<TransitionResponse> OkAsync(Task<TransitionResponse> asked)
    {
        var answer = await asked;
        Assert.True(answer.Success, answer.Reason);
        return answer;
    }

    private static Task<TransitionResponse> ResumeAsync(IWorkItemService ild, string id, long number, WorkItemStatus status = WorkItemStatus.Running, DateTime? since = null)
        => ild.ResumeClaimAsync(id, new ResumeClaimRequest { Number = number, Status = status, Since = since }, Ct)!;

    private static async Task<(string State, string? ClaimedBy)> BeatAsync(IWorkItemService ild, string id, long number, DateTime? since = null)
    {
        var answer = Assert.Single((await ild.HeartbeatAsync(new HeartbeatRequest { Held = [new HeldItemDto(id, number) { Since = since }] }, Ct)).Items);
        return (answer.State, answer.ClaimedBy);
    }

    private static async Task<bool> IsBranchInUseAsync(IWorkItemService ild, string id, string? branch)
        => Assert.Single((await ild.HeartbeatAsync(new HeartbeatRequest { Held = [new HeldItemDto(id, 1) { Branch = branch }] }, Ct)).Items).BranchInUse;

    private async Task<int> SilentFor20MinutesAsync()
    {
        _clock.Now = _clock.Now.AddMinutes(20);
        return await Service(null).SweepAsync(_db, _clock.Now, Ct);
    }

    [Fact]
    public async Task Of_two_ILDs_the_first_gets_the_item_and_each_sees_who_has_it()
    {
        await BothSeenAsync();
        var id = await ItemAsync();

        var won = await MoveAsync(_gaming, id, WorkItemStatus.Running);
        var lost = await MoveAsync(_cluster, id, WorkItemStatus.Running);

        Assert.Equal((true, 1L), (won.Success, won.ClaimNumber));
        Assert.Equal((false, "Claimed by Gaming PC", "Gaming PC", (long?)null), (lost.Success, lost.Reason, lost.ClaimedBy, lost.ClaimNumber));
        var holder = new ClaimHolderDto("Gaming PC", "https://gaming.example.test", true, _clock.Now, _clock.Now.AddMinutes(15));
        Assert.Equal(new WorkItemClaimDto(1, holder, null, false), (await _gaming.GetAsync(id, Ct))!.Claim);
        Assert.Equal(new WorkItemClaimDto(1, holder with { IsYou = false }, null, false), (await _cluster.GetAsync(id, Ct))!.Claim);
    }

    [Fact]
    public async Task Only_a_Ready_item_is_claimed()
    {
        await BothSeenAsync();
        var id = await ItemAsync(WorkItemStatus.Backlog);

        var refused = await MoveAsync(_gaming, id, WorkItemStatus.Running);

        Assert.Equal((false, "Only a Ready item can be claimed", WorkItemStatus.Backlog), (refused.Success, refused.Reason, refused.ActualStatus));
    }

    [Theory]
    [InlineData(WorkItemStatus.HumanFeedback, false, true)]
    [InlineData(WorkItemStatus.WaitingForIld, false, true)]
    [InlineData(WorkItemStatus.HumanFeedback, true, false)]
    [InlineData(WorkItemStatus.Backlog, false, false)]
    [InlineData(WorkItemStatus.WorkQueue, false, false)]
    [InlineData(WorkItemStatus.Ready, false, false)]
    [InlineData(WorkItemStatus.Done, false, false)]
    public async Task The_holder_keeps_its_claim_while_its_run_lives_and_ends_it_with_any_other_move(WorkItemStatus target, bool release, bool keeps)
    {
        var id = await HeldByGamingAsync();

        var moved = await OkAsync(MoveAsync(_gaming, id, target, release));

        Assert.Equal(keeps ? 1L : null, moved.ClaimNumber);
        var claim = (await _gaming.GetAsync(id, Ct))!.Claim;
        Assert.Equal((1L, keeps, release), (claim.Number, claim.Holder != null, claim.CanResume));
        Assert.Null(claim.Lapsed);
        // The holder ended it itself, so a run of it that still asks is over.
        Assert.Equal(keeps ? "held" : "moved", (await BeatAsync(_gaming, id, 1)).State);
        if (keeps) return;
        Assert.Equal(Moved, (await MoveAsync(_gaming, id, WorkItemStatus.HumanFeedback, claim: 1)).Reason);
        // Only an item that still waits for a person is given back, to try its run again.
        Assert.Equal(release ? null : Moved, (await ResumeAsync(_gaming, id, 1)).Reason);
    }

    public static TheoryData<string, Func<IWorkItemService, string, string, Task>> Writes => new()
    {
        { "update", (ild, id, _) => ild.UpdateAsync(id, new UpdateWorkItemRequest { Title = "mine" }, Ct) },
        { "delete", (ild, id, _) => ild.DeleteAsync(id, Ct) },
        { "add a dependency", (ild, id, other) => ild.AddDependencyAsync(id, other, Ct) },
        { "remove a dependency", (ild, id, other) => ild.RemoveDependencyAsync(id, other, Ct) },
    };

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task A_held_item_is_read_only_for_every_other_ILD(string _, Func<IWorkItemService, string, string, Task> write)
    {
        var id = await HeldByGamingAsync();
        var other = await ItemAsync();

        var refused = await Assert.ThrowsAsync<WorkItemClaimedException>(() => write(_cluster, id, other));

        Assert.Equal(("Gaming PC", "Claimed by Gaming PC"), (refused.ClaimedBy, refused.Message));
        await write(_gaming, id, other);
    }

    [Fact]
    public async Task A_drop_on_the_board_is_refused_for_an_item_another_ILD_holds_with_or_without_a_new_status()
    {
        var id = await HeldByGamingAsync();
        var above = await ItemAsync();

        foreach (var target in new WorkItemStatus?[] { null, WorkItemStatus.Backlog })
        {
            var refused = await _cluster.ReorderAsync(id, new ReorderWorkItemRequest { AboveId = above, TargetStatus = target }, Ct);
            Assert.Equal((ReorderWorkItemOutcome.TransitionRefused, "Claimed by Gaming PC", "Gaming PC"), (refused.Outcome, refused.Reason, refused.ClaimedBy));
        }
        var placed = await _gaming.ReorderAsync(id, new ReorderWorkItemRequest { AboveId = above, TargetStatus = WorkItemStatus.HumanFeedback }, Ct);
        Assert.True(placed.Item!.Claim.Holder!.IsYou);
    }

    [Fact]
    public async Task Any_ILD_records_a_pull_request_and_cleans_up_a_dependency_of_a_held_item()
    {
        var id = await HeldByGamingAsync();
        var dependency = await ItemAsync();
        await _gaming.AddDependencyAsync(id, dependency, Ct);

        Assert.Equal(RecordPullRequestOutcome.Recorded, await _cluster.RecordPullRequestAsync(id, new RecordPullRequestRequest { Url = PullRequest }, Ct));
        await _cluster.DeleteAsync(dependency, Ct);

        var item = (await _gaming.GetAsync(id, Ct))!;
        Assert.Equal((1, 0, true), (item.PullRequests.Count, item.Dependencies.Count, item.Claim.Holder!.IsYou));
    }

    public static TheoryData<WorkItemStatus, bool, WorkItemStatus, string?> Timeouts => new()
    {
        { WorkItemStatus.Running, false, WorkItemStatus.Ready, null },
        { WorkItemStatus.WaitingForIld, false, WorkItemStatus.Ready, null },
        { WorkItemStatus.Running, true, WorkItemStatus.HumanFeedback, $"Gaming PC stopped answering. This item has a pull request: {PullRequest}" },
        { WorkItemStatus.HumanFeedback, true, WorkItemStatus.HumanFeedback, "Which colour?" },
    };

    [Theory]
    [MemberData(nameof(Timeouts))]
    public async Task A_silent_ILD_loses_its_item_and_takes_it_back_in_place_while_nobody_touched_it(
        WorkItemStatus status, bool pullRequest, WorkItemStatus after, string? reason)
    {
        var id = await HeldByGamingAsync(status, "Which colour?");
        if (pullRequest) await _gaming.RecordPullRequestAsync(id, new RecordPullRequestRequest { Url = PullRequest, Merged = true }, Ct);

        Assert.Equal(1, await SilentFor20MinutesAsync());

        var lapsed = (await _cluster.GetAsync(id, Ct))!;
        Assert.Equal((after, reason), (lapsed.Status, lapsed.StatusReason));
        Assert.Equal(new WorkItemClaimDto(1, null, new LapsedClaimDto("Gaming PC", "https://gaming.example.test", false, _clock.Now), false), lapsed.Claim);
        Assert.Equal("Gaming PC stopped answering", (await _cluster.GetHistoryAsync(id, Ct))![0].Reason);

        Assert.Equal("lapsed", (await BeatAsync(_gaming, id, 1)).State);
        var back = await OkAsync(ResumeAsync(_gaming, id, 1, status));
        Assert.Equal((status, 1L), (back.ActualStatus, back.ClaimNumber));
        Assert.Equal("held", (await BeatAsync(_gaming, id, 1)).State);
    }

    [Theory]
    [InlineData(false, "moved", null, Moved)]
    [InlineData(true, "lost", "Cluster", "Claimed by Cluster")]
    public async Task An_ILD_that_comes_back_ends_its_run_when_someone_moved_or_claimed_the_item(
        bool claimed, string state, string? claimedBy, string refusal)
    {
        var id = await HeldByGamingAsync(WorkItemStatus.HumanFeedback);
        await SilentFor20MinutesAsync();
        await OkAsync(MoveAsync(_cluster, id, WorkItemStatus.Ready));
        if (claimed) await OkAsync(MoveAsync(_cluster, id, WorkItemStatus.Running));

        Assert.Equal((state, claimedBy), await BeatAsync(_gaming, id, 1));

        foreach (var refused in new[] { await ResumeAsync(_gaming, id, 1), await MoveAsync(_gaming, id, WorkItemStatus.Done, claim: 1) })
            Assert.Equal((false, refusal, claimedBy), (refused.Success, refused.Reason, refused.ClaimedBy));
    }

    [Theory]
    [InlineData(WorkItemStatus.HumanFeedback, 1L, "held")]
    [InlineData(WorkItemStatus.Running, 1L, "held")]
    [InlineData(WorkItemStatus.Done, null, "moved")]
    public async Task A_run_whose_claim_just_lapsed_moves_its_item_as_the_holder_under_its_old_number(WorkItemStatus target, long? claim, string state)
    {
        var id = await HeldByGamingAsync();
        await SilentFor20MinutesAsync();

        var moved = await OkAsync(MoveAsync(_gaming, id, target, claim: 1));

        Assert.Equal((target, claim), (moved.ActualStatus, moved.ClaimNumber));
        var after = (await _gaming.GetAsync(id, Ct))!.Claim;
        Assert.Equal((1L, null), (after.Number, after.Lapsed));
        Assert.Equal(state, (await BeatAsync(_gaming, id, 1)).State);
    }

    [Theory]
    [InlineData(WorkItemStatus.Ready, null, "lapsed", null)]
    [InlineData(WorkItemStatus.HumanFeedback, null, "lapsed", null)]
    [InlineData(WorkItemStatus.WorkQueue, null, "moved", Moved)]
    [InlineData(WorkItemStatus.Running, "Gaming PC", "held", null)]
    [InlineData(WorkItemStatus.Running, "Cluster", "lost", "Claimed by Cluster")]
    public async Task An_item_restored_from_before_the_claim_goes_on_under_the_runs_number(
        WorkItemStatus restored, string? holder, string state, string? refusal)
    {
        await BothSeenAsync();
        var holderId = holder == null ? (Guid?)null : await _db.Instances.Where(i => i.Name == holder).Select(i => i.Id).SingleAsync(Ct);
        foreach (var takeBack in new Func<string, DateTime, Task<TransitionResponse>>[]
        {
            (id, began) => ResumeAsync(_gaming, id, 3, since: began),
            (id, began) => MoveAsync(_gaming, id, WorkItemStatus.HumanFeedback, claim: 3, since: began),
        })
        {
            var id = await ItemAsync(restored);
            var began = _clock.Now = _clock.Now.AddMinutes(6);
            await _db.WorkItems.Where(w => w.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.ClaimInstanceId, holderId).SetProperty(w => w.ClaimNumber, 1), Ct);

            // Every ILD reports the pull requests it knows, so one of the run itself must not cost it the item.
            await _cluster.RecordPullRequestAsync(id, new RecordPullRequestRequest { Url = PullRequest }, Ct);

            Assert.Equal((state, state == "lost" ? holder : null), await BeatAsync(_gaming, id, 3, began));
            var back = await takeBack(id, began);

            Assert.Equal((refusal == null, refusal, refusal == null ? 3L : (long?)null), (back.Success, back.Reason, back.ClaimNumber));
            Assert.Equal(refusal == null ? 3 : 1, (await _gaming.GetAsync(id, Ct))!.Claim.Number);
        }
    }

    public static TheoryData<string, Func<WorkItemClaimTests, string, Task<string>>> DoneAfterTheRestore => new()
    {
        { "claimed and released", async (t, id) =>
            {
                await OkAsync(MoveAsync(t._cluster, id, WorkItemStatus.Running));
                await OkAsync(MoveAsync(t._cluster, id, WorkItemStatus.HumanFeedback, release: true));
                return id;
            } },
        { "claimed and timed out", async (t, id) =>
            {
                await OkAsync(MoveAsync(t._cluster, id, WorkItemStatus.Running));
                Assert.Equal(1, await t.SilentFor20MinutesAsync());
                return id;
            } },
        { "put away and made Ready again", async (t, id) =>
            {
                await OkAsync(MoveAsync(t._cluster, id, WorkItemStatus.Backlog));
                await OkAsync(MoveAsync(t._cluster, id, WorkItemStatus.Ready));
                return id;
            } },
        { "claimed anew by the same ILD", async (t, id) =>
            {
                await OkAsync(MoveAsync(t._gaming, id, WorkItemStatus.Running));
                return id;
            } },
        { "a new item with the id", (t, _) => t.ItemAsync() },
    };

    [Theory]
    [MemberData(nameof(DoneAfterTheRestore))]
    public async Task What_was_done_after_a_restore_stands_against_a_run_from_before_it(string _, Func<WorkItemClaimTests, string, Task<string>> doAsync)
    {
        await BothSeenAsync();
        var restored = await ItemAsync();
        var began = _clock.Now = _clock.Now.AddHours(1);
        _clock.Now = _clock.Now.AddHours(1);

        var id = await doAsync(this, restored);

        Assert.Equal("moved", (await BeatAsync(_gaming, id, 9, began)).State);
        Assert.Equal(Moved, (await ResumeAsync(_gaming, id, 9, since: began)).Reason);
        Assert.Equal(Moved, (await MoveAsync(_gaming, id, WorkItemStatus.Done, claim: 9, since: began)).Reason);
    }

    [Fact]
    public async Task A_restored_item_is_given_back_only_to_a_run_that_began_clearly_after_its_last_change()
    {
        await BothSeenAsync();
        var id = await ItemAsync();

        Assert.Equal("moved", (await BeatAsync(_gaming, id, 3)).State);
        Assert.Equal("moved", (await BeatAsync(_gaming, id, 3, _clock.Now.AddMinutes(4))).State);
        Assert.Equal("lapsed", (await BeatAsync(_gaming, id, 3, _clock.Now.AddMinutes(6))).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_dependency_that_opened_after_the_run_started_does_not_keep_it_from_its_item(bool resume)
    {
        var id = await HeldByGamingAsync();
        await SilentFor20MinutesAsync();
        await _cluster.AddDependencyAsync(id, await ItemAsync(), Ct);

        await OkAsync(resume ? ResumeAsync(_gaming, id, 1) : MoveAsync(_gaming, id, WorkItemStatus.Running, claim: 1));
    }

    [Fact]
    public async Task An_earlier_run_of_the_holder_does_not_move_the_item_it_claimed_anew()
    {
        var id = await HeldByGamingAsync();
        var above = await ItemAsync();
        await OkAsync(MoveAsync(_gaming, id, WorkItemStatus.Ready));
        await OkAsync(MoveAsync(_gaming, id, WorkItemStatus.Running));
        Task<ReorderWorkItemResponse> DropAsync(long claim, WorkItemStatus? target) => _gaming.ReorderAsync(
            id, new ReorderWorkItemRequest { AboveId = above, TargetStatus = target, ClaimNumber = claim }, Ct);

        Assert.Equal(Moved, (await MoveAsync(_gaming, id, WorkItemStatus.Done, claim: 1)).Reason);
        var drop = await DropAsync(1, null);
        Assert.Equal((ReorderWorkItemOutcome.TransitionRefused, Moved), (drop.Outcome, drop.Reason));

        Assert.Equal(WorkItemStatus.HumanFeedback, (await DropAsync(2, WorkItemStatus.HumanFeedback)).Item!.Status);
    }

    [Fact]
    public async Task The_item_an_ILD_claimed_anew_is_no_longer_that_of_its_earlier_run()
    {
        var id = await HeldByGamingAsync();
        await OkAsync(MoveAsync(_gaming, id, WorkItemStatus.Ready));
        Assert.Equal(2, (await OkAsync(MoveAsync(_gaming, id, WorkItemStatus.Running))).ClaimNumber);

        Assert.Equal("moved", (await BeatAsync(_gaming, id, 1)).State);
        Assert.Equal("gone", (await BeatAsync(_gaming, "no such item", 1)).State);
    }

    [Fact]
    public async Task Only_the_holders_heartbeat_keeps_a_claim_and_a_poll_of_the_holder_does_too()
    {
        var heard = await HeldByGamingAsync();
        var polled = await HeldByGamingAsync();
        var silent = await HeldByGamingAsync();
        _clock.Now = _clock.Now.AddMinutes(10);
        await BeatAsync(_gaming, heard, 1);
        await _gaming.PollAsync([polled], Ct);
        Assert.Equal("lost", (await BeatAsync(_cluster, silent, 1)).State);
        await _cluster.PollAsync([silent], Ct);

        _clock.Now = _clock.Now.AddMinutes(10);
        Assert.Equal(1, await Service(null).SweepAsync(_db, _clock.Now, Ct));

        Assert.NotNull((await _cluster.GetAsync(silent, Ct))!.Claim.Lapsed);
    }

    [Fact]
    public async Task After_a_time_without_sweeps_every_claim_gets_fresh_time()
    {
        var id = await HeldByGamingAsync(WorkItemStatus.HumanFeedback);
        var server = Service(null);
        await server.SweepAsync(_db, _clock.Now, Ct);

        _clock.Now = _clock.Now.AddHours(3);
        Assert.Equal(0, await server.ReclaimStaleAsync(TimeSpan.FromMinutes(15), Ct));

        Assert.Equal(_clock.Now.AddMinutes(15), (await _cluster.GetAsync(id, Ct))!.Claim.Holder!.ExpiresAt);
        Assert.Equal(1, await SilentFor20MinutesAsync());
    }

    [Theory]
    [InlineData("example.com/owner/repo", false)]
    [InlineData("example.com/owner/other", true)]
    public async Task A_branch_of_one_repository_has_one_claim_at_a_time(string otherAddress, bool allowed)
    {
        await BothSeenAsync();
        var first = await ItemAsync(branch: "release", address: "example.com/owner/repo");
        var second = await ItemAsync(branch: "release", address: otherAddress);
        await OkAsync(MoveAsync(_gaming, first, WorkItemStatus.Running));

        var answer = await MoveAsync(_cluster, second, WorkItemStatus.Running);

        Assert.Equal(allowed ? (true, null, null) : (false, $"The branch release is in use by #{first}", "branchInUse"),
            (answer.Success, answer.Reason, answer.Refusal));
        if (allowed) return;
        await SilentFor20MinutesAsync();
        await OkAsync(MoveAsync(_cluster, second, WorkItemStatus.Running));
        Assert.Equal($"The branch release is in use by #{second}", (await ResumeAsync(_gaming, first, 1)).Reason);
        Assert.Equal($"The branch release is in use by #{second}", (await MoveAsync(_gaming, first, WorkItemStatus.WaitingForIld, claim: 1)).Reason);
        await OkAsync(MoveAsync(_gaming, first, WorkItemStatus.Done, claim: 1));
    }

    [Fact]
    public async Task The_branch_of_a_claim_is_the_one_its_run_works_on_and_not_the_one_the_item_was_edited_to()
    {
        await BothSeenAsync();
        var first = await ItemAsync(branch: "feature/x", address: Address);
        var second = await ItemAsync(branch: "feature/x", address: Address);
        await OkAsync(MoveAsync(_gaming, first, WorkItemStatus.Running));

        await _gaming.UpdateAsync(first, new UpdateWorkItemRequest { BranchNameOverride = "feature/next-time" }, Ct);
        Assert.Equal("branchInUse", (await MoveAsync(_cluster, second, WorkItemStatus.Running)).Refusal);

        Assert.False(await IsBranchInUseAsync(_gaming, first, "feature/renamed"));
        await OkAsync(MoveAsync(_cluster, second, WorkItemStatus.Running));
    }

    [Fact]
    public async Task A_claim_does_not_get_the_branch_of_another_by_a_heartbeat_or_an_edit()
    {
        await BothSeenAsync();
        var first = await ItemAsync(branch: "feature/x", address: Address);
        var second = await ItemAsync(branch: "feature/y", address: Address);
        var third = await ItemAsync(branch: "feature/y", address: Address);
        await OkAsync(MoveAsync(_gaming, first, WorkItemStatus.Running));
        await OkAsync(MoveAsync(_cluster, second, WorkItemStatus.Running));

        Assert.True(await IsBranchInUseAsync(_cluster, second, "feature/x"));
        await Assert.ThrowsAsync<BranchInUseException>(
            () => _cluster.UpdateAsync(second, new UpdateWorkItemRequest { BranchNameOverride = "feature/x" }, Ct));

        Assert.Equal("feature/y", (await _cluster.GetAsync(second, Ct))!.BranchNameOverride);
        Assert.Equal("branchInUse", (await MoveAsync(_gaming, third, WorkItemStatus.Running)).Refusal);
        await _cluster.UpdateAsync(third, new UpdateWorkItemRequest { BranchNameOverride = "feature/x" }, Ct);
    }

    [Fact]
    public async Task An_ILD_without_an_identity_works_as_before_until_one_with_an_identity_was_seen_and_the_upgraded_one_adopts_its_items()
    {
        var old = Service(null);
        var waiting = await ItemAsync(WorkItemStatus.Backlog, "feature/x", Address);
        await OkAsync(MoveAsync(old, waiting, WorkItemStatus.Running));
        await OkAsync(MoveAsync(old, waiting, WorkItemStatus.HumanFeedback));
        var returned = await ItemAsync();
        await OkAsync(MoveAsync(old, returned, WorkItemStatus.Running));
        await SilentFor20MinutesAsync();

        await BothSeenAsync();
        var refused = await MoveAsync(old, waiting, WorkItemStatus.Running);
        Assert.Equal((false, "This ILD is too old for this WorkItem Server. Update it."), (refused.Success, refused.Reason));
        await Assert.ThrowsAsync<IldTooOldException>(() => old.PollAsync([waiting], Ct));

        Assert.Equal("held", (await BeatAsync(_cluster, waiting, 0)).State);
        Assert.Equal("lost", (await BeatAsync(_gaming, waiting, 0)).State);
        var sameBranch = await ItemAsync(branch: "feature/x", address: Address);
        Assert.Equal("branchInUse", (await MoveAsync(_gaming, sameBranch, WorkItemStatus.Running)).Refusal);
        Assert.Equal("lapsed", (await BeatAsync(_cluster, returned, 0)).State);
        Assert.Equal(0, (await OkAsync(ResumeAsync(_cluster, returned, 0))).ClaimNumber);
    }

    [Fact]
    public async Task Changes_are_the_items_someone_else_or_the_server_changed()
    {
        var lapses = await HeldByGamingAsync(WorkItemStatus.HumanFeedback);
        var mine = await ItemAsync();
        _clock.Now = _clock.Now.AddMinutes(1);
        var start = await _cluster.GetChangesAsync(null, Ct);
        Assert.Empty(start.Ids);

        await _cluster.UpdateAsync(mine, new UpdateWorkItemRequest { Title = "mine" }, Ct);
        var theirs = await _gaming.CreateAsync(new CreateWorkItemRequest { Title = "theirs" }, Ct);
        // A row this young may have an uncommitted one before it.
        Assert.Equal(start.Latest, (await _cluster.GetChangesAsync(start.Latest, Ct)).Latest);
        await SilentFor20MinutesAsync();
        _clock.Now = _clock.Now.AddMinutes(1);

        var changes = await _cluster.GetChangesAsync(start.Latest, Ct);

        Assert.Equal(new[] { lapses, theirs.Id }.Order(), changes.Ids.Order());
        Assert.Empty((await _cluster.GetChangesAsync(changes.Latest, Ct)).Ids);
    }
}
