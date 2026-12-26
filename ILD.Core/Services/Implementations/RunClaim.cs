using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Core.Services.Implementations;

/// <summary>The run lost its work item and has been ended: what drives it stops, without a failure and without a retry.</summary>
public sealed class RunLostItemException(string reason) : OperationCanceledException(reason);

/// <summary>
/// Whether a run still has its work item, asked directly before each thing it does outside: an answer from before a long
/// test run says nothing about now.
/// </summary>
internal sealed class RunClaim(IServiceProvider sp, LoopRun run, CancellationToken ct)
{
    public static readonly TimeSpan AskAgainAfter = TimeSpan.FromSeconds(15);

    private readonly IWorkItemClaims? _claims = sp.GetService<IWorkItemClaims>();

    /// <summary>Waits for as long as the WorkItem server does not answer. Throws <see cref="RunLostItemException"/> when the item is lost.</summary>
    public async Task WaitUntilHeldAsync()
    {
        while (!await IsHeldAsync())
            await WaitAsync();
    }

    /// <summary>False when the WorkItem server did not answer. Throws <see cref="RunLostItemException"/> when the item is lost.</summary>
    public async Task<bool> IsHeldAsync()
    {
        if (_claims is null) return true;
        var check = await _claims.ConfirmAsync(run.WorkItemId, run.Id, ct);
        if (check is ClaimCheck.Refused refused) throw new RunLostItemException(refused.Reason);
        // The item of a run that was cancelled meanwhile is nobody's, which is not refused.
        ct.ThrowIfCancellationRequested();
        await SayWhatItWaitsForAsync(check is ClaimCheck.NoAnswer noAnswer
            ? noAnswer.Problem ?? "The WorkItem Server does not answer."
            : null);
        return check is ClaimCheck.Held;
    }

    private async Task SayWhatItWaitsForAsync(string? waitsFor)
    {
        if (waitsFor == run.ServerWait) return;
        await sp.GetRequiredService<ILoopRunStore>().SetServerWaitAsync(run.Id, waitsFor);
        run.ServerWait = waitsFor;
        if (sp.GetService<IRunNotifier>() is { } notifier)
            await notifier.RunStateChangedAsync(run.Id, run.Status, run.Status);
    }

    public Task WaitAsync()
        => sp.GetService<IRemoteRetryDelay>() is { } delay ? delay.DelayAsync(AskAgainAfter, ct) : Task.Delay(AskAgainAfter, ct);
}
