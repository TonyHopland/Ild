using System.Linq.Expressions;
using System.Runtime.ExceptionServices;
using ILD.Data.Analytics;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace ILD.Data.Stores;

public class LoopRunStore : ILoopRunStore
{
    /// <summary>
    /// The single definition of "alive" — a run the engine still has in flight.
    /// Hoisted because the queries built on it are two halves of one mechanism:
    /// the startup reconciler settles the runs <see cref="GetActiveRunsAsync"/>
    /// returns, and the scheduler heartbeats and gates on the work items
    /// <see cref="GetActiveWorkItemIdsAsync"/> returns. Were the two predicates
    /// to drift, a status added to one and not the other would either leave a
    /// run the reconciler never settles but the scheduler heartbeats forever, or
    /// drop one out of the heartbeat and let the server hand its item to a
    /// second concurrent run.
    /// </summary>
    private static readonly Expression<Func<LoopRun, bool>> IsAlive =
        r => r.Status == LoopRunStatus.Running || r.Status == LoopRunStatus.WaitingHuman;

    private readonly AppDbContext _db;

    public LoopRunStore(AppDbContext db)
    {
        _db = db;
    }

    /// <summary>
    /// Only the runs whose item is on the server in use: a run of another server has its item's number by chance. All
    /// of them while no server has said which it is.
    /// </summary>
    private async Task<IQueryable<LoopRun>> OfThisServerAsync(IQueryable<LoopRun> runs)
        => await ServerIdAsync() is { } server ? runs.Where(r => r.ServerId == null || r.ServerId == server) : runs;

    private async Task<Guid?> ServerIdAsync()
    {
        var value = await _db.AppSettings.AsNoTracking()
            .Where(s => s.Key == LoopRun.ServerIdSetting).Select(s => s.Value).FirstOrDefaultAsync();
        return Guid.TryParse(value, out var id) ? id : null;
    }

    public async Task SetRunsServerAsync(Guid serverId, IReadOnlyCollection<Guid>? runIds = null)
    {
        var unnamed = _db.LoopRuns.Where(r => r.ServerId == null);
        if (runIds != null) unnamed = unnamed.Where(r => runIds.Contains(r.Id));
        await unnamed.ExecuteUpdateAsync(s => s.SetProperty(r => r.ServerId, serverId));
        foreach (var run in _db.ChangeTracker.Entries<LoopRun>().Where(e => e.Entity.ServerId == null && (runIds?.Contains(e.Entity.Id) ?? true)).ToList())
            SetUnchanged(run.Property(r => r.ServerId), serverId);
    }

    public async Task<IReadOnlyList<LoopRun>> GetRunsWithItemToMoveAsync()
        => await (await OfThisServerAsync(_db.LoopRuns)).Where(r => r.ItemToMove).ToListAsync();

    public async Task SetServerWaitAsync(Guid runId, string? waitsFor)
    {
        await _db.LoopRuns.Where(r => r.Id == runId).ExecuteUpdateAsync(s => s.SetProperty(r => r.ServerWait, waitsFor));
        if (_db.ChangeTracker.Entries<LoopRun>().FirstOrDefault(e => e.Entity.Id == runId) is { } tracked)
            SetUnchanged(tracked.Property(r => r.ServerWait), waitsFor);
    }

    public async Task SetItemToMoveAsync(Guid runId, bool toMove)
    {
        await _db.LoopRuns.Where(r => r.Id == runId).ExecuteUpdateAsync(s => s.SetProperty(r => r.ItemToMove, toMove));
        if (_db.ChangeTracker.Entries<LoopRun>().FirstOrDefault(e => e.Entity.Id == runId) is { } tracked)
            SetUnchanged(tracked.Property(r => r.ItemToMove), toMove);
    }

    public async Task<LoopRun?> GetByIdAsync(Guid id)
    {
        return await _db.LoopRuns
            .Include(r => r.LoopTemplateVersion)
                .ThenInclude(v => v!.LoopTemplate)
            .FirstOrDefaultAsync(r => r.Id == id);
    }

    public async Task<LoopRun?> GetByPrUrlAsync(string prUrl)
        => await (await OfThisServerAsync(_db.LoopRuns)).FirstOrDefaultAsync(r => r.PrUrl == prUrl);

