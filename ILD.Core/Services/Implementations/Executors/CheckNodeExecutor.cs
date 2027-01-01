using System.Text.Json;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations.Executors;

/// <summary>
/// Runs the named checks (every check not on demand when none is named) at the worktree as it is now, through the check service,
/// and waits until each has a result there: passed, failed, or could not be run. Before it starts, it kills a check
/// still running at an older tree and cancels the repeats an agent queued, since neither gives the result it needs;
/// attempts that finished at the current tree count. It takes <c>on_success</c> when every check passed, with the summary
/// of the checks and the flaky tests and changed definitions as warnings; a warning alone never fails the node, nor does
/// a repository that defines no checks. Otherwise it takes <c>on_failure</c>, its output only the checks that failed,
/// each with the end of its log. A result stored for the tree is reused, so a loop that comes back with nothing changed
/// does not run the suites again; and when the same checks fail again at the same trees as at this node's last visit that ended,
/// it stops for a person instead of sending the run round again with the same input.
/// </summary>
public sealed class CheckNodeExecutor : INodeExecutor
{
    /// <summary>How often the node starts the checks again for one still without a result at the current tree (the tree moved under it) before a person is asked. One the check service gave up on is not started again.</summary>
    internal const int MaxRounds = 3;

    /// <summary>How the output of the stop for checks failing unchanged starts: by it the stop is known again once a person has answered and the run's reason is cleared.</summary>
    private const string FailingUnchangedOpening = "The same checks (";

    public NodeType NodeType => NodeType.Check;

