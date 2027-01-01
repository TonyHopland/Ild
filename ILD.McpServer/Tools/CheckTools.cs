using System.ComponentModel;
using ModelContextProtocol.Server;

namespace ILD.McpServer.Tools;

/// <summary>
/// A run running, waiting for, reading and comparing its repository's checks (the test suites in <c>ild.config.json</c>)
/// through ILD instead of running the test commands itself. ILD keeps each result by the exact tree it ran at, so a
/// repeat of an unchanged tree is answered from the store, and a wait returns progress rather than making the agent
/// sleep. Run-only: the checks belong to a run's worktree.
///
/// Drift warning: these shapes must stay in lockstep with the agent-API endpoints
/// (<c>AgentChecksController</c>, <c>api/v1/agent/checks/...</c>) they call.
/// </summary>
[McpServerToolType]
[RunOnly]
public sealed class CheckTools
{
    private readonly IldClient _ild;

    public CheckTools(IldClient ild) { _ild = ild; }

    [McpServerTool(Name = "run_checks")]
    [Description("Run the repository's checks (its test suites, defined in ild.config.json) at the tree your worktree holds now, through ILD. A check with a preview gets a throwaway copy of that preview profile started and removed for it: a copy that does not start is state error with its log. Use this and the other check tools instead of running test commands yourself: ILD stores every result by the exact contents of the worktree, so a check that already ran at this tree is returned at once (cached: true) and nothing runs again, one already running is joined, and the result is what ILD recorded. Defaults to every check that is not on demand. Answers per check {executionId, state, treeHash, cached, attempts (\"passed 4/5\"), exitCode, failedTests, flakyTests, reportError, error, elapsedSeconds, lineCount, tail}, where tail is the last 20 numbered log lines and failedTests and flakyTests come from the check's test report when it declares one. state is queued, running, passed, failed, cancelled, or error: error means the check gave no result, with the reason in error: it could not be run (a bad working directory, a worktree that kept changing), or it was killed or lost the connection to the run before it ended. After a lost connection call run_checks again; otherwise fix the cause first (a killed check is often out of memory) rather than calling it again unchanged. With wait (the default) it blocks until every check ends or waitSeconds pass (default 240, at most 300). A check can take many minutes: to wait for a long one, call wait_for_checks with the cursor and waitSeconds up to 300, as many times as it takes; each answer shows every check as queued, running (elapsedSeconds since it started) or ended with its report. Do not run the tests yourself, sleep, poll or set a timer. With wait=false it returns at once. repeat: N runs N more attempts at the same tree, one after another, to expose a flaky test: it is reported in flakyTests with how often it failed. repeat needs checks: name only the check you are chasing a flaky test in (checks: [\"frontend\"], repeat: 5); repeat without checks is refused. The repeats stop when the worktree moves to another tree (a commit or an edit), and a Check node cancels any still queued, keeping the attempts that finished. Read a full log with get_check_log or search_check_log.")]
    public Task<string> RunChecks(
        [Description("Names of the checks to run, as defined in ild.config.json. Default: every check that is not on demand; an on-demand one runs only when named here.")] string[]? checks = null,
        [Description("Wait until the checks end (default true). false returns at once with the execution ids; follow them with wait_for_checks.")] bool wait = true,
        [Description("How long to wait, 0 to 300 seconds. Default 240. The wait ending early is not a failure: see allDone.")] int? waitSeconds = null,
        [Description("Run this many more attempts at the same tree after the first (0 to 20), for a flaky test. Only with checks naming the checks to repeat. Default 0.")] int? repeat = null,
        CancellationToken ct = default)
        => _ild.PostJsonAsync("api/v1/agent/checks/run", new { checks, wait, waitSeconds, repeat }, ct);

    [McpServerTool(Name = "wait_for_checks", ReadOnly = true)]
    [Description("Wait for checks you started to end, instead of sleeping, polling or setting a timer: use this whenever a check is still running. Long-polls until one of the given executions finishes, then answers {cursor, allDone, waitedSeconds, checks, hint} with the report of each execution that finished since the cursor and the progress of those still running (state, elapsedSeconds, lineCount, and the last 20 log lines as tail). When waitSeconds pass first it answers the same with only progress; if allDone is false, call this again with the same executionIds and the cursor it gave, so nothing finished in between is missed. Each report has the shape run_checks describes; a state of error means the check could not be run, with the reason in error. A check can take many minutes (one queued behind another waits longer): keep calling this with the cursor and waitSeconds up to 300 until allDone is true, rather than running the tests yourself. Lower waitSeconds if your client cuts a long call off; the cursor is unaffected.")]
    public Task<string> WaitForChecks(
        [Description("The executionIds to wait for, 1 to 20, as returned by run_checks.")] string[] executionIds,
        [Description("The cursor of the last answer; leave out the first time.")] string? cursor = null,
        [Description("How long to wait for one to finish, 0 to 300. Default 240.")] int? waitSeconds = null,
        CancellationToken ct = default)
    {
        var query = $"ids={Uri.EscapeDataString(string.Join(',', executionIds))}";
        if (!string.IsNullOrEmpty(cursor))
            query += $"&since={Uri.EscapeDataString(cursor)}";
        if (waitSeconds is { } wait)
            query += $"&waitSeconds={wait}";
        return _ild.GetRawAsync($"api/v1/agent/checks/wait?{query}", ct);
    }

