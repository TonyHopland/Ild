using System.Collections.Concurrent;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ILD.Tests.Integration;

/// <summary>
/// The real finished-run cleaner, reporting when its first call for a run has finished. The engine drops its handles on a run
/// before it calls the cleaner, so a run can look idle (<c>LoopEngineHarness.WaitUntilIdleAsync</c>) while the cleaner is still
/// reading the database on the one shared test connection; a test that resumes a run waits for the cleanup the drive ends with
/// before it uses the connection again.
/// </summary>
internal sealed class SettlingFinishedRunCleaner(IFinishedRunCleaner inner) : IFinishedRunCleaner
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _cleaned = new();

    public async Task<bool> RemoveLocalStateAsync(Guid runId, bool allowFailed = false)
    {
        try { return await inner.RemoveLocalStateAsync(runId, allowFailed); }
        finally { Cleaned(runId).TrySetResult(); }
    }

    private TaskCompletionSource Cleaned(Guid runId)
        => _cleaned.GetOrAdd(runId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    /// <summary>Wrap the cleaner a host registers; call from the factory's service configuration.</summary>
    public static void Register(IServiceCollection services)
        => services.Replace(ServiceDescriptor.Singleton<IFinishedRunCleaner>(
            sp => new SettlingFinishedRunCleaner(ActivatorUtilities.CreateInstance<FinishedRunCleaner>(sp))));

    /// <summary>
    /// Completes once the cleaner's first call for <paramref name="runId"/> has finished: for a run no drive had touched before
    /// it was resumed, the end of the drive the resume launched, and then every change the drive queued has been handed to the
    /// change feed, which reads the database on the same connection after the drive. Throws when that does not happen in time.
    /// </summary>
    public static async Task WaitUntilSettledAsync(IServiceProvider services, Guid runId)
    {
        await ((SettlingFinishedRunCleaner)services.GetRequiredService<IFinishedRunCleaner>()).Cleaned(runId).Task.WaitAsync(TimeSpan.FromSeconds(10));
        await ((LoopEngine)services.GetRequiredService<ILoopEngine>()).FlushPublishedChangesAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }
}
