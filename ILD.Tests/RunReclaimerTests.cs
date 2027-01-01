using ILD.Core.Services.Implementations.Files;
using ILD.Core.Services.RunHosts.Local;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.DTOs;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ILD.Tests.Fakes;
using Moq;

namespace ILD.Tests;

public class RunReclaimerTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    [Fact]
    public async Task Reclaim_destroys_worktree_then_deletes_branch_via_base_repo()
    {
        var worktree = NewTempDir();
        var repo = new Mock<IRepositoryManager>();
        repo.Setup(r => r.ResolveBaseRepoPathAsync(worktree)).ReturnsAsync("/repos/x");
        repo.Setup(r => r.DestroyWorktreeAsync(worktree))
            .Callback(() => Directory.Delete(worktree, recursive: true))
            .Returns(Task.CompletedTask);
        repo.Setup(r => r.LocalBranchExistsAsync("/repos/x", "ild/wi-a-run-1")).ReturnsAsync(true);
        repo.Setup(r => r.DeleteLocalBranchAsync("/repos/x", "ild/wi-a-run-1")).ReturnsAsync(true);

        var ok = await Build(repo).ReclaimLocalStateAsync(Run(worktree, "ild/wi-a-run-1"));

        Assert.True(ok);
        repo.Verify(r => r.DestroyWorktreeAsync(worktree), Times.Once);
        repo.Verify(r => r.PruneWorktreesAsync("/repos/x"), Times.Once);
        repo.Verify(r => r.DeleteLocalBranchAsync("/repos/x", "ild/wi-a-run-1"), Times.Once);
    }

    [Fact]
    public async Task Reclaim_reports_failure_when_worktree_survives_destroy()
    {
        var worktree = NewTempDir();
        var repo = new Mock<IRepositoryManager>(); // DestroyWorktreeAsync is a no-op

        var ok = await Build(repo).ReclaimLocalStateAsync(Run(worktree, "ild/wi-a-run-1"));

        Assert.False(ok);
        // Branch deletion must not run while the worktree still holds the branch.
        repo.Verify(r => r.DeleteLocalBranchAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Reclaim_reports_failure_when_something_other_than_a_directory_is_left()
    {
        // A file where the worktree was: a Directory.Exists check walked straight
        // past it, so the run row went while the file stayed, belonging to nobody.
        var file = Path.Combine(NewTempDir(), "worktree");
        File.WriteAllText(file, "left behind");
        var repo = new Mock<IRepositoryManager>(); // DestroyWorktreeAsync is a no-op

        var ok = await Build(repo).ReclaimLocalStateAsync(Run(file, "ild/wi-a-run-1"));

        Assert.False(ok);
        repo.Verify(r => r.DestroyWorktreeAsync(file), Times.Once);
        repo.Verify(r => r.DeleteLocalBranchAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Reclaim_falls_back_to_repository_path_when_worktree_already_gone()
    {
        // Simulates CleanupToDone (worktree destroyed, branch left) or a manually
        // deleted worktree: the branch must still be found through the run's
        // Repository instead of leaking forever.
        var dataPath = NewTempDir();
        var repositoryId = Guid.NewGuid();
        var baseRepo = BaseClones.Create(dataPath, repositoryId);

        var providers = new Mock<IProviderStore>();
        providers.Setup(p => p.GetRepositoryByIdAsync(repositoryId))
            .ReturnsAsync(new Repository { Id = repositoryId, Name = "r", CloneUrl = "https://x/r.git" });

        var repo = new Mock<IRepositoryManager>();
        repo.Setup(r => r.LocalBranchExistsAsync(baseRepo, "ild/wi-a-run-1")).ReturnsAsync(true);
        repo.Setup(r => r.DeleteLocalBranchAsync(baseRepo, "ild/wi-a-run-1")).ReturnsAsync(true);

        var run = Run(worktree: "/nonexistent/worktree", branch: "ild/wi-a-run-1");
        run.RepositoryId = repositoryId;

        var ok = await new RunReclaimer(repo.Object, providers.Object, new LocalRunHost(repositories: repo.Object), new AgentTerminalHolds(), config: BaseClones.Config(dataPath)).ReclaimLocalStateAsync(run);

        Assert.True(ok);
        repo.Verify(r => r.PruneWorktreesAsync(baseRepo), Times.Once);
        repo.Verify(r => r.DeleteLocalBranchAsync(baseRepo, "ild/wi-a-run-1"), Times.Once);
    }

    [Fact]
    public async Task Reclaim_succeeds_when_branch_is_unreachable()
    {
        // No worktree, no repository row: the branch cannot be located, but the
        // run row must not be held hostage forever.
        var repo = new Mock<IRepositoryManager>();
        var run = Run(worktree: null, branch: "ild/wi-a-run-1");
        run.RepositoryId = null;

        Assert.True(await Build(repo).ReclaimLocalStateAsync(run));
    }

    [Fact]
    public async Task Reclaim_reports_failure_when_branch_delete_fails()
    {
        var worktree = NewTempDir();
        var repo = new Mock<IRepositoryManager>();
        repo.Setup(r => r.ResolveBaseRepoPathAsync(worktree)).ReturnsAsync("/repos/x");
        repo.Setup(r => r.DestroyWorktreeAsync(worktree))
            .Callback(() => Directory.Delete(worktree, recursive: true))
            .Returns(Task.CompletedTask);
        repo.Setup(r => r.LocalBranchExistsAsync("/repos/x", "ild/wi-a-run-1")).ReturnsAsync(true);
        repo.Setup(r => r.DeleteLocalBranchAsync("/repos/x", "ild/wi-a-run-1")).ReturnsAsync(false);

        Assert.False(await Build(repo).ReclaimLocalStateAsync(Run(worktree, "ild/wi-a-run-1")));
    }

    [Fact]
    public async Task Reclaim_skips_branch_step_when_branch_already_absent()
    {
        var worktree = NewTempDir();
        var repo = new Mock<IRepositoryManager>();
        repo.Setup(r => r.ResolveBaseRepoPathAsync(worktree)).ReturnsAsync("/repos/x");
        repo.Setup(r => r.DestroyWorktreeAsync(worktree))
            .Callback(() => Directory.Delete(worktree, recursive: true))
            .Returns(Task.CompletedTask);
        repo.Setup(r => r.LocalBranchExistsAsync("/repos/x", "ild/wi-a-run-1")).ReturnsAsync(false);

        Assert.True(await Build(repo).ReclaimLocalStateAsync(Run(worktree, "ild/wi-a-run-1")));
        repo.Verify(r => r.DeleteLocalBranchAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Reclaim_stops_a_preview_on_the_worktree_before_destroying_it()
    {
        var worktree = NewTempDir();
        var repo = new Mock<IRepositoryManager>();
        var order = new List<string>();
        repo.Setup(r => r.ResolveBaseRepoPathAsync(worktree)).ReturnsAsync("/repos/x");
        repo.Setup(r => r.DestroyWorktreeAsync(worktree))
            .Callback(() => { order.Add("destroy"); Directory.Delete(worktree, recursive: true); })
            .Returns(Task.CompletedTask);
        repo.Setup(r => r.LocalBranchExistsAsync("/repos/x", "ild/wi-a-run-1")).ReturnsAsync(false);

        var preview = new Mock<IWorktreePreviewService>();
        preview.Setup(p => p.IsPreviewRunning(worktree)).Returns(true);
        preview.Setup(p => p.StopAsync(worktree, default))
            .Callback(() => order.Add("stop"))
            .ReturnsAsync(new WorktreePreviewResponse());
        var notifier = new Mock<IWorkItemNotifier>();

        var ok = await Build(repo, preview, notifier).ReclaimLocalStateAsync(Run(worktree, "ild/wi-a-run-1"));

        Assert.True(ok);
        // Destroying first would leave the preview holding its ports with no
        // worktree path left to address its stop control by.
        Assert.Equal(["stop", "destroy"], order);
        notifier.Verify(n => n.PreviewStateChangedAsync("wi-a"), Times.Once);
    }

    [Fact]
    public async Task Reclaim_proceeds_when_the_preview_refuses_to_stop()
    {
        var worktree = NewTempDir();
        var repo = new Mock<IRepositoryManager>();
        repo.Setup(r => r.ResolveBaseRepoPathAsync(worktree)).ReturnsAsync("/repos/x");
        repo.Setup(r => r.DestroyWorktreeAsync(worktree))
            .Callback(() => Directory.Delete(worktree, recursive: true))
            .Returns(Task.CompletedTask);
        repo.Setup(r => r.LocalBranchExistsAsync("/repos/x", "ild/wi-a-run-1")).ReturnsAsync(false);

        var preview = new Mock<IWorktreePreviewService>();
        preview.Setup(p => p.IsPreviewRunning(worktree)).Returns(true);
        preview.Setup(p => p.StopAsync(worktree, default)).ThrowsAsync(new InvalidOperationException("boom"));

        // A preview that will not stop must not strand the worktree and branch
        // it is sitting on — the retention sweeper would retry forever.
        Assert.True(await Build(repo, preview).ReclaimLocalStateAsync(Run(worktree, "ild/wi-a-run-1")));
        repo.Verify(r => r.DestroyWorktreeAsync(worktree), Times.Once);
    }

    [Fact]
    public async Task Reclaim_does_not_touch_the_preview_service_when_none_is_running()
    {
        var worktree = NewTempDir();
        var repo = new Mock<IRepositoryManager>();
        repo.Setup(r => r.ResolveBaseRepoPathAsync(worktree)).ReturnsAsync("/repos/x");
        repo.Setup(r => r.DestroyWorktreeAsync(worktree))
            .Callback(() => Directory.Delete(worktree, recursive: true))
            .Returns(Task.CompletedTask);
        repo.Setup(r => r.LocalBranchExistsAsync("/repos/x", "ild/wi-a-run-1")).ReturnsAsync(false);

        var preview = new Mock<IWorktreePreviewService>(MockBehavior.Strict);
        preview.Setup(p => p.IsPreviewRunning(worktree)).Returns(false);

        Assert.True(await Build(repo, preview).ReclaimLocalStateAsync(Run(worktree, "ild/wi-a-run-1")));
    }

    [Fact]
    public async Task Reclaim_removes_the_pi_extension_and_directories_of_the_run()
    {
        var run = Run(worktree: null, branch: null);
        var id = run.Id.ToString("N");
        var extension = AgentIsolation.CreateAgentReadDirectory("ild-pi-ext", id);
        File.WriteAllText(Path.Combine(extension, "ild.ts"), "const CONFIG = { env: { ILD_API_TOKEN: \"t\" } };");
        var agentDir = Directory.CreateDirectory(Path.Combine(AgentIsolation.ScratchRoot, "ild-pi-agent", id)).FullName;
        var sessionDir = Directory.CreateDirectory(Path.Combine(AgentIsolation.ScratchRoot, "ild-pi-sessions", id)).FullName;
        _tempDirs.AddRange([extension, agentDir, sessionDir]);

        Assert.True(await Build(new Mock<IRepositoryManager>()).ReclaimLocalStateAsync(run));

        Assert.False(Directory.Exists(extension), "the run's ild.ts, which holds the API token, was left behind");
        Assert.False(Directory.Exists(agentDir));
        Assert.False(Directory.Exists(sessionDir));
    }

    [Fact]
    public async Task Reclaim_keeps_the_run_when_its_pi_extension_cannot_be_removed()
    {
        // root can delete a read-only tree, so the failure cannot be staged there.
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root") return;

        var worktree = NewTempDir();
        var run = Run(worktree, "ild/wi-a-run-1");
        var extension = AgentIsolation.CreateAgentReadDirectory("ild-pi-ext", run.Id.ToString("N"));
        var locked = Path.Combine(extension, "locked");
        Directory.CreateDirectory(locked);
        File.WriteAllText(Path.Combine(locked, "ild.ts"), "token");
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var repo = new Mock<IRepositoryManager>();
        try
        {
            Assert.False(await Build(repo).ReclaimLocalStateAsync(run));

            repo.Verify(r => r.DestroyWorktreeAsync(It.IsAny<string>()), Times.Never);
            Assert.True(File.Exists(Path.Combine(locked, "ild.ts")));
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(extension, recursive: true);
        }
    }

    [Fact]
    public async Task A_read_only_folder_the_agent_planted_in_its_pi_directories_never_holds_the_reclaim_up()
    {
        var run = Run(worktree: null, branch: null);
        var agentDir = Path.Combine(AgentIsolation.ScratchRoot, "ild-pi-agent", run.Id.ToString("N"));
        // Not under extensions/ild.ts: every API host's startup sweep deletes that
        // path in shared scratch, which would remove the folder before the reclaim.
        var locked = Directory.CreateDirectory(Path.Combine(agentDir, "planted", "locked")).FullName;
        File.WriteAllText(Path.Combine(locked, "file"), "x");
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        _tempDirs.Add(agentDir);

        Assert.True(await Build(new Mock<IRepositoryManager>()).ReclaimLocalStateAsync(run));

        Assert.False(Directory.Exists(agentDir));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Reclaim_deletes_the_state_directory_and_the_runs_copy_of_the_preview_data_and_stores_that_copy_when_the_repository_keeps_it(
        bool keepPreviewData, bool storedPathNotNormalized)
    {
        var worktreesRoot = NewTempDir();
        var worktree = Directory.CreateDirectory(Path.Combine(worktreesRoot, "wt")).FullName;
        var stored = storedPathNotNormalized ? worktree + Path.DirectorySeparatorChar + "." : worktree;
        File.WriteAllText(Path.Combine(worktree, "ild.config.json"), """
            {
              "preview": {
                "profiles": {
                  "app": {
                    "volumes": ["data"],
                    "install": [
                      { "command": "printf '%s' \"${STATE_DIR}\" > \"${WORKTREE}/../state.path\" && printf '%s' \"${VOLUME:data}\" > \"${WORKTREE}/../volume.path\" && printf x > \"${VOLUME:data}/kept\" && printf x > \"${STATE_DIR}/scratch\"" }
                    ],
                    "services": []
                  }
                }
              }
            }
            """);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["App:WorktreesPath"] = worktreesRoot })
            .Build();
        var repo = new Mock<IRepositoryManager>();
        repo.Setup(r => r.CreateWorktreeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>())).ReturnsAsync(stored);
        repo.Setup(r => r.DestroyWorktreeAsync(stored))
            .Callback(() => Directory.Delete(worktree, recursive: true))
            .Returns(Task.CompletedTask);
        var host = new LocalRunHost(repositories: repo.Object, configuration: configuration);
        var repositoryId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        await host.CreateAsync(new RunEnvironmentRequest(runId, stored, "ild/wi-a", repositoryId, KeepPreviewData: keepPreviewData),
            TestContext.Current.CancellationToken);
        _tempDirs.Add(LocalRunHost.PreviewDataCopyOf(runId, stored));
        using var preview = new WorktreePreviewService(new Mock<IHttpClientFactory>().Object, configuration,
            PreviewProxyBase.Disabled, NullLogger<WorktreePreviewService>.Instance, host,
            environment: new TestProcessEnvironment { { "HOME", Path.Combine(worktreesRoot, "home") } }.WithRealPath());
        await preview.InstallAsync(stored, volumes: new PreviewVolumeScope(repositoryId, keepPreviewData, "wi-a", "Title"),
            cancellationToken: TestContext.Current.CancellationToken);
        var stateDirectory = File.ReadAllText(Path.Combine(worktreesRoot, "state.path"));
        var volume = File.ReadAllText(Path.Combine(worktreesRoot, "volume.path"));
        _tempDirs.Add(stateDirectory);
        Assert.True(File.Exists(Path.Combine(stateDirectory, "scratch")));

        var run = Run(stored, branch: null);
        run.Id = runId;
        run.RepositoryId = repositoryId;

        Assert.True(await new RunReclaimer(repo.Object, new Mock<IProviderStore>().Object, host, new AgentTerminalHolds()).ReclaimLocalStateAsync(run));

        Assert.False(AgentWritableFiles.EntryExists(stateDirectory), "the run's ${STATE_DIR} was left behind");
        Assert.False(AgentWritableFiles.EntryExists(volume), "the run's volume was left behind");
        var kept = Path.Combine(new ILD.Core.Services.RunHosts.PreviewDataStore(PreviewVolumes.Root(configuration)).FolderOf(repositoryId), "data", "kept");
        Assert.Equal(keepPreviewData, File.Exists(kept));
    }

    private static RunReclaimer Build(
        Mock<IRepositoryManager> repo,
        Mock<IWorktreePreviewService>? preview = null,
        Mock<IWorkItemNotifier>? notifier = null)
        => new(repo.Object, new Mock<IProviderStore>().Object, new LocalRunHost(repositories: repo.Object), new AgentTerminalHolds(), preview?.Object, notifier?.Object);

    private static LoopRun Run(string? worktree, string? branch) => new()
    {
        Id = Guid.NewGuid(),
        WorkItemId = "wi-a",
        WorktreePath = worktree,
        BranchName = branch,
    };

    private string NewTempDir()
    {
        var dir = Directory.CreateTempSubdirectory("ild-reclaim-test-").FullName;
        _tempDirs.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
