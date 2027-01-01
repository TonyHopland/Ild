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
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>();
            await EndPreviewCopiesAsync(scope.ServiceProvider, await store.ListUnfinishedRunIdsAsync(cancellationToken), cancellationToken);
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

    // A run with an unfinished check may still run that check, and the copy of a preview started for it.
    private async Task EndPreviewCopiesAsync(IServiceProvider services, IReadOnlyList<Guid> runIds, CancellationToken cancellationToken)
    {
        foreach (var runId in runIds)
        {
            try
            {
                if (await services.GetRequiredService<ILoopRunStore>().GetByIdAsync(runId) is { WorktreePath: { Length: > 0 } worktree })
                    await services.GetRequiredService<IWorktreePreviewService>().EndCopiesLeftBehindAsync(runId, worktree, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Could not end what the unfinished checks of run {RunId} left running", runId);
            }
        }
    }
}
