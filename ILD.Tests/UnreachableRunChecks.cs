using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.RunHosts;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>The real check service over a run whose files its run host cannot reach: every read of them fails as the host reports it.</summary>
internal static class UnreachableRunChecks
{
    /// <summary>The ways a run host says a run's files cannot be reached, by name for a theory.</summary>
    public static TheoryData<string> Failures => new() { "unreachable", "pod lost", "predates containers" };

    public static Exception Failure(string name) => name switch
    {
        "unreachable" => new RunUnreachableException("could not run a command in the container of run 0b5e: connection refused"),
        "pod lost" => new RunPodLostException(Guid.Empty, "The run's pod is gone."),
        "predates containers" => new PredatesContainersException(),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    public static RunChecks Create(Exception failure, params CheckExecution[] executions)
    {
        var runs = new Mock<ILoopRunStore>();
        runs.Setup(r => r.GetByIdAsync(It.IsAny<Guid>())).ReturnsAsync((Guid id) => new LoopRun { Id = id, WorktreePath = "/runs/unreachable/worktree" });
        var store = new Mock<ICheckExecutionStore>();
        store.Setup(s => s.ListAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string? check, CancellationToken _) => (IReadOnlyList<CheckExecution>)executions.Where(e => check is null || e.Check == check).ToList());
        store.Setup(s => s.ListSummarizedAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<CheckExecution>)[]);
        var files = new Mock<IRunFiles>();
        files.Setup(f => f.OpenFileForReadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        var services = new ServiceCollection();
        services.AddSingleton(runs.Object);
        services.AddSingleton(store.Object);
        services.AddSingleton(files.Object);
        return new RunChecks(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<RunChecks>.Instance);
    }
}
