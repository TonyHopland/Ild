using System.Linq.Expressions;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Core.Services.RunHosts;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Moq;

namespace ILD.Tests;

/// <summary>
/// Renaming a live run's branch until it is pushed: who may, which names, and that git, the host and the run's row
/// are only ever left in step (ADR-0008).
/// </summary>
public class RunBranchRenameServiceTests : IDisposable
{
    private const string Old = "ild/wi-1-run-old";
    private const string New = "feature/better-name";

    private readonly List<string> _tempDirs = [];
    private readonly TestDb _db = new();
    private readonly Mock<IRepositoryManager> _git = new();
    private readonly Mock<IRunLifecycle> _host = new();
    private readonly Mock<ILoopEngine> _engine = new();
    private readonly FakeClaims _claims = new();
    private readonly Mock<IWorkItemManager> _workItems = new();
    private readonly Guid _repoId = Guid.NewGuid();
    private readonly string _dataPath;
    private readonly string _clone;
    private readonly RunBranchRenameService _svc;

    public RunBranchRenameServiceTests()
    {
        _dataPath = Path.Combine(Path.GetTempPath(), $"ild-rename-test-{Guid.NewGuid():N}");
        _tempDirs.Add(_dataPath);
        _clone = BaseClones.Create(_dataPath, _repoId);
        var remote = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        _db.Context.RemoteProviders.Add(remote);
        _db.Context.Repositories.Add(new Repository
        {
            Id = _repoId, Name = "repo", RemoteProviderId = remote.Id, CloneUrl = "https://example/repo.git",
        });
        _db.Context.SaveChanges();

        // Nothing is pushed, nothing local or remote holds the new name, and git and the host do as told.
        OnOrigin(_ => false);
        _git.Setup(g => g.LocalBranchExistsAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(false);
        _git.Setup(g => g.RenameBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, null));
        _svc = Service(_db.LoopRuns);
        // A parked run is applied straight away: the engine, with no driver, calls the service back.
        _engine.Setup(e => e.ApplyPendingBranchRenameAsync(It.IsAny<Guid>()))
            .Returns(async (Guid id) => { await _svc.ApplyPendingAsync(id); return true; });
    }

    public void Dispose()
    {
        _db.Dispose();
        foreach (var dir in _tempDirs)
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private RunBranchRenameService Service(ILoopRunStore runs)
        => new(runs, _db.Providers, _git.Object, new BranchNameOverrideService(_db.LoopRuns, _db.Providers, _git.Object, BaseClones.Config(_dataPath)),
            new EventLogService(_db.EventLogs, new NoopRunNotifier()), _engine.Object, _host.Object, _workItems.Object, TestActors.Instance, claims: _claims);

    private void OnOrigin(Func<string, bool?> answer)
        => _git.Setup(g => g.RemoteHasBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
            .ReturnsAsync((string _, string branch, CancellationToken _, GitAuthOptions? _) => answer(branch));

    private LoopRun Seed(Action<LoopRun>? configure = null, string workItem = "WI-1", string branch = Old, LoopRunStatus status = LoopRunStatus.Running)
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        _db.Context.LoopTemplates.Add(template);
        _db.Context.LoopTemplateVersions.Add(version);
        var run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = workItem, RepositoryId = _repoId, LoopTemplateVersionId = version.Id, Status = status,
            RecoveryPolicy = RecoveryPolicy.AutoResume, BranchName = branch, WorktreePath = $"/wt/{Guid.NewGuid():N}", StartedAt = DateTime.UtcNow,
        };
        configure?.Invoke(run);
        _db.Context.LoopRuns.Add(run);
        _db.Context.SaveChanges();
        return run;
    }

    private LoopRun Reload(Guid id)
    {
        _db.Context.ChangeTracker.Clear();
        return _db.Context.LoopRuns.Single(r => r.Id == id);
    }