    [McpServerTool(Name = "get_check_log", ReadOnly = true)]
    [Description("Read the output of a check execution of this run, with line numbers: the last lines (tail) or a page (offset and limit). Works while the check is still running, and for any execution this run has stored. Answers {executionId, check, state, totalLines, firstLine, lastLine, hasMore, text}. With neither tail nor offset it returns the last 200 lines. To find something in a long log use search_check_log rather than reading it all.")]
    public Task<string> GetCheckLog(
        [Description("The execution id, from run_checks, wait_for_checks or list_tested_checks.")] string executionId,
        [Description("Return the last N lines (1 to 1000). Not with offset or limit.")] int? tail = null,
        [Description("The line number to start at, from 1, to read a page.")] int? offset = null,
        [Description("How many lines to return from offset (1 to 1000, default 200).")] int? limit = null,
        CancellationToken ct = default)
    {
        var query = new List<string>();
        if (tail is { } t) query.Add($"tail={t}");
        if (offset is { } o) query.Add($"offset={o}");
        if (limit is { } l) query.Add($"limit={l}");
        return _ild.GetRawAsync($"api/v1/agent/checks/executions/{Uri.EscapeDataString(executionId)}/log{(query.Count > 0 ? "?" + string.Join('&', query) : "")}", ct);
    }

    [McpServerTool(Name = "search_check_log", ReadOnly = true)]
    [Description("Search the output of a check execution of this run with a regular expression, and get each matching line with the lines around it and their numbers (matched lines are marked >). Works while the check is still running. Answers {executionId, check, state, totalLines, matches, truncated, found: [{line, text, context}]}; matches counts every match, found holds up to maxMatches of them. Use it to find a failure in a long log, then get_check_log with offset to read around it.")]
    public Task<string> SearchCheckLog(
        [Description("The execution id, from run_checks, wait_for_checks or list_tested_checks.")] string executionId,
        [Description("A regular expression (.NET syntax), matched against each line.")] string pattern,
        [Description("Lines of context before and after each match, 0 to 20. Default 3.")] int? context = null,
        [Description("The most matches to return, 1 to 200. Default 50.")] int? maxMatches = null,
        CancellationToken ct = default)
    {
        var query = $"pattern={Uri.EscapeDataString(pattern)}";
        if (context is { } c) query += $"&context={c}";
        if (maxMatches is { } m) query += $"&maxMatches={m}";
        return _ild.GetRawAsync($"api/v1/agent/checks/executions/{Uri.EscapeDataString(executionId)}/log/search?{query}", ct);
    }

    [McpServerTool(Name = "compare_checks", ReadOnly = true)]
    [Description("Compare how a check's tests did at two trees of this run: which started failing, started passing, fail at both, or are flaky at either. Needs a finished execution of the check with a test report at each tree. from and to are a tree hash (see list_tested_checks), \"current\" (the worktree now) or \"base\" (the tree of origin/<base branch>). \"base\" only matches if this run already ran the check at that tree: ILD does not check out the base branch itself, so it answers an error saying so otherwise; to compare with base later, run the check before changing anything. Answers {check, from, to, comparison: {newlyFailing, newlyPassing, failingInBoth, flakyInEither}}. A test fails at a tree when it failed in every attempt there.")]
    public Task<string> CompareChecks(
        [Description("The check name, as defined in ild.config.json.")] string check,
        [Description("A tree hash, \"current\" or \"base\": where the comparison starts.")] string from,
        [Description("A tree hash, \"current\" or \"base\": where it ends.")] string to,
        CancellationToken ct = default)
        => _ild.GetRawAsync($"api/v1/agent/checks/compare?check={Uri.EscapeDataString(check)}&from={Uri.EscapeDataString(from)}&to={Uri.EscapeDataString(to)}", ct);

    [McpServerTool(Name = "list_tested_checks", ReadOnly = true)]
    [Description("List the trees this run has run its checks at, so you can find an earlier result: per check and tree its treeHash, labels (\"current\" where the tree is what the worktree holds now, \"base\" where it is the tree of origin/<base branch>), the latest execution id and state, how the finished attempts did (\"attempts\", \"passedAttempts\"), and onDemand when run_checks runs it only when named. Use a treeHash with compare_checks and an execution id with get_check_log.")]
    public Task<string> ListTestedChecks(
        [Description("Only this check. Default: every check.")] string? check = null,
        CancellationToken ct = default)
        => _ild.GetRawAsync($"api/v1/agent/checks/tested{(string.IsNullOrEmpty(check) ? "" : $"?check={Uri.EscapeDataString(check)}")}", ct);
}