    public async IAsyncEnumerable<NodeOutcome> ExecuteAsync(NodeExecutionContext ctx)
    {
        // Re-entry after a person answered the stop below: the answer routes, and nothing is run again.
        if (ctx.Run.ExternalActionResult is not null)
        {
            var answer = ctx.Run.ExternalActionResult;
            if (ctx.Run.ExternalActionResultType == ExternalActionResultType.Reject)
                answer = await WithStoppedReportAsync(ctx, answer);
            yield return NodeOutcome.FromExternalAction(
                answer, ctx.Run.ExternalActionResultType, ctx.Run.ExternalActionEdgeName, "Rejected");
            yield break;
        }

        var input = ctx.Run.PreviousNodeOutput;
        yield return new NodeOutcome.NodeStarting(input);

        var checks = ctx.Services.GetRequiredService<IRunChecks>();
        var logger = ctx.Services.GetRequiredService<ILogger<CheckNodeExecutor>>();
        var ct = ctx.CancellationToken;
        var (names, onlyOnDemand, error) = await ChooseAsync(checks, ctx, ct);
        if (error is not null)
        {
            yield return new NodeOutcome.Fail(EdgeType.OnFailure, error);
            yield break;
        }

        // A repository with no checks has nothing to fail: the loop goes on, and the output says so.
        if (names.Count == 0)
        {
            yield return new NodeOutcome.Success(EdgeType.OnSuccess, onlyOnDemand
                ? "Every check in ild.config.json is on demand, and this node names none."
                : CheckNodeResults.Summary([]));
            yield break;
        }

        var previous = await PreviousVisitAsync(ctx, logger);
        IReadOnlyList<CheckNodeResult> results = [];
        List<Guid> ids = [];
        List<string> givenUp = [];
        for (var round = 1; round <= MaxRounds; round++)
        {
            await ClearAsync(checks, ctx.Run.Id, names, ct);
            var (starts, startError) = await StartAsync(checks, ctx.Run.Id, names, ct);
            await CheckRequest.From(CheckRequest.Node, starts).RecordAsync(
                ctx.Services.GetRequiredService<IEventLogService>(), ctx.Run.Id, ctx.Node.Id, logger);
            ids = starts.Select(s => s.Executions[^1].Id).ToList();
            // What was started is waited for even when a later check could not start: it runs on, and its result is part of the answer.
            await checks.WaitUntilAsync(ctx.Run.Id, rows => !ids.Any(id => IsPending(rows, id)), null, ctx.Services.GetRequiredService<TimeProvider>(), ct);

            if (startError is not null)
            {
                var (started, startedError) = await ReadAsync(checks, ctx.Run.Id, names.Take(ids.Count).ToList(), ct);
                var output = startedError is not null ? $"{startError}\n\n{Unreadable(startedError)}"
                    : started is { Count: > 0 } ? $"{startError}\n\n{CheckNodeResults.Summary(started)}"
                    : startError;
                yield return new NodeOutcome.Fail(EdgeType.OnFailure, startError, output);
                yield break;
            }

            var (read, readError) = await ReadAsync(checks, ctx.Run.Id, names, ct);
            if (read is null)
            {
                yield return new NodeOutcome.Fail(EdgeType.OnFailure, Unreadable(readError!));
                yield break;
            }
            results = read;
            givenUp = await GivenUpAsync(checks, ctx.Run.Id, ids, results, ct);
            if (givenUp.Count > 0 || results.All(r => r.IsSettled))
                break;
        }

        // Asked before the results are judged: with the tree back where the check last ran, a given-up check reads as settled.
        if (givenUp.Count > 0)
        {
            var errors = await ErrorsAsync(checks, ctx.Run.Id, ids, ct);
            yield return new NodeOutcome.WaitingAction(
                HumanFeedbackReasons.ChecksWithoutResult,
                $"No result for {string.Join(", ", givenUp)}: files kept changing while each ran, so none was started again.\n\n{CheckNodeResults.Summary(results)}{errors}");
            yield break;
        }

        // Neither a pass nor a failure: whatever keeps the tree moving is not something the loop can fix.
        if (!results.All(r => r.IsSettled))
        {
            var unsettled = string.Join(", ", results.Where(r => !r.IsSettled).Select(r => $"{r.Check} ({r.Status})"));
            var errors = await ErrorsAsync(checks, ctx.Run.Id, ids, ct);
            yield return new NodeOutcome.WaitingAction(
                HumanFeedbackReasons.ChecksWithoutResult,
                $"No result for {unsettled} after starting the checks {MaxRounds} times: files kept changing while they ran.\n\n{CheckNodeResults.Summary(results)}{errors}");
            yield break;
        }

        if (results.All(r => r.IsPassed))
        {
            yield return new NodeOutcome.Success(EdgeType.OnSuccess, CheckNodeResults.Summary(results));
            yield break;
        }

        var report = await CheckNodeResults.FailureReportAsync(results, id => checks.ReadLogAsync(ctx.Run.Id, id, ct));
        if (previous is not null && await FailsAsBeforeAsync(checks, ctx.Run.Id, previous, results, ct))
        {
            var failing = string.Join(", ", results.Where(r => !r.IsPassed).Select(r => r.Check));
            yield return new NodeOutcome.WaitingAction(
                HumanFeedbackReasons.ChecksFailingUnchanged,
                $"{FailingUnchangedOpening}{failing}) failed again and no file has changed since the last time, so another round would end the same way. You decide how the run goes on.\n\n{report}");
            yield break;
        }
        yield return new NodeOutcome.Fail(EdgeType.OnFailure, "The checks did not all pass.", report);
    }

    /// <summary>
    /// The note a person sent on along <c>on_failure</c>, followed by the report this visit stopped with when the same checks
    /// failed unchanged: the next node has the failure to work on, not only the note.
    /// </summary>
    private static async Task<string> WithStoppedReportAsync(NodeExecutionContext ctx, string note)
    {
        var nodes = await ctx.Services.GetRequiredService<ILoopRunStore>().GetRunNodesAsync(ctx.Run.Id);
        return ParkedNode.WaitingVisit(nodes, ctx.Node.Id)?.Output is { } stopped && stopped.StartsWith(FailingUnchangedOpening, StringComparison.Ordinal)
            ? $"{note}\n\n{stopped}"
            : note;
    }