    private IReadOnlyList<(EventType Type, string Message)> Events(Guid id)
        => _db.Context.EventLogs.Where(e => e.LoopRunId == id).AsEnumerable().Select(e => (e.EventType, e.Data ?? string.Empty)).ToList();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_the_claim_no_rename_is_taken_and_one_that_waits_stays_waiting(bool refused)
    {
        var run = Seed();
        _claims.Answer = FakeClaims.Not(refused);
        await Assert.ThrowsAsync(FakeClaims.ThrownFor(refused), () => _svc.RequestAsync(run.Id, New, TestActors.Human, TestContext.Current.CancellationToken));
        Assert.Null(Reload(run.Id).PendingBranchName);

        await _db.LoopRuns.SetPendingBranchNameAsync(run.Id, New);
        await _svc.ApplyPendingAsync(run.Id, TestContext.Current.CancellationToken);

        Assert.Equal((Old, New), (Reload(run.Id).BranchName, Reload(run.Id).PendingBranchName));
        _git.Verify(g => g.RenameBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_name_another_item_was_claimed_with_while_the_rename_waited_drops_it_and_the_item_gets_the_runs_name_back()
    {
        ItemHolds(New).ReturnsAsync(true);
        var run = Seed(r => r.PendingBranchName = New);
        _claims.Answer = new ClaimCheck.Held(BranchInUse: true);

        await _svc.ApplyPendingAsync(run.Id, TestContext.Current.CancellationToken);

        var after = Reload(run.Id);
        Assert.Equal((Old, null, BranchRenameNotes.Dropped($"another claimed work item works on {New}")), (after.BranchName, after.PendingBranchName, after.BranchRenameNote));
        _workItems.Verify(ItemName(Old), Times.Once);
        _git.Verify(g => g.RenameBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // -- Eligibility -------------------------------------------------------------

    [Fact]
    public async Task A_live_unpushed_run_may_rename_its_branch()
    {
        var state = await _svc.StateAsync(Seed().Id, TestContext.Current.CancellationToken);

        Assert.True(state!.Eligible);
    }

    [Theory]
    [InlineData("pr", BranchRenameLock.PrOpen)]
    [InlineData("existing", BranchRenameLock.ExistingBranch)]
    [InlineData("noworktree", BranchRenameLock.NoWorktree)]
    [InlineData("finished", BranchRenameLock.Ended)]
    [InlineData("pushed", BranchRenameLock.Pushed)]
    [InlineData("unreachable", BranchRenameLock.OriginUnreachable)]
    public async Task A_run_is_locked_for_each_reason_and_says_which(string scenario, string code)
    {
        var run = scenario switch
        {
            "pr" => Seed(r => r.PrUrl = "https://example/pr/1"),
            "existing" => Seed(r => r.UseExistingBranch = true),
            "noworktree" => Seed(r => r.WorktreePath = null),
            "finished" => Seed(status: LoopRunStatus.Completed),
            _ => Seed(),
        };
        if (scenario == "pushed") OnOrigin(_ => true);
        if (scenario == "unreachable") OnOrigin(_ => null);

        var state = await _svc.StateAsync(run.Id, TestContext.Current.CancellationToken);
        var result = await _svc.RequestAsync(run.Id, New, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.False(state!.Eligible);
        Assert.Equal(code, state.Lock!.Code);
        Assert.Equal(BranchRenameOutcome.NotEligible, result.Outcome);
        Assert.Null(Reload(run.Id).PendingBranchName);
    }

    // -- Names -------------------------------------------------------------------

    [Fact]
    public async Task An_illegal_name_is_invalid()
    {
        var result = await _svc.RequestAsync(Seed().Id, "feature foo", TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(BranchRenameOutcome.Invalid, result.Outcome);
    }

    [Fact]
    public async Task A_name_another_run_holds_is_taken()
    {
        Seed(workItem: "WI-9", branch: New, status: LoopRunStatus.Completed);

        var result = await _svc.RequestAsync(Seed().Id, New, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(BranchRenameOutcome.Taken, result.Outcome);
        Assert.Contains("WI-9", result.Message);
    }

    [Fact]
    public async Task A_name_that_is_a_local_branch_is_taken()
    {
        _git.Setup(g => g.LocalBranchExistsAsync(_clone, New)).ReturnsAsync(true);

        var result = await _svc.RequestAsync(Seed().Id, New, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(BranchRenameOutcome.Taken, result.Outcome);
    }

    [Fact]
    public async Task A_name_that_is_on_origin_is_taken()
    {
        OnOrigin(branch => branch == New);

        var result = await _svc.RequestAsync(Seed().Id, New, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(BranchRenameOutcome.Taken, result.Outcome);
    }

    [Fact]
    public async Task The_runs_own_hold_on_its_current_name_is_not_a_conflict_so_the_same_name_is_a_no_op()
    {
        var run = Seed();

        var result = await _svc.RequestAsync(run.Id, Old, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(BranchRenameOutcome.Unchanged, result.Outcome);
        Assert.Null(Reload(run.Id).PendingBranchName);
    }

    [Fact]
    public async Task A_blank_name_asks_for_the_generated_one()
    {
        var run = Seed();

        var result = await _svc.RequestAsync(run.Id, "  ", TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(BranchRenameOutcome.Pending, result.Outcome);
        Assert.Equal($"ild/wi-WI-1-run-{run.Id:N}", Reload(run.Id).PendingBranchName);
    }

    // -- The work item's name ----------------------------------------------------

    private static Expression<Func<IWorkItemManager, Task<bool>>> ItemName(string? name = null, WorkItemActor? actor = null)
        => w => w.UpdateAsync(It.Is<WorkItemActor>(a => actor == null || a == actor), "WI-1", null, null, null, null, null,
            It.Is<string>(n => name == null ? n != null : n == name), null, null, null, false);

    private Moq.Language.Flow.ISetup<IWorkItemManager, Task<bool>> ItemHolds(string? name)
    {
        _workItems.Setup(w => w.GetWorkItemAsync("WI-1")).ReturnsAsync(new WorkItemView { Id = "WI-1", BranchNameOverride = name });
        return _workItems.Setup(ItemName());
    }

    [Theory]
    [InlineData(New, New)]
    [InlineData("", "")]
    public async Task The_item_gets_the_name_asked_for_so_the_next_run_uses_it_too(string asked, string written)
    {
        ItemHolds(Old).ReturnsAsync(true);

        await _svc.RequestAsync(Seed().Id, asked, TestActors.Human, TestContext.Current.CancellationToken);

        _workItems.Verify(ItemName(written, TestActors.Human), Times.Once);
    }

    [Fact]
    public async Task A_name_another_claimed_item_works_on_is_taken_and_changes_nothing()
    {
        ItemHolds(Old).ThrowsAsync(new WorkItemBranchInUseException("in use by #12"));
        var run = Seed(status: LoopRunStatus.WaitingHuman);

        var result = await _svc.RequestAsync(run.Id, New, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(new(BranchRenameOutcome.Taken, "in use by #12"), result);
        Assert.Equal((Old, null), (Reload(run.Id).BranchName, Reload(run.Id).PendingBranchName));
    }

    [Theory]
    [InlineData(New, "")]
    [InlineData("chosen/for-the-next-run", null)]
    public async Task A_dropped_rename_gives_the_item_back_the_name_its_run_has(string itemHolds, string? written)
    {
        ItemHolds(itemHolds).ReturnsAsync(true);
        var run = Seed(r => { r.BranchName = $"ild/wi-WI-1-run-{r.Id:N}"; r.PendingBranchName = New; });
        OnOrigin(_ => true);

        await _svc.ApplyPendingAsync(run.Id, TestContext.Current.CancellationToken);

        Assert.Null(Reload(run.Id).PendingBranchName);
        _workItems.Verify(ItemName(), Times.Exactly(written is null ? 0 : 1));
        if (written is not null)
            _workItems.Verify(ItemName(written), Times.Once);
    }

    [Fact]
    public async Task A_rename_waits_when_the_item_cannot_have_its_old_name_back_yet()
    {
        ItemHolds(New).ThrowsAsync(new HttpRequestException("away"));
        var run = Seed(r => r.PendingBranchName = New);
        OnOrigin(_ => true);

        await _svc.ApplyPendingAsync(run.Id, TestContext.Current.CancellationToken);

        Assert.Equal(New, Reload(run.Id).PendingBranchName);
    }

    // -- Kept work ---------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_kept_work_lets_its_custom_name_go(bool kept)
    {
        var run = Seed(r => r.WorkKept = kept, branch: New, status: LoopRunStatus.Cancelled);

        await _svc.FreeCustomNameAsync(run.Id, TestContext.Current.CancellationToken);

        Assert.Equal(kept ? $"ild/wi-WI-1-run-{run.Id:N}" : New, Reload(run.Id).BranchName);
        _git.Verify(g => g.RenameBranchAsync(run.WorktreePath!, New, $"ild/wi-WI-1-run-{run.Id:N}", It.IsAny<CancellationToken>()), Times.Exactly(kept ? 1 : 0));
    }

    // -- Pending and parked ------------------------------------------------------

    [Fact]
    public async Task A_running_run_saves_the_name_as_pending_and_changes_nothing()
    {
        var run = Seed();

        var result = await _svc.RequestAsync(run.Id, New, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(BranchRenameOutcome.Pending, result.Outcome);
        var after = Reload(run.Id);
        Assert.Equal(New, after.PendingBranchName);
        Assert.Equal(Old, after.BranchName);
        _git.Verify(g => g.RenameBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_parked_run_is_renamed_at_once()
    {
        var run = Seed(status: LoopRunStatus.WaitingHuman);

        var result = await _svc.RequestAsync(run.Id, New, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(BranchRenameOutcome.Applied, result.Outcome);
        var after = Reload(run.Id);
        Assert.Equal(New, after.BranchName);
        Assert.Null(after.PendingBranchName);
        _git.Verify(g => g.RenameBranchAsync(run.WorktreePath!, Old, New, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_parked_run_a_driver_owns_stays_pending()
    {
        _engine.Setup(e => e.ApplyPendingBranchRenameAsync(It.IsAny<Guid>())).ReturnsAsync(false);
        var run = Seed(status: LoopRunStatus.WaitingHuman);

        var result = await _svc.RequestAsync(run.Id, New, TestActors.Human, TestContext.Current.CancellationToken);

        Assert.Equal(BranchRenameOutcome.Pending, result.Outcome);
        Assert.Equal(New, Reload(run.Id).PendingBranchName);
    }

    // -- Applying ----------------------------------------------------------------

    [Fact]
    public async Task Applying_renames_in_git_then_the_host_then_the_row_and_logs_it()
    {
        var run = Seed(r => r.PendingBranchName = New);
        var order = new List<string>();
        _git.Setup(g => g.RenameBranchAsync(run.WorktreePath!, Old, New, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("git")).ReturnsAsync((true, null));
        _host.Setup(h => h.RenameBranchAsync(run.Id, New, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("host")).Returns(Task.CompletedTask);

        await _svc.ApplyPendingAsync(run.Id, TestContext.Current.CancellationToken);

        Assert.Equal(["git", "host"], order);
        var after = Reload(run.Id);
        Assert.Equal(New, after.BranchName);
        Assert.Null(after.PendingBranchName);
        Assert.Equal($"Branch renamed `{Old}` → `{New}`", after.BranchRenameNote);
        Assert.Contains(Events(run.Id), e => e.Type == EventType.BranchRenamed && e.Message == $"Branch renamed `{Old}` → `{New}`");
    }

    [Fact]
    public async Task A_branch_pushed_in_the_meantime_drops_the_rename_and_says_why()
    {
        var run = Seed(r => r.PendingBranchName = New);
        OnOrigin(branch => branch == Old);

        await _svc.ApplyPendingAsync(run.Id, TestContext.Current.CancellationToken);

        var after = Reload(run.Id);
        Assert.Equal(Old, after.BranchName);
        Assert.Null(after.PendingBranchName);
        Assert.StartsWith("Dropped:", after.BranchRenameNote);
        Assert.Contains("pushed", after.BranchRenameNote);
        Assert.Contains(Events(run.Id), e => e.Type == EventType.BranchRenameDropped && e.Message.Contains("pushed"));
        _git.Verify(g => g.RenameBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_name_taken_in_the_meantime_drops_the_rename()
    {
        var run = Seed(r => r.PendingBranchName = New);
        Seed(workItem: "WI-9", branch: New, status: LoopRunStatus.Completed);

        await _svc.ApplyPendingAsync(run.Id, TestContext.Current.CancellationToken);

        var after = Reload(run.Id);
        Assert.Equal(Old, after.BranchName);
        Assert.Null(after.PendingBranchName);
        Assert.Contains(Events(run.Id), e => e.Type == EventType.BranchRenameDropped);
    }

    [Fact]
    public async Task A_pull_request_opened_in_the_meantime_drops_the_rename()
    {
        var run = Seed(r => { r.PendingBranchName = New; r.PrUrl = "https://example/pr/1"; });

        await _svc.ApplyPendingAsync(run.Id, TestContext.Current.CancellationToken);

        Assert.Equal(Old, Reload(run.Id).BranchName);
        Assert.Contains(Events(run.Id), e => e.Type == EventType.BranchRenameDropped);
    }

    [Fact]
    public async Task A_git_refusal_drops_the_rename_without_touching_the_host()
    {
        var run = Seed(r => r.PendingBranchName = New);
        _git.Setup(g => g.RenameBranchAsync(It.IsAny<string>(), Old, New, It.IsAny<CancellationToken>())).ReturnsAsync((false, "boom"));

        await _svc.ApplyPendingAsync(run.Id, TestContext.Current.CancellationToken);

        Assert.Equal(Old, Reload(run.Id).BranchName);
        _host.Verify(h => h.RenameBranchAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_host_that_cannot_follow_is_refused_with_its_message_and_git_is_put_back()
    {
        var run = Seed(r => r.PendingBranchName = New);
        _host.Setup(h => h.RenameBranchAsync(run.Id, New, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("no patch verb"));

        await _svc.ApplyPendingAsync(run.Id, TestContext.Current.CancellationToken);

        var after = Reload(run.Id);
        Assert.Equal(Old, after.BranchName);
        Assert.Contains("no patch verb", after.BranchRenameNote);
        _git.Verify(g => g.RenameBranchAsync(run.WorktreePath!, New, Old, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_drive_stopped_after_git_renamed_still_finishes_the_rename()
    {
        var run = Seed(r => r.PendingBranchName = New);
        using var stop = new CancellationTokenSource();
        // A pause or a cancel lands while git renames: the host and the row must still follow, or the run names a branch git no longer has.
        _git.Setup(g => g.RenameBranchAsync(run.WorktreePath!, Old, New, It.IsAny<CancellationToken>()))
            .Callback(() => stop.Cancel()).ReturnsAsync((true, null));
        _host.Setup(h => h.RenameBranchAsync(run.Id, New, It.IsAny<CancellationToken>()))
            .Returns((Guid _, string _, CancellationToken ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; });

        await _svc.ApplyPendingAsync(run.Id, stop.Token);

        var after = Reload(run.Id);
        Assert.Equal(New, after.BranchName);
        Assert.Null(after.PendingBranchName);
        _host.Verify(h => h.RenameBranchAsync(run.Id, New, It.IsAny<CancellationToken>()), Times.Once);
        _git.Verify(g => g.RenameBranchAsync(run.WorktreePath!, New, Old, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_drive_stopped_before_git_renamed_changes_nothing()
    {
        var run = Seed(r => r.PendingBranchName = New);
        using var stop = new CancellationTokenSource();
        // The last check before git, origin's answer, is where the stop lands.
        _git.Setup(g => g.RemoteHasBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
            .Callback(() => stop.Cancel()).ReturnsAsync(false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _svc.ApplyPendingAsync(run.Id, stop.Token));

        var after = Reload(run.Id);
        Assert.Equal(Old, after.BranchName);
        Assert.Equal(New, after.PendingBranchName);
        _git.Verify(g => g.RenameBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_failed_row_update_renames_git_and_the_host_back()
    {
        var run = Seed(r => r.PendingBranchName = New);
        var store = new Mock<ILoopRunStore>();
        store.Setup(s => s.GetByIdAsync(run.Id)).ReturnsAsync(run);
        store.Setup(s => s.GetByBranchNameAsync(It.IsAny<string>(), It.IsAny<Guid?>())).ReturnsAsync((LoopRun?)null);
        store.Setup(s => s.RecordBranchRenameAsync(run.Id, New, It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("db down"));
        var svc = Service(store.Object);

        await svc.ApplyPendingAsync(run.Id, TestContext.Current.CancellationToken);

        _git.Verify(g => g.RenameBranchAsync(run.WorktreePath!, Old, New, It.IsAny<CancellationToken>()), Times.Once);
        _git.Verify(g => g.RenameBranchAsync(run.WorktreePath!, New, Old, It.IsAny<CancellationToken>()), Times.Once);
        _host.Verify(h => h.RenameBranchAsync(run.Id, Old, It.IsAny<CancellationToken>()), Times.Once);
        store.Verify(s => s.RecordBranchRenameAsync(run.Id, null, It.Is<string>(n => n.StartsWith("Dropped:"))), Times.Once);
    }

    // -- What the rename leaves behind -------------------------------------------

    [Fact]
    public async Task The_reclaimer_deletes_the_new_local_branch_not_the_old_one()
    {
        var run = Seed(r => r.PendingBranchName = New);
        await _svc.ApplyPendingAsync(run.Id, TestContext.Current.CancellationToken);
        var renamed = Reload(run.Id);

        var worktree = Path.Combine(_clone, "wt");
        Directory.CreateDirectory(worktree);
        var repo = new Mock<IRepositoryManager>();
        repo.Setup(r => r.ResolveBaseRepoPathAsync(worktree)).ReturnsAsync("/repos/x");
        repo.Setup(r => r.DestroyWorktreeAsync(worktree)).Callback(() => Directory.Delete(worktree, recursive: true)).Returns(Task.CompletedTask);
        repo.Setup(r => r.LocalBranchExistsAsync("/repos/x", New)).ReturnsAsync(true);
        repo.Setup(r => r.DeleteLocalBranchAsync("/repos/x", New)).ReturnsAsync(true);
        renamed.WorktreePath = worktree;
        var reclaimer = new RunReclaimer(repo.Object, new Mock<IProviderStore>().Object, new ILD.Core.Services.RunHosts.Local.LocalRunHost(repositories: repo.Object), new AgentTerminalHolds());

        Assert.True(await reclaimer.ReclaimLocalStateAsync(renamed));

        repo.Verify(r => r.DeleteLocalBranchAsync("/repos/x", New), Times.Once);
        repo.Verify(r => r.DeleteLocalBranchAsync("/repos/x", Old), Times.Never);
    }
}
