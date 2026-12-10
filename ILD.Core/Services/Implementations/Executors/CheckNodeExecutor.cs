using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations.Executors;

/// <summary>
/// Runs the named checks (every check when none is named) at the worktree as it is now, through the check service,
/// and waits for them. It takes <c>on_success</c> when every check passed and <c>on_failure</c> otherwise; either way
/// its output is the summary of the checks at the current tree, with the flaky tests and changed definitions as
/// warnings. A warning alone never fails the node, nor does a repository that defines no checks. A result stored for the tree is reused, so a loop that comes back
/// with nothing changed does not run the suites again.
/// </summary>
public sealed class CheckNodeExecutor : INodeExecutor
{
    public NodeType NodeType => NodeType.Check;

    public async IAsyncEnumerable<NodeOutcome> ExecuteAsync(NodeExecutionContext ctx)
    {
        var input = ctx.Run.PreviousNodeOutput;
        yield return new NodeOutcome.NodeStarting(input);

        var checks = ctx.Services.GetRequiredService<IRunChecks>();
        var ct = ctx.CancellationToken;
        var (names, error) = await ChooseAsync(checks, ctx, ct);
        if (error is not null)
        {
            yield return new NodeOutcome.Fail(EdgeType.OnFailure, error);
            yield break;
        }

        // A repository with no checks has nothing to fail: the loop goes on, and the output says so.
        if (names.Count == 0)
        {
            yield return new NodeOutcome.Success(EdgeType.OnSuccess, CheckNodeResults.Summary([]));
            yield break;
        }

        var (starts, startError) = await StartAsync(checks, ctx.Run.Id, names, ct);
        await CheckRequest.From(CheckRequest.Node, starts).RecordAsync(
            ctx.Services.GetRequiredService<IEventLogService>(), ctx.Run.Id, ctx.Node.Id,
            ctx.Services.GetRequiredService<ILogger<CheckNodeExecutor>>());
        var ids = starts.Select(s => s.Executions[^1].Id).ToList();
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

        var (results, readError) = await ReadAsync(checks, ctx.Run.Id, names, ct);
        if (results is null)
        {
            yield return new NodeOutcome.Fail(EdgeType.OnFailure, Unreadable(readError!));
            yield break;
        }

        var summary = CheckNodeResults.Summary(results);
        if (results.All(r => r.IsPassed))
            yield return new NodeOutcome.Success(EdgeType.OnSuccess, summary);
        else
            yield return new NodeOutcome.Fail(EdgeType.OnFailure, "The checks did not all pass.", summary);
    }

    private static async Task<(List<string> Names, string? Error)> ChooseAsync(IRunChecks checks, NodeExecutionContext ctx, CancellationToken ct)
    {
        var defined = await ListDefinedAsync(checks, ctx.Run.Id, ct);
        if (defined.Error is not null)
            return ([], defined.Error);
        var wanted = NodeConfig.Parse<NodeConfig.Check>(ctx.Node.Config).Checks?
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
        if (wanted.Count == 0)
            return (defined.Names.ToList(), null);

        var missing = wanted.Where(w => !defined.Names.Contains(w, StringComparer.OrdinalIgnoreCase)).ToList();
        if (missing.Count > 0)
            return ([], $"Check {string.Join(", ", missing.Select(m => $"'{m}'"))} is not defined in ild.config.json. It defines: {string.Join(", ", defined.Names)}.");
        // The names as the repository spells them.
        return (wanted.Select(w => defined.Names.First(d => string.Equals(d, w, StringComparison.OrdinalIgnoreCase))).ToList(), null);
    }

    private static async Task<(IReadOnlyList<string> Names, string? Error)> ListDefinedAsync(IRunChecks checks, Guid runId, CancellationToken ct)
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
