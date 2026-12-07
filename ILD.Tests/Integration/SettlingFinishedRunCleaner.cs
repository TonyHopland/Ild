using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ILD.Tests.Integration;

/// <summary>
/// The real finished-run cleaner, with a count of the calls still in flight. The engine drops its handles on a run before it
/// calls the cleaner, so a run can look idle (<c>LoopEngineHarness.WaitUntilIdleAsync</c>) while the cleaner is still reading
/// the database on the one shared test connection; a test that resumes a run waits on both before it uses the connection again.
/// </summary>
internal sealed class SettlingFinishedRunCleaner(IFinishedRunCleaner inner) : IFinishedRunCleaner
{
    private int _inFlight;

    public async Task<bool> RemoveLocalStateAsync(Guid runId, bool allowFailed = false)
    {
        Interlocked.Increment(ref _inFlight);
        try { return await inner.RemoveLocalStateAsync(runId, allowFailed); }
        finally { Interlocked.Decrement(ref _inFlight); }
    }

    /// <summary>Wrap the cleaner a host registers; call from the factory's service configuration.</summary>
    public static void Register(IServiceCollection services)
        => services.Replace(ServiceDescriptor.Singleton<IFinishedRunCleaner>(
            sp => new SettlingFinishedRunCleaner(ActivatorUtilities.CreateInstance<FinishedRunCleaner>(sp))));

    /// <summary>Let the run's drive and then the cleaner it ends with finish, so the shared connection is free.</summary>
    public static async Task WaitUntilSettledAsync(IServiceProvider services, Guid runId)
    {
        await LoopEngineHarness.WaitUntilIdleAsync((LoopEngine)services.GetRequiredService<ILoopEngine>(), runId);
        var cleaner = (SettlingFinishedRunCleaner)services.GetRequiredService<IFinishedRunCleaner>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref cleaner._inFlight) > 0 && sw.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(2);
    }
}