    public async Task<LoopRun?> GetByWorktreePathAsync(string worktreePath)
        => await _db.LoopRuns
            .Where(r => r.WorktreePath == worktreePath)
            .OrderByDescending(r => r.StartedAt ?? r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync();

    public async Task<LoopRun?> GetByBranchNameAsync(string branchName, Guid? repositoryId)
        => await _db.LoopRuns
            .Where(r => r.BranchName == branchName && r.RepositoryId == repositoryId)
            .OrderByDescending(r => r.StartedAt ?? r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync();

    public async Task<LoopRun?> GetByWorkItemAsync(string workItemId)
        => await (await OfThisServerAsync(_db.LoopRuns)).FirstOrDefaultAsync(r => r.WorkItemId == workItemId);

    public async Task<IReadOnlyList<LoopRun>> GetAllByWorkItemAsync(string workItemId)
        => await (await OfThisServerAsync(_db.LoopRuns))
            .Include(r => r.RunNodes).ThenInclude(rn => rn.LoopNode)
            .Where(r => r.WorkItemId == workItemId)
            .OrderByDescending(r => r.StartedAt ?? r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .ToListAsync();

    public async Task<IReadOnlyList<LoopRun>> GetWithPrAutoMergeAsync(IReadOnlyCollection<PrAutoMerge> states)
        => await (await OfThisServerAsync(_db.LoopRuns)).AsNoTracking()
            .Where(r => r.PrUrl != null && r.PrAutoMerge != null && states.Contains(r.PrAutoMerge.Value))
            .ToListAsync();

    public async Task<IReadOnlyList<LoopRun>> GetAllByWorkItemsAsync(IReadOnlyCollection<string> workItemIds)
        => await (await OfThisServerAsync(_db.LoopRuns))
            .Include(r => r.RunNodes).ThenInclude(rn => rn.LoopNode)
            .Where(r => workItemIds.Contains(r.WorkItemId))
            .OrderByDescending(r => r.StartedAt ?? r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .ToListAsync();

    public async Task<IReadOnlyList<LoopRun>> GetByWorkItemPagedAsync(string workItemId, int skip, int take)
        => await (await OfThisServerAsync(_db.LoopRuns)).AsNoTracking()
            .Where(r => r.WorkItemId == workItemId)
            .OrderByDescending(r => r.StartedAt)
            .ThenByDescending(r => r.Id)
            .Skip(skip).Take(take)
            .ToListAsync();

    public async Task<LoopRun?> GetActiveByWorkItemAsync(string workItemId)
        => await (await OfThisServerAsync(_db.LoopRuns))
            .Where(r => r.WorkItemId == workItemId)
            .Where(IsAlive)
            .OrderByDescending(r => r.StartedAt ?? r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync();

    public async Task<LoopRun?> GetLatestByWorkItemAsync(string workItemId)
        => await (await OfThisServerAsync(_db.LoopRuns))
            .Where(r => r.WorkItemId == workItemId)
            .OrderByDescending(r => r.StartedAt ?? r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync();

    public async Task RecordAgentTerminalUsageAsync(
        Guid runId, Guid terminalId, string agentName, IReadOnlyList<(string SessionId, TokenUsage Used)> sessions,
        DateTime now, CancellationToken ct = default)
    {
        var day = now.Date;
        var rows = await TerminalRowsAsync(terminalId, ct);
        foreach (var (sessionId, used) in sessions)
        {
            var earlier = rows.Where(u => u.SessionId == sessionId && u.Day < day).ToList();
            var input = Math.Max(0, used.InputTokens - earlier.Sum(u => u.InputTokens));
            var output = Math.Max(0, used.OutputTokens - earlier.Sum(u => u.OutputTokens));
            var cost = used.CostUsd is { } total ? Math.Max(0m, total - earlier.Sum(u => u.CostUsd ?? 0m)) : (decimal?)null;

            var row = rows.FirstOrDefault(u => u.SessionId == sessionId && u.Day == day);
            if (row is null)
            {
                if (input == 0 && output == 0 && (cost ?? 0m) == 0m) continue;
                row = AddTerminalRow(runId, terminalId, sessionId, now);
            }
            row.AgentName = agentName;
            row.InputTokens = input;
            row.OutputTokens = output;
            row.CacheReadTokens = Math.Max(0, (used.CacheReadTokens ?? 0) - earlier.Sum(u => u.CacheReadTokens));
            row.CacheWriteTokens = Math.Max(0, (used.CacheWriteTokens ?? 0) - earlier.Sum(u => u.CacheWriteTokens));
            row.CostUsd = cost;
            row.Model = used.Model;
        }
        await _db.SaveChangesAsync(ct);
    }

    public async Task RecordAgentTerminalSessionsAsync(
        Guid runId, Guid terminalId, string agentName, IReadOnlyList<string> sessionIds, DateTime now, CancellationToken ct = default)
    {
        var rows = await TerminalRowsAsync(terminalId, ct);
        foreach (var sessionId in sessionIds)
        {
            if (rows.Any(u => u.SessionId == sessionId && u.Day == now.Date)) continue;
            AddTerminalRow(runId, terminalId, sessionId, now).AgentName = agentName;
        }
        await _db.SaveChangesAsync(ct);
    }

    private Task<List<AgentTerminalUsage>> TerminalRowsAsync(Guid terminalId, CancellationToken ct)
        => _db.AgentTerminalUsages.IgnoreQueryFilters().Where(u => u.TerminalId == terminalId).ToListAsync(ct);

    private AgentTerminalUsage AddTerminalRow(Guid runId, Guid terminalId, string sessionId, DateTime now)
    {
        var row = new AgentTerminalUsage
        {
            Id = Guid.NewGuid(), LoopRunId = runId, TerminalId = terminalId, SessionId = sessionId, Day = now.Date, RecordedAt = now,
        };
        _db.AgentTerminalUsages.Add(row);
        return row;
    }

    public async Task<IReadOnlyList<AgentTerminalUsage>> GetAgentTerminalUsageAsync(Guid runId)
        => await _db.AgentTerminalUsages.AsNoTracking().Where(u => u.LoopRunId == runId).ToListAsync();

    public async Task<IReadOnlyList<AgentTerminalUsage>> GetAgentTerminalSessionsAsync(Guid runId)
        => await _db.AgentTerminalUsages.IgnoreQueryFilters().AsNoTracking().Where(u => u.LoopRunId == runId).ToListAsync();

    public async Task<IReadOnlyList<LoopRun>> GetAllAsync(int skip = 0, int take = 100)
        => await _db.LoopRuns
            .Include(r => r.RunNodes).ThenInclude(rn => rn.LoopNode)
            .Include(r => r.TerminalUsage)
            // A second collection in one query would repeat every node, output and all, for each usage row.
            .AsSplitQuery()
            .Include(r => r.LoopTemplateVersion)
            .OrderByDescending(r => r.StartedAt ?? r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .Skip(skip).Take(take)
            .ToListAsync();

    public async Task<IReadOnlyList<LoopRun>> GetRunningRunsAsync()
        => await (await OfThisServerAsync(_db.LoopRuns)).Where(r => r.Status == LoopRunStatus.Running).ToListAsync();

    public async Task<IReadOnlyList<LoopRun>> GetActiveRunsAsync()
        => await (await OfThisServerAsync(_db.LoopRuns)).Where(IsAlive).ToListAsync();

    // The two sweeps below run on a timer for the life of the process, so they
    // ask the database for the runs they act on rather than for every live run
    // to sift in memory: the predicate is the entity's own (one definition,
    // evaluated in SQL here and in memory by the matching property), and
    // AsNoTracking keeps a pass that touches nothing from filling the change
    // tracker — the same reasoning as GetActiveWorkItemIdsAsync.
    public async Task<IReadOnlyList<LoopRun>> GetRecoverableRunsAsync()
        => await (await OfThisServerAsync(_db.LoopRuns)).AsNoTracking().Where(LoopRun.Recoverable).ToListAsync();

    public async Task<IReadOnlyList<LoopRun>> GetThrottleParkedRunsAsync()
        => await (await OfThisServerAsync(_db.LoopRuns)).AsNoTracking().Where(LoopRun.ThrottleParked).ToListAsync();

    public async Task<IReadOnlyDictionary<string, Guid>> GetActiveRunRepositoriesAsync()
    {
        var runs = await (await OfThisServerAsync(_db.LoopRuns)).AsNoTracking()
            .Where(IsAlive)
            .Where(r => r.RepositoryId != null)
            .OrderByDescending(r => r.StartedAt ?? r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .Select(r => new { r.WorkItemId, RepositoryId = r.RepositoryId!.Value })
            .ToListAsync();
        return runs.DistinctBy(r => r.WorkItemId, StringComparer.Ordinal).ToDictionary(r => r.WorkItemId, r => r.RepositoryId, StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<string>> GetActiveWorkItemIdsAsync()
    {
        // Projecting the one column the caller wants is also what keeps these
        // rows out of the scope's change tracker — EF tracks entities in a
        // result, not scalars. AsNoTracking states the intent and holds the line
        // if the projection ever grows back into an entity.
        var ids = await (await OfThisServerAsync(_db.LoopRuns)).AsNoTracking()
            .Where(IsAlive)
            .Select(r => r.WorkItemId)
            .ToListAsync();

        // Deduplicated client-side: SQL DISTINCT would run under the database
        // collation, and ordinal is how every caller compares these ids.
        return ids
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    public async Task<IReadOnlyList<LoopRun>> GetReclaimableRunsAsync(DateTime cutoff, int skip = 0, int take = 200)
        => await _db.LoopRuns.AsNoTracking()
            .Where(r => !r.Retain
                && (r.Status == LoopRunStatus.Completed
                    || r.Status == LoopRunStatus.Failed
                    || r.Status == LoopRunStatus.Cancelled)
                && r.CompletedAt != null
                && r.CompletedAt < cutoff)
            .OrderBy(r => r.CompletedAt)
            .ThenBy(r => r.Id)
            .Skip(skip).Take(take)
            .ToListAsync();

    public async Task<IReadOnlyList<LoopRun>> GetRunsWithLeftoverLocalStateAsync(int skip = 0, int take = 200)
        => await _db.LoopRuns.AsNoTracking()
            .Where(r => !r.Retain
                && (r.Status == LoopRunStatus.Completed
                    || r.Status == LoopRunStatus.Failed
                    || r.Status == LoopRunStatus.Cancelled)
                && ((r.WorktreePath != null && r.WorktreePath != "")
                    || (r.BranchName != null && r.BranchName != "")
                    || _db.AdapterSessionSnapshots.Any(s => s.LoopRunId == r.Id)))
            .OrderBy(r => r.CompletedAt)
            .ThenBy(r => r.Id)
            .Skip(skip).Take(take)
            .ToListAsync();

    public async Task<IReadOnlyList<LoopRun>> GetRunsWithWorktreeAsync()
        => await _db.LoopRuns.AsNoTracking()
            .Where(r => r.WorktreePath != null && r.WorktreePath != "")
            .ToListAsync();

    public async Task<IReadOnlyList<LoopRun>> GetPrAwaitingMergeRunsAsync()
        => await _db.LoopRuns
            .Where(r => r.Status == LoopRunStatus.WaitingHuman
                && r.PrUrl != null
                && r.HumanFeedbackReason == HumanFeedbackReasons.PrAwaitingMerge)
            .ToListAsync();

    public async Task<IReadOnlyList<LoopRunNode>> GetRunNodesAsync(Guid runId)
        => await _db.LoopRunNodes
            .Where(rn => rn.LoopRunId == runId)
            .OrderBy(rn => rn.CreatedAt)
            .ToListAsync();

    public async Task<IReadOnlyList<LoopRunNode>> GetRunNodesWithNodeAsync(Guid runId)
        => await _db.LoopRunNodes
            .Include(rn => rn.LoopNode)
            .Where(rn => rn.LoopRunId == runId)
            .OrderBy(rn => rn.CreatedAt)
            .ToListAsync();

    public async Task<IReadOnlyList<LoopRunSessionBinding>> GetSessionBindingsAsync(Guid runId)
        => await _db.LoopRunSessionBindings
            .Where(s => s.LoopRunId == runId)
            .OrderBy(s => s.AdapterName)
            .ThenBy(s => s.PlaceholderId)
            .ToListAsync();

    public async Task<LoopRunSessionBinding?> GetSessionBindingAsync(Guid runId, string adapterName, string placeholderId)
        => await _db.LoopRunSessionBindings.FirstOrDefaultAsync(s =>
            s.LoopRunId == runId
            && s.AdapterName == adapterName
            && s.PlaceholderId == placeholderId);

    public async Task UpsertSessionBindingAsync(Guid runId, string adapterName, string placeholderId, string sessionId)
    {
        var existing = await GetSessionBindingAsync(runId, adapterName, placeholderId);
        if (existing is null)
        {
            _db.LoopRunSessionBindings.Add(new LoopRunSessionBinding
            {
                LoopRunId = runId,
                AdapterName = adapterName,
                PlaceholderId = placeholderId,
                SessionId = sessionId,
            });
        }
        else
        {
            existing.SessionId = sessionId;
        }

        await _db.SaveChangesAsync();
    }

    public async Task<IReadOnlyList<LoopRunVariable>> GetVariablesAsync(Guid runId)
    {
        // AsNoTracking so a long-lived engine context (reused across every node
        // in a run, see LoopEngine) reads fresh column values from the row each
        // time instead of EF identity resolution handing back an already-tracked
        // instance with a stale in-memory Value — the set_loop_variable MCP tool
        // writes variables from a separate scope/process. This mirrors ReloadAsync's
        // guard for LoopRun.
        var rows = await _db.LoopRunVariables
            .AsNoTracking()
            .Where(v => v.LoopRunId == runId)
            .ToListAsync();
        // A run written before names were matched ignoring case can hold names
        // that differ only in case; the most recently updated one is the variable.
        return rows
            .GroupBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.MaxBy(v => v.UpdatedAt ?? v.CreatedAt)!)
            .OrderBy(v => v.Name, StringComparer.Ordinal)
            .ToList();
    }

    public Task<Guid?> GetRunningNodeIdAsync(Guid runId)
        => _db.LoopRunNodes
            .AsNoTracking()
            .Where(rn => rn.LoopRunId == runId && rn.Status == LoopRunNodeStatus.Running)
            .OrderByDescending(rn => rn.StartedAt ?? rn.CreatedAt)
            .ThenByDescending(rn => rn.Id)
            .Select(rn => (Guid?)rn.Id)
            .FirstOrDefaultAsync();

    public Task<Guid?> GetWaitingHumanLoopNodeIdAsync(Guid runId, Guid runNodeId)
        => _db.LoopRunNodes
            .AsNoTracking()
            .Where(rn => rn.Id == runNodeId && rn.LoopRunId == runId && rn.Status == LoopRunNodeStatus.WaitingHuman)
            // Not one a retry left behind: the node has not been visited since.
            .Where(rn => !_db.LoopRunNodes.Any(later =>
                later.LoopRunId == runId && later.LoopNodeId == rn.LoopNodeId && later.StartedAt > rn.StartedAt))
            .Select(rn => (Guid?)rn.LoopNodeId)
            .FirstOrDefaultAsync();

    private const string AppendSeparator = "\n";

    private static string Joined(string held, string added) => held.Length == 0 ? added : held + AppendSeparator + added;

    public async Task<VariableWriteEffect> SetVariableAsync(Guid runId, string name, string value)
        => (await SetVariablesAsync(runId, [new VariableAssignment(name, value)]))[0];

    public async Task<int> AppendVariableAsync(Guid runId, string name, string text)
        => (await WriteVariablesAsync(runId, [new VariableAssignment(name, text, Append: true)]))[0].Length;

    public async Task<IReadOnlyList<VariableWriteEffect>> SetVariablesAsync(Guid runId, IReadOnlyList<VariableAssignment> assignments)
        => (await WriteVariablesAsync(runId, assignments)).Select(w => w.Effect).ToList();

    private async Task<IReadOnlyList<(VariableWriteEffect Effect, int Length)>> WriteVariablesAsync(Guid runId, IReadOnlyList<VariableAssignment> assignments)
    {
        var runningNodeId = await GetRunningNodeIdAsync(runId);

        // Each history row must name the value its write actually replaced, so a
        // replace is a compare-and-swap on the value read: a concurrent write to
        // the same variable in between makes it miss, and the whole batch is
        // rolled back and tried again. New rows are saved once, at the end, so a
        // miss leaves nothing of this context flushed into the rolled-back work.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            // Rolled back or committed, what an attempt added must not stay on a
            // context the engine keeps for the whole run: its next save would
            // write a rolled-back row after all.
            var added = new List<object>();
            var created = new Dictionary<string, LoopRunVariable>(StringComparer.OrdinalIgnoreCase);
            await using var tx = await _db.Database.BeginTransactionAsync();
            try
            {
                var effects = new List<(VariableWriteEffect, int)>();
                foreach (var assignment in assignments)
                {
                    var value = AppDbContext.WithoutNul(assignment.Value);
                    string? storedName = null;
                    string? previousValue = null;
                    var appended = false;
                    var length = value.Length;
                    if (created.TryGetValue(assignment.Name, out var pending))
                    {
                        appended = assignment.Append;
                        (storedName, previousValue) = (pending.Name, appended ? null : pending.Value);
                        pending.Value = appended ? Joined(pending.Value, value) : value;
                        length = pending.Value.Length;
                    }
                    else
                    {
                        // {{Var.X}} reads names ignoring case, so a write matches the
                        // same way; lower() is translated on PostgreSQL and SQLite alike.
                        var lowered = assignment.Name.ToLowerInvariant();
                        var existing = await _db.LoopRunVariables
                            .AsNoTracking()
                            .Where(v => v.LoopRunId == runId && v.Name.ToLower() == lowered)
                            .OrderByDescending(v => v.UpdatedAt ?? v.CreatedAt)
                            .Select(v => new { v.Name, v.Value })
                            .FirstOrDefaultAsync();
                        if (existing is not null)
                        {
                            appended = assignment.Append;
                            (storedName, previousValue) = (existing.Name, appended ? null : existing.Value);
                            // An append is one UPDATE that concatenates in the database, so appends made at the same moment all
                            // land; only a replace has to know the value it replaces.
                            var swapped = appended
                                ? await _db.LoopRunVariables
                                    .Where(v => v.LoopRunId == runId && v.Name == existing.Name)
                                    .ExecuteUpdateAsync(s => s
                                        .SetProperty(v => v.Value, v => v.Value == "" ? value : v.Value + AppendSeparator + value)
                                        .SetProperty(v => v.UpdatedAt, DateTime.UtcNow)) == 1
                                : await _db.LoopRunVariables
                                    .Where(v => v.LoopRunId == runId && v.Name == existing.Name && v.Value == existing.Value)
                                    .ExecuteUpdateAsync(s => s
                                        .SetProperty(v => v.Value, value)
                                        .SetProperty(v => v.UpdatedAt, DateTime.UtcNow)) == 1;
                            if (!swapped) throw new VariableChangedUnderneathException();
                            if (appended)
                                length = await _db.LoopRunVariables
                                    .Where(v => v.LoopRunId == runId && v.Name == existing.Name)
                                    .Select(v => v.Value.Length)
                                    .FirstAsync();
                        }
                        else
                        {
                            var row = new LoopRunVariable { LoopRunId = runId, Name = assignment.Name, Value = value };
                            _db.LoopRunVariables.Add(row);
                            added.Add(row);
                            created[assignment.Name] = row;
                        }
                    }

                    var write = new LoopRunVariableWrite
                    {
                        LoopRunId = runId,
                        RunNodeId = runningNodeId,
                        Name = storedName ?? assignment.Name,
                        Value = value,
                        PreviousValue = previousValue,
                        IsAppend = appended,
                        WrittenAt = DateTime.UtcNow,
                    };
                    _db.LoopRunVariableWrites.Add(write);
                    added.Add(write);
                    effects.Add((storedName is null ? VariableWriteEffect.Created
                        : appended ? VariableWriteEffect.Appended
                        : previousValue != value ? VariableWriteEffect.Changed
                        : VariableWriteEffect.Unchanged, length));
                }

                await _db.SaveChangesAsync();
                await tx.CommitAsync();
                Detach(added);
                return effects;
            }
            catch (VariableChangedUnderneathException)
            {
                Detach(added);
                await tx.RollbackAsync();
            }
            catch (DbUpdateException ex) when (created.Count > 0)
            {
                Detach(added);
                await tx.RollbackAsync();
                // A create only loses to another write creating the same variable;
                // if none of them exists now, the failure was something else.
                var lowered = created.Keys.Select(n => n.ToLowerInvariant()).ToList();
                if (!await _db.LoopRunVariables.AnyAsync(v => v.LoopRunId == runId && lowered.Contains(v.Name.ToLower())))
                    ExceptionDispatchInfo.Throw(ex);
            }
            catch
            {
                Detach(added);
                throw;
            }
        }

        throw new InvalidOperationException(
            $"Variables {string.Join(", ", assignments.Select(a => $"'{a.Name}'"))} kept changing underneath this write; giving up after 5 attempts.");
    }

    private void Detach(IEnumerable<object> entities)
    {
        foreach (var entity in entities)
            _db.Entry(entity).State = EntityState.Detached;
    }

    private sealed class VariableChangedUnderneathException : Exception;

    public async Task<IReadOnlyList<TurnVariableChange>> GetTurnVariableChangesForWorkItemAsync(string workItemId)
    {
        var writes = await _db.LoopRunVariableWrites
            .AsNoTracking()
            .Where(w => w.LoopRun.WorkItemId == workItemId)
            .OrderBy(w => w.Id)
            .Select(w => new { w.LoopRunId, w.RunNodeId, w.Name, w.Value, w.PreviousValue, w.IsAppend })
            .ToListAsync();

        var changes = new List<TurnVariableChange>();
        foreach (var variable in writes.GroupBy(w => (w.LoopRunId, w.Name)))
        {
            var history = variable.ToList();
            foreach (var turn in history
                .Select((w, index) => (w, index))
                .Where(x => x.w.RunNodeId is not null)
                .GroupBy(x => x.w.RunNodeId!.Value))
            {
                var first = turn.First().w;
                var (last, lastIndex) = turn.Last();
                var turnWrites = turn.Select(x => x.w).ToList();
                var appendedOnly = turnWrites.All(w => w.IsAppend);
                var value = turnWrites.Aggregate((string?)null, (held, w) => w.IsAppend && held is not null ? Joined(held, w.Value) : w.Value);
                if (!turnWrites.Any(w => w.IsAppend) && first.PreviousValue is not null && last.Value == first.PreviousValue)
                    continue;
                changes.Add(new TurnVariableChange(
                    last.LoopRunId,
                    turn.Key,
                    last.Name,
                    value!,
                    Created: first.PreviousValue is null && !first.IsAppend,
                    ChangedLater: history.Skip(lastIndex + 1).Any(w => w.IsAppend || last.IsAppend || w.Value != last.Value),
                    Appended: appendedOnly));
            }
        }
        return changes;
    }

    public async Task<LoopRunNode?> GetRunNodeAsync(Guid runId, Guid nodeId)
        => await _db.LoopRunNodes
            .Where(rn => rn.LoopRunId == runId && rn.LoopNodeId == nodeId)
            .OrderByDescending(rn => rn.StartedAt ?? rn.CreatedAt)
            .ThenByDescending(rn => rn.Id)
            .FirstOrDefaultAsync();

    public async Task<LoopRunNode?> GetRunNodeByIdAsync(Guid runNodeId)
        => await _db.LoopRunNodes.FindAsync(runNodeId).AsTask();

    public async Task CreateRunAsync(LoopRun run)
    {
        run.ServerId ??= await ServerIdAsync();
        _db.LoopRuns.Add(run);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Refused (e.g. a second live run for the work item): the row must
            // not stay queued on the context for the next unrelated save.
            _db.Entry(run).State = EntityState.Detached;
            throw;
        }
    }

    public async Task ReloadAsync(LoopRun run)
    {
        // Refresh a (possibly long-held) tracked instance with the row's
        // current column values. A plain re-query is not enough: EF identity
        // resolution returns the already-tracked instance with its in-memory
        // values, so control-plane fields written by other scopes (IsPaused,
        // Retain, Status=Cancelled) stay invisible without an explicit reload.
        var entry = _db.Entry(run);
        if (entry.State == EntityState.Detached)
        {
            _db.LoopRuns.Attach(run);
            entry = _db.Entry(run);
        }
        await entry.ReloadAsync();
    }

    public async Task UpdateRunAsync(LoopRun run)
    {
        // Use Entry(...).State = Modified instead of DbSet.Update to mark
        // only the root entity Modified. DbSet.Update walks the entity
        // graph, attaching reachable navigation entities (e.g.
        // LoopTemplateVersion, RunNodes) as Modified too — and EF's
        // relationship fixup also pulls in any navigation already linked
        // via POCO references from prior scopes (see e.g. LoopRunNode.LoopRun
        // populated by an earlier per-attempt scope), causing those stale
        // entities to be saved back over fresh data.
        var entry = _db.Entry(run);
        if (entry.State == EntityState.Detached)
            _db.LoopRuns.Attach(run);
        _db.Entry(run).State = EntityState.Modified;
        // The two contended PR columns are not excluded here: doing it per call
        // only ever covered the run passed to this one, while a heartbeat pass
        // holds every waiting run tracked in the same scope. The rule is in the
        // model instead (AppDbContext.ConfigureTargetedOnlyColumns), so no save
        // anywhere can carry them.
        await _db.SaveChangesAsync();
    }

    public async Task SetCurrentAiSessionIdAsync(Guid runId, string? sessionId)
        => await _db.LoopRuns
            .Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.CurrentAiSessionId, sessionId));

    public async Task SetRunNodeAiSessionIdAsync(Guid runId, Guid loopNodeId, string sessionId)
    {
        // The visit being executed is the newest Running one of this node in this run.
        var visitId = await _db.LoopRunNodes
            .Where(rn => rn.LoopRunId == runId && rn.LoopNodeId == loopNodeId && rn.Status == LoopRunNodeStatus.Running)
            .OrderByDescending(rn => rn.CreatedAt)
            .Select(rn => (Guid?)rn.Id)
            .FirstOrDefaultAsync();
        if (visitId is null) return;
        await _db.LoopRunNodes
            .Where(rn => rn.Id == visitId)
            .ExecuteUpdateAsync(s => s.SetProperty(rn => rn.AiSessionId, sessionId));
    }

    public async Task ClearSteeringNoteAsync(Guid runId)
        => await _db.LoopRuns
            .Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.SteeringNote, (string?)null));

    public async Task SetHumanFeedbackReasonAsync(Guid runId, string? reason)
    {
        reason = reason is null ? null : AppDbContext.WithoutNul(reason);
        var at = DateTime.UtcNow;
        await _db.LoopRuns
            .Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.HumanFeedbackReason, reason).SetProperty(r => r.UpdatedAt, at));
        if (_db.ChangeTracker.Entries<LoopRun>().FirstOrDefault(e => e.Entity.Id == runId) is { } tracked)
        {
            SetUnchanged(tracked.Property(r => r.HumanFeedbackReason), reason);
            SetUnchanged(tracked.Property(r => r.UpdatedAt), at);
        }
    }

    public async Task MarkEndedAsync(Guid runId, LoopRunStatus status, DateTime completedAt, string? humanFeedbackReason)
    {
        humanFeedbackReason = humanFeedbackReason is null ? null : AppDbContext.WithoutNul(humanFeedbackReason);
        var at = DateTime.UtcNow;
        await _db.LoopRuns
            .Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, status)
                .SetProperty(r => r.CompletedAt, completedAt)
                .SetProperty(r => r.HumanFeedbackReason, humanFeedbackReason)
                .SetProperty(r => r.UpdatedAt, at));
        if (_db.ChangeTracker.Entries<LoopRun>().FirstOrDefault(e => e.Entity.Id == runId) is { } tracked)
        {
            SetUnchanged(tracked.Property(r => r.Status), status);
            SetUnchanged(tracked.Property(r => r.CompletedAt), completedAt);
            SetUnchanged(tracked.Property(r => r.HumanFeedbackReason), humanFeedbackReason);
            SetUnchanged(tracked.Property(r => r.UpdatedAt), at);
        }
    }

