using Moq;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using ILD.Core.Services.Implementations.Files;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Local;
using System.Diagnostics;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Tests.Fakes;
using Microsoft.Extensions.Logging;

namespace ILD.Tests;

public sealed class RepositoryManagerTests : IDisposable
{
    // Not a group this host knows, so the mirrors stay where they are made.

    private static readonly Guid RepoId = Guid.NewGuid();
    private readonly string _tmp;
    private readonly string _repo;
    private bool _repoInitialised;
    private readonly string _mirrors;
    private readonly List<AuditingRunner> _auditors = new();

    private RepositoryManager NewManager(string worktreesRoot, ILogger<RepositoryManager>? logger = null)
    {
        var runner = new AuditingRunner();
        runner.Forbid(_repo);
        runner.Forbid(worktreesRoot);
        lock (_auditors) _auditors.Add(runner);
        return new RepositoryManager(runner, new LocalRunHost(runner), logger, worktreesRoot, _mirrors);
    }

    private void Forbid(string path)
    {
        lock (_auditors) foreach (var auditor in _auditors) auditor.Forbid(path);
    }

    public RepositoryManagerTests()
    {
        _tmp = Path.Combine(Path.GetTempPath(), "ild-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tmp);
        _mirrors = Path.Combine(_tmp, "mirrors");
        _repo = Path.Combine(_tmp, "repo");
    }

    /// <summary>The source repository, created on first use: tests that run no real git never pay for it.</summary>
    private string Repo
    {
        get
        {
            if (_repoInitialised) return _repo;
            Directory.CreateDirectory(_repo);
            Git(_repo, "init", "-b", "main");
            Git(_repo, "config", "user.email", "t@t.io");
            Git(_repo, "config", "user.name", "Tester");
            File.WriteAllText(Path.Combine(_repo, "README.md"), "hello\n");
            Git(_repo, "add", "-A");
            Git(_repo, "commit", "-m", "init");
            _repoInitialised = true;
            return _repo;
        }
    }

    /// <summary>A second source repository, for tests that need two clones; it holds <c>OTHER.md</c>.</summary>
    private string OtherRepo()
    {
        var other = Path.Combine(_tmp, "other");
        Directory.CreateDirectory(other);
        Git(other, "init", "-b", "main");
        Git(other, "config", "user.email", "t@t.io");
        Git(other, "config", "user.name", "Tester");
        File.WriteAllText(Path.Combine(other, "OTHER.md"), "other\n");
        Git(other, "add", "-A");
        Git(other, "commit", "-m", "init");
        Forbid(other);
        return other;
    }

    public void Dispose()
    {
        var violations = _auditors.SelectMany(a => a.Violations).ToList();
        try { Directory.Delete(_tmp, recursive: true); } catch { }
        GC.SuppressFinalize(this);
        Assert.True(violations.Count == 0, "git isolation violated:\n" + string.Join("\n", violations));
    }

    [Fact]
    public async Task CreateWorktree_creates_a_new_branch_and_directory()
    {
        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        var path = await mgr.CreateWorktreeAsync(Repo, "feature-x", RepoId);

        Assert.True(Directory.Exists(path));
        Assert.True(File.Exists(Path.Combine(path, "README.md")));

        Assert.True((await mgr.ValidateWorktreeHealthAsync(path)));
    }

    [Fact]
    public async Task CreateWorktree_supports_branch_names_with_slashes()
    {
        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        var path = await mgr.CreateWorktreeAsync(Repo, "ild/wi-11", RepoId);

        Assert.EndsWith(Path.Combine("ild", "wi-11"), path);
        Assert.True(Directory.Exists(path));
        Assert.True(File.Exists(Path.Combine(path, "README.md")));
        Assert.True((await mgr.ValidateWorktreeHealthAsync(path)));
    }

    [Fact]
    public async Task A_branch_name_given_up_by_a_rename_gets_a_worktree_of_its_own()
    {
        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        var first = await mgr.CreateWorktreeAsync(Repo, "feature-given-up", RepoId);
        Assert.True((await mgr.RenameBranchAsync(first, "feature-given-up", "ild/kept", TestContext.Current.CancellationToken)).Success);

        var second = await mgr.CreateWorktreeAsync(Repo, "feature-given-up", RepoId);

        Assert.NotEqual(first, second);
        Assert.Equal("feature-given-up", GitOutput(second, "branch", "--show-current").Trim());
        Assert.Equal(second, await mgr.CreateWorktreeAsync(Repo, "feature-given-up", RepoId));
    }

    [Fact]
    public async Task Commit_and_diff_round_trip()
    {
        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        var path = await mgr.CreateWorktreeAsync(Repo, "feature-y", RepoId);
        File.WriteAllText(Path.Combine(path, "new.txt"), "content\n");

        Assert.True((await mgr.CommitAsync(path, "add file")));

        Assert.False(await mgr.HasUncommittedChangesAsync(path));

        // CommitAsync runs `git add -A`, so anything the worktree setup dropped
        // on disk rides along into the run commit — and from there into the PR.
        // Only the agent's own edit belongs here.
        var committed = GitOutput(path, "show", "--pretty=", "--name-only", "HEAD")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .ToList();
        Assert.Equal(new[] { "new.txt" }, committed);
    }

    [Fact]
    public async Task Commit_never_pushes_an_untracked_env_file_even_without_gitignore()
    {
        // The repo custom .env is injected as process env, but a preview/install step
        // (or the repo) could materialise it on disk. Even with no .gitignore entry,
        // an untracked .env must never ride into the run commit — and thence the PR.
        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        var path = await mgr.CreateWorktreeAsync(Repo, "feature-secret", RepoId);

        File.WriteAllText(Path.Combine(path, ".env"), "API_TOKEN=super-secret\n");
        File.WriteAllText(Path.Combine(path, ".ild.env"), "DB_PASSWORD=hunter2\n");
        File.WriteAllText(Path.Combine(path, "app.txt"), "code\n");

        Assert.True((await mgr.CommitAsync(path, "add app")));

        var committed = GitOutput(path, "show", "--pretty=", "--name-only", "HEAD")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .ToList();
        // The agent's real edit is committed; the secret files are held back.
        Assert.Contains("app.txt", committed);
        Assert.DoesNotContain(".env", committed);
        Assert.DoesNotContain(".ild.env", committed);
    }

    [Fact]
    public async Task Commit_still_tracks_changes_to_a_deliberately_committed_env_file()
    {
        // The exclude only affects untracked paths, so a repo that intentionally
        // tracks its own .env keeps working — its edits still commit normally.
        Git(Repo, "config", "user.email", "t@t.io");
        File.WriteAllText(Path.Combine(Repo, ".env"), "PUBLIC=1\n");
        Git(Repo, "add", "-f", ".env");
        Git(Repo, "commit", "-m", "track env");

        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        var path = await mgr.CreateWorktreeAsync(Repo, "feature-tracked-env", RepoId);

        File.WriteAllText(Path.Combine(path, ".env"), "PUBLIC=2\n");
        Assert.True((await mgr.CommitAsync(path, "edit tracked env")));

        var committed = GitOutput(path, "show", "--pretty=", "--name-only", "HEAD")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .ToList();
        Assert.Contains(".env", committed);
    }

    [Fact]
    public async Task CreateWorktree_does_not_write_tool_config_into_the_worktree()
    {
        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        // The seed repo has no opencode.json, so anything present afterwards was
        // synthesized by worktree creation rather than checked out from the repo.
        Assert.False(File.Exists(Path.Combine(Repo, "opencode.json")));

        var path = await mgr.CreateWorktreeAsync(Repo, "feature-no-stub", RepoId);

        Assert.False(File.Exists(Path.Combine(path, "opencode.json")));
    }

    [Fact]
    public async Task DestroyWorktree_removes_directory()
    {
        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        var path = await mgr.CreateWorktreeAsync(Repo, "feature-z", RepoId);
        Assert.True(Directory.Exists(path));

        await mgr.DestroyWorktreeAsync(path);
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public async Task DestroyWorktree_clears_a_read_only_folder_the_agent_left_without_following_links()
    {
        // root can delete a read-only tree, so the failure cannot be staged there.
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root") return;

        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        var path = await mgr.CreateWorktreeAsync(Repo, "feature-locked", RepoId);
        var locked = Directory.CreateDirectory(Path.Combine(path, "locked")).FullName;
        File.WriteAllText(Path.Combine(locked, "file"), "x");
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var outside = Directory.CreateDirectory(Path.Combine(_tmp, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "keep"), "x");
        Directory.CreateSymbolicLink(Path.Combine(path, "link"), outside);

        await mgr.DestroyWorktreeAsync(path);

        Assert.False(Directory.Exists(path));
        Assert.True(File.Exists(Path.Combine(outside, "keep")));
    }

    [Theory]
    [InlineData("file")]
    [InlineData("dangling-link")]
    public async Task DestroyWorktree_removes_whatever_is_left_where_the_worktree_was(string kind)
    {
        // Neither is a directory, so a Directory.Exists check would walk past both
        // and leave them on disk; a link must go as the link, not as its target.
        if (!OperatingSystem.IsLinux() && kind == "dangling-link") return;

        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        var path = Path.Combine(_tmp, "leftover-" + kind);
        if (kind == "file")
            File.WriteAllText(path, "left behind");
        else
            File.CreateSymbolicLink(path, Path.Combine(_tmp, "nowhere"));

        await mgr.DestroyWorktreeAsync(path);

        Assert.False(AgentWritableFiles.EntryExists(path));
    }

    [Fact]
    public async Task DestroyWorktree_reports_a_worktree_it_could_not_remove()
    {
        // Nothing can unlink an entry in a directory it cannot write, so this is a
        // delete that fails for both git and the agent. root is exempt from that.
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root") return;

        var logger = new RecordingLogger<RepositoryManager>();
        var mgr = NewManager(Path.Combine(_tmp, "wt"), logger);
        var path = await mgr.CreateWorktreeAsync(Repo, "feature-stuck", RepoId);
        var parent = Path.GetDirectoryName(path)!;
        File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        try
        {
            await mgr.DestroyWorktreeAsync(path);

            Assert.True(Directory.Exists(path), "the test did not manage to stage a failing delete");
            Assert.Contains(logger.Warnings, warning => warning.Contains(path));
        }
        finally
        {
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task CreateWorktree_gives_each_repository_its_own_folder_for_the_same_branch()
    {
        var root = Path.Combine(_tmp, "wt");
        var other = OtherRepo();

        var mgr = NewManager(root);
        var first = await mgr.CreateWorktreeAsync(Repo, "feature/foo", RepoId);
        var second = await mgr.CreateWorktreeAsync(other, "feature/foo", Guid.NewGuid());

        Assert.NotEqual(first, second);
        Assert.True(await mgr.ValidateWorktreeHealthAsync(first));
        Assert.True(await mgr.ValidateWorktreeHealthAsync(second));
        Assert.True(File.Exists(Path.Combine(first, "README.md")));
        Assert.True(File.Exists(Path.Combine(second, "OTHER.md")));
    }

    [Fact]
    public async Task CreateWorktree_keeps_using_a_healthy_worktree_at_the_old_per_branch_path()
    {
        var root = Path.Combine(_tmp, "wt");
        var legacy = Path.Combine(root, "feature", "old");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        Git(Repo, "worktree", "add", "-b", "feature/old", legacy);

        var path = await NewManager(root).CreateWorktreeAsync(Repo, "feature/old", RepoId);

        Assert.Equal(legacy, path);
    }

    [Fact]
    public async Task CreateWorktree_leaves_another_clones_unhealthy_worktree_at_the_old_path_alone()
    {
        var root = Path.Combine(_tmp, "wt");
        var other = OtherRepo();
        var legacy = Path.Combine(root, "feature", "foo");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        Git(other, "worktree", "add", "-b", "feature/foo", legacy);
        File.WriteAllText(Path.Combine(other, ".git", "worktrees", "foo", "HEAD"), "garbage");
        var mgr = NewManager(root);
        Assert.False(await mgr.ValidateWorktreeHealthAsync(legacy));

        var path = await mgr.CreateWorktreeAsync(Repo, "feature/foo", RepoId);

        Assert.Equal(Path.Combine(root, RepoId.ToString("N"), "feature", "foo"), path);
        Assert.True(await mgr.ValidateWorktreeHealthAsync(path));
        Assert.True(Directory.Exists(legacy));
        Assert.Contains(legacy, GitOutput(other, "worktree", "list"));
    }

    [Fact]
    public async Task CreateWorktree_clears_an_unhealthy_worktree_at_the_old_path_before_using_the_new_one()
    {
        var root = Path.Combine(_tmp, "wt");
        var legacy = Path.Combine(root, "feature", "broken");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        Git(Repo, "worktree", "add", "-b", "feature/broken", legacy);
        // Still registered and pointing at this clone, but git can no longer work in it.
        File.WriteAllText(Path.Combine(Repo, ".git", "worktrees", "broken", "HEAD"), "garbage");
        var mgr = NewManager(root);
        Assert.False(await mgr.ValidateWorktreeHealthAsync(legacy));

        var path = await mgr.CreateWorktreeAsync(Repo, "feature/broken", RepoId);

        Assert.Equal(Path.Combine(root, RepoId.ToString("N"), "feature", "broken"), path);
        Assert.True(await mgr.ValidateWorktreeHealthAsync(path));
        Assert.False(Directory.Exists(legacy));
    }

    [Fact]
    public async Task CreateWorktree_recreates_stale_non_repo_directory()
    {
        var root = Path.Combine(_tmp, "wt");
        var stalePath = Path.Combine(root, RepoId.ToString("N"), "ild", "wi-11");
        Directory.CreateDirectory(stalePath);
        File.WriteAllText(Path.Combine(stalePath, "leftover.txt"), "stale");

        var mgr = NewManager(root);

        var path = await mgr.CreateWorktreeAsync(Repo, "ild/wi-11", RepoId);
        Assert.Equal(stalePath, path);
        Assert.True(File.Exists(Path.Combine(path, "README.md")));
        Assert.False(File.Exists(Path.Combine(path, "leftover.txt")));
        Assert.True((await mgr.ValidateWorktreeHealthAsync(path)));
    }

    [Fact]
    public async Task ReadFile_returns_content_and_blocks_path_traversal()
    {
        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        var path = await mgr.CreateWorktreeAsync(Repo, "feature-r", RepoId);

        Assert.Contains("hello", (await mgr.ReadFileAsync(path, "README.md")));
        Assert.Null((await mgr.ReadFileAsync(path, "../README.md")));
    }

    private AuditingRunner LastRunner => _auditors[^1];

    /// <summary>A run branch with one commit in a worktree of a clone of a local origin.</summary>
    private async Task<(string Origin, string Worktree, RepositoryManager Mgr)> CommittedRunBranchAsync(string branch)
    {
        var (work, mgr) = CloneWithOrigin();
        var origin = GitOutput(work, "remote", "get-url", "origin").Trim();
        var wt = await mgr.CreateWorktreeAsync(work, branch, RepoId);
        File.WriteAllText(Path.Combine(wt, "run.txt"), "run output\n");
        Assert.True(await mgr.CommitAsync(wt, "run work"));
        return (origin, wt, mgr);
    }

    /// <summary>
    /// The Start node's steps for a run on an existing branch, against real git: a bare origin with a
    /// <c>Planning</c> branch, a base clone holding a stale local <c>Planning</c>, then fetch, reset the base to
    /// origin/main, set <c>Planning</c> to origin/Planning, and attach the worktree to it.
    /// </summary>
    private async Task<(string Work, string Bare, RepositoryManager Mgr, string Worktree, GitAuthOptions Auth, string OriginTip)> ContinuedBranchAsync()
    {
        var work = Path.Combine(_tmp, "ec-work");
        var bare = Path.Combine(_tmp, "ec-origin.git");
        var target = Path.Combine(_tmp, "ec-base");
        Directory.CreateDirectory(work);
        Git(work, "init", "-b", "main");
        Git(work, "config", "user.email", "t@t.io");
        Git(work, "config", "user.name", "Tester");
        File.WriteAllText(Path.Combine(work, "a.txt"), "a\n");
        Git(work, "add", "-A");
        Git(work, "commit", "-m", "seed");
        Git(work, "checkout", "-b", "Planning");
        File.WriteAllText(Path.Combine(work, "plan.txt"), "first\n");
        Git(work, "add", "-A");
        Git(work, "commit", "-m", "planning one");
        Git(work, "checkout", "main");
        Git(_tmp, "clone", "--bare", work, bare);

        var mgr = NewManager(Path.Combine(_tmp, "ec-wt"));
        var auth = new GitAuthOptions(bare, null);
        var (cloned, cloneError) = await mgr.CloneAsync(bare, target, TestContext.Current.CancellationToken, auth);
        Assert.True(cloned, cloneError);

        // A local Planning left behind at an old commit, and the branch moving on at origin since.
        Git(target, "branch", "Planning", "main");
        Git(work, "checkout", "Planning");
        File.WriteAllText(Path.Combine(work, "plan.txt"), "second\n");
        Git(work, "add", "-A");
        Git(work, "commit", "-m", "planning two");
        Git(work, "push", bare, "Planning");
        var originTip = GitOut(work, "rev-parse", "HEAD");

        Assert.True(await mgr.FetchAsync(target, TestContext.Current.CancellationToken, auth));
        Assert.True(await mgr.RemoteBranchExistsInBaseRepoAsync(target, "Planning"));
        Assert.True(await mgr.ResetHardAsync(target, "origin/main", TestContext.Current.CancellationToken));
        Assert.True(await mgr.ResetLocalBranchToOriginAsync(target, "Planning"));
        var wt = await mgr.CreateWorktreeAsync(target, "Planning", RepoId);
        return (work, bare, mgr, wt, auth, originTip);
    }

    [Fact]
    public async Task A_run_continuing_an_existing_branch_gets_a_worktree_at_the_origin_tip_replacing_a_stale_local_branch()
    {
        var (_, _, mgr, wt, _, originTip) = await ContinuedBranchAsync();

        Assert.Equal(originTip, await mgr.GetHeadCommitAsync(wt));
        Assert.Equal("second\n", File.ReadAllText(Path.Combine(wt, "plan.txt")));
        Assert.Equal("Planning", GitOut(wt, "rev-parse", "--abbrev-ref", "HEAD"));
        Assert.Equal(0, await mgr.GetCommitsAheadCountAsync(wt, "origin/Planning"));
    }

    [Fact]
    public async Task A_run_continuing_an_existing_branch_keeps_main_at_origin_main_so_the_branch_diffs_against_it()
    {
        var (_, _, mgr, wt, _, _) = await ContinuedBranchAsync();

        Assert.Equal(GitOut(wt, "rev-parse", "origin/main"), GitOut(wt, "rev-parse", "main"));
        Assert.Equal("2", GitOut(wt, "rev-list", "--count", "main..HEAD"));
        Assert.Equal("Planning", GitOut(wt, "rev-parse", "--abbrev-ref", "HEAD"));
        Assert.Equal(2, await mgr.GetCommitsAheadCountAsync(wt, "main"));
    }

    [Fact]
    public async Task A_continued_branch_is_pushed_fast_forward_and_origin_gets_the_runs_commit()
    {
        var (_, bare, mgr, wt, auth, originTip) = await ContinuedBranchAsync();
        File.WriteAllText(Path.Combine(wt, "run.txt"), "the run's work\n");
        Git(wt, "config", "user.email", "t@t.io");
        Git(wt, "config", "user.name", "Tester");
        Git(wt, "add", "-A");
        Git(wt, "commit", "-m", "run work");
        var runTip = GitOut(wt, "rev-parse", "HEAD");

        var (ok, error) = await mgr.PushAsync(wt, "Planning", TestContext.Current.CancellationToken, auth);

        Assert.True(ok, error);
        Assert.Equal(runTip, GitOut(bare, "rev-parse", "Planning"));
        // Built on the commit that was there: what origin had is still its ancestor.
        Git(bare, "merge-base", "--is-ancestor", originTip, runTip);
    }

    [Fact]
    public async Task A_continued_branch_that_moved_on_at_origin_is_refused_never_forced()
    {
        var (work, bare, mgr, wt, auth, _) = await ContinuedBranchAsync();
        File.WriteAllText(Path.Combine(wt, "run.txt"), "the run's work\n");
        Git(wt, "config", "user.email", "t@t.io");
        Git(wt, "config", "user.name", "Tester");
        Git(wt, "add", "-A");
        Git(wt, "commit", "-m", "run work");
        // Somebody else pushes to the branch while the run works: its history now diverges from the run's.
        File.WriteAllText(Path.Combine(work, "other.txt"), "somebody else's\n");
        Git(work, "add", "-A");
        Git(work, "commit", "-m", "elsewhere");
        Git(work, "push", bare, "Planning");
        var theirs = GitOut(bare, "rev-parse", "Planning");

        var (ok, error) = await mgr.PushAsync(wt, "Planning", TestContext.Current.CancellationToken, auth);

        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Equal(theirs, GitOut(bare, "rev-parse", "Planning"));
        var pushes = LastRunner.Calls.Where(c => c.Args.Contains("push")).ToList();
        Assert.NotEmpty(pushes);
        Assert.DoesNotContain(pushes, c => c.Args.Any(a => a == "--force" || a == "-f" || a.StartsWith('+') || a.StartsWith("--force-with-lease")));
    }

    [Fact]
    public async Task CloneAsync_authenticates_only_the_orchestrators_mirror_operations()
    {
        var origin = Path.Combine(_tmp, "clone-origin");
        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        Directory.CreateDirectory(origin);
        Git(origin, "init", "-b", "main");
        Git(origin, "config", "user.email", "t@t.io");
        Git(origin, "config", "user.name", "Tester");
        File.WriteAllText(Path.Combine(origin, "a.txt"), "a\n");
        Git(origin, "add", "-A");
        Git(origin, "commit", "-m", "seed");
        var target = Path.Combine(_tmp, "clone-target");

        var (ok, error) = await mgr.CloneAsync(origin, target, TestContext.Current.CancellationToken,
            new GitAuthOptions(origin, "token-123", "GitLab"));

        Assert.True(ok, error);
        Assert.True(File.Exists(Path.Combine(target, "a.txt")));
        var calls = LastRunner.Calls;
        var authenticated = calls.Where(c => c.Environment?.ContainsKey("ILD_GIT_PASSWORD") == true).ToList();
        Assert.NotEmpty(authenticated);
        Assert.All(authenticated, call =>
        {
            Assert.True(call.Orchestrator, "only the orchestrator's mirror operations carry the token");
            Assert.False(string.IsNullOrWhiteSpace(call.Environment!["GIT_ASKPASS"]));
            Assert.Equal("oauth2", call.Environment["ILD_GIT_USERNAME"]);
            Assert.Equal("token-123", call.Environment["ILD_GIT_PASSWORD"]);
        });
        // The agent's clone is made from a bundle on stdin, so no git call of ours names the origin to it.
        Assert.DoesNotContain(calls, c => !c.Orchestrator && c.Args.Contains(origin));
    }

    [Fact]
    public async Task PushAsync_uses_non_blank_username_for_forgejo_style_remotes()
    {
        var (origin, wt, mgr) = await CommittedRunBranchAsync("ild/wi-17");

        var (ok, error) = await mgr.PushAsync(wt, "ild/wi-17", TestContext.Current.CancellationToken,
            new GitAuthOptions(origin, "token-123", "Forgejo"));

        Assert.True(ok, error);
        var push = LastRunner.Calls.Single(c => c.Args.Contains("push"));
        Assert.True(push.Orchestrator);
        Assert.Equal("git", push.Environment!["ILD_GIT_USERNAME"]);
        Assert.Equal("token-123", push.Environment["ILD_GIT_PASSWORD"]);
    }

    [Fact]
    public async Task PushAsync_sends_the_azure_devops_pat_as_the_password_under_a_placeholder_username()
    {
        var (origin, wt, mgr) = await CommittedRunBranchAsync("ild/wi-18");

        var (ok, error) = await mgr.PushAsync(wt, "ild/wi-18", TestContext.Current.CancellationToken,
            new GitAuthOptions(origin, "pat-123", "AzureDevOps"));

        Assert.True(ok, error);
        var push = LastRunner.Calls.Single(c => c.Args.Contains("push"));
        Assert.Equal("pat", push.Environment!["ILD_GIT_USERNAME"]);
        Assert.Equal("pat-123", push.Environment["ILD_GIT_PASSWORD"]);
    }

    [Fact]
    public async Task DeleteLocalBranchAsync_deletes_existing_branch()
    {
        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        // Create a branch to delete
        Git(Repo, "branch", "to-delete");

        var success = await mgr.DeleteLocalBranchAsync(Repo, "to-delete");
        Assert.True(success);

        // Verify branch is gone
        var listResult = GitOutput(Repo, "branch", "--list", "to-delete");
        Assert.Empty(listResult.Trim());
    }

    [Fact]
    public async Task ResolveBaseRepoPathAsync_returns_base_repo_from_worktree()
    {
        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        var wtPath = await mgr.CreateWorktreeAsync(Repo, "resolve-test", RepoId);

        var basePath = await mgr.ResolveBaseRepoPathAsync(wtPath);
        Assert.NotNull(basePath);
        Assert.Equal(Repo, Path.GetFullPath(basePath));
    }

    [Fact]
    public async Task A_worktree_of_a_clone_outside_the_repos_folder_stays_usable_and_is_reclaimed_without_the_clone()
    {
        // A run parked while its repository still named a clone of its own: only the worktree's pointer leads there.
        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        var worktree = await mgr.CreateWorktreeAsync(Repo, "parked", RepoId);
        var reclaimer = new RunReclaimer(mgr, Mock.Of<IProviderStore>(), new LocalRunHost(repositories: mgr),
            new AgentTerminalHolds(), config: BaseClones.Config(Path.Combine(_tmp, "data")));

        Assert.True(await mgr.ValidateWorktreeHealthAsync(worktree));
        Assert.True(await reclaimer.ReclaimLocalStateAsync(
            new LoopRun { Id = Guid.NewGuid(), WorktreePath = worktree, BranchName = "parked", RepositoryId = RepoId }));

        Assert.False(Directory.Exists(worktree));
        Assert.Empty(GitOutput(Repo, "branch", "--list", "parked").Trim());
        Assert.True(Directory.Exists(Path.Combine(Repo, ".git")));
    }

    [Fact]
    public async Task ResetHardAsync_resets_working_tree_to_revision()
    {
        var mgr = NewManager(Path.Combine(_tmp, "wt"));

        // Create a commit to have something to reset from
        File.WriteAllText(Path.Combine(Repo, "file-a.txt"), "content a\n");
        Git(Repo, "add", "-A");
        Git(Repo, "commit", "-m", "add file-a");
        var commitA = GitOutput(Repo, "rev-parse", "HEAD").Trim();

        // Create another commit
        File.WriteAllText(Path.Combine(Repo, "file-b.txt"), "content b\n");
        Git(Repo, "add", "-A");
        Git(Repo, "commit", "-m", "add file-b");

        // Reset back to first commit
        var success = await mgr.ResetHardAsync(Repo, commitA, TestContext.Current.CancellationToken);
        Assert.True(success);

        // file-b.txt should be gone after reset --hard
        Assert.False(File.Exists(Path.Combine(Repo, "file-b.txt")));
        Assert.True(File.Exists(Path.Combine(Repo, "file-a.txt")));
    }

    [Fact]
    public async Task ListWorktreeFiles_tags_each_file_with_its_change_status()
    {
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-files", RepoId);

        // Committed changes on the branch: add, modify, delete.
        File.WriteAllText(Path.Combine(wt, "added.txt"), "new file\n");
        File.WriteAllText(Path.Combine(wt, "mod.txt"), "changed\n");
        File.Delete(Path.Combine(wt, "gone.txt"));
        Git(wt, "add", "-A");
        Git(wt, "commit", "-m", "branch work");
        // An uncommitted, untracked file must still register as added.
        File.WriteAllText(Path.Combine(wt, "untracked.txt"), "scratch\n");

        var files = await mgr.ListWorktreeFilesAsync(wt);
        var byPath = files.ToDictionary(f => f.Path, f => f.ChangeStatus);

        Assert.Equal("added", byPath["added.txt"]);
        Assert.Equal("added", byPath["untracked.txt"]);
        Assert.Equal("modified", byPath["mod.txt"]);
        Assert.Equal("deleted", byPath["gone.txt"]);
        Assert.Equal("none", byPath["keep.txt"]);
    }

    [Fact]
    public async Task ReadWorktreeFile_returns_content_and_diff_for_changed_files()
    {
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-read", RepoId);

        File.WriteAllText(Path.Combine(wt, "mod.txt"), "changed\n");
        File.Delete(Path.Combine(wt, "gone.txt"));
        Git(wt, "add", "-A");
        Git(wt, "commit", "-m", "edit");
        File.WriteAllText(Path.Combine(wt, "untracked.txt"), "scratch\n");

        var modified = await mgr.ReadWorktreeFileAsync(wt, "mod.txt");
        Assert.NotNull(modified);
        Assert.Equal("modified", modified!.ChangeStatus);
        Assert.Contains("changed", modified.Content);
        Assert.Contains("+changed", modified.Diff);

        var untracked = await mgr.ReadWorktreeFileAsync(wt, "untracked.txt");
        Assert.NotNull(untracked);
        Assert.Equal("added", untracked!.ChangeStatus);
        Assert.Contains("scratch", untracked.Content);
        Assert.Contains("+scratch", untracked.Diff);

        var deleted = await mgr.ReadWorktreeFileAsync(wt, "gone.txt");
        Assert.NotNull(deleted);
        Assert.Equal("deleted", deleted!.ChangeStatus);
        Assert.Null(deleted.Content);
        Assert.NotNull(deleted.Diff);

        var unchanged = await mgr.ReadWorktreeFileAsync(wt, "keep.txt");
        Assert.NotNull(unchanged);
        Assert.Equal("none", unchanged!.ChangeStatus);
        Assert.Null(unchanged.Diff);
        Assert.Contains("keep", unchanged.Content);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task OpenWorktreeFile_reports_an_unreadable_file_rather_than_answering_not_found()
    {
        if (Environment.IsPrivilegedProcess) Assert.Skip("root reads a mode-0000 file");
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-download", RepoId);
        var locked = Path.Combine(wt, "locked.png");
        File.WriteAllText(locked, "png");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        Directory.CreateDirectory(Path.Combine(wt, "sub"));

        await Assert.ThrowsAsync<WorktreeFileUnreadableException>(() => mgr.OpenWorktreeFileAsync(wt, "locked.png"));

        Assert.Null(await mgr.OpenWorktreeFileAsync(wt, "sub"));
        Assert.Null(await mgr.OpenWorktreeFileAsync(wt, "nope.png"));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task ReadWorktreeFile_reports_a_file_it_cannot_read()
    {
        if (Environment.IsPrivilegedProcess) Assert.Skip("root reads a mode-0000 file");
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-unreadable", RepoId);
        var locked = Path.Combine(wt, "locked.png");
        File.WriteAllText(locked, "png");
        File.SetUnixFileMode(locked, UnixFileMode.None);

        await Assert.ThrowsAsync<WorktreeFileUnreadableException>(() => mgr.ReadWorktreeFileAsync(wt, "locked.png"));
    }

    [Fact]
    public async Task ReadWorktreeFile_answers_not_found_for_a_directory_and_a_missing_file()
    {
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-notfile", RepoId);
        Directory.CreateDirectory(Path.Combine(wt, "sub"));

        Assert.Null(await mgr.ReadWorktreeFileAsync(wt, "sub"));
        Assert.Null(await mgr.ReadWorktreeFileAsync(wt, "nope.txt"));
    }

    [Fact]
    public async Task ListWorktreeFiles_diffs_committed_work_against_stored_default_branch_when_origin_head_unset()
    {
        var (work, mgr) = CloneWithOrigin();
        // Production worktrees don't carry refs/remotes/origin/HEAD; reproduce
        // that so the diff can only anchor via the stored default branch.
        Git(work, "symbolic-ref", "-d", "refs/remotes/origin/HEAD");

        var wt = await mgr.CreateWorktreeAsync(work, "feature-stored-branch", RepoId);
        File.WriteAllText(Path.Combine(wt, "added.txt"), "new file\n");
        File.WriteAllText(Path.Combine(wt, "mod.txt"), "changed\n");
        Git(wt, "add", "-A");
        Git(wt, "commit", "-m", "branch work"); // committed, unpushed, clean tree

        var files = await mgr.ListWorktreeFilesAsync(wt, "main");
        var byPath = files.ToDictionary(f => f.Path, f => f.ChangeStatus);

        Assert.Equal("added", byPath["added.txt"]);
        Assert.Equal("modified", byPath["mod.txt"]);

        // Without the stored branch, origin/HEAD is unresolvable and the diff
        // silently collapses — the very regression this story fixes.
        var collapsed = await mgr.ListWorktreeFilesAsync(wt);
        Assert.Equal("none", collapsed.Single(f => f.Path == "mod.txt").ChangeStatus);
    }

    [Fact]
    public async Task ReadWorktreeFile_diffs_against_stored_default_branch_when_origin_head_unset()
    {
        var (work, mgr) = CloneWithOrigin();
        Git(work, "symbolic-ref", "-d", "refs/remotes/origin/HEAD");

        var wt = await mgr.CreateWorktreeAsync(work, "feature-stored-read", RepoId);
        File.WriteAllText(Path.Combine(wt, "mod.txt"), "changed\n");
        Git(wt, "add", "-A");
        Git(wt, "commit", "-m", "edit");

        var modified = await mgr.ReadWorktreeFileAsync(wt, "mod.txt", "main");
        Assert.NotNull(modified);
        Assert.Equal("modified", modified!.ChangeStatus);
        Assert.Contains("+changed", modified.Diff);
    }

    [Fact]
    public async Task ListWorktreeFiles_falls_back_to_origin_head_when_stored_branch_does_not_resolve()
    {
        var (work, mgr) = CloneWithOrigin();
        // origin/HEAD stays set (as after a fresh clone).
        var wt = await mgr.CreateWorktreeAsync(work, "feature-fallback", RepoId);
        File.WriteAllText(Path.Combine(wt, "mod.txt"), "changed\n");
        Git(wt, "add", "-A");
        Git(wt, "commit", "-m", "edit");

        // A bogus stored branch can't resolve; the diff must fall back to
        // origin/HEAD instead of collapsing to empty.
        var files = await mgr.ListWorktreeFilesAsync(wt, "no-such-branch");
        Assert.Equal("modified", files.Single(f => f.Path == "mod.txt").ChangeStatus);
    }

    [Fact]
    public async Task ListWorktreeCommits_lists_the_run_branch_first_parent_commits_newest_first()
    {
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-commits", RepoId);
        var forkPoint = GitOut(wt, "rev-parse", "HEAD");

        var none = await mgr.ListWorktreeCommitsAsync(wt, "main");
        Assert.Equal(forkPoint, none.BaseSha);
        Assert.Empty(none.Commits);

        File.WriteAllText(Path.Combine(wt, "a.txt"), "alpha\n");
        Git(wt, "add", "-A");
        Git(wt, "commit", "-m", "Add a", "-m", "A body line that is not the subject.");
        var first = GitOut(wt, "rev-parse", "HEAD");

        // A side branch merged in: its own commit is not one of the run's steps.
        Git(wt, "checkout", "-b", "side");
        File.WriteAllText(Path.Combine(wt, "side.txt"), "side\n");
        Git(wt, "add", "-A");
        Git(wt, "commit", "-m", "Side work");
        Git(wt, "checkout", "feature-commits");
        Git(wt, "merge", "--no-ff", "side", "-m", "Merge side");
        var merge = GitOut(wt, "rev-parse", "HEAD");

        File.WriteAllText(Path.Combine(wt, "b.txt"), "beta\n");
        Git(wt, "add", "-A");
        Git(wt, "commit", "-m", "Add b");
        var last = GitOut(wt, "rev-parse", "HEAD");

        var listed = await mgr.ListWorktreeCommitsAsync(wt, "main");

        Assert.Equal(forkPoint, listed.BaseSha);
        Assert.Equal(
            new[] { (last, merge, "Add b"), (merge, first, "Merge side"), (first, forkPoint, "Add a") },
            listed.Commits.Select(c => (c.Sha, c.ParentSha, c.Subject)).ToArray());
    }

    [Fact]
    public async Task ListWorktreeCommits_answers_no_base_when_none_resolves_or_the_worktree_is_not_one()
    {
        var (work, mgr) = CloneWithOrigin();
        Git(work, "symbolic-ref", "-d", "refs/remotes/origin/HEAD");
        var wt = await mgr.CreateWorktreeAsync(work, "feature-no-base", RepoId);
        File.WriteAllText(Path.Combine(wt, "a.txt"), "alpha\n");
        Git(wt, "add", "-A");
        Git(wt, "commit", "-m", "Add a");

        var unresolved = await mgr.ListWorktreeCommitsAsync(wt, "no-such-branch");
        Assert.Null(unresolved.BaseSha);
        Assert.Empty(unresolved.Commits);

        var notAWorktree = Path.Combine(_tmp, "plain-directory");
        Directory.CreateDirectory(notAWorktree);
        var unhealthy = await mgr.ListWorktreeCommitsAsync(notAWorktree, "main");
        Assert.Null(unhealthy.BaseSha);
        Assert.Empty(unhealthy.Commits);
    }

    [Fact]
    public async Task ListWorktreeFiles_reports_only_what_the_range_changed()
    {
        var (mgr, wt, forkPoint, first, second) = await BranchWithTwoCommitsAndPendingWorkAsync();

        var secondOnly = await StatusesAsync(new WorktreeDiffRange { From = first, To = second });
        Assert.Equal("added", secondOnly["b.txt"]);
        Assert.Equal("modified", secondOnly["mod.txt"]);
        Assert.Equal("none", secondOnly.GetValueOrDefault("a.txt", "none"));
        // A range ending at a commit is committed history only.
        Assert.Equal("none", secondOnly["c.txt"]);
        Assert.Equal("none", secondOnly["keep.txt"]);

        // a.txt is gone from disk since, but it is what this commit changed.
        var firstOnly = await StatusesAsync(new WorktreeDiffRange { From = forkPoint, To = first });
        Assert.Equal("added", firstOnly["a.txt"]);
        Assert.Equal("none", firstOnly["b.txt"]);
        Assert.Equal("none", firstOnly["mod.txt"]);
        Assert.Equal("none", firstOnly["c.txt"]);

        var pending = await StatusesAsync(new WorktreeDiffRange { From = second });
        Assert.Equal("added", pending["c.txt"]);
        Assert.Equal("modified", pending["keep.txt"]);
        Assert.Equal("deleted", pending["a.txt"]);
        Assert.Equal("none", pending["b.txt"]);
        Assert.Equal("none", pending["mod.txt"]);

        async Task<Dictionary<string, string>> StatusesAsync(WorktreeDiffRange range) =>
            (await mgr.ListWorktreeFilesAsync(wt, "main", range)).ToDictionary(f => f.Path, f => f.ChangeStatus);
    }

    [Fact]
    public async Task ReadWorktreeFile_diffs_only_across_the_range()
    {
        var (mgr, wt, forkPoint, first, second) = await BranchWithTwoCommitsAndPendingWorkAsync();
        var firstOnly = new WorktreeDiffRange { From = forkPoint, To = first };
        var secondOnly = new WorktreeDiffRange { From = first, To = second };
        var pending = new WorktreeDiffRange { From = second };

        var gone = await mgr.ReadWorktreeFileAsync(wt, "a.txt", "main", firstOnly);
        Assert.NotNull(gone);
        Assert.Equal("added", gone!.ChangeStatus);
        Assert.Null(gone.Content);
        Assert.Contains("+alpha", gone.Diff);

        var later = await mgr.ReadWorktreeFileAsync(wt, "b.txt", "main", firstOnly);
        Assert.Equal("none", later!.ChangeStatus);
        Assert.Null(later.Diff);
        Assert.Equal("beta\n", later.Content);

        var modified = await mgr.ReadWorktreeFileAsync(wt, "mod.txt", "main", secondOnly);
        Assert.Equal("modified", modified!.ChangeStatus);
        Assert.Contains("+changed", modified.Diff);

        var untrackedInCommits = await mgr.ReadWorktreeFileAsync(wt, "c.txt", "main", secondOnly);
        Assert.Equal("none", untrackedInCommits!.ChangeStatus);
        Assert.Null(untrackedInCommits.Diff);
        Assert.Equal("scratch\n", untrackedInCommits.Content);

        var untrackedPending = await mgr.ReadWorktreeFileAsync(wt, "c.txt", "main", pending);
        Assert.Equal("added", untrackedPending!.ChangeStatus);
        Assert.Contains("+scratch", untrackedPending.Diff);

        var editedPending = await mgr.ReadWorktreeFileAsync(wt, "keep.txt", "main", pending);
        Assert.Equal("modified", editedPending!.ChangeStatus);
        Assert.Contains("+keep edited", editedPending.Diff);

        var committedPending = await mgr.ReadWorktreeFileAsync(wt, "b.txt", "main", pending);
        Assert.Equal("none", committedPending!.ChangeStatus);
        Assert.Null(committedPending.Diff);
    }

    [Fact]
    public async Task A_range_ending_at_a_commit_leaves_out_a_file_deleted_but_not_committed()
    {
        var (mgr, wt, forkPoint, first, second) = await BranchWithTwoCommitsAndPendingWorkAsync();
        var secondOnly = new WorktreeDiffRange { From = first, To = second };

        // a.txt is gone from disk without the deletion being committed: the
        // second commit did not touch it, so there is nothing to show for it.
        var listed = await mgr.ListWorktreeFilesAsync(wt, "main", secondOnly);
        Assert.DoesNotContain(listed, f => f.Path == "a.txt");
        Assert.Null(await mgr.ReadWorktreeFileAsync(wt, "a.txt", "main", secondOnly));

        // Where the range did change it, it stays, as does the pending deletion.
        var firstOnly = await mgr.ListWorktreeFilesAsync(wt, "main", new WorktreeDiffRange { From = forkPoint, To = first });
        Assert.Equal("added", firstOnly.Single(f => f.Path == "a.txt").ChangeStatus);
        var pending = await mgr.ListWorktreeFilesAsync(wt, "main", new WorktreeDiffRange { From = second });
        Assert.Equal("deleted", pending.Single(f => f.Path == "a.txt").ChangeStatus);
    }

    [Fact]
    public async Task WriteWorktreeFile_answers_with_the_file_under_the_range_it_was_saved_in()
    {
        var (mgr, wt, _, first, second) = await BranchWithTwoCommitsAndPendingWorkAsync();

        var inCommits = await mgr.WriteWorktreeFileAsync(wt, "mod.txt", "rewritten\n", "main", new WorktreeDiffRange { From = first, To = second });
        Assert.Equal(WorktreeFileWriteOutcome.Saved, inCommits.Outcome);
        Assert.Equal("rewritten\n", await File.ReadAllTextAsync(Path.Combine(wt, "mod.txt"), TestContext.Current.CancellationToken));
        // The save is not committed, so the commit's own change is what shows.
        Assert.Equal("modified", inCommits.File!.ChangeStatus);
        Assert.Contains("+changed", inCommits.File.Diff);
        Assert.DoesNotContain("rewritten", inCommits.File.Diff);

        var inPending = await mgr.WriteWorktreeFileAsync(wt, "mod.txt", "again\n", "main", new WorktreeDiffRange { From = second });
        Assert.Equal("modified", inPending.File!.ChangeStatus);
        Assert.Contains("-changed", inPending.File.Diff);
        Assert.Contains("+again", inPending.File.Diff);
    }

    /// <summary>
    /// A run branch of two commits — the first adds a.txt, the second adds b.txt
    /// and edits mod.txt — with work on top that is not committed: c.txt
    /// untracked, keep.txt edited and a.txt deleted.
    /// </summary>
    private async Task<(RepositoryManager Mgr, string Wt, string ForkPoint, string First, string Second)> BranchWithTwoCommitsAndPendingWorkAsync()
    {
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-range", RepoId);
        var forkPoint = GitOut(wt, "rev-parse", "HEAD");

        File.WriteAllText(Path.Combine(wt, "a.txt"), "alpha\n");
        Git(wt, "add", "-A");
        Git(wt, "commit", "-m", "Add a");
        var first = GitOut(wt, "rev-parse", "HEAD");

        File.WriteAllText(Path.Combine(wt, "b.txt"), "beta\n");
        File.WriteAllText(Path.Combine(wt, "mod.txt"), "changed\n");
        Git(wt, "add", "-A");
        Git(wt, "commit", "-m", "Add b");
        var second = GitOut(wt, "rev-parse", "HEAD");

        File.WriteAllText(Path.Combine(wt, "c.txt"), "scratch\n");
        File.WriteAllText(Path.Combine(wt, "keep.txt"), "keep edited\n");
        File.Delete(Path.Combine(wt, "a.txt"));
        return (mgr, wt, forkPoint, first, second);
    }

    [Fact]
    public async Task InspectRemoteAsync_reads_default_branch_from_symref_and_name_from_url()
    {
        var dir = Path.Combine(_tmp, "ins-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var origin = Path.Combine(dir, "inspect-proj.git");
        Directory.CreateDirectory(origin);
        Git(origin, "init", "-b", "develop");
        Git(origin, "config", "user.email", "t@t.io");
        Git(origin, "config", "user.name", "Tester");
        File.WriteAllText(Path.Combine(origin, "README.md"), "x\n");
        Git(origin, "add", "-A");
        Git(origin, "commit", "-m", "seed");

        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        var info = await mgr.InspectRemoteAsync(origin, TestContext.Current.CancellationToken);

        Assert.NotNull(info);
        Assert.Equal("develop", info!.DefaultBranch);
        Assert.Equal("inspect-proj", info.Name);
    }

    [Fact]
    public async Task InspectRemoteAsync_returns_null_for_unfetchable_remote()
    {
        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        var missing = Path.Combine(_tmp, "does-not-exist-" + Guid.NewGuid().ToString("N"));

        Assert.Null(await mgr.InspectRemoteAsync(missing, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadWorktreeFile_flags_binary_and_blocks_path_traversal()
    {
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-binary", RepoId);

        // A NUL byte makes the file binary — content is withheld, and nothing
        // the viewer could draw comes back for an extension it can't render.
        File.WriteAllBytes(Path.Combine(wt, "blob.bin"), new byte[] { 1, 2, 0, 3, 4 });

        var binary = await mgr.ReadWorktreeFileAsync(wt, "blob.bin");
        Assert.NotNull(binary);
        Assert.True(binary!.IsBinary);
        Assert.Null(binary.Content);
        Assert.Null(binary.ImageMimeType);
        Assert.Null(binary.ImageBase64);

        Assert.Null(await mgr.ReadWorktreeFileAsync(wt, "../README.md"));
        Assert.Null(await mgr.ReadWorktreeFileAsync(wt, "does-not-exist.txt"));
    }

    [Fact]
    public async Task ReadWorktreeFile_inlines_a_renderable_image_as_base64()
    {
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-image", RepoId);

        var bytes = PngBytes();
        File.WriteAllBytes(Path.Combine(wt, "logo.PNG"), bytes);

        var image = await mgr.ReadWorktreeFileAsync(wt, "logo.PNG");
        Assert.NotNull(image);
        // Still binary with no text content — the bytes ride alongside.
        Assert.True(image!.IsBinary);
        Assert.Null(image.Content);
        Assert.Equal("image/png", image.ImageMimeType);
        Assert.Equal(Convert.ToBase64String(bytes), image.ImageBase64);
    }

    [Fact]
    public async Task ReadWorktreeFile_falls_back_to_the_binary_shape_for_an_oversized_image()
    {
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-huge-image", RepoId);

        // Past the inlining cap the read must degrade to the plain binary
        // response rather than either erroring or shipping the payload.
        var huge = new byte[(4 * 1024 * 1024) + 1];
        huge[0] = 0; // NUL — binary
        File.WriteAllBytes(Path.Combine(wt, "huge.png"), huge);

        var image = await mgr.ReadWorktreeFileAsync(wt, "huge.png");
        Assert.NotNull(image);
        Assert.True(image!.IsBinary);
        Assert.Null(image.Content);
        Assert.Null(image.ImageMimeType);
        Assert.Null(image.ImageBase64);
    }

    [Fact]
    public async Task ReadWorktreeFile_serves_svg_as_text_rather_than_as_an_image()
    {
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-svg", RepoId);

        // An SVG from a worktree is untrusted markup, so it is read as source
        // and never handed to the viewer as something to draw.
        const string svg = "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>";
        File.WriteAllText(Path.Combine(wt, "icon.svg"), svg);

        var file = await mgr.ReadWorktreeFileAsync(wt, "icon.svg");
        Assert.NotNull(file);
        Assert.False(file!.IsBinary);
        Assert.Equal(svg, file.Content);
        Assert.Null(file.ImageMimeType);
        Assert.Null(file.ImageBase64);
    }

    [Fact]
    public async Task WriteWorktreeFile_saves_the_edit_and_reports_what_it_changed()
    {
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-write", RepoId);
        var head = GitOut(wt, "rev-parse", "HEAD");

        var saved = await mgr.WriteWorktreeFileAsync(wt, "mod.txt", "edited\n");

        Assert.Equal(WorktreeFileWriteOutcome.Saved, saved.Outcome);
        Assert.NotNull(saved.File);
        Assert.Equal("edited\n", await File.ReadAllTextAsync(Path.Combine(wt, "mod.txt"), TestContext.Current.CancellationToken));
        // The answer is read back off disk, so it already knows the file changed.
        Assert.Equal("modified", saved.File!.ChangeStatus);
        Assert.Equal("edited\n", saved.File.Content);
        Assert.Contains("+edited", saved.File.Diff);
        // Saving touches the working tree and nothing else: no commit, no index.
        Assert.Equal(head, GitOut(wt, "rev-parse", "HEAD"));
        Assert.Contains("mod.txt", GitOut(wt, "status", "--porcelain"));
    }

    [Fact]
    public async Task WriteWorktreeFile_refuses_a_path_that_escapes_the_worktree()
    {
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-write-escape", RepoId);
        var outside = Path.Combine(Directory.GetParent(wt)!.FullName, "outside.txt");
        await File.WriteAllTextAsync(outside, "untouched\n", TestContext.Current.CancellationToken);

        // Out of the worktree names nothing in it, which is what the read side
        // says about the same path too.
        Assert.Equal(WorktreeFileWriteOutcome.NotFound, await OutcomeAsync(mgr, wt, "../outside.txt"));
        Assert.Equal("untouched\n", await File.ReadAllTextAsync(outside, TestContext.Current.CancellationToken));

        // Neither does the write invent a file the read side would not serve:
        // it opens what is there rather than creating what is not, so a path
        // with nothing at it stays empty instead of being filled in.
        Assert.Equal(WorktreeFileWriteOutcome.NotFound, await OutcomeAsync(mgr, wt, "does-not-exist.txt"));
        Assert.False(File.Exists(Path.Combine(wt, "does-not-exist.txt")));

        // A directory standing where the file should be is refused the same
        // way, rather than escaping as an error the endpoint cannot answer.
        Directory.CreateDirectory(Path.Combine(wt, "a-directory"));
        Assert.Equal(WorktreeFileWriteOutcome.NotFound, await OutcomeAsync(mgr, wt, "a-directory"));
        Assert.True(Directory.Exists(Path.Combine(wt, "a-directory")));

        // Bytes are a different refusal: the file is there, it just cannot take
        // text — and the caller is told which of the two it hit.
        File.WriteAllBytes(Path.Combine(wt, "blob.bin"), new byte[] { 1, 2, 0, 3, 4 });
        Assert.Equal(WorktreeFileWriteOutcome.NotText, await OutcomeAsync(mgr, wt, "blob.bin"));
        Assert.Equal(new byte[] { 1, 2, 0, 3, 4 }, await File.ReadAllBytesAsync(Path.Combine(wt, "blob.bin"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WriteWorktreeFile_replaces_the_file_without_leaving_a_mark_on_it()
    {
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-write-bytes", RepoId);
        var target = Path.Combine(wt, "mod.txt");

        // Longer than the sniff reads, so the write has to truncate rather than
        // overwrite in place, and non-ASCII so the encoding is not incidental.
        await File.WriteAllTextAsync(target, new string('x', 9000), TestContext.Current.CancellationToken);
        await mgr.WriteWorktreeFileAsync(wt, "mod.txt", "aå\n");

        // Byte for byte: UTF-8, no byte order mark, nothing of the old contents
        // left past the end of the new ones.
        Assert.Equal(new byte[] { 0x61, 0xC3, 0xA5, 0x0A }, await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_link_out_of_the_worktree_is_not_a_way_through_the_guard()
    {
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-write-link", RepoId);
        var outside = Path.Combine(Directory.GetParent(wt)!.FullName, "outside.txt");
        await File.WriteAllTextAsync(outside, "untouched\n", TestContext.Current.CancellationToken);

        // Spelled entirely inside the worktree, both of these lead out of it —
        // the file link directly, the directory link one segment at a time.
        File.CreateSymbolicLink(Path.Combine(wt, "escape.txt"), outside);
        Directory.CreateSymbolicLink(Path.Combine(wt, "out"), Directory.GetParent(wt)!.FullName);

        Assert.Equal(WorktreeFileWriteOutcome.NotFound, await OutcomeAsync(mgr, wt, "escape.txt"));
        Assert.Equal(WorktreeFileWriteOutcome.NotFound, await OutcomeAsync(mgr, wt, "out/outside.txt"));
        Assert.Equal("untouched\n", await File.ReadAllTextAsync(outside, TestContext.Current.CancellationToken));

        // The boundary is the same one the read side draws, so neither hands the
        // file back either.
        Assert.Null(await mgr.ReadWorktreeFileAsync(wt, "escape.txt"));
        Assert.Null(await mgr.ReadWorktreeFileAsync(wt, "out/outside.txt"));
    }

    [Fact]
    public async Task A_chain_of_links_too_long_to_follow_is_refused_rather_than_half_resolved()
    {
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-write-chain", RepoId);
        var outside = Path.Combine(Directory.GetParent(wt)!.FullName, "outside.txt");
        await File.WriteAllTextAsync(outside, "untouched\n", TestContext.Current.CancellationToken);

        // Every hop but the last sits inside the worktree, and only the far end
        // leads out. A guard that gives up part way through the chain stops on
        // one of the inside hops and calls it resolved — while it is still a
        // link, which the write would then follow the rest of the way out.
        File.CreateSymbolicLink(Path.Combine(wt, "hop-0.txt"), outside);
        for (var i = 1; i <= 48; i++)
            File.CreateSymbolicLink(Path.Combine(wt, $"hop-{i}.txt"), Path.Combine(wt, $"hop-{i - 1}.txt"));

        Assert.Equal(WorktreeFileWriteOutcome.NotFound, await OutcomeAsync(mgr, wt, "hop-48.txt"));
        Assert.Null(await mgr.ReadWorktreeFileAsync(wt, "hop-48.txt"));
        Assert.Equal("untouched\n", await File.ReadAllTextAsync(outside, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_link_within_the_worktree_still_writes_through_to_its_target()
    {
        var (work, mgr) = CloneWithOrigin();
        var wt = await mgr.CreateWorktreeAsync(work, "feature-write-inner-link", RepoId);
        var target = Path.Combine(wt, "inner.txt");
        await File.WriteAllTextAsync(target, "before\n", TestContext.Current.CancellationToken);
        File.CreateSymbolicLink(Path.Combine(wt, "alias.txt"), target);

        // Following links is not the same as refusing them: one that stays
        // inside the worktree lands inside it, which is all the guard asks.
        Assert.Equal(WorktreeFileWriteOutcome.Saved, await OutcomeAsync(mgr, wt, "alias.txt", "after\n"));
        Assert.Equal("after\n", await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken));

        // Short chains are followed the whole way; only exhausting the budget
        // above refuses.
        File.CreateSymbolicLink(Path.Combine(wt, "alias-to-alias.txt"), Path.Combine(wt, "alias.txt"));
        Assert.Equal(WorktreeFileWriteOutcome.Saved, await OutcomeAsync(mgr, wt, "alias-to-alias.txt", "again\n"));
        Assert.Equal("again\n", await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WriteWorktreeFile_refuses_a_worktree_that_is_missing_or_not_one()
    {
        var mgr = NewManager(Path.Combine(_tmp, "wt"));
        // A work item between runs has no worktree path at all, and a stale one
        // may name a directory git no longer knows about.
        var plainDir = Path.Combine(_tmp, "not-a-worktree-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(plainDir);
        await File.WriteAllTextAsync(Path.Combine(plainDir, "file.txt"), "before\n", TestContext.Current.CancellationToken);

        // None of these is a missing file — the worktree itself is the problem,
        // and the refusal says so rather than blaming the path.
        Assert.Equal(WorktreeFileWriteOutcome.WorktreeUnavailable, await OutcomeAsync(mgr, null!, "file.txt"));
        Assert.Equal(
            WorktreeFileWriteOutcome.WorktreeUnavailable,
            await OutcomeAsync(mgr, Path.Combine(_tmp, "gone-" + Guid.NewGuid().ToString("N")), "file.txt"));
        Assert.Equal(WorktreeFileWriteOutcome.WorktreeUnavailable, await OutcomeAsync(mgr, plainDir, "file.txt"));
        Assert.Equal("before\n", await File.ReadAllTextAsync(Path.Combine(plainDir, "file.txt"), TestContext.Current.CancellationToken));
    }

    /// <summary>A real 1x1 PNG — has the NUL bytes that make it read as binary.</summary>
    private static byte[] PngBytes() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    // Builds a repo with a real "origin" remote so origin/HEAD (the diff base)
    // resolves the way it does for a cloned-on-demand base repo in production.
    // ── Branch-sync primitives (the pull-branch path) ──────────────────────

    /// <summary>
    /// An origin plus a worktree on a run branch that has already been pushed to
    /// it — the shape <c>PullBranchAsync</c> operates on. The origin path is
    /// returned so a test can land a commit on the remote branch behind the
    /// worktree's back, which is exactly the case a pull exists to pick up.
    /// </summary>
    private async Task<(string Origin, string Worktree, RepositoryManager Mgr)> PushedRunBranchAsync(string branch)
    {
        var (work, mgr) = CloneWithOrigin();
        var origin = GitOutput(work, "remote", "get-url", "origin").Trim();
        var wt = await mgr.CreateWorktreeAsync(work, branch, RepoId);
        Git(wt, "push", "-u", "origin", branch);
        return (origin, wt, mgr);
    }

    /// <summary>Commit <paramref name="content"/> to <paramref name="branch"/> in the origin repo.</summary>
    private static void CommitOnOrigin(string origin, string branch, string file, string content)
    {
        Git(origin, "checkout", branch);
        File.WriteAllText(Path.Combine(origin, file), content);
        Git(origin, "add", "-A");
        Git(origin, "commit", "-m", $"remote edit to {file}");
    }

    [Fact]
    public async Task Fetch_then_rebase_picks_up_commits_pushed_to_the_branch_after_it_was_created()
    {
        var (origin, wt, mgr) = await PushedRunBranchAsync("ild/wi-1-run-1");
        CommitOnOrigin(origin, "ild/wi-1-run-1", "mod.txt", "pushed by a human\n");

        Assert.True(await mgr.FetchAsync(wt, TestContext.Current.CancellationToken, new GitAuthOptions(origin, null)));
        Assert.Equal(1, await mgr.GetCommitsBehindCountAsync(wt, "origin/ild/wi-1-run-1"));

        var rebase = await mgr.RebaseAsync(wt, "origin/ild/wi-1-run-1", TestContext.Current.CancellationToken);

        Assert.True(rebase.Success);
        Assert.Empty(rebase.ConflictedFiles);
        Assert.Equal("pushed by a human\n", File.ReadAllText(Path.Combine(wt, "mod.txt")));
        Assert.Equal(0, await mgr.GetCommitsBehindCountAsync(wt, "origin/ild/wi-1-run-1"));
    }

    [Fact]
    public async Task RebaseAsync_aborts_a_conflicting_rebase_and_reports_the_conflicted_files()
    {
        var (origin, wt, mgr) = await PushedRunBranchAsync("ild/wi-2-run-1");

        // The run's own commit and a remote commit touch the same line.
        File.WriteAllText(Path.Combine(wt, "mod.txt"), "written by the agent\n");
        Git(wt, "add", "-A");
        Git(wt, "commit", "-m", "agent work");
        var localHead = GitOutput(wt, "rev-parse", "HEAD").Trim();
        CommitOnOrigin(origin, "ild/wi-2-run-1", "mod.txt", "written by a human\n");
        Assert.True(await mgr.FetchAsync(wt, TestContext.Current.CancellationToken, new GitAuthOptions(origin, null)));

        var rebase = await mgr.RebaseAsync(wt, "origin/ild/wi-2-run-1", TestContext.Current.CancellationToken);

        Assert.False(rebase.Success);
        Assert.Contains("mod.txt", rebase.ConflictedFiles);

        // The abort is the point: a worktree left mid-rebase has no usable branch
        // and would break every later node in the run.
        Assert.Equal(localHead, GitOutput(wt, "rev-parse", "HEAD").Trim());
        Assert.Equal("written by the agent\n", File.ReadAllText(Path.Combine(wt, "mod.txt")));
        Assert.Empty(GitOutput(wt, "status", "--porcelain").Trim());
        var rebaseState = GitOutput(wt, "rev-parse", "--git-path", "rebase-merge").Trim();
        Assert.False(Directory.Exists(Path.Combine(wt, rebaseState)));
    }

    /// <summary>
    /// Ends the rebase the way <see cref="ProcessRunner"/> does on cancellation —
    /// it kills the process tree and throws, rather than returning a failure code —
    /// and records every call with the token it was handed.
    /// </summary>
    private sealed class CancellingRebaseRunner : IProcessRunner
    {
        public List<(IReadOnlyList<string> Args, CancellationToken Token, ProcessRunOptions? Options)> Calls { get; } = new();

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> args, string? workingDirectory = null, CancellationToken ct = default, IReadOnlyDictionary<string, string?>? environmentVariables = null, ProcessRunOptions? options = null)
        {
            Calls.Add((args, ct, options));
            if (args.Contains("rebase") && !args.Contains("--abort"))
                throw new OperationCanceledException(ct);
            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
        }
    }

    [Fact]
    public async Task RebaseAsync_unwinds_before_letting_a_cancellation_propagate()
    {
        var runner = new CancellingRebaseRunner();
        // A directory with a .git directory is a clone of ours, which is all the manager checks before it runs git.
        Directory.CreateDirectory(Path.Combine(_repo, ".git"));
        var mgr = new RepositoryManager(runner, new LocalRunHost(runner), null, Path.Combine(_tmp, "wt"), _mirrors);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => mgr.RebaseAsync(_repo, "origin/ild/wi-6-run-1", cts.Token));

        // Cancelling the run does not clean up after it: the worktree outlives the
        // run (ADR-0008), so a rebase killed mid-flight has to be unwound here or
        // it never is. The abort must carry an uncancelled token, or it would be
        // killed on arrival for the same reason the rebase was.
        var abort = runner.Calls.Single(c => c.Args.Contains("--abort"));
        Assert.False(abort.Token.IsCancellationRequested);
        Assert.True(abort.Options?.AgentScoped);
        Assert.True(runner.Calls.First(c => c.Args.Contains("rebase") && !c.Args.Contains("--abort")).Options?.AgentScoped);
    }

    [Fact]
    public async Task Pull_path_authenticates_the_fetch_and_leaks_no_credential_to_the_rebase()
    {
        var (origin, wt, mgr) = await PushedRunBranchAsync("ild/wi-3-run-1");
        CommitOnOrigin(origin, "ild/wi-3-run-1", "mod.txt", "pushed by a human\n");
        var auth = new GitAuthOptions(origin, "token-123", "Forgejo");
        var before = LastRunner.Calls.Count;

        Assert.True(await mgr.FetchAsync(wt, TestContext.Current.CancellationToken, auth));
        Assert.True((await mgr.RebaseAsync(wt, "origin/ild/wi-3-run-1", TestContext.Current.CancellationToken)).Success);

        var calls = LastRunner.Calls.Skip(before).ToList();
        // The fetch is the only half of a pull that talks to the remote.
        var authenticated = calls.Where(c => c.Environment?.ContainsKey("ILD_GIT_PASSWORD") == true).ToList();
        Assert.NotEmpty(authenticated);
        Assert.All(authenticated, c =>
        {
            Assert.True(c.Orchestrator);
            Assert.Equal("token-123", c.Environment!["ILD_GIT_PASSWORD"]);
            Assert.False(string.IsNullOrWhiteSpace(c.Environment["GIT_ASKPASS"]));
        });
        // The rebase is local-only: no token, no askpass path, nothing for an
        // agent-authored git hook to read back out of the environment (ADR-0014).
        var rebase = calls.Single(c => c.Args.Contains("rebase"));
        Assert.False(rebase.Orchestrator);
        Assert.DoesNotContain(rebase.Environment?.Keys ?? [], k => k is "GIT_ASKPASS" or "ILD_GIT_USERNAME" or "ILD_GIT_PASSWORD");
    }

    [Fact]
    public async Task GetUncommittedFilesAsync_names_tracked_changes_and_ignores_untracked_files()
    {
        var (_, wt, mgr) = await PushedRunBranchAsync("ild/wi-4-run-1");

        Assert.Empty(await mgr.GetUncommittedFilesAsync(wt));

        File.WriteAllText(Path.Combine(wt, "mod.txt"), "edited\n");
        File.Delete(Path.Combine(wt, "gone.txt"));
        // Untracked scratch must not count as dirty: a rebase leaves it alone.
        File.WriteAllText(Path.Combine(wt, "scratch.log"), "noise\n");

        var dirty = await mgr.GetUncommittedFilesAsync(wt);

        Assert.Equal(new[] { "gone.txt", "mod.txt" }, dirty.OrderBy(f => f, StringComparer.Ordinal));
    }

    [Fact]
    public async Task RemoteBranchExistsAsync_reports_whether_the_branch_was_ever_pushed()
    {
        var (_, wt, mgr) = await PushedRunBranchAsync("ild/wi-5-run-1");

        Assert.True(await mgr.RemoteBranchExistsAsync(wt, "ild/wi-5-run-1"));
        Assert.False(await mgr.RemoteBranchExistsAsync(wt, "ild/wi-5-run-2"));
    }

    [Fact]
    public async Task RemoteHasBranchAsync_asks_a_real_remote_without_a_local_clone()
    {
        // The branch-conflict check runs before any run — and therefore before
        // the base repo is necessarily cloned — so this has to answer from the
        // URL alone, with no worktree and no prior fetch.
        var (work, mgr) = CloneWithOrigin();
        Git(work, "checkout", "-b", "feature/published");
        File.WriteAllText(Path.Combine(work, "f.txt"), "x\n");
        Git(work, "add", "-A");
        Git(work, "commit", "-m", "c");
        // origin has main checked out, so pushing a different branch is fine.
        Git(work, "push", "-u", "origin", "feature/published");

        var remoteUrl = GitOut(work, "remote", "get-url", "origin");

        Assert.True(await mgr.RemoteHasBranchAsync(remoteUrl, "feature/published", TestContext.Current.CancellationToken));
        Assert.False(await mgr.RemoteHasBranchAsync(remoteUrl, "feature/never-pushed", TestContext.Current.CancellationToken));
        // A remote we cannot reach is unanswered, not "absent" — the caller must
        // be able to tell those apart.
        Assert.Null(await mgr.RemoteHasBranchAsync(Path.Combine(_tmp, "no-such-remote"), "feature/published", TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Answers every git call with success and no output — the shape that used to
    /// make <c>RemoteHasBranchAsync</c> report an existing branch as absent.
    /// </summary>
    private sealed class SilentSuccessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> args, string? workingDirectory = null, CancellationToken ct = default, IReadOnlyDictionary<string, string?>? environmentVariables = null, ProcessRunOptions? options = null)
            => Task.FromResult(new ProcessResult(0, string.Empty, string.Empty));
    }

    [Fact]
    public async Task RemoteHasBranchAsync_trusts_the_exit_code_even_when_stdout_is_empty()
    {
        // `--exit-code` puts the answer in the exit code; corroborating it against
        // stdout only adds a way to mistake an existing branch for a free one, and
        // that is the direction the conflict check must never fail in.
        var mgr = new RepositoryManager(new SilentSuccessRunner(), LocalRunHost.Shared, worktreesRoot: Path.Combine(_tmp, "wt"), mirrorsRoot: _mirrors);

        Assert.True(await mgr.RemoteHasBranchAsync("https://example.invalid/repo.git", "feature/foo", TestContext.Current.CancellationToken));
    }

    private static async Task<WorktreeFileWriteOutcome> OutcomeAsync(
        RepositoryManager mgr, string worktreePath, string relativePath, string content = "clobbered\n")
        => (await mgr.WriteWorktreeFileAsync(worktreePath, relativePath, content)).Outcome;

    private (string Work, RepositoryManager Mgr) CloneWithOrigin()
    {
        var origin = Path.Combine(_tmp, "origin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(origin);
        Git(origin, "init", "-b", "main");
        Git(origin, "config", "user.email", "t@t.io");
        Git(origin, "config", "user.name", "Tester");
        File.WriteAllText(Path.Combine(origin, "keep.txt"), "keep\n");
        File.WriteAllText(Path.Combine(origin, "mod.txt"), "original\n");
        File.WriteAllText(Path.Combine(origin, "gone.txt"), "doomed\n");
        Git(origin, "add", "-A");
        Git(origin, "commit", "-m", "seed");

        var work = Path.Combine(_tmp, "work-" + Guid.NewGuid().ToString("N"));
        Git(_tmp, "clone", origin, work);
        Git(work, "config", "user.email", "t@t.io");
        Git(work, "config", "user.name", "Tester");

        var mgr = NewManager(Path.Combine(_tmp, "wt-" + Guid.NewGuid().ToString("N")));
        Forbid(work);
        return (work, mgr);
    }

    private static string GitOutput(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        return p.StandardOutput.ReadToEnd();
    }

    private static void Git(string cwd, params string[] args) => GitOut(cwd, args);

    /// <summary>Runs git and returns its trimmed stdout, throwing on a non-zero exit.</summary>
    private static string GitOut(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)}: {p.StandardError.ReadToEnd()}");
        return stdout.Trim();
    }

    private static (RepositoryManager Mgr, FakeRunHost Host) ContainerRun(string root)
    {
        // The worktree exists only on the run's host, so nothing of it can be followed on ILD's own disk.
        var host = new FakeRunHost { Kind = RunHostKind.Container, TrustsClones = true }
            .WithDirectory(root)
            .WithFile("/etc/passwd", "root:x:0:0\n")
            .WithFile(root + "/inside/a.txt", "inside\n");
        host.Links[root + "/out"] = "/";
        host.Links[root + "/shortcut"] = root + "/inside";
        return (new RepositoryManager(new AuditingRunner(), host), host);
    }

    [Fact]
    public async Task A_link_out_of_a_container_worktree_is_not_a_way_through_either()
    {
        const string root = "/ild-run/abc/repo";
        var (mgr, host) = ContainerRun(root);

        Assert.Null(await mgr.ReadWorktreeFileAsync(root, "out/etc/passwd"));
        Assert.Null(await mgr.OpenWorktreeFileAsync(root, "out/etc/passwd"));
        Assert.Null(await mgr.ReadWorktreeFileCappedAsync(root, "out/etc/passwd", 1024));
        Assert.Equal(WorktreeFileWriteOutcome.NotFound, await OutcomeAsync(mgr, root, "out/etc/passwd"));
        Assert.Equal("root:x:0:0\n", System.Text.Encoding.UTF8.GetString(await ReadAllAsync(host, "/etc/passwd")));
    }

    [Fact]
    public async Task A_worktree_file_operation_asks_the_host_to_resolve_links_once()
    {
        const string root = "/ild-run/abc/repo";
        var (mgr, host) = ContainerRun(root);

        await mgr.ReadWorktreeFileCappedAsync(root, "shortcut/a.txt", 1024);
        Assert.Equal(1, host.ResolveLinksCalls);

        await mgr.OpenWorktreeFileAsync(root, "inside/a.txt");
        Assert.Equal(2, host.ResolveLinksCalls);
    }

    [Fact]
    public async Task A_link_that_stays_inside_a_container_worktree_is_followed()
    {
        const string root = "/ild-run/abc/repo";
        var (mgr, _) = ContainerRun(root);

        var read = await mgr.ReadWorktreeFileCappedAsync(root, "shortcut/a.txt", 1024);

        Assert.Equal("inside\n", read?.Text);
    }

    private static async Task<byte[]> ReadAllAsync(FakeRunHost host, string path)
    {
        await using var stream = (await host.OpenFileForReadAsync(path))!;
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        return bytes.ToArray();
    }
}
