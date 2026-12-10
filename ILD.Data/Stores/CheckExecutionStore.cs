using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace ILD.Data.Stores;

public sealed class CheckExecutionStore(AppDbContext db) : ICheckExecutionStore
{
    public async Task<CheckExecution> QueueAsync(Guid loopRunId, string check, string treeHash, string definitionHash, CancellationToken ct = default)
    {
        var execution = new CheckExecution
        {
            Id = Guid.NewGuid(),
            LoopRunId = loopRunId,
            Check = check,
            TreeHash = treeHash,
            DefinitionHash = definitionHash,
            State = CheckExecutionState.Queued,
            StartedAt = DateTime.UtcNow,
        };
        db.CheckExecutions.Add(execution);
        await db.SaveChangesAsync(ct);
        return execution;
    }

    public async Task<CheckExecution> StartAsync(Guid id, string treeHash, CancellationToken ct = default)
    {
        var execution = await db.CheckExecutions.FirstAsync(c => c.Id == id, ct);
        if (execution.State is CheckExecutionState.Passed or CheckExecutionState.Failed or CheckExecutionState.Cancelled)
            throw new InvalidOperationException($"Check execution {id} has ended ({execution.State}) and cannot be started.");
        var previous = await db.CheckExecutions
            .Where(c => c.LoopRunId == execution.LoopRunId && c.Check == execution.Check && c.TreeHash == treeHash
                && c.DefinitionHash == execution.DefinitionHash && c.Id != id)
            .MaxAsync(c => (int?)c.Attempt, ct);
        execution.TreeHash = treeHash;
        execution.State = CheckExecutionState.Running;
        execution.StartedAt = DateTime.UtcNow;
        execution.Attempt = (previous ?? 0) + 1;
        await db.SaveChangesAsync(ct);
        return execution;
    }

    public async Task<CheckExecution?> FinishAsync(Guid id, CheckExecutionState state, int? exitCode, CancellationToken ct = default,
        IReadOnlyList<CheckTestResult>? results = null, string? reportError = null)
    {
        var execution = await db.CheckExecutions.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (execution is null || execution.State is CheckExecutionState.Passed or CheckExecutionState.Failed or CheckExecutionState.Cancelled)
            return execution;
        execution.State = state;
        execution.ExitCode = exitCode;
        execution.EndedAt = DateTime.UtcNow;
        execution.ReportError = reportError;
        foreach (var result in results ?? [])
        {
            result.Id = Guid.NewGuid();
            result.CheckExecutionId = id;
            db.CheckTestResults.Add(result);
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (results is { Count: > 0 })
        {
            // The report is a bonus: the check's own result is saved without it.
            foreach (var entry in db.ChangeTracker.Entries<CheckTestResult>().Where(e => e.State == EntityState.Added).ToList())
                entry.State = EntityState.Detached;
            execution.ReportError = $"Could not store the test report: {ex.InnerException?.Message ?? ex.Message}";
            await db.SaveChangesAsync(ct);
        }
        return execution;
    }

    public async Task EndUnrunAsync(Guid id, string? error, Guid? supersededById, CancellationToken ct = default)
    {
        var execution = await db.CheckExecutions.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (execution is null || execution.State is CheckExecutionState.Passed or CheckExecutionState.Failed or CheckExecutionState.Cancelled)
            return;
        execution.State = CheckExecutionState.Cancelled;
        execution.EndedAt = DateTime.UtcNow;
        execution.Error = error is { Length: > CheckExecution.MaxErrorLength } ? error[..CheckExecution.MaxErrorLength] : error;
        execution.SupersededById = supersededById;
        await db.SaveChangesAsync(ct);
    }

    public async Task<CheckExecution?> FindFinishedAsync(Guid loopRunId, string check, string treeHash, string definitionHash, CancellationToken ct = default)
        => await db.CheckExecutions.AsNoTracking()
            .Where(c => c.LoopRunId == loopRunId && c.Check == check && c.TreeHash == treeHash && c.DefinitionHash == definitionHash
                && (c.State == CheckExecutionState.Passed || c.State == CheckExecutionState.Failed))
            .OrderByDescending(c => c.Attempt)
            .FirstOrDefaultAsync(ct);

    public async Task<CheckExecution?> GetAsync(Guid id, CancellationToken ct = default)
        => await db.CheckExecutions.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);

    public async Task<IReadOnlyList<CheckExecution>> ListAsync(Guid loopRunId, string? check = null, CancellationToken ct = default)
        => await db.CheckExecutions.AsNoTracking()
            .Where(c => c.LoopRunId == loopRunId && (check == null || c.Check == check))
            .OrderBy(c => c.StartedAt)
            .ToListAsync(ct);


    public async Task<IReadOnlyList<CheckExecution>> ListWithResultsAsync(Guid loopRunId, string check, string treeHash, CancellationToken ct = default)
        => await db.CheckExecutions.AsNoTracking()
            .Include(c => c.TestResults)
            .Where(c => c.LoopRunId == loopRunId && c.Check == check && c.TreeHash == treeHash
                && (c.State == CheckExecutionState.Passed || c.State == CheckExecutionState.Failed))
            .OrderBy(c => c.DefinitionHash).ThenBy(c => c.Attempt)
            .ToListAsync(ct);

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
        => await db.CheckExecutions.Where(c => c.Id == id).ExecuteDeleteAsync(ct);

    public async Task<int> CancelUnfinishedAsync(Guid? loopRunId = null, CancellationToken ct = default)
        => await db.CheckExecutions
            .Where(c => (loopRunId == null || c.LoopRunId == loopRunId) && (c.State == CheckExecutionState.Queued || c.State == CheckExecutionState.Running))
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.State, CheckExecutionState.Cancelled)
                .SetProperty(c => c.EndedAt, DateTime.UtcNow), ct);
}
