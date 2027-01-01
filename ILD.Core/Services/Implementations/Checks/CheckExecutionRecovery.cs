using ILD.Core.Services.Interfaces;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;
using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations.Checks;

/// <summary>
/// At startup, the checks a previous process left Queued or Running are marked Cancelled: nothing runs them any more,
/// and a row that stayed Running would be waited on for ever.
/// </summary>
public sealed class CheckExecutionRecovery(IServiceScopeFactory scopes, ILogger<CheckExecutionRecovery> log) : IHostedService
{
    private static readonly TimeSpan CopyLimit = TimeSpan.FromMinutes(1);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>();
            await EndPreviewCopiesAsync(scope.ServiceProvider, await store.ListUnfinishedAsync(cancellationToken), cancellationToken);
            var cancelled = await store.CancelUnfinishedAsync(ct: cancellationToken);
            if (cancelled > 0)
                log.LogInformation("Marked {Count} check execution(s) cancelled that an earlier process left unfinished", cancelled);
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            log.LogWarning(ex, "Could not cancel the check executions an earlier process left unfinished");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // An unfinished check may have left the copy of a preview it was given. Only what that copy started is ended: the run
    // may be resumed already, and have an agent and checks of its own.
    private async Task EndPreviewCopiesAsync(IServiceProvider services, IReadOnlyList<(Guid RunId, Guid ExecutionId)> unfinished, CancellationToken cancellationToken)
    {
        foreach (var (runId, executionId) in unfinished)
        {
            // A run host that does not answer must not keep ILD from starting.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CopyLimit);
            try
            {
                if (await services.GetRequiredService<ILoopRunStore>().GetByIdAsync(runId) is { WorktreePath: { Length: > 0 } worktree })
                    await services.GetRequiredService<IWorktreePreviewService>().EndCopyLeftBehindAsync(runId, executionId, worktree, limit.Token);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Could not end what check execution {ExecutionId} of run {RunId} left running", executionId, runId);
            }
        }
    }
}
