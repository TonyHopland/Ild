using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Core.Services.Implementations.Checks;

/// <summary>One check as the Check node and the <c>{{Checks.*}}</c> placeholders report it, at the worktree's current tree.</summary>
/// <param name="Status">passed, failed, error (it could not be run), cancelled, running, queued, or <see cref="CheckResultFields.NotRun"/>.</param>
/// <param name="Attempts">How the attempts at the tree did (<c>passed 4/5</c>); empty when none finished.</param>
/// <param name="FailedTests">Tests that failed in every attempt.</param>
/// <param name="FlakyTests">Tests that passed in some attempts and failed in others, each with how often.</param>
/// <param name="DefinitionChanged">The check's definition differs from the one on the base branch.</param>
/// <param name="DefinitionError">Why the definition could not be compared with the base branch's; null when it could. A warning, never a failure of the node.</param>
/// <param name="AttemptCount">How many attempts finished at the tree.</param>
/// <param name="TestCounts">The test counts of the latest finished attempt; null when its report had no test results.</param>
/// <param name="ExecutionId">The execution the status is of; null when there is none at the tree.</param>
/// <param name="Error">Why that execution could not be run, when it could not.</param>
public sealed record CheckNodeResult(
    string Check, string Status, string TreeHash, string Attempts,
    IReadOnlyList<string> FailedTests, IReadOnlyList<string> FlakyTests, bool DefinitionChanged, string? DefinitionError = null,
    int AttemptCount = 0, CheckTestCounts? TestCounts = null, Guid? ExecutionId = null, string? Error = null, bool OnDemand = false)
{
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string Errored = "error";

    public bool IsPassed => Status == Passed;

    /// <summary>It has a result at the tree: passed, failed, or could not be run. Not running, queued, stopped or never run there.</summary>
    public bool IsSettled => Status is Passed or Failed or Errored;

    /// <summary>It ran to the end and did not pass: something to fix, as opposed to one that has no result yet.</summary>
    public bool IsRed => Status is "failed" or "error" or "cancelled";

    /// <summary>What a person sees before merging: flaky tests and a definition that differs from the base's.</summary>
    public IReadOnlyList<string> Warnings => [.. TestWarnings(FlakyTests), .. DefinitionWarnings];

    /// <summary>The warnings about the tests at a tree: its flaky tests, each with how often it failed.</summary>
    public static IReadOnlyList<string> TestWarnings(IReadOnlyList<string> flakyTests)
        => flakyTests.Count > 0 ? [$"flaky tests: {string.Join(", ", flakyTests)}"] : [];

    /// <summary>The warnings about the check's definition rather than its tests at this tree.</summary>
    public IReadOnlyList<string> DefinitionWarnings
    {
        get
        {
            var warnings = new List<string>();
            if (DefinitionChanged)
                warnings.Add(DefinitionChangedWarning);
            if (DefinitionError is not null)
                warnings.Add(DefinitionErrorWarning(DefinitionError));
            return warnings;
        }
    }

    public const string DefinitionChangedWarning = "definition changed in this branch";

    public static string DefinitionErrorWarning(string reason) => $"definition could not be compared with the base: {reason}";
}

/// <summary>Reads the checks' results at the current tree from <see cref="IRunChecks"/> and says them as text, in one place for the node, the prompts and the API.</summary>
public static class CheckNodeResults
{
    private const int MaxListed = 20;

    /// <summary>What a <c>{{Checks.*}}</c> placeholder renders when the results could not be read.</summary>
    public const string Unavailable = "check results unavailable: they could not be read";

