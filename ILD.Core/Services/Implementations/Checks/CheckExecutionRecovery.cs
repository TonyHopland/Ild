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
            var cancelled = await scope.ServiceProvider.GetRequiredService<ICheckExecutionStore>().CancelUnfinishedAsync(ct: cancellationToken);
            if (cancelled > 0)
                log.LogInformation("Marked {Count} check execution(s) cancelled that an earlier process left unfinished", cancelled);
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            log.LogWarning(ex, "Could not cancel the check executions an earlier process left unfinished");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