    /// <summary>The checks without a pass or a failure that the check service gave up on because the worktree kept changing.</summary>
    private static async Task<List<string>> GivenUpAsync(
        IRunChecks checks, Guid runId, List<Guid> ids, IReadOnlyList<CheckNodeResult> results, CancellationToken ct)
    {
        var rows = (await checks.ListAsync(runId, ct: ct)).ToDictionary(e => e.Id);
        var gaveUp = ids.Select(id => Holder(rows, id)).Where(e => e?.TreeKeptChanging == true)
            .Select(e => e!.Check).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return results
            .Where(r => r.Status is not (CheckNodeResult.Passed or CheckNodeResult.Failed) && gaveUp.Contains(r.Check))
            .Select(r => r.Check).ToList();
    }

    /// <summary>Why each of the executions that ended without a result did, as a block to put after the summary; empty when none says.</summary>
    private static async Task<string> ErrorsAsync(IRunChecks checks, Guid runId, List<Guid> ids, CancellationToken ct)
    {
        var rows = (await checks.ListAsync(runId, ct: ct)).ToDictionary(e => e.Id);
        var errors = ids.Select(id => Holder(rows, id)?.Error).Where(e => e is not null).ToList();
        return errors.Count == 0 ? string.Empty : $"\n\n{string.Join("\n", errors)}";
    }

    /// <summary>Kills each check running at a tree the worktree no longer holds and cancels the repeats queued for it: neither can give its result at the current tree.</summary>
    private static async Task ClearAsync(IRunChecks checks, Guid runId, List<string> names, CancellationToken ct)
    {
        foreach (var name in names)
        {
            await checks.CancelRepeatsAsync(runId, name);
            // A check that cannot be hashed or read says why when it is started.
            try { await checks.CancelStaleAsync(runId, name, ct); }
            catch (CheckUnavailableException) { }
        }
    }

