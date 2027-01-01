using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace ILD.Api.Services;

/// <summary>One check execution as an agent reads it: the state, how the attempts at its tree did, and the end of its log.</summary>
public sealed record CheckReport(
    Guid ExecutionId,
    string Check,
    string State,
    string TreeHash,
    bool? Cached,
    string? Attempts,
    int? ExitCode,
    IReadOnlyList<string>? FailedTests,
    IReadOnlyList<string>? FlakyTests,
    string? ReportError,
    string? Error,
    int ElapsedSeconds,
    int LineCount,
    string Tail,
    string? Note);

/// <summary>What <c>run_checks</c> and <c>wait_for_checks</c> answer: the checks that ended since the cursor and those still going, and the cursor to pass next.</summary>
public sealed record CheckWaitResult(string Cursor, bool AllDone, int WaitedSeconds, IReadOnlyList<CheckReport> Checks, string? Hint);

public sealed record CheckLogPage(Guid ExecutionId, string Check, string State, int TotalLines, int FirstLine, int LastLine, bool HasMore, string Text);

public sealed record CheckLogMatch(int Line, string Text, string Context);

public sealed record CheckLogSearch(Guid ExecutionId, string Check, string State, int TotalLines, int Matches, bool Truncated, IReadOnlyList<CheckLogMatch> Found);

public sealed record CheckTreeRef(string Ref, string TreeHash);

public sealed record CheckComparisonReport(string Check, CheckTreeRef From, CheckTreeRef To, CheckComparison Comparison);

/// <summary>An agent's request names something that does not exist or cannot be done; the message is for the agent.</summary>
public sealed class CheckRequestException(string message, bool notFound = false) : Exception(message)
{
    public bool NotFound { get; } = notFound;
}

