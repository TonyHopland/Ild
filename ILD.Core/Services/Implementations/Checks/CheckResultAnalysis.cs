using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Core.Services.Implementations.Checks;

/// <summary>How a test did across the attempts at one tree and definition hash that ran it.</summary>
public enum CheckTestStatus
{
    /// <summary>Passed in every attempt that ran it.</summary>
    Passing,
    /// <summary>Failed in every attempt that ran it.</summary>
    Failing,
    /// <summary>Passed in some attempts and failed in others.</summary>
    Flaky,
}

/// <summary>One test across the attempts: <see cref="Ran"/> attempts ran it (a skip is not a run), <see cref="Failed"/> of them failed it.</summary>
public sealed record CheckTestSummary(string Name, CheckTestStatus Status, int Ran, int Failed)
{
    /// <summary>For example <c>failed 1/5</c>.</summary>
    public string Description => $"failed {Failed}/{Ran}";
}

/// <summary>
/// The attempts at one key: <see cref="PassedAttempts"/> of <see cref="Attempts"/> passed. <see cref="Tests"/> holds the
/// tests that ran, by name; in a summary of <c>ICheckExecutionStore.ListSummarizedAsync</c> only those that failed in at
/// least one attempt. <see cref="Passed"/>, <see cref="Failed"/> and <see cref="Skipped"/> count every result of the
/// latest finished attempt, whatever <see cref="Tests"/> holds, so tests that share a name count each.
/// </summary>
public sealed record CheckSummary(int Attempts, int PassedAttempts, IReadOnlyList<CheckTestSummary> Tests, int Passed = 0, int Failed = 0, int Skipped = 0)
{
    /// <summary>Every result of the latest finished attempt.</summary>
    public int Total => Passed + Failed + Skipped;

    /// <summary>Tests that passed in some attempts and failed in others.</summary>
    public int Flaky => Tests.Count(t => t.Status == CheckTestStatus.Flaky);

    /// <summary>For example <c>passed 4/5</c>.</summary>
    public string Description => $"passed {PassedAttempts}/{Attempts}";
}

/// <summary>What changed between two trees for one check. Each list holds test names.</summary>
public sealed record CheckComparison(
    IReadOnlyList<string> NewlyFailing,
    IReadOnlyList<string> NewlyPassing,
    IReadOnlyList<string> FailingInBoth,
    IReadOnlyList<string> FlakyInEither);

/// <summary>Flaky detection and comparison over the stored attempts. Pure: it reads only what it is given.</summary>
public static class CheckResultAnalysis
{
    /// <summary>
    /// The summary of executions at one (check, tree hash, definition hash) with their <see cref="CheckExecution.TestResults"/>.
    /// The counts are the latest execution's columns, or its results where it has none.
    /// Only Passed and Failed executions count. A test that appears twice in one attempt fails that attempt if any of them failed.
    /// </summary>
    public static CheckSummary Summarize(IEnumerable<CheckExecution> executions)
    {
        var finished = executions.Where(e => e.State is CheckExecutionState.Passed or CheckExecutionState.Failed).ToList();
        var ran = new Dictionary<string, (int Ran, int Failed)>(StringComparer.Ordinal);
        foreach (var execution in finished)
        {
            foreach (var test in execution.TestResults.Where(t => t.Outcome != CheckTestOutcome.Skipped).GroupBy(t => t.Name))
            {
                var failed = test.Any(t => t.Outcome == CheckTestOutcome.Failed);
                var (r, f) = ran.GetValueOrDefault(test.Key);
                ran[test.Key] = (r + 1, f + (failed ? 1 : 0));
            }
        }

        var tests = ran
            .Select(e => new CheckTestSummary(
                e.Key,
                e.Value.Failed == 0 ? CheckTestStatus.Passing : e.Value.Failed == e.Value.Ran ? CheckTestStatus.Failing : CheckTestStatus.Flaky,
                e.Value.Ran,
                e.Value.Failed))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();
        var latest = finished.OrderByDescending(e => e.EndedAt).ThenByDescending(e => e.Attempt).FirstOrDefault();
        int Count(int? stored, CheckTestOutcome outcome) => stored ?? latest?.TestResults.Count(t => t.Outcome == outcome) ?? 0;
        return new CheckSummary(
            finished.Count,
            finished.Count(e => e.State == CheckExecutionState.Passed),
            tests,
            Count(latest?.PassedTests, CheckTestOutcome.Passed),
            Count(latest?.FailedTests, CheckTestOutcome.Failed),
            Count(latest?.SkippedTests, CheckTestOutcome.Skipped));
    }

    /// <summary>The summary of the finished executions among those at one (check, tree hash), at the latest definition.</summary>
    public static CheckSummary SummarizeLatestDefinition(IEnumerable<CheckExecution> executions)
        => Summarize(AtLatestDefinition(executions
            .Where(e => e.State is CheckExecutionState.Passed or CheckExecutionState.Failed)
            .OrderBy(e => e.DefinitionHash, StringComparer.Ordinal).ThenBy(e => e.Attempt)
            .ToList()));

    /// <summary>The executions at the definition hash of the latest finished one: attempts at an older definition of the check are not attempts at this one.</summary>
    internal static List<CheckExecution> AtLatestDefinition(IReadOnlyList<CheckExecution> executions)
    {
        var latest = executions.OrderByDescending(e => e.EndedAt).FirstOrDefault()?.DefinitionHash;
        return executions.Where(e => e.DefinitionHash == latest).ToList();
    }

    /// <summary>
    /// Whether the change from <paramref name="from"/> to <paramref name="to"/> broke tests or was already red. A flaky
    /// test in either lands only in <see cref="CheckComparison.FlakyInEither"/>, since it is not failing at that tree.
    /// </summary>
    public static CheckComparison Compare(CheckSummary from, CheckSummary to)
    {
        var before = from.Tests.ToDictionary(t => t.Name, t => t.Status);
        var after = to.Tests.ToDictionary(t => t.Name, t => t.Status);
        CheckTestStatus? Before(string name) => before.TryGetValue(name, out var s) ? s : null;

        var flaky = before.Concat(after).Where(e => e.Value == CheckTestStatus.Flaky).Select(e => e.Key).Distinct().ToHashSet();
        var failingNow = after.Where(e => e.Value == CheckTestStatus.Failing).Select(e => e.Key).Where(n => !flaky.Contains(n)).ToList();
        return new CheckComparison(
            Sorted(failingNow.Where(n => Before(n) != CheckTestStatus.Failing)),
            Sorted(after.Where(e => e.Value == CheckTestStatus.Passing && Before(e.Key) == CheckTestStatus.Failing).Select(e => e.Key)),
            Sorted(failingNow.Where(n => Before(n) == CheckTestStatus.Failing)),
            Sorted(flaky));
    }

    private static IReadOnlyList<string> Sorted(IEnumerable<string> names) => names.Order(StringComparer.Ordinal).ToList();
}