    /// <summary>
    /// The last request this node made at an earlier visit that ended, read before this visit makes any; null when there is none
    /// or it cannot be read. A visit cut off before its end (by a restart, say) is run again and is not an earlier one.
    /// </summary>
    private static async Task<CheckRequest?> PreviousVisitAsync(NodeExecutionContext ctx, ILogger logger)
    {
        var events = await ctx.Services.GetRequiredService<IEventLogStore>().GetByRunIdAfterAsync(
            ctx.Run.Id, 0, long.MaxValue,
            [EventType.NodeStarted, EventType.ChecksRequested, EventType.NodeCompleted, EventType.NodeFailed, EventType.HumanFeedbackRequested]);
        EventLog? pending = null, last = null;
        foreach (var e in events.Where(e => e.NodeId == ctx.Node.Id).OrderBy(e => e.Id))
        {
            if (e.EventType == EventType.NodeStarted)
                pending = null;
            else if (e.EventType == EventType.ChecksRequested)
                pending = e;
            else
                last = pending ?? last;
        }
        if (last is null)
            return null;
        try
        {
            var request = CheckRequest.Parse(last.Data);
            return request.Source == CheckRequest.Node ? request : null;
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "The checks requested in event {EventId} of run {RunId} could not be read", last.Id, ctx.Run.Id);
            return null;
        }
    }

    /// <summary>
    /// True when the earlier visit's request ran the same checks at the same trees as <paramref name="results"/> hold now and
    /// the same of them failed there: nothing the run did since changed the answer.
    /// </summary>
    private static async Task<bool> FailsAsBeforeAsync(
        IRunChecks checks, Guid runId, CheckRequest previous, IReadOnlyList<CheckNodeResult> results, CancellationToken ct)
    {
        if (previous.Checks.Count != results.Count)
            return false;
        var rows = (await checks.ListAsync(runId, ct: ct)).ToDictionary(e => e.Id);
        foreach (var result in results)
        {
            var entry = previous.Checks.FirstOrDefault(c => string.Equals(c.Check, result.Check, StringComparison.OrdinalIgnoreCase));
            if (entry is null || entry.TreeHash != result.TreeHash || entry.ExecutionIds.Count == 0)
                return false;
            var failedThen = Holder(rows, entry.ExecutionIds[^1]) is { } row && CheckNodeResults.StatusOf(row) is CheckNodeResult.Failed or CheckNodeResult.Errored;
            if (failedThen != !result.IsPassed)
                return false;
        }
        return true;
    }

    /// <summary>The execution holding the result of <paramref name="id"/>: itself, or the one it was passed over for.</summary>
    private static CheckExecution? Holder(IReadOnlyDictionary<Guid, CheckExecution> rows, Guid id)
    {
        for (var hops = 0; hops <= rows.Count && rows.TryGetValue(id, out var row); hops++)
        {
            if (row.SupersededById is not { } holder)
                return row;
            id = holder;
        }
        return null;
    }

    /// <summary>The checks the node names, or else every one that is not on demand; <c>OnlyOnDemand</c> when that leaves none of some.</summary>
    private static async Task<(List<string> Names, bool OnlyOnDemand, string? Error)> ChooseAsync(IRunChecks checks, NodeExecutionContext ctx, CancellationToken ct)
    {
        var (defined, error) = await ListDefinedAsync(checks, ctx.Run.Id, ct);
        if (error is not null)
            return ([], false, error);
        var wanted = NodeConfig.Parse<NodeConfig.Check>(ctx.Node.Config).Checks?
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
        var names = defined.Select(d => d.Name).ToList();
        if (wanted.Count == 0)
        {
            var all = defined.Where(d => !d.OnDemand).Select(d => d.Name).ToList();
            return (all, all.Count == 0 && names.Count > 0, null);
        }

        var missing = wanted.Where(w => !names.Contains(w, StringComparer.OrdinalIgnoreCase)).ToList();
        if (missing.Count > 0)
            return ([], false, $"Check {string.Join(", ", missing.Select(m => $"'{m}'"))} is not defined in ild.config.json. It defines: {DefinedCheck.Listed(defined)}.");
        // The names as the repository spells them.
        return (wanted.Select(w => names.First(d => string.Equals(d, w, StringComparison.OrdinalIgnoreCase))).ToList(), false, null);
    }

    private static async Task<(IReadOnlyList<DefinedCheck> Checks, string? Error)> ListDefinedAsync(IRunChecks checks, Guid runId, CancellationToken ct)
    {
        try { return (await checks.ListChecksAsync(runId, ct), null); }
        catch (CheckUnavailableException ex) { return ([], ex.Message); }
    }

    /// <summary>Starts every check without waiting, up to the first that cannot start.</summary>
    private static async Task<(List<CheckStart> Starts, string? Error)> StartAsync(IRunChecks checks, Guid runId, List<string> names, CancellationToken ct)
    {
        var starts = new List<CheckStart>();
        try
        {
            foreach (var name in names)
                starts.Add(await checks.StartAsync(runId, name, 0, ct));
            return (starts, null);
        }
        catch (CheckUnavailableException ex)
        {
            return (starts, ex.Message);
        }
    }

    /// <summary>The results at the current tree, or null and why when they cannot be read.</summary>
    private static async Task<(IReadOnlyList<CheckNodeResult>? Results, string? Error)> ReadAsync(
        IRunChecks checks, Guid runId, List<string> names, CancellationToken ct)
    {
        try { return (await CheckNodeResults.ReadAsync(checks, runId, names, ct), null); }
        catch (CheckUnavailableException ex) { return (null, ex.Message); }
    }

    private static string Unreadable(string reason) => $"The results of the checks could not be read: {reason}";

    /// <summary>Still queued or running. An execution passed over for one that holds its tree's result is pending through that one.</summary>
    private static bool IsPending(IReadOnlyDictionary<Guid, CheckExecution> rows, Guid id)
        => rows.TryGetValue(id, out var row)
           && (row.State is CheckExecutionState.Queued or CheckExecutionState.Running
               || (row.SupersededById is { } holder && IsPending(rows, holder)));
}