/// <summary>
/// Answers the agent's check tools over <see cref="IRunChecks"/>: starting and waiting (a long-poll that returns progress
/// and a cursor rather than making the agent sleep), reading and searching a log by line, comparing trees.
/// </summary>
public sealed class CheckReports(IRunChecks checks, IEventLogService events, ILogger<CheckReports> logger, TimeProvider time)
{
    public const int MaxWaitSeconds = 300;
    public const int DefaultWaitSeconds = 240;
    public const int MaxRepeat = 20;
    public const int MaxIds = 20;
    public const int TailLines = 20;
    public const int DefaultLogLines = 200;
    public const int MaxLogLines = 1000;
    public const int MaxLineChars = 2000;
    public const int MaxContext = 20;
    public const int MaxMatchesLimit = 200;

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    public async Task<CheckWaitResult> RunAsync(
        Guid runId, IReadOnlyList<string>? names, bool wait, int waitSeconds, int repeat, CancellationToken ct, bool fromCommand = false)
    {
        RequireWait(waitSeconds);
        if (repeat is < 0 or > MaxRepeat)
            throw new CheckRequestException($"repeat must be between 0 and {MaxRepeat}.");
        if (repeat > 0 && names is not { Count: > 0 })
            throw new CheckRequestException(
                "repeat needs the checks to repeat named in checks, for example checks: [\"frontend\"], repeat: 5. Repeat only the check whose flaky test you are chasing: repeating every check runs the slow ones many times over for nothing.");
        var defined = await checks.ListChecksAsync(runId, ct);
        if (defined.Count == 0)
            throw new CheckRequestException("ild.config.json defines no checks.");
        var chosen = names is { Count: > 0 }
            ? names.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : defined.Where(d => !d.OnDemand).Select(d => d.Name).ToList();
        if (chosen.Count == 0)
            throw new CheckRequestException($"Every check is on demand, so name the ones to run in checks. It defines: {DefinedCheck.Listed(defined)}.");

        // Every name is validated before anything starts.
        foreach (var name in chosen)
            if (!defined.Any(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new CheckRequestException($"Check '{name}' is not defined in ild.config.json. It defines: {DefinedCheck.Listed(defined)}.");

        var started = new List<CheckStart>();
        try
        {
            foreach (var name in chosen)
                started.Add(await checks.StartAsync(runId, name, repeat, ct));
        }
        finally
        {
            await CheckRequest.From(fromCommand ? CheckRequest.Command : CheckRequest.Agent, started).RecordAsync(events, runId, null, logger);
        }
        var ids = started.Select(s => s.Executions[^1].Id).ToList();
        var cached = started.ToDictionary(s => s.Executions[^1].Id, s => s.Cached);
        return await WaitCoreAsync(runId, ids, null, wait ? waitSeconds : 0, untilAll: true, cached, ct);
    }

    public Task<CheckWaitResult> WaitAsync(Guid runId, IReadOnlyList<Guid> ids, string? since, int waitSeconds, CancellationToken ct)
    {
        RequireWait(waitSeconds);
        var distinct = ids.Distinct().ToList();
        if (distinct.Count is 0 or > MaxIds)
            throw new CheckRequestException($"executionIds must name 1 to {MaxIds} executions, comma separated.");
        return WaitCoreAsync(runId, distinct, since is null ? null : DecodeCursor(since), waitSeconds, untilAll: false, null, ct);
    }

    private async Task<CheckWaitResult> WaitCoreAsync(
        Guid runId, IReadOnlyList<Guid> ids, HashSet<Guid>? seen, int waitSeconds, bool untilAll, Dictionary<Guid, bool>? cached, CancellationToken ct)
    {
        var started = time.GetUtcNow();
        Standing Read(IReadOnlyDictionary<Guid, CheckExecution> rows)
        {
            var current = ids.Select(id => new Tracked(id, rows.GetValueOrDefault(id))).ToList();
            var pending = current.Where(c => c.Row is { State: CheckExecutionState.Queued or CheckExecutionState.Running }).ToList();
            var ended = current.Where(c => !pending.Contains(c) && seen?.Contains(c.Id) != true).ToList();
            return new Standing(current, pending, ended);
        }

        var rows = await checks.WaitUntilAsync(runId, r =>
        {
            var (_, pending, ended) = Read(r);
            return untilAll ? pending.Count == 0 : ended.Count > 0 || pending.Count == 0;
        }, TimeSpan.FromSeconds(waitSeconds), time, ct);

        var (current, pending, ended) = Read(rows);
        var reports = new List<CheckReport>();
        foreach (var (id, row) in ended.Concat(pending))
            reports.Add(row is null ? Unknown(id) : await ReportAsync(runId, Superseding(row, rows), cached?.GetValueOrDefault(id), ct));
        var cursor = EncodeCursor(current.Where(c => pending.All(p => p.Id != c.Id)).Select(c => c.Id).Concat(seen ?? []));
        return new CheckWaitResult(
            cursor, pending.Count == 0, (int)(time.GetUtcNow() - started).TotalSeconds, reports,
            pending.Count == 0 ? null
                : "Not finished (each check above is queued or running, with elapsedSeconds): a check can take many minutes, so call wait_for_checks again with this cursor and the same executionIds, as many times as it takes. Do not run the tests yourself, sleep or poll the log.");
    }

    private readonly record struct Tracked(Guid Id, CheckExecution? Row);

    /// <summary>The executions waited for, those of them still queued or running, and those that ended and were not reported before.</summary>
    private sealed record Standing(List<Tracked> Current, List<Tracked> Pending, List<Tracked> Ended);

    private static void RequireWait(int waitSeconds)
    {
        if (waitSeconds is < 0 or > MaxWaitSeconds)
            throw new CheckRequestException($"waitSeconds must be between 0 and {MaxWaitSeconds}.");
    }

    private static CheckReport Unknown(Guid id)
        => new(id, string.Empty, "unknown", string.Empty, null, null, null, null, null, null, null, 0, 0, string.Empty,
            "No such execution in this run: the id is wrong. list_tested_checks shows the executions there are.");

    /// <summary>
    /// An execution that was not run because its tree already had a result stands for the execution that holds it,
    /// followed through any holder that was itself passed over; one whose holder is not in <paramref name="rows"/> stands for itself.
    /// </summary>
    public static CheckExecution Superseding(CheckExecution row, IReadOnlyDictionary<Guid, CheckExecution> rows)
    {
        var seen = new HashSet<Guid> { row.Id };
        while (row.SupersededById is { } holder && rows.TryGetValue(holder, out var earlier) && seen.Add(earlier.Id))
            row = earlier;
        return row;
    }

    private async Task<CheckReport> ReportAsync(Guid runId, CheckExecution row, bool? cached, CancellationToken ct)
    {
        var lines = Lines(await checks.ReadLogAsync(runId, row.Id, ct));
        var finished = row.State is CheckExecutionState.Passed or CheckExecutionState.Failed;
        CheckSummary? summary = finished ? await checks.GetSummaryAsync(runId, row.Check, row.TreeHash, ct) : null;
        var end = row.EndedAt ?? time.GetUtcNow().UtcDateTime;
        // A check that could not be run (a bad cwd, a worktree that never held still) ends Cancelled with the reason.
        var status = CheckNodeResults.StatusOf(row);
        var errored = status == "error";
        return new CheckReport(
            row.Id, row.Check, status, row.TreeHash, cached,
            summary is { Attempts: > 0 } ? summary.Description : null,
            row.ExitCode,
            summary is null ? null : CheckNodeResults.FailedTests(summary),
            summary is null ? null : CheckNodeResults.FlakyTests(summary),
            row.ReportError,
            row.Error,
            (int)Math.Max(0, (end - row.StartedAt).TotalSeconds),
            lines.Count,
            Numbered(lines, Math.Max(1, lines.Count - TailLines + 1), lines.Count),
            errored ? "The check could not be run; error says why. Fix that and call run_checks again." : null);
    }

    /// <param name="raw">The lines as the check printed them, whole and without numbers, for a reader that passes the log on (the <c>ild-check</c> shim), who needs lines whose numbers hold while the check runs, so a running one is read to the end of its head; not the numbered, clipped lines an agent reads.</param>
    public async Task<CheckLogPage> LogAsync(Guid runId, Guid executionId, int? tail, int? offset, int? limit, CancellationToken ct, bool raw = false)
    {
        if (tail is not null && (offset is not null || limit is not null))
            throw new CheckRequestException("Give either tail, or offset and limit.");
        var (row, lines) = await ReadAsync(runId, executionId, ct, head: raw);
        int first, count;
        if (offset is null && limit is null)
        {
            count = Math.Clamp(tail ?? DefaultLogLines, 1, MaxLogLines);
            first = Math.Max(1, lines.Count - count + 1);
        }
        else
        {
            first = offset ?? 1;
            if (first < 1) throw new CheckRequestException("offset is the first line number to return and starts at 1.");
            count = Math.Clamp(limit ?? DefaultLogLines, 1, MaxLogLines);
        }
        var last = Math.Min(lines.Count, first + count - 1);
        return new CheckLogPage(row.Id, row.Check, CheckNodeResults.StatusOf(row), lines.Count, first, last, last < lines.Count, raw ? string.Join('\n', lines.Skip(first - 1).Take(Math.Max(0, last - first + 1))) : Numbered(lines, first, last));
    }

    public async Task<CheckLogSearch> SearchAsync(Guid runId, Guid executionId, string? pattern, int context, int maxMatches, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(pattern))
            throw new CheckRequestException("pattern is required.");
        if (context is < 0 or > MaxContext)
            throw new CheckRequestException($"context must be between 0 and {MaxContext}.");
        if (maxMatches is < 1 or > MaxMatchesLimit)
            throw new CheckRequestException($"maxMatches must be between 1 and {MaxMatchesLimit}.");
        Regex regex;
        try { regex = new Regex(pattern, RegexOptions.CultureInvariant, RegexTimeout); }
        catch (ArgumentException ex) { throw new CheckRequestException($"pattern is not a valid regular expression: {ex.Message}"); }

        var (row, lines) = await ReadAsync(runId, executionId, ct);
        var found = new List<CheckLogMatch>();
        var matches = 0;
        try
        {
            for (var i = 0; i < lines.Count; i++)
            {
                if (!regex.IsMatch(lines[i])) continue;
                matches++;
                if (found.Count >= maxMatches) continue;
                found.Add(new CheckLogMatch(i + 1, Clip(lines[i]), Numbered(lines, Math.Max(1, i + 1 - context), Math.Min(lines.Count, i + 1 + context), mark: i + 1)));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            throw new CheckRequestException("pattern took too long to match; use a simpler expression.");
        }
        return new CheckLogSearch(row.Id, row.Check, CheckNodeResults.StatusOf(row), lines.Count, matches, matches > found.Count, found);
    }

    public async Task<CheckComparisonReport> CompareAsync(Guid runId, string check, string from, string to, CancellationToken ct)
    {
        var defined = await checks.ListChecksAsync(runId, ct);
        var name = defined.FirstOrDefault(d => string.Equals(d.Name, check, StringComparison.OrdinalIgnoreCase))?.Name
            ?? throw new CheckRequestException($"Check '{check}' is not defined in ild.config.json. It defines: {DefinedCheck.Listed(defined)}.");
        var left = new CheckTreeRef(from, await ResolveAsync(runId, name, from, ct));
        var right = new CheckTreeRef(to, await ResolveAsync(runId, name, to, ct));
        try
        {
            return new CheckComparisonReport(name, left, right, await checks.CompareAsync(runId, name, left.TreeHash, right.TreeHash, ct));
        }
        catch (CheckNotTestedException ex)
        {
            var tip = from == "base" || to == "base"
                ? " \"base\" only finds a tree this run has already tested: ILD does not check out the base branch itself. To have a base result, run the check before changing anything (or while the worktree matches the base again). list_tested_checks shows the trees that were tested."
                : " list_tested_checks shows the trees this run has tested.";
            throw new CheckRequestException(ex.Message + tip);
        }
    }

    private async Task<string> ResolveAsync(Guid runId, string check, string tree, CancellationToken ct)
    {
        try
        {
            return tree switch
            {
                "current" => await checks.CurrentTreeHashAsync(runId, check, ct),
                "base" => await checks.BaseTreeHashAsync(runId, check, ct),
                _ => string.IsNullOrWhiteSpace(tree) ? throw new CheckRequestException("from and to are required: a tree hash, \"current\" or \"base\".") : tree.Trim(),
            };
        }
        catch (CheckUnavailableException ex)
        {
            throw new CheckRequestException($"Could not resolve \"{tree}\": {ex.Message}");
        }
    }

    public Task<IReadOnlyList<CheckTestedTree>> TestedAsync(Guid runId, string? check, CancellationToken ct)
        => checks.ListTestedAsync(runId, check, ct);

    private async Task<(CheckExecution Row, List<string> Lines)> ReadAsync(Guid runId, Guid executionId, CancellationToken ct, bool head = false)
    {
        var row = (await checks.ListAsync(runId, ct: ct)).FirstOrDefault(e => e.Id == executionId)
            ?? throw new CheckRequestException($"Execution {executionId} is not an execution of this run.", notFound: true);
        return (row, Lines(head ? await checks.ReadLogHeadAsync(runId, executionId, ct) : await checks.ReadLogAsync(runId, executionId, ct)));
    }

    /// <summary>A log's lines as the check printed them: without the carriage returns, and without the empty line after the last newline.</summary>
    public static List<string> Lines(string? log)
    {
        if (string.IsNullOrEmpty(log)) return [];
        var lines = log.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    /// <summary>A line cut to <see cref="MaxLineChars"/>, marked with … when it was cut.</summary>
    public static string Clip(string line) => line.Length <= MaxLineChars ? line : line[..MaxLineChars] + "…";

    /// <summary>Lines <paramref name="first"/> to <paramref name="last"/> (1-based), each led by its number; <paramref name="mark"/> flags one with &gt;.</summary>
    private static string Numbered(List<string> lines, int first, int last, int? mark = null)
    {
        var text = new StringBuilder();
        for (var n = first; n <= last && n <= lines.Count; n++)
        {
            if (text.Length > 0) text.Append('\n');
            text.Append(mark is null ? "" : n == mark ? "> " : "  ").Append(n).Append(": ").Append(Clip(lines[n - 1]));
        }
        return text.ToString();
    }

    private static string EncodeCursor(IEnumerable<Guid> done)
        => WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(done.Distinct().ToList()));

    private static HashSet<Guid> DecodeCursor(string cursor)
    {
        try
        {
            return (JsonSerializer.Deserialize<List<Guid>>(WebEncoders.Base64UrlDecode(cursor)) ?? throw new FormatException()).ToHashSet();
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new CheckRequestException("The cursor is not one this server issued; call without 'cursor' to start again.");
        }
    }
}

/// <summary>
/// The body of <c>POST checks/run</c>; everything is optional. <see cref="FromCommand"/> marks a request the check shim makes
/// for a test command the agent typed, so a person sees it as that rather than as a <c>run_checks</c> call.
/// </summary>
public sealed record RunChecksRequest(IReadOnlyList<string>? Checks, bool? Wait, int? WaitSeconds, int? Repeat, bool? FromCommand = null);