    /// <summary>
    /// The result of each of <paramref name="names"/> (every check when null) at the tree the worktree holds now, whatever
    /// ran there before: its latest attempt there, passing over one that was stopped (cancelled with no reason given),
    /// which holds no result, when an earlier one does. Nothing is run: a check with no attempt there is <see cref="CheckResultFields.NotRun"/>.
    /// A caller that has read the run's executions with <c>ICheckExecutionStore.ListSummarizedAsync</c> passes them as
    /// <paramref name="executions"/>, so they are not read again.
    /// </summary>
    public static async Task<IReadOnlyList<CheckNodeResult>> ReadAsync(
        IRunChecks checks, Guid runId, IReadOnlyList<string>? names = null, CancellationToken ct = default,
        IReadOnlyList<CheckExecution>? executions = null)
    {
        var results = new List<CheckNodeResult>();
        foreach (var (name, tree, changed, definitionError, onDemand) in await checks.ReadCurrentAsync(runId, names, ct))
        {
            var own = executions?.Where(e => e.Check == name) ?? await checks.ListAsync(runId, name, ct);
            var atTree = own
                .Where(e => e.TreeHash == tree && e.SupersededById is null)
                .OrderByDescending(e => e.StartedAt)
                .ToList();
            var latest = atTree.FirstOrDefault(e => !IsStopped(e)) ?? atTree.FirstOrDefault();
            if (latest is null)
            {
                results.Add(new CheckNodeResult(name, CheckResultFields.NotRun, tree, "", [], [], changed, definitionError, OnDemand: onDemand));
                continue;
            }

            var summary = executions is null
                ? await checks.GetSummaryAsync(runId, name, tree, ct)
                : CheckResultAnalysis.SummarizeLatestDefinition(executions.Where(e => e.Check == name && e.TreeHash == tree));
            results.Add(new CheckNodeResult(
                name, StatusOf(latest), tree,
                summary.Attempts > 0 ? summary.Description : "",
                FailedTests(summary),
                FlakyTests(summary),
                changed, definitionError, summary.Attempts, CheckTestCounts.Of(summary), latest.Id, latest.Error, onDemand));
        }
        return results;
    }

    private static bool IsStopped(CheckExecution execution)
        => execution.State == CheckExecutionState.Cancelled && execution.Error is null;

    /// <summary>The tests that failed in every attempt.</summary>
    public static List<string> FailedTests(CheckSummary summary)
        => summary.Tests.Where(t => t.Status == CheckTestStatus.Failing).Select(t => t.Name).ToList();

    /// <summary>The tests that failed in some attempts only, each with how often.</summary>
    public static List<string> FlakyTests(CheckSummary summary)
        => summary.Tests.Where(t => t.Status == CheckTestStatus.Flaky).Select(t => $"{t.Name} ({t.Description})").ToList();

    /// <summary>An execution that ended Cancelled with a reason could not be run at all, which is not the same as being stopped.</summary>
    public static string StatusOf(CheckExecution execution)
        => execution.State == CheckExecutionState.Cancelled && execution.Error is not null
            ? "error"
            : execution.State.ToString().ToLowerInvariant();

    /// <summary><c>passed</c> when every check passed, <c>failed</c> when one is red, otherwise (nothing ran yet) <see cref="CheckResultFields.NotRun"/>.</summary>
    public static string Overall(IReadOnlyList<CheckNodeResult> results)
        => results.Count > 0 && results.All(r => r.IsPassed) ? CheckNodeResult.Passed
            : results.Any(r => r.IsRed) ? "failed"
            : CheckResultFields.NotRun;

    /// <summary>Every check on a line of its own, then its failed and flaky tests and its warning.</summary>
    public static string Summary(IReadOnlyList<CheckNodeResult> results)
    {
        if (results.Count == 0) return "No checks are defined in ild.config.json.";
        var lines = new List<string> { $"Checks: {Overall(results)}" };
        foreach (var r in results)
            lines.AddRange(Lines(r));
        return string.Join("\n", lines);
    }

    /// <summary>The lines of the failed checks only, each with why it could not run or the end of its log, read by <paramref name="readLog"/>.</summary>
    public static async Task<string> FailureReportAsync(IReadOnlyList<CheckNodeResult> results, Func<Guid, Task<string?>> readLog)
    {
        var lines = new List<string> { "Checks: failed" };
        foreach (var r in results.Where(r => r.IsSettled && !r.IsPassed))
        {
            lines.AddRange(Lines(r));
            if (r.Error is not null)
                lines.Add($"  Error: {r.Error}");
            if (r.ExecutionId is not { } id)
                continue;
            var log = await readLog(id);
            if (string.IsNullOrWhiteSpace(log))
            {
                lines.Add("  Log: empty");
                continue;
            }
            var (tail, cut) = Tail(log);
            lines.Add(cut ? $"  Log (last {tail.Count} lines; read the whole log of execution {id} with get_check_log):" : "  Log:");
            lines.AddRange(tail.Select(l => "    " + l));
        }
        return string.Join("\n", lines);
    }

    internal const int LogTailLines = 60;
    internal const int LogTailChars = 6000;

    private static (List<string> Lines, bool Cut) Tail(string log)
    {
        var all = log.TrimEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var tail = new List<string>();
        var chars = 0;
        for (var i = all.Count - 1; i >= 0 && tail.Count < LogTailLines; i--)
        {
            chars += all[i].Length + 1;
            if (chars > LogTailChars && tail.Count > 0) break;
            tail.Insert(0, all[i].Length > LogTailChars ? all[i][^LogTailChars..] : all[i]);
        }
        return (tail, tail.Count < all.Count);
    }

