using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Local;
using ILD.Tests.Fakes;
using Moq;

namespace ILD.Tests;

/// <summary>That callers get the role they use of the one run host, and that a backend without a role has none rather than a refusal.</summary>
public class RunHostRolesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void The_local_backend_has_no_sweep_and_no_sign_in_container_and_routes_its_own_terminal_command()
    {
        var local = new LocalRunHost();

        var selection = RunHostSelection.For(local);

        Assert.Same(local, selection.Host);
        Assert.Same(local, selection.Operator);
        Assert.Null(selection.Sweep);
        Assert.Null(selection.SignIn);
        Assert.Same(local, selection.LocalTerminalCommands);
    }

    [Fact]
    public async Task The_local_operator_view_says_nothing_of_containers()
    {
        IRunHostOperator op = new LocalRunHost();

        Assert.Equal(RunHostKind.Local, op.Kind);
        Assert.Null(await op.WarningAsync(Ct));
        Assert.Empty(await op.DirectRoutesAsync(Ct));
        Assert.Empty(await op.IsolatedRangesAsync(Ct));
        Assert.Null(op.AttachTargetFor("/anywhere"));
        await op.ShutdownAsync(Ct);
    }

    [Fact]
    public async Task The_sweeper_needs_only_the_sweep_role()
    {
        var sweep = new Mock<IRunSweep>();
        sweep.SetupGet(s => s.SweepInterval).Returns(TimeSpan.FromMinutes(10));
        var warmed = new TaskCompletionSource();
        sweep.Setup(s => s.WarmAgentToolsAsync(It.IsAny<CancellationToken>())).Callback(() => warmed.TrySetResult()).Returns(Task.CompletedTask);
        // Also where nothing is pruned: replaced tool versions go all the same.
        var retired = new TaskCompletionSource();
        sweep.Setup(s => s.RemoveRetiredToolsAsync(It.IsAny<CancellationToken>())).Callback(() => retired.TrySetResult()).Returns(Task.CompletedTask);
        var sweeper = new RunHostSweeper(sweep.Object, _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()));

        await sweeper.StartAsync(Ct);
        await warmed.Task.WaitAsync(TestLimits.Wait, Ct);
        await retired.Task.WaitAsync(TestLimits.Wait, Ct);
        await sweeper.StopAsync(Ct);

        sweep.Verify(s => s.CheckAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task The_sweeper_prunes_the_toolchain_store_on_its_schedule_with_the_repositories_ILD_has()
    {
        var repository = Guid.NewGuid();
        var pruned = new List<IReadOnlySet<Guid>>();
        var twice = new TaskCompletionSource();
        var sweep = SweepWithStore(prunes: true);
        sweep.Setup(s => s.PruneToolStoreAsync(It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlySet<Guid> repositories, CancellationToken _) => { lock (pruned) { pruned.Add(repositories); if (pruned.Count == 2) twice.TrySetResult(); } })
            .Returns(Task.CompletedTask);
        var sweeper = new RunHostSweeper(sweep.Object, _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()), null, _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid> { repository }))
        {
            PruneStart = TimeSpan.FromMilliseconds(10),
            PruneInterval = TimeSpan.FromMilliseconds(50),
        };

        await sweeper.StartAsync(Ct);
        await twice.Task.WaitAsync(TestLimits.Wait, Ct);
        await sweeper.StopAsync(Ct);

        Assert.All(pruned, p => Assert.Equal([repository], p));
    }

    [Fact]
    public async Task The_sweeper_does_not_prune_a_store_that_is_not_pruned_or_without_the_repositories_to_compare_against()
    {
        var off = SweepWithStore(prunes: false);
        var offSweeper = new RunHostSweeper(off.Object, _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()), null, _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()))
        {
            PruneStart = TimeSpan.FromMilliseconds(10),
            PruneInterval = TimeSpan.FromMilliseconds(20),
        };
        await offSweeper.StartAsync(Ct);
        await Task.Delay(300, Ct);
        await offSweeper.StopAsync(Ct);
        off.Verify(s => s.PruneToolStoreAsync(It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<CancellationToken>()), Times.Never);

        var unknown = SweepWithStore(prunes: true);
        var unknownSweeper = new RunHostSweeper(unknown.Object, _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()))
        {
            PruneStart = TimeSpan.FromMilliseconds(10),
            PruneInterval = TimeSpan.FromMilliseconds(20),
        };
        await unknownSweeper.StartAsync(Ct);
        await Task.Delay(300, Ct);
        await unknownSweeper.StopAsync(Ct);
        unknown.Verify(s => s.PruneToolStoreAsync(It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_prune_that_throws_is_logged_and_the_next_pass_still_runs()
    {
        var log = new RecordingLogger<RunHostSweeper>();
        var twice = new TaskCompletionSource();
        var calls = 0;
        var sweep = SweepWithStore(prunes: true);
        sweep.Setup(s => s.PruneToolStoreAsync(It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<CancellationToken>()))
            .Callback(() => { if (Interlocked.Increment(ref calls) == 2) twice.TrySetResult(); })
            .ThrowsAsync(new InvalidOperationException("boom"));
        var sweeper = new RunHostSweeper(sweep.Object, _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()), log, _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()))
        {
            PruneStart = TimeSpan.FromMilliseconds(10),
            PruneInterval = TimeSpan.FromMilliseconds(50),
        };

        await sweeper.StartAsync(Ct);
        await twice.Task.WaitAsync(TestLimits.Wait, Ct);
        await sweeper.StopAsync(Ct);

        Assert.Contains(log.Warnings, w => w.Contains("Pruning the toolchain store failed", StringComparison.Ordinal));
    }

    private static Mock<IRunSweep> SweepWithStore(bool prunes)
    {
        var sweep = new Mock<IRunSweep>();
        sweep.SetupGet(s => s.SweepInterval).Returns(TimeSpan.FromMinutes(10));
        sweep.SetupGet(s => s.PrunesToolStore).Returns(prunes);
        return sweep;
    }

    [Fact]
    public async Task The_sweeper_of_a_backend_without_a_sweep_does_nothing()
    {
        var sweeper = new RunHostSweeper(null, _ => throw new InvalidOperationException("nothing to sweep"));

        await sweeper.StartAsync(Ct);
        await sweeper.StopAsync(Ct);
    }

    [Fact]
    public async Task A_file_open_for_read_answers_null_for_a_directory_and_for_nothing()
    {
        IRunFiles files = new LocalRunHost();
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "ild.config.json");
            await File.WriteAllTextAsync(file, "{}", Ct);

            await using (var read = await files.OpenFileForReadAsync(file, Ct))
                Assert.Equal("{}", await new StreamReader(read!).ReadToEndAsync(Ct));
            Assert.Null(await files.OpenFileForReadAsync(dir.FullName, Ct));
            Assert.Null(await files.OpenFileForReadAsync(Path.Combine(dir.FullName, "none"), Ct));
        }
        finally { dir.Delete(true); }
    }
}
