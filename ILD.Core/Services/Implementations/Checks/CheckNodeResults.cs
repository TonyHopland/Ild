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
public sealed record CheckNodeResult(
    string Check, string Status, string TreeHash, string Attempts,
    IReadOnlyList<string> FailedTests, IReadOnlyList<string> FlakyTests, bool DefinitionChanged)
{
    public const string Passed = "passed";

    public bool IsPassed => Status == Passed;

    /// <summary>It ran to the end and did not pass: something to fix, as opposed to one that has no result yet.</summary>
    public bool IsRed => Status is "failed" or "error" or "cancelled";

    /// <summary>What a person sees before merging: flaky tests and a definition that differs from the base's.</summary>
    public IReadOnlyList<string> Warnings
    {
        get
        {
            var warnings = new List<string>();
            if (FlakyTests.Count > 0)
                warnings.Add($"flaky tests: {string.Join(", ", FlakyTests)}");
            if (DefinitionChanged)
                warnings.Add(DefinitionChangedWarning);
            return warnings;
        }
    }

    public const string DefinitionChangedWarning = "definition changed in this branch";
}

/// <summary>Reads the checks' results at the current tree from <see cref="IRunChecks"/> and says them as text, in one place for the node, the prompts and the API.</summary>
public static class CheckNodeResults
{
    private const int MaxListed = 20;

    /// <summary>What a <c>{{Checks.*}}</c> placeholder renders when the results could not be read.</summary>
    public const string Unavailable = "check results unavailable: they could not be read";

    /// <summary>
    /// The result of each of <paramref name="names"/> (every check when null) at the tree the worktree holds now, whatever
    /// ran there before. Nothing is run: a check with no result there is <see cref="CheckResultFields.NotRun"/>.
    /// </summary>
    public static async Task<IReadOnlyList<CheckNodeResult>> ReadAsync(
        IRunChecks checks, Guid runId, IReadOnlyList<string>? names = null, CancellationToken ct = default)
    {
        var results = new List<CheckNodeResult>();
        foreach (var name in names ?? await checks.ListChecksAsync(runId, ct))
        {
            var tree = await checks.CurrentTreeHashAsync(runId, name, ct);
            var latest = (await checks.ListAsync(runId, name, ct))
                .Where(e => e.TreeHash == tree && e.SupersededById is null)
                .OrderByDescending(e => e.StartedAt)
                .FirstOrDefault();
            var changed = await checks.DefinitionChangedAsync(runId, name, ct);
            if (latest is null)
            {
                results.Add(new CheckNodeResult(name, CheckResultFields.NotRun, tree, "", [], [], changed));
                continue;
            }

            var summary = await checks.GetSummaryAsync(runId, name, tree, ct);
            results.Add(new CheckNodeResult(
                name, StatusOf(latest), tree,
                summary.Attempts > 0 ? summary.Description : "",
                summary.Tests.Where(t => t.Status == CheckTestStatus.Failing).Select(t => t.Name).ToList(),
                summary.Tests.Where(t => t.Status == CheckTestStatus.Flaky).Select(t => $"{t.Name} ({t.Description})").ToList(),
                changed));
        }
        return results;
    }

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
        {
            var detail = string.Join(", ", new[] { r.Attempts, $"tree {Short(r.TreeHash)}" }.Where(d => d.Length > 0));
            lines.Add($"- {r.Check}: {r.Status} ({detail})");
            if (r.FailedTests.Count > 0)
                lines.Add($"  Failed tests: {Listed(r.FailedTests)}");
            if (r.FlakyTests.Count > 0)
                lines.Add($"  Flaky tests: {Listed(r.FlakyTests)}");
            if (r.DefinitionChanged)
                lines.Add($"  Warning: {CheckNodeResult.DefinitionChangedWarning}");
        }
        return string.Join("\n", lines);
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
            return string.Equals(field, CheckResultFields.Status, StringComparison.OrdinalIgnoreCase) ? Overall(results) : Summary(results);

        var r = results.FirstOrDefault(x => string.Equals(x.Check, check, StringComparison.OrdinalIgnoreCase));
        if (r is null)
            return $"check '{check}' is not defined";
        return field.ToLowerInvariant() switch
        {
            "status" => r.Status,
            "treehash" => r.TreeHash,
            "attempts" => r.Attempts,
            "failedtests" => r.FailedTests.Count == 0 ? "none" : Listed(r.FailedTests),
            "flakytests" => r.FlakyTests.Count == 0 ? "none" : Listed(r.FlakyTests),
            _ => r.DefinitionChanged ? "yes" : "no",
        };
    }

    private static string Short(string treeHash) => treeHash.Length > 12 ? treeHash[..12] : treeHash;

    private static string Listed(IReadOnlyList<string> tests)
        => tests.Count <= MaxListed
            ? string.Join(", ", tests)
            : $"{string.Join(", ", tests.Take(MaxListed))} and {tests.Count - MaxListed} more";
}
