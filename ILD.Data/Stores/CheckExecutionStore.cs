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
        SetCounts(execution, CountsOf(results ?? []));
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
            SetCounts(execution, default);
            execution.ReportError = $"Could not store the test report: {ex.InnerException?.Message ?? ex.Message}";
            await db.SaveChangesAsync(ct);
        }
        return execution;
    }

    public async Task EndUnrunAsync(Guid id, string? error, Guid? supersededById, bool treeKeptChanging, CancellationToken ct = default)
    {
        var execution = await db.CheckExecutions.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (execution is null || execution.State is CheckExecutionState.Passed or CheckExecutionState.Failed or CheckExecutionState.Cancelled)
            return;
        execution.State = CheckExecutionState.Cancelled;
        execution.EndedAt = DateTime.UtcNow;
        execution.Error = error is { Length: > CheckExecution.MaxErrorLength } ? error[..CheckExecution.MaxErrorLength] : error;
        execution.SupersededById = supersededById;
        execution.TreeKeptChanging = treeKeptChanging;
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

    public async Task<IReadOnlyList<CheckExecution>> ListSummarizedAsync(Guid loopRunId, string? check = null, string? treeHash = null, CancellationToken ct = default)
    {
        var executions = await db.CheckExecutions.AsNoTracking()
            .Where(c => c.LoopRunId == loopRunId && (check == null || c.Check == check) && (treeHash == null || c.TreeHash == treeHash))
            .OrderBy(c => c.StartedAt)
            .ToListAsync(ct);
        var finished = executions.Where(c => c.State is CheckExecutionState.Passed or CheckExecutionState.Failed).ToList();

        var uncounted = finished.Where(c => c.PassedTests is null).ToList();
        if (uncounted.Count > 0)
        {
            var counts = await CountStoredAsync(uncounted.Select(c => c.Id).ToList(), ct);
            foreach (var execution in uncounted)
                SetCounts(execution, counts.GetValueOrDefault(execution.Id));
        }

        var withFailures = finished.Where(c => c.FailedTests > 0).Select(c => c.Id).ToList();
        if (withFailures.Count == 0)
            return executions;
        var results = await db.CheckTestResults.AsNoTracking()
            .Where(r => withFailures.Contains(r.CheckExecutionId) && r.Outcome == CheckTestOutcome.Failed)
            .ToListAsync(ct);

        var failed = results.ToLookup(r => r.CheckExecutionId);
        foreach (var attempts in finished.GroupBy(c => (c.Check, c.TreeHash, c.DefinitionHash)).Where(g => g.Count() > 1))
        {
            var ids = attempts.Select(c => c.Id).ToList();
            var names = ids.SelectMany(id => failed[id]).Select(r => r.Name).Distinct().ToList();
            if (names.Count == 0) continue;
            results.AddRange(await db.CheckTestResults.AsNoTracking()
                .Where(r => ids.Contains(r.CheckExecutionId) && r.Outcome == CheckTestOutcome.Passed && names.Contains(r.Name))
                .ToListAsync(ct));
        }

        var byExecution = results.ToLookup(r => r.CheckExecutionId);
        foreach (var execution in finished)
            execution.TestResults = byExecution[execution.Id].ToList();
        return executions;
    }

    public async Task<IReadOnlyList<UntrimmedCheckExecution>> ListUntrimmedAsync(CancellationToken ct = default)
        => await db.CheckExecutions
            .Where(c => !c.TestsTrimmed
                && (c.State == CheckExecutionState.Passed || c.State == CheckExecutionState.Failed)
                && (c.LoopRun!.Status == LoopRunStatus.Completed
                    || c.LoopRun.Status == LoopRunStatus.Cancelled
                    || c.LoopRun.Status == LoopRunStatus.Failed)
                && !db.CheckExecutions.Any(o => o.LoopRunId == c.LoopRunId
                    && (o.State == CheckExecutionState.Queued || o.State == CheckExecutionState.Running)))
            .Select(c => new UntrimmedCheckExecution(c.Id, c.LoopRunId, c.LoopRun!.Status, c.LoopRun.WorkItemId))
            .ToListAsync(ct);

    public async Task TrimTestResultsAsync(Guid id, LoopRunStatus runStatus, CancellationToken ct = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var execution = await db.CheckExecutions.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == id && !c.TestsTrimmed && c.LoopRun!.Status == runStatus, ct);
        if (execution is null)
            return;
        if (execution.PassedTests is null)
            SetCounts(execution, (await CountStoredAsync([id], ct)).GetValueOrDefault(id));

        var failedAtKey = db.CheckTestResults
            .Where(f => f.Outcome == CheckTestOutcome.Failed
                && f.CheckExecution!.LoopRunId == execution.LoopRunId && f.CheckExecution.Check == execution.Check
                && f.CheckExecution.TreeHash == execution.TreeHash && f.CheckExecution.DefinitionHash == execution.DefinitionHash)
            .Select(f => f.Name);
        await db.CheckTestResults
            .Where(r => r.CheckExecutionId == id && r.Outcome != CheckTestOutcome.Failed
                && !(r.Outcome == CheckTestOutcome.Passed && failedAtKey.Contains(r.Name)))
            .ExecuteDeleteAsync(ct);
        await db.CheckExecutions.Where(c => c.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(c => c.PassedTests, execution.PassedTests)
            .SetProperty(c => c.FailedTests, execution.FailedTests)
            .SetProperty(c => c.SkippedTests, execution.SkippedTests)
            .SetProperty(c => c.TestsTrimmed, true), ct);
        await transaction.CommitAsync(ct);
    }

    private readonly record struct TestCounts(int Passed, int Failed, int Skipped);

    private static void SetCounts(CheckExecution execution, TestCounts counts)
        => (execution.PassedTests, execution.FailedTests, execution.SkippedTests) = (counts.Passed, counts.Failed, counts.Skipped);

    private static TestCounts CountsOf(IReadOnlyList<CheckTestResult> results)
        => new(
            results.Count(r => r.Outcome == CheckTestOutcome.Passed),
            results.Count(r => r.Outcome == CheckTestOutcome.Failed),
            results.Count(r => r.Outcome == CheckTestOutcome.Skipped));

    private async Task<Dictionary<Guid, TestCounts>> CountStoredAsync(IReadOnlyList<Guid> executionIds, CancellationToken ct)
    {
        var rows = await db.CheckTestResults
            .Where(r => executionIds.Contains(r.CheckExecutionId))
            .GroupBy(r => new { r.CheckExecutionId, r.Outcome })
            .Select(g => new { g.Key.CheckExecutionId, g.Key.Outcome, Count = g.Count() })
            .ToListAsync(ct);
        return rows.GroupBy(r => r.CheckExecutionId).ToDictionary(g => g.Key, g =>
        {
            int Of(CheckTestOutcome outcome) => g.Where(r => r.Outcome == outcome).Sum(r => r.Count);
            return new TestCounts(Of(CheckTestOutcome.Passed), Of(CheckTestOutcome.Failed), Of(CheckTestOutcome.Skipped));
        });
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
        => await db.CheckExecutions.Where(c => c.Id == id).ExecuteDeleteAsync(ct);

    public async Task<IReadOnlyList<(Guid RunId, Guid ExecutionId)>> ListUnfinishedAsync(CancellationToken ct = default)
        => (await db.CheckExecutions
            .Where(c => c.State == CheckExecutionState.Queued || c.State == CheckExecutionState.Running)
            .Select(c => new { c.LoopRunId, c.Id })
            .ToListAsync(ct))
            .Select(c => (c.LoopRunId, c.Id))
            .ToList();

    public async Task<int> CancelUnfinishedAsync(Guid? loopRunId = null, CancellationToken ct = default)
        => await db.CheckExecutions
            .Where(c => (loopRunId == null || c.LoopRunId == loopRunId) && (c.State == CheckExecutionState.Queued || c.State == CheckExecutionState.Running))
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.State, CheckExecutionState.Cancelled)
                .SetProperty(c => c.EndedAt, DateTime.UtcNow), ct);
}
