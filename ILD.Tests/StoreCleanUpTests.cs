using System.Diagnostics;
using ILD.Core.Services.RunHosts;
using ILD.Tests.Fakes;
using Moq;

namespace ILD.Tests;

public sealed class StoreCleanUpTests
{
    private readonly Mock<IRunSweep> _sweep = new();

    private StoreCleanUp New()
        => new(_sweep.Object, _ => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>()), new ManualTimeProvider(), CancellationToken.None);

    private static async Task<StoreCleanUpState> EndedAsync(StoreCleanUp cleanUp)
    {
        var waited = Stopwatch.StartNew();
        while (cleanUp.Last is not { Running: false } && waited.Elapsed < TestLimits.Wait) await Task.Delay(5, TestContext.Current.CancellationToken);
        return cleanUp.Last!;
    }

    private void Answer(Task<StoreCleanUpOutcome> outcome)
        => _sweep.Setup(s => s.CleanUpToolStoreAsync(It.IsAny<IReadOnlySet<Guid>>(), TimeSpan.FromDays(2), It.IsAny<CancellationToken>())).Returns(outcome);

    [Fact]
    public async Task Asked_twice_it_runs_once_and_then_says_what_it_freed()
    {
        var release = new TaskCompletionSource<StoreCleanUpOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        Answer(release.Task);
        var cleanUp = New();

        cleanUp.Start();
        cleanUp.Start();
        Assert.True(cleanUp.Last!.Running);
        release.SetResult(new StoreCleanUpOutcome(2, 2048, []));
        var last = await EndedAsync(cleanUp);

        Assert.Equal((2, 2048L, (string?)null), (last.Removed, last.FreedBytes, last.Error));
        Assert.Single(_sweep.Invocations);
    }

    [Fact]
    public async Task A_clean_up_that_fails_says_why()
    {
        Answer(Task.FromException<StoreCleanUpOutcome>(new InvalidOperationException("the engine is gone")));
        var cleanUp = New();

        cleanUp.Start();

        Assert.Equal("the engine is gone", (await EndedAsync(cleanUp)).Error);
    }
}
