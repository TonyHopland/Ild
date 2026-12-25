using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Moq;

namespace ILD.Tests;

/// <summary>
/// The check that stands between a custom branch name and a run: what may not be
/// that name, what holds it, and whether origin already has it.
/// </summary>
public class BranchNameOverrideServiceTests : IDisposable
{
    /// <summary>
    /// Temp base-clone directories stood up by <see cref="Setup"/>, removed when
    /// the test class is torn down — otherwise every run leaves one behind.
    /// </summary>
    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { /* best effort — a leftover temp dir must not fail a test */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task An_illegal_name_is_a_validation_error_not_a_conflict()
    {
        var (svc, _, _, _) = Setup();

        var verdict = await svc.InspectAsync("feature foo", null, "WI-1", null, TestContext.Current.CancellationToken);

        Assert.NotNull(verdict.ValidationError);
        Assert.Null(verdict.Conflict);
        Assert.NotNull(verdict.Problem);
    }

    [Fact]
    public async Task The_same_branch_held_in_another_repository_is_not_a_conflict()
    {
        var (svc, db, repoId, git) = Setup();
        var other = new Repository
        {
            Id = Guid.NewGuid(),
            Name = "other",
            RemoteProviderId = db.Context.Repositories.Single(r => r.Id == repoId).RemoteProviderId,
            CloneUrl = "https://example/other.git",
        };
        db.Context.Repositories.Add(other);
        db.Context.SaveChanges();
        SeedRun(db, other.Id, "WI-9", "feature/foo", LoopRunStatus.Completed);
        git.Setup(g => g.LocalBranchExistsAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(false);
        git.Setup(g => g.RemoteHasBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
            .ReturnsAsync(false);

        var verdict = await svc.InspectAsync("feature/foo", repoId, "WI-1", null, TestContext.Current.CancellationToken);

        Assert.Null(verdict.Problem);
    }

    [Fact]
    public async Task A_run_of_the_same_work_item_holding_the_branch_is_a_conflict_naming_that_run()
    {
        var (svc, db, repoId, git) = Setup();
        var run = SeedRun(db, repoId, "WI-1", "feature/foo", LoopRunStatus.Completed);

        var verdict = await svc.InspectAsync("feature/foo", repoId, "WI-1", null, TestContext.Current.CancellationToken);

        Assert.Null(verdict.ValidationError);
        Assert.Contains("`feature/foo`", verdict.Conflict);
        Assert.Contains("already used locally", verdict.Conflict);
        Assert.Contains(run.Id.ToString(), verdict.Conflict);
        Assert.Contains("this work item", verdict.Conflict);
        // The remote is never consulted once a local holder is found.
        git.Verify(g => g.RemoteHasBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()), Times.Never);
    }

    /// <summary>
    /// Both ways of freeing the branch refuse a run that has not finished, so
    /// the advice has to depend on the holder's status — pointing someone at
    /// Clean up or Delete while the holder is live sends them to a 400.
    /// </summary>
    [Theory]
    [InlineData(LoopRunStatus.Running)]
    [InlineData(LoopRunStatus.WaitingHuman)]
    public async Task An_active_holder_is_told_to_end_the_run_before_freeing_the_branch(LoopRunStatus status)
    {
        var (svc, db, repoId, _) = Setup();
        SeedRun(db, repoId, "WI-1", "feature/foo", status);

        var verdict = await svc.InspectAsync("feature/foo", repoId, "WI-1", null, TestContext.Current.CancellationToken);

        Assert.Contains("still active", verdict.Conflict);
        Assert.Contains("cancel it", verdict.Conflict);
    }

    [Theory]
    [InlineData(LoopRunStatus.Completed)]
    [InlineData(LoopRunStatus.Failed)]
    [InlineData(LoopRunStatus.Cancelled)]
    public async Task A_finished_holder_is_offered_cleanup_as_the_non_destructive_way_out(LoopRunStatus status)
    {
        var (svc, db, repoId, _) = Setup();
        SeedRun(db, repoId, "WI-1", "feature/foo", status);

        var verdict = await svc.InspectAsync("feature/foo", repoId, "WI-1", null, TestContext.Current.CancellationToken);

        Assert.Contains("Clean up that run", verdict.Conflict);
        Assert.Contains("keeping its history", verdict.Conflict);
        Assert.DoesNotContain("still active", verdict.Conflict);
    }

    [Fact]
    public async Task A_run_of_another_work_item_holding_the_branch_names_that_work_item()
    {
        var (svc, db, repoId, _) = Setup();
        SeedRun(db, repoId, "WI-9", "feature/foo", LoopRunStatus.Running);

        var verdict = await svc.InspectAsync("feature/foo", repoId, "WI-1", null, TestContext.Current.CancellationToken);

        Assert.Contains("work item WI-9", verdict.Conflict);
    }

    [Fact]
    public async Task A_local_branch_that_origin_does_not_have_is_a_conflict()
    {
        var (svc, _, repoId, git) = Setup(baseRepoOnDisk: true);
        git.Setup(g => g.LocalBranchExistsAsync(It.IsAny<string>(), "feature/foo")).ReturnsAsync(true);
        OriginAnswers(git, "feature/foo", false);

        var verdict = await svc.InspectAsync("feature/foo", repoId, "WI-1", null, TestContext.Current.CancellationToken);

        Assert.Contains("already exists locally", verdict.Conflict);
    }

    [Fact]
    public async Task A_branch_on_origin_is_continued_even_when_the_base_clone_has_it()
    {
        var (svc, _, repoId, git) = Setup(baseRepoOnDisk: true);
        git.Setup(g => g.LocalBranchExistsAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        OriginAnswers(git, "Planning", true);

        var verdict = await svc.InspectAsync("Planning", repoId, "WI-1", null, TestContext.Current.CancellationToken);

        Assert.Null(verdict.Problem);
        Assert.Equal(RemoteBranchState.Existing, verdict.State);
    }

    [Fact]
    public async Task A_branch_missing_from_origin_is_a_new_one()
    {
        var (svc, _, repoId, git) = Setup();
        OriginAnswers(git, "Planning", false);

        var verdict = await svc.InspectAsync("Planning", repoId, "WI-1", null, TestContext.Current.CancellationToken);

        Assert.Null(verdict.Problem);
        Assert.Equal(RemoteBranchState.New, verdict.State);
    }

    [Fact]
    public async Task An_origin_that_does_not_answer_leaves_the_state_unknown()
    {
        var (svc, _, repoId, git) = Setup();
        OriginAnswers(git, "Planning", null);

        var verdict = await svc.InspectAsync("Planning", repoId, "WI-1", null, TestContext.Current.CancellationToken);

        Assert.Null(verdict.Problem);
        Assert.Equal(RemoteBranchState.Unknown, verdict.State);
    }

    [Fact]
    public async Task The_default_branch_origin_names_is_refused_even_when_the_stored_one_is_stale()
    {
        var (svc, _, repoId, git) = Setup();
        OriginAnswers(git, "trunk", true, liveDefault: "trunk");

        var verdict = await svc.InspectAsync("trunk", repoId, "WI-1", null, TestContext.Current.CancellationToken);

        Assert.Contains("default branch", verdict.ValidationError);
    }

    [Fact]
    public async Task The_base_branch_is_refused_before_origin_is_asked()
    {
        var (svc, _, repoId, git) = Setup();

        var verdict = await svc.InspectAsync("release/1.0", repoId, "WI-1", "release/1.0", TestContext.Current.CancellationToken);

        Assert.Contains("base branch", verdict.ValidationError);
        git.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_origin_whose_head_names_no_branch_does_not_make_main_the_default()
    {
        var (svc, db, repoId, git) = Setup();
        db.Context.Repositories.Single(r => r.Id == repoId).DefaultBranch = "develop";
        db.Context.SaveChanges();
        OriginAnswers(git, "main", true, liveDefault: null);

        var verdict = await svc.InspectAsync("main", repoId, "WI-1", null, TestContext.Current.CancellationToken);

        Assert.Null(verdict.Problem);
        Assert.Equal(RemoteBranchState.Existing, verdict.State);
    }

    [Fact]
    public async Task A_missing_repository_is_named_as_why_the_state_is_unknown()
    {
        var (svc, _, _, _) = Setup();

        var verdict = await svc.InspectAsync("feature/foo", null, "WI-1", null, TestContext.Current.CancellationToken);

        Assert.Contains("no repository attached", verdict.UnknownReason);
    }

    private static void OriginAnswers(Mock<IRepositoryManager> git, string branch, bool? has, string? liveDefault = "main")
    {
        git.Setup(g => g.RemoteHasBranchAsync("https://example/repo.git", branch, It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
            .ReturnsAsync(has);
        git.Setup(g => g.InspectRemoteAsync("https://example/repo.git", It.IsAny<CancellationToken>(), It.IsAny<GitAuthOptions?>()))
            .ReturnsAsync(new RemoteRepositoryInfo(liveDefault, "repo"));
    }

    private static LoopRun SeedRun(TestDb db, Guid repositoryId, string workItemId, string branchName, LoopRunStatus status)
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        db.Context.LoopTemplates.Add(template);
        db.Context.LoopTemplateVersions.Add(version);
        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = workItemId,
            RepositoryId = repositoryId,
            LoopTemplateVersionId = version.Id,
            Status = status,
            RecoveryPolicy = RecoveryPolicy.AutoResume,
            BranchName = branchName,
            StartedAt = DateTime.UtcNow,
        };
        db.Context.LoopRuns.Add(run);
        db.Context.SaveChanges();
        return run;
    }

    /// <param name="baseRepoOnDisk">
    /// Point the repository's worktrees path at a real directory holding a
    /// <c>.git</c>, so the local-branch lookup is reached at all. Without it the
    /// base clone simply isn't there yet, which is not a conflict.
    /// </param>
    private (BranchNameOverrideService svc, TestDb db, Guid repoId, Mock<IRepositoryManager> git) Setup(
        bool baseRepoOnDisk = false)
    {
        var db = new TestDb();
        var remote = new RemoteProvider { Id = Guid.NewGuid(), Name = "r", Type = "Forgejo", Url = "https://example" };
        string? worktreesPath = null;
        if (baseRepoOnDisk)
        {
            worktreesPath = Path.Combine(Path.GetTempPath(), $"ild-branch-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(worktreesPath, ".git"));
            _tempDirs.Add(worktreesPath);
        }
        var repo = new Repository
        {
            Id = Guid.NewGuid(),
            Name = "repo",
            RemoteProviderId = remote.Id,
            CloneUrl = "https://example/repo.git",
            WorktreesPath = worktreesPath,
        };
        db.Context.RemoteProviders.Add(remote);
        db.Context.Repositories.Add(repo);
        db.Context.SaveChanges();

        var git = new Mock<IRepositoryManager>();
        var svc = new BranchNameOverrideService(db.LoopRuns, db.Providers, git.Object);
        return (svc, db, repo.Id, git);
    }
}