    public async Task<bool> SetRetainAsync(Guid runId, bool retain)
    {
        var at = DateTime.UtcNow;
        var set = await _db.LoopRuns
            .Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Retain, retain).SetProperty(r => r.UpdatedAt, at));
        if (_db.ChangeTracker.Entries<LoopRun>().FirstOrDefault(e => e.Entity.Id == runId) is { } tracked)
        {
            SetUnchanged(tracked.Property(r => r.Retain), retain);
            SetUnchanged(tracked.Property(r => r.UpdatedAt), at);
        }
        return set > 0;
    }

    public async Task<bool> ClearLocalGitStateAsync(Guid runId)
    {
        var at = DateTime.UtcNow;
        var cleared = await _db.LoopRuns
            .Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.WorktreePath, (string?)null)
                .SetProperty(r => r.BranchName, (string?)null)
                .SetProperty(r => r.UpdatedAt, at));
        if (_db.ChangeTracker.Entries<LoopRun>().FirstOrDefault(e => e.Entity.Id == runId) is { } tracked)
        {
            SetUnchanged(tracked.Property(r => r.WorktreePath), null);
            SetUnchanged(tracked.Property(r => r.BranchName), null);
            SetUnchanged(tracked.Property(r => r.UpdatedAt), at);
        }
        return cleared > 0;
    }

    public async Task SetPendingBranchNameAsync(Guid runId, string? branchName)
    {
        branchName = branchName is null ? null : AppDbContext.WithoutNul(branchName);
        var at = DateTime.UtcNow;
        await _db.LoopRuns
            .Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.PendingBranchName, branchName).SetProperty(r => r.UpdatedAt, at));
        if (_db.ChangeTracker.Entries<LoopRun>().FirstOrDefault(e => e.Entity.Id == runId) is { } tracked)
        {
            SetUnchanged(tracked.Property(r => r.PendingBranchName), branchName);
            SetUnchanged(tracked.Property(r => r.UpdatedAt), at);
        }
    }

    public async Task RecordBranchRenameAsync(Guid runId, string? newBranchName, string note)
    {
        newBranchName = newBranchName is null ? null : AppDbContext.WithoutNul(newBranchName);
        note = AppDbContext.WithoutNul(note);
        var at = DateTime.UtcNow;
        await _db.LoopRuns
            .Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.BranchName, r => newBranchName ?? r.BranchName)
                .SetProperty(r => r.PendingBranchName, (string?)null)
                .SetProperty(r => r.BranchRenameNote, note)
                .SetProperty(r => r.UpdatedAt, at));
        if (_db.ChangeTracker.Entries<LoopRun>().FirstOrDefault(e => e.Entity.Id == runId) is { } tracked)
        {
            if (newBranchName is not null)
                SetUnchanged(tracked.Property(r => r.BranchName), newBranchName);
            SetUnchanged(tracked.Property(r => r.PendingBranchName), null);
            SetUnchanged(tracked.Property(r => r.BranchRenameNote), note);
            SetUnchanged(tracked.Property(r => r.UpdatedAt), at);
        }
    }

    public async Task<bool> UnderRunLockAsync(Guid runId, Func<Task> body)
    {
        await using var tx = await _db.Database.BeginTransactionAsync();
        if (!await RunRowLock.TakeAsync(_db, runId)) return false;
        await body();
        await tx.CommitAsync();
        return true;
    }

    public async Task<bool> TryChangeRunAsync(LoopRun run, Func<LoopRun, bool> stillValid, Action<LoopRun> change)
    {
        var changed = false;
        await UnderRunLockAsync(run.Id, async () =>
        {
            await ReloadAsync(run);
            if (!stillValid(run)) return;
            change(run);
            await _db.SaveChangesAsync();
            changed = true;
        });
        return changed;
    }

    private static void SetUnchanged<T>(PropertyEntry<LoopRun, T> property, T value)
    {
        property.CurrentValue = value;
        property.OriginalValue = value;
        property.IsModified = false;
    }

    public async Task SetPrCommentLedgerAsync(Guid runId, string? json)
        => await _db.LoopRuns
            .Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.PrCommentLedger, json));

    public async Task<string?> GetPrCommentLedgerAsync(Guid runId)
        => await _db.LoopRuns
            .AsNoTracking()
            .Where(r => r.Id == runId)
            .Select(r => r.PrCommentLedger)
            .FirstOrDefaultAsync();

    public async Task<bool> TrySetPrCommentLedgerAsync(Guid runId, string? expected, string? json)
    {
        var rows = expected is null
            ? await _db.LoopRuns
                .Where(r => r.Id == runId && r.PrCommentLedger == null)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.PrCommentLedger, json))
            : await _db.LoopRuns
                .Where(r => r.Id == runId && r.PrCommentLedger == expected)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.PrCommentLedger, json));
        return rows > 0;
    }

    public async Task<string?> GetPrCommentQueueAsync(Guid runId)
        // No tracking: a caller re-reading inside one scope must see the row as
        // it is now, not the copy the change tracker already handed it.
        => await _db.LoopRuns
            .AsNoTracking()
            .Where(r => r.Id == runId)
            .Select(r => r.PrCommentQueue)
            .FirstOrDefaultAsync();

    public async Task<bool> TrySetPrCommentQueueAsync(Guid runId, string? expected, string? json)
    {
        // Null is its own branch because SQL never matches a parameter against
        // NULL with '='; the two shapes have to be written separately.
        var rows = expected is null
            ? await _db.LoopRuns
                .Where(r => r.Id == runId && r.PrCommentQueue == null)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.PrCommentQueue, json))
            : await _db.LoopRuns
                .Where(r => r.Id == runId && r.PrCommentQueue == expected)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.PrCommentQueue, json));
        return rows > 0;
    }

    public async Task<bool> TrySetPrAutoMergeAsync(Guid runId, PrAutoMerge? expected, PrAutoMerge? next, string? error = null, string? attemptHead = null)
    {
        error = error is null ? null : AppDbContext.WithoutNul(error);
        if (error is { Length: > 1024 })
            error = error[..1024];
        var target = expected is null
            ? _db.LoopRuns.Where(r => r.Id == runId && r.PrAutoMerge == null)
            : _db.LoopRuns.Where(r => r.Id == runId && r.PrAutoMerge == expected);
        if (next == PrAutoMerge.IldMerging)
            target = target.Where(r => r.Status == LoopRunStatus.WaitingHuman
                && r.HumanFeedbackReason == HumanFeedbackReasons.PrAwaitingMerge);
        var rows = attemptHead is null
            ? await target.ExecuteUpdateAsync(s => s.SetProperty(r => r.PrAutoMerge, next).SetProperty(r => r.PrAutoMergeError, error))
            : await target.ExecuteUpdateAsync(s => s
                .SetProperty(r => r.PrAutoMerge, next)
                .SetProperty(r => r.PrAutoMergeError, error)
                .SetProperty(r => r.PrMergeAttemptHead, attemptHead));
        return rows > 0;
    }

    public async Task RecordPrPushAsync(Guid runId, string? pushedCommit)
        => await _db.LoopRuns
            .Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.PrSnapshot, (string?)null)
                .SetProperty(r => r.PrPushedCommit, pushedCommit));

    public async Task<bool> TryRecordPrPollAsync(Guid runId, Guid prNodeId, string? prSnapshot, string? prPolledEdgeStates)
    {
        var now = DateTime.UtcNow;
        var rows = await _db.LoopRuns
            .Where(r => r.Id == runId
                && r.Status == LoopRunStatus.WaitingHuman
                && r.HumanFeedbackReason == HumanFeedbackReasons.PrAwaitingMerge
                && r.CurrentNodeId == prNodeId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.PrSnapshot, prSnapshot)
                .SetProperty(r => r.PrPolledEdgeStates, prPolledEdgeStates)
                .SetProperty(r => r.UpdatedAt, now));
        if (rows == 0)
            return false;
        KeepTrackedInStep(runId, e =>
        {
            Settle(e.Property(r => r.PrSnapshot), prSnapshot);
            Settle(e.Property(r => r.PrPolledEdgeStates), prPolledEdgeStates);
            Settle(e.Property(r => r.UpdatedAt), now);
        });
        return true;
    }

    public async Task SetPrMergedAsync(Guid runId)
    {
        var now = DateTime.UtcNow;
        await _db.LoopRuns
            .Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.IsPrMerged, true)
                .SetProperty(r => r.UpdatedAt, now));
        KeepTrackedInStep(runId, e =>
        {
            Settle(e.Property(r => r.IsPrMerged), true);
            Settle(e.Property(r => r.UpdatedAt), now);
        });
    }

    // A targeted update bypasses the change tracker. If this scope holds the run tracked, bring it in
    // line with what was written and mark the values clean, so a later SaveChanges has nothing stale
    // to write for these columns.
    private void KeepTrackedInStep(Guid runId, Action<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<LoopRun>> settle)
    {
        var entry = _db.ChangeTracker.Entries<LoopRun>().FirstOrDefault(e => e.Entity.Id == runId);
        if (entry is not null)
            settle(entry);
    }

    private static void Settle<T>(Microsoft.EntityFrameworkCore.ChangeTracking.PropertyEntry<LoopRun, T> property, T value)
    {
        property.CurrentValue = value;
        property.OriginalValue = value;
        property.IsModified = false;
    }

    public async Task ClearPrPushedCommitAsync(Guid runId, string expected)
        => await _db.LoopRuns
            .Where(r => r.Id == runId && r.PrPushedCommit == expected)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.PrPushedCommit, (string?)null));

    public async Task CreateRunNodeAsync(LoopRunNode runNode)
    {
        _db.LoopRunNodes.Add(runNode);
        await _db.SaveChangesAsync();
    }

    public async Task UpdateRunNodeAsync(LoopRunNode runNode)
    {
        // Same rationale as UpdateRunAsync: avoid DbSet.Update graph
        // traversal which would drag a navigation-linked LoopRun into the
        // new context as Modified and clobber it on save.
        var entry = _db.Entry(runNode);
        if (entry.State == EntityState.Detached)
            _db.LoopRunNodes.Attach(runNode);
        _db.Entry(runNode).State = EntityState.Modified;
        await _db.SaveChangesAsync();
    }

    public async Task DeleteRunNodeAsync(Guid runNodeId)
    {
        var existing = await _db.LoopRunNodes.FindAsync(runNodeId);
        if (existing == null) return;
        _db.LoopRunNodes.Remove(existing);
        await _db.SaveChangesAsync();
    }

    public async Task<IReadOnlyList<LoopRunNode>> InterruptRunningNodesAsync(Guid runId)
    {
        var running = await _db.LoopRunNodes
            .Where(rn => rn.LoopRunId == runId && rn.Status == LoopRunNodeStatus.Running)
            .ToListAsync();
        if (running.Count == 0) return running;
        var now = DateTime.UtcNow;
        foreach (var rn in running)
        {
            rn.Status = LoopRunNodeStatus.Interrupted;
            rn.CompletedAt = now;
        }
        await _db.SaveChangesAsync();
        return running;
    }

    public async Task<LoopNode?> GetStartNodeAsync(Guid versionId)
        => await _db.LoopNodes.FirstOrDefaultAsync(n => n.LoopTemplateVersionId == versionId && n.NodeType == NodeType.Start);

    public async Task<IReadOnlyList<LoopNode>> GetNodesForVersionAsync(Guid versionId)
        => await _db.LoopNodes.Where(n => n.LoopTemplateVersionId == versionId).ToListAsync();

    public async Task<IReadOnlyList<LoopNodeEdge>> GetEdgesForNodeIdsAsync(IReadOnlyList<Guid> nodeIds)
        => await _db.LoopNodeEdges.Where(e => nodeIds.Contains(e.SourceNodeId)).ToListAsync();

    public Task<bool> HasFailureEdgeAsync(Guid nodeId)
        => _db.LoopNodeEdges.AnyAsync(e => e.SourceNodeId == nodeId && e.EdgeType == EdgeType.OnFailure);

    public async Task<LoopNodeEdge?> GetEdgeAsync(Guid edgeId)
        => await _db.LoopNodeEdges.FindAsync(edgeId).AsTask();

    public async Task<IReadOnlyList<Guid>> GetFailedRunIdsAsync()
        => await _db.LoopRuns
            .Where(r => r.Status == LoopRunStatus.Failed)
            .Select(r => r.Id)
            .ToListAsync();

    public async Task<WorkItemStatusReason?> GetWorkItemStatusReasonAsync(string workItemId)
        => await _db.WorkItemStatusReasons.AsNoTracking().FirstOrDefaultAsync(r => r.WorkItemId == workItemId);

    public async Task<IReadOnlyDictionary<string, WorkItemStatusReason>> GetWorkItemStatusReasonsAsync(IReadOnlyCollection<string> workItemIds)
        => await _db.WorkItemStatusReasons.AsNoTracking()
            .Where(r => workItemIds.Contains(r.WorkItemId))
            .ToDictionaryAsync(r => r.WorkItemId, StringComparer.Ordinal);

    public async Task SetWorkItemStatusReasonAsync(string workItemId, string text)
    {
        text = AppDbContext.WithoutNul(text);
        var at = DateTime.UtcNow;
        if (await UpdateWorkItemStatusReasonAsync(workItemId, text, at)) return;

        var row = new WorkItemStatusReason { WorkItemId = workItemId, Text = text, At = at };
        _db.WorkItemStatusReasons.Add(row);
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Another writer inserted the row first; the later reason wins.
            if (!await UpdateWorkItemStatusReasonAsync(workItemId, text, at)) throw;
        }
        finally
        {
            _db.Entry(row).State = EntityState.Detached;
        }
    }

    private async Task<bool> UpdateWorkItemStatusReasonAsync(string workItemId, string text, DateTime at)
        => await _db.WorkItemStatusReasons
            .Where(r => r.WorkItemId == workItemId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Text, text).SetProperty(r => r.At, at)) > 0;

    public async Task ClearWorkItemStatusReasonAsync(string workItemId)
        => await _db.WorkItemStatusReasons.Where(r => r.WorkItemId == workItemId).ExecuteDeleteAsync();

    public async Task<bool> DeleteAsync(Guid runId)
    {
        try
        {
            return await DeleteOnceAsync(runId);
        }
        catch (DbUpdateConcurrencyException)
        {
            // An analytics clear removed the rollup row this delete was about to update.
            _db.ChangeTracker.Clear();
            return await DeleteOnceAsync(runId);
        }
    }

    private async Task<bool> DeleteOnceAsync(Guid runId)
    {
        var run = await _db.LoopRuns.FirstOrDefaultAsync(r => r.Id == runId);
        if (run == null) return false;
        if (run.Status == LoopRunStatus.Running) return false;

        var eventLogs = await _db.EventLogs
            .Where(e => e.LoopRunId == runId)
            .ToListAsync();

        // Archive this run's analytics into the durable rollup before its rows
        // are cascade-deleted, so token/cost/timing history survives reclaim.
        await ArchiveRunAnalyticsAsync(run, eventLogs);

        if (eventLogs.Count > 0)
            _db.EventLogs.RemoveRange(eventLogs);

        _db.LoopRuns.Remove(run);
        await _db.SaveChangesAsync();
        return true;
    }

    /// <summary>
    /// Fold a soon-to-be-deleted run's metrics into the daily analytics rollup
    /// keyed by (date, template, provider): the run's own figures under its start day
    /// and primary provider, what its agent terminals used under the day it was spent
    /// and the opened agent. Queued on the context and
    /// committed by the caller's <c>SaveChanges</c> alongside the deletion.
    /// </summary>
    private async Task ArchiveRunAnalyticsAsync(LoopRun run, IReadOnlyList<EventLog> eventLogs)
    {
        var nodes = await _db.LoopRunNodes
            .Where(n => n.LoopRunId == run.Id)
            .Select(n => new NodeFact(
                n.StartedAt, n.CompletedAt, n.IncomingEdgeId,
                n.InputTokens ?? 0, n.OutputTokens ?? 0, n.CostUsd ?? 0m, n.AiProvider, n.CheckShimBypasses ?? 0))
            .ToListAsync();

        var edgeIds = nodes.Where(n => n.IncomingEdgeId.HasValue).Select(n => n.IncomingEdgeId!.Value).Distinct().ToList();
        var edges = edgeIds.Count == 0
            ? new Dictionary<Guid, EdgeInfo>()
            : await _db.LoopNodeEdges
                .Where(e => edgeIds.Contains(e.Id))
                .ToDictionaryAsync(e => e.Id, e => new EdgeInfo(e.EdgeType, e.Name));

        var template = await _db.LoopTemplateVersions
            .Where(v => v.Id == run.LoopTemplateVersionId)
            .Select(v => new { v.LoopTemplateId, v.LoopTemplate.Name })
            .FirstOrDefaultAsync();

        var feedback = eventLogs
            .Where(e => e.EventType == EventType.HumanFeedbackRequested || e.EventType == EventType.HumanFeedbackReceived)
            .Select(e => new FeedbackFact(e.EventType, e.Id, e.Timestamp))
            .ToList();

        var contribution = RunAnalyticsAggregator.BuildContribution(
            template?.LoopTemplateId ?? Guid.Empty,
            template?.Name ?? "(deleted template)",
            run.Status,
            run.StartedAt ?? run.CreatedAt,
            nodes,
            edges,
            feedback);

        var terminal = await _db.AgentTerminalUsages
            .Where(u => u.LoopRunId == run.Id)
            .Select(u => new TerminalFact(u.Day, u.AgentName, u.InputTokens, u.OutputTokens, u.CostUsd ?? 0m))
            .ToListAsync();

        // Grouped first: a bucket added here is not found by a query until it is saved.
        var contributions = RunAnalyticsAggregator
            .BuildTerminalContributions(contribution.TemplateId, contribution.TemplateName, terminal)
            .Prepend(contribution)
            .GroupBy(c => (c.BucketDate, c.AiProvider));
        foreach (var group in contributions)
        {
            var metrics = new AnalyticsMetrics();
            foreach (var part in group) metrics.Add(part.Metrics);
            await AddToBucketAsync(group.First() with { Metrics = metrics });
        }
    }

    private async Task AddToBucketAsync(RunContribution contribution)
    {
        var bucket = await _db.LoopRunAnalyticsBuckets.FirstOrDefaultAsync(b =>
            b.BucketDate == contribution.BucketDate
            && b.LoopTemplateId == contribution.TemplateId
            && b.AiProvider == contribution.AiProvider);

        if (bucket is null)
        {
            bucket = new LoopRunAnalyticsBucket
            {
                Id = Guid.NewGuid(),
                BucketDate = contribution.BucketDate,
                LoopTemplateId = contribution.TemplateId,
                TemplateName = contribution.TemplateName,
                AiProvider = contribution.AiProvider,
            };
            _db.LoopRunAnalyticsBuckets.Add(bucket);
        }

        var m = contribution.Metrics;
        bucket.TemplateName = contribution.TemplateName;
        bucket.RunCount += m.RunCount;
        bucket.CompletedRuns += m.CompletedRuns;
        bucket.FailedRuns += m.FailedRuns;
        bucket.CancelledRuns += m.CancelledRuns;
        bucket.NodeCount += m.NodeCount;
        bucket.TotalNodeSeconds += m.TotalNodeSeconds;
        bucket.OnFailureRoutings += m.OnFailureRoutings;
        bucket.RejectRoutings += m.RejectRoutings;
        bucket.FeedbackCount += m.FeedbackCount;
        bucket.TotalFeedbackSeconds += m.TotalFeedbackSeconds;
        bucket.TotalInputTokens += m.TotalInputTokens;
        bucket.TotalOutputTokens += m.TotalOutputTokens;
        bucket.TotalCostUsd += m.TotalCostUsd;
        bucket.CheckShimBypasses += m.CheckShimBypasses;
    }
}