    private static List<string> Lines(CheckNodeResult r)
    {
        var parts = new List<string>();
        if (r.TestCounts is not null) parts.Add(r.TestCounts.Description);
        if (r.AttemptCount > 1) parts.Add($"attempts: {r.Attempts}");
        var detail = string.Join("; ", [.. parts, $"tree {Short(r.TreeHash)}"]);
        var lines = new List<string> { $"- {r.Check}: {r.Status} ({detail})" };
        if (r.FailedTests.Count > 0)
            lines.Add($"  Failed tests: {Listed(r.FailedTests)}");
        if (r.FlakyTests.Count > 0)
            lines.Add($"  Flaky tests: {Listed(r.FlakyTests)}");
        lines.AddRange(r.DefinitionWarnings.Select(w => $"  Warning: {w}"));
        return lines;
    }

    /// <summary>
    /// The text of <paramref name="key"/> (<c>Checks.Status</c>, <c>Checks.Summary</c> or <c>Checks.&lt;check&gt;.&lt;Field&gt;</c>)
    /// over <paramref name="results"/>; null results (they could not be read) render as a visible marker, never as empty text a prompt would read as "nothing to report".
    /// </summary>
    public static string Render(string key, IReadOnlyList<CheckNodeResult>? results)
    {
        if (results is null)
            return Unavailable;
        if (!PromptPlaceholderRegistry.TryCheckPlaceholder(key, out var check, out var field))
            return "";
        if (check is null)
        {
            // These speak of all checks, which leaves the on-demand ones out; one is read by naming it.
            var all = results.Where(x => !x.OnDemand).ToList();
            return string.Equals(field, CheckResultFields.Status, StringComparison.OrdinalIgnoreCase) ? Overall(all) : Summary(all);
        }

        var r = results.FirstOrDefault(x => string.Equals(x.Check, check, StringComparison.OrdinalIgnoreCase));
        if (r is null)
            return $"check '{check}' is not defined";
        return Field(r, field);
    }

    private static string Field(CheckNodeResult r, string field)
    {
        bool Is(string name) => string.Equals(field, name, StringComparison.OrdinalIgnoreCase);
        if (Is(CheckResultFields.Status)) return r.Status;
        if (Is(CheckResultFields.TreeHash)) return r.TreeHash;
        if (Is(CheckResultFields.Attempts)) return r.Attempts;
        if (Is(CheckResultFields.FailedTests)) return r.FailedTests.Count == 0 ? "none" : Listed(r.FailedTests);
        if (Is(CheckResultFields.FlakyTests)) return r.FlakyTests.Count == 0 ? "none" : Listed(r.FlakyTests);
        if (Is(CheckResultFields.DefinitionChanged))
            return r.DefinitionError is not null ? "could not be compared" : r.DefinitionChanged ? "yes" : "no";
        throw new ArgumentOutOfRangeException(nameof(field), field, "Not a field of a check.");
    }

    private static string Short(string treeHash) => treeHash.Length > 12 ? treeHash[..12] : treeHash;

    private static string Listed(IReadOnlyList<string> tests)
        => tests.Count <= MaxListed
            ? string.Join(", ", tests)
            : $"{string.Join(", ", tests.Take(MaxListed))} and {tests.Count - MaxListed} more";
}

/// <summary>
/// The results of the latest finished attempt at a tree, and beside them the tests that are flaky across its attempts.
/// </summary>
public sealed record CheckTestCounts(int Total, int Passed, int Failed, int Flaky, int Skipped)
{
    /// <summary>For example <c>7587 tests: 7580 passed, 2 failed, 5 skipped</c>; failed, flaky and skipped appear only when non-zero.</summary>
    public string Description
    {
        get
        {
            var parts = new List<string> { $"{Passed} passed" };
            if (Failed > 0) parts.Add($"{Failed} failed");
            if (Flaky > 0) parts.Add($"{Flaky} flaky");
            if (Skipped > 0) parts.Add($"{Skipped} skipped");
            return $"{Total} {(Total == 1 ? "test" : "tests")}: {string.Join(", ", parts)}";
        }
    }

    /// <summary>Null when the latest finished attempt reported no test results, so nothing is said about counts.</summary>
    public static CheckTestCounts? Of(CheckSummary summary)
        => summary.Total == 0 ? null : new CheckTestCounts(summary.Total, summary.Passed, summary.Failed, summary.Flaky, summary.Skipped);
}
