using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Core.Services.RunHosts.Local;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>The checks service over a real git repository and real shell commands, with the results in SQLite.</summary>
public class RunChecksTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ild-checks-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _worktree;
    private readonly string _outside;
    private readonly TestDb _db = new();
    private readonly List<Guid> _runs = [];
    private readonly IServiceProvider _services;
    private readonly IServiceCollection _collection;

    public RunChecksTests()
    {
        _worktree = Path.Combine(_root, "worktree");
        _outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(_worktree);
        Directory.CreateDirectory(_outside);

        // Commands count their processes in files outside the worktree, which is the tree under test.
        var checks = new Dictionary<string, object>
        {
            ["all"] = new { command = $"echo out; echo x >> {Quote("all.count")}" },
            ["scoped"] = new { command = $"echo x >> {Quote("scoped.count")}", paths = new[] { "src/**" } },
            ["failing"] = new { command = $"echo x >> {Quote("failing.count")}; echo broken >&2; exit 3" },
            ["gated"] = new { command = $"echo x >> {Quote("gated.count")}; while [ ! -f {Quote("go")} ]; do sleep 0.05; done; echo done" },
            ["hanging"] = new { command = $"echo $$ > {Quote("hanging.pid")}; echo x >> {Quote("hanging.count")}; exec sleep 600" },
            // The subshell exits at once, so the child is in no tree of the check's, and setsid puts it in no group of it either.
            ["serving"] = new { command = $"echo x >> {Quote("serving.count")}; [ -f {Quote("server.pid")} ] && exit 0; (setsid sleep 600 > /dev/null 2>&1 & echo $! > {Quote("server.pid")}); exec sleep 600" },
            ["hangs-after-first"] = new { command = $"n=$(cat {Quote("hangs-after-first.count")} 2>/dev/null | wc -l); echo x >> {Quote("hangs-after-first.count")}; if [ \"$n\" -ge 1 ]; then exec sleep 600; fi" },
            ["changes-once"] = new { command = $"echo x >> {Quote("changes-once.count")}; [ -f changed.txt ] || echo new > changed.txt" },
            ["changes-many"] = new { command = $"n=$(cat {Quote("changes-many.count")} 2>/dev/null | wc -l); echo x >> {Quote("changes-many.count")}; [ $n -eq 0 ] && exec sleep 600; for f in a01 a02 a03 a04 a05 a06 a07 a08 a09 a10 a11 zz; do echo x >> $f.txt; done" },
            ["changes-always"] = new { command = $"echo x >> {Quote("changes-always.count")}; echo $RANDOM >> churn.txt" },
            ["noisy"] = new { command = $"head -c 200 /dev/zero | tr '\\0' A; echo; while [ ! -f {Quote("go")} ]; do sleep 0.05; done; echo END" },
            ["shim-off"] = new { command = $"echo \"shim=$ILD_CHECK_SHIM\" > {Quote("shim-off.txt")}" },
            ["bad-cwd"] = new { command = "true", cwd = "missing" },
            ["chatty"] = new { command = $"for i in 1 2 3 4 5 6 7 8 9 10; do echo \"line $i\"; done; echo \"error: boom\"; while [ ! -f {Quote("go")} ]; do sleep 0.05; done; echo finished" },
            ["flaky"] = new
            {
                command = $"n=$(cat {Quote("flaky.count")} 2>/dev/null | wc -l); echo x >> {Quote("flaky.count")}; mkdir -p ignored; " +
                    "if [ $((n % 2)) -eq 0 ]; then echo '<testsuites><testsuite name=\"s\"><testcase classname=\"c\" name=\"t\"><failure message=\"boom\"/></testcase></testsuite></testsuites>' > ignored/report.xml; exit 1; " +
                    "else echo '<testsuites><testsuite name=\"s\"><testcase classname=\"c\" name=\"t\"/></testsuite></testsuites>' > ignored/report.xml; fi",
                report = new { format = "junit", path = "ignored/report.xml" },
            },
            ["junit-report"] = new { command = $"mkdir -p ignored; cp '{Path.Combine(AppContext.BaseDirectory, "Fixtures", "reports", "vitest-junit.xml")}' ignored/report.xml; exit 1", report = new { format = "junit", path = "ignored/*.xml" } },
            ["no-report"] = new { command = "exit 2", report = new { format = "junit", path = "ignored/report.xml" } },
            ["bad-report"] = new { command = "mkdir -p ignored; echo '<oops' > ignored/report.xml", report = new { format = "junit", path = "ignored/report.xml" } },
        };
        Directory.CreateDirectory(Path.Combine(_worktree, "src"));
        Directory.CreateDirectory(Path.Combine(_worktree, "docs"));
        File.WriteAllText(Path.Combine(_worktree, "src", "code.txt"), "code\n");
        File.WriteAllText(Path.Combine(_worktree, "docs", "readme.txt"), "docs\n");
        File.WriteAllText(Path.Combine(_worktree, ".gitignore"), "ignored/\n");
        File.WriteAllText(Path.Combine(_worktree, PreviewConfigLoader.ConfigFileName), JsonSerializer.Serialize(new { checks }));
        Git("init", "--quiet", "-b", "main");
        Git("add", "-A");
        Git("-c", "user.name=t", "-c", "user.email=t@t", "commit", "--quiet", "-m", "initial");

        var services = new ServiceCollection();
        _collection = services;
        services.AddScoped(_ => _db.OnOwnConnection());
        services.AddScoped<ILoopRunStore, LoopRunStore>();
        services.AddScoped<ICheckExecutionStore, CheckExecutionStore>();
        services.AddSingleton(new Mock<IWorkItemManager>().Object);
        services.AddSingleton(NoPackageFeeds.Resolver);
        services.AddSingleton<IProcessRunner, ProcessRunner>();
        _services = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        foreach (var run in _runs) CheckLogFiles.DeleteForRun(run);
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    private string Quote(string name) => $"'{Path.Combine(_outside, name)}'";

    private void Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _worktree, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, process.StandardError.ReadToEnd());
    }

    private string GitOutput(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _worktree, RedirectStandardOutput = true };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output;
    }

    private Guid NewRun()
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = "WI-" + Guid.NewGuid().ToString("N"),
            LoopTemplateVersionId = version.Id,
            Status = LoopRunStatus.Running,
            RecoveryPolicy = RecoveryPolicy.AutoResume,
            WorktreePath = _worktree,
        };
        _db.Context.LoopTemplates.Add(template);
        _db.Context.LoopTemplateVersions.Add(version);
        _db.Context.LoopRuns.Add(run);
        _db.Context.SaveChanges();
        _runs.Add(run.Id);
        return run.Id;
    }

    private RunChecks Service(int headChars = CheckLog.DefaultHeadChars, int tailChars = CheckLog.DefaultTailChars, TimeSpan? treeWatch = null)
        => new(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RunChecks>.Instance, headChars, tailChars, treeWatch: treeWatch);

    /// <summary>A service over the same database whose run files are the real ones except for the calls in <paramref name="overrides"/>, by method name.</summary>
    private RunChecks ServiceWith(
        Dictionary<string, Func<object?[], object?>>? overrides = null, RunReadLimits? limits = null, TimeSpan? treeWatch = null, IRunCommands? commands = null)
    {
        var services = new ServiceCollection();
        foreach (var descriptor in _collection) ((ICollection<ServiceDescriptor>)services).Add(descriptor);
        services.AddSingleton(Overriding(_services.GetRunFiles(), overrides ?? []));
        if (commands is not null) services.AddSingleton(commands);
        return new RunChecks(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<RunChecks>.Instance,
            CheckLog.DefaultHeadChars, CheckLog.DefaultTailChars, limits, treeWatch);
    }

    private static T Overriding<T>(T inner, Dictionary<string, Func<object?[], object?>> overrides) where T : class
    {
        var proxy = DispatchProxy.Create<T, Overridable<T>>();
        ((Overridable<T>)(object)proxy).Setup(inner, overrides);
        return proxy;
    }

    /// <summary>Run commands whose first <paramref name="times"/> lists of what changed between two trees are over the output limit.</summary>
    private IRunCommands TooManyChangesToList(int times = int.MaxValue)
    {
        var real = _services.GetRunCommands();
        var lists = 0;
        return Overriding(real, new()
        {
            [nameof(IRunCommands.RunToolAsync)] = args => ((IReadOnlyList<string>)args[2]!).Any(a => a.Contains("diff-tree")) && lists++ < times
                ? Task.FromException<RunHostOutput>(new ReadLimitExceededException(1))
                : real.RunToolAsync((string)args[0]!, (string)args[1]!, (IReadOnlyList<string>)args[2]!, (RunToolStreams?)args[3], (CancellationToken)args[4]!),
        });
    }

    /// <summary>A scratch.tmp in the worktree that, between <see cref="Start"/> and <see cref="Stop"/>, is different at every reading of the tree.</summary>
    private sealed class ChurningFile(string worktree)
    {
        private readonly string _path = Path.Combine(worktree, "scratch.tmp");
        private readonly Lock _gate = new();
        private bool _churning;
        private int _readings;

        public int Readings { get { lock (_gate) return _readings; } }

        public IRunCommands Commands(IRunCommands real) => Overriding(real, new()
        {
            [nameof(IRunCommands.RunToolAsync)] = args =>
            {
                if (((IReadOnlyList<string>)args[2]!).Any(a => a.Contains("write-tree")))
                    lock (_gate)
                        if (_churning) File.WriteAllText(_path, $"{++_readings}\n");
                return real.RunToolAsync((string)args[0]!, (string)args[1]!, (IReadOnlyList<string>)args[2]!, (RunToolStreams?)args[3], (CancellationToken)args[4]!);
            },
        });

        public void Start() { lock (_gate) _churning = true; }

        public void Stop()
        {
            lock (_gate)
            {
                _churning = false;
                File.Delete(_path);
            }
        }
    }

    public class Overridable<T> : DispatchProxy
    {
        private T _inner = default!;
        private Dictionary<string, Func<object?[], object?>> _overrides = [];

        public void Setup(T inner, Dictionary<string, Func<object?[], object?>> overrides)
        {
            _inner = inner;
            _overrides = overrides;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (_overrides.TryGetValue(targetMethod!.Name, out var replacement)) return replacement(args!);
            try { return targetMethod.Invoke(_inner, args); }
            catch (TargetInvocationException ex) { throw ex.InnerException!; }
        }
    }

    private int Count(string name)
    {
        var path = Path.Combine(_outside, name + ".count");
        return File.Exists(path) ? File.ReadAllLines(path).Length : 0;
    }

    private void Edit(string relativePath, string text)
    {
        var path = Path.Combine(_worktree, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TestLimits.Wait;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the condition.");
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_second_request_at_the_same_tree_returns_the_stored_result_without_running()
    {
        var run = NewRun();
        var checks = Service();

        var first = await checks.RunAsync(run, "all", ct: Ct);
        var second = await checks.RunAsync(run, "all", ct: Ct);

        Assert.Equal(CheckExecutionState.Passed, first.State);
        Assert.Equal(0, first.ExitCode);
        Assert.Equal(1, first.Attempt);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(1, Count("all"));
        Assert.Contains("out", await checks.ReadLogAsync(run, first.Id, Ct));
    }

    [Fact]
    public async Task The_tests_of_a_report_are_stored_on_the_execution_and_the_exit_code_stands()
    {
        var run = NewRun();

        var execution = await Service().RunAsync(run, "junit-report", ct: Ct);

        Assert.Equal(CheckExecutionState.Failed, execution.State);
        Assert.Equal(1, execution.ExitCode);
        Assert.Null(execution.ReportError);
        var stored = _db.Context.CheckTestResults.AsNoTracking().Where(r => r.CheckExecutionId == execution.Id).OrderBy(r => r.Name).ToList();
        Assert.Equal(
            [CheckTestOutcome.Passed, CheckTestOutcome.Failed, CheckTestOutcome.Skipped],
            stored.Select(r => r.Outcome));
        Assert.Contains("expected 2 to be 3", stored[1].Message);
    }

    [Fact]
    public async Task A_missing_report_is_recorded_and_leaves_the_state_and_exit_code_as_they_were()
    {
        var run = NewRun();

        var execution = await Service().RunAsync(run, "no-report", ct: Ct);

        Assert.Equal(CheckExecutionState.Failed, execution.State);
        Assert.Equal(2, execution.ExitCode);
        Assert.Contains("no report was written", execution.ReportError);
        Assert.Empty(_db.Context.CheckTestResults);
    }

    [Fact]
    public async Task An_unreadable_report_is_recorded_and_does_not_fail_a_passing_check()
    {
        var run = NewRun();

        var execution = await Service().RunAsync(run, "bad-report", ct: Ct);

        Assert.Equal(CheckExecutionState.Passed, execution.State);
        Assert.Equal(0, execution.ExitCode);
        Assert.Contains("Could not read the test report", execution.ReportError);
        Assert.Empty(_db.Context.CheckTestResults);
    }

    [Fact]
    public async Task A_report_left_by_an_earlier_attempt_is_deleted_and_never_parsed()
    {
        var run = NewRun();
        var leftover = Path.Combine(_worktree, "ignored", "report.xml");
        Edit("ignored/report.xml", "<testsuite><testcase classname=\"old\" name=\"stale\"/></testsuite>");

        var execution = await Service().RunAsync(run, "no-report", ct: Ct);

        Assert.False(File.Exists(leftover));
        Assert.Contains("no report was written", execution.ReportError);
        Assert.Empty(_db.Context.CheckTestResults);
    }

    [Fact]
    public async Task A_leftover_report_that_cannot_be_deleted_is_never_read_and_the_check_still_ends()
    {
        var run = NewRun();
        Edit("ignored/report.xml", "<testsuite><testcase classname=\"old\" name=\"stale\"/></testsuite>");
        var checks = ServiceWith(new() { ["DeleteAsync"] = _ => Task.FromResult(false) });

        var execution = await checks.RunAsync(run, "junit-report", ct: Ct);

        Assert.Equal(CheckExecutionState.Failed, execution.State);
        Assert.Equal(1, execution.ExitCode);
        Assert.Contains("could not be removed", execution.ReportError);
        Assert.Empty(_db.Context.CheckTestResults);
    }

    [Fact]
    public async Task A_report_over_the_file_size_limit_is_recorded_and_not_parsed()
    {
        var run = NewRun();
        var checks = ServiceWith(limits: new RunReadLimits { MaxFileBytes = 100 });

        var execution = await checks.RunAsync(run, "junit-report", ct: Ct);

        Assert.Equal(CheckExecutionState.Failed, execution.State);
        Assert.Contains("is larger than", execution.ReportError);
        Assert.Empty(_db.Context.CheckTestResults);
    }

    [Fact]
    public async Task A_matching_file_in_a_subdirectory_is_ignored()
    {
        var run = NewRun();
        Edit("ignored/nested/report.xml", "<testsuite><testcase classname=\"nested\" name=\"x\"/></testsuite>");

        var execution = await Service().RunAsync(run, "no-report", ct: Ct);

        Assert.True(File.Exists(Path.Combine(_worktree, "ignored", "nested", "report.xml")));
        Assert.Contains("no report was written", execution.ReportError);
        Assert.Empty(_db.Context.CheckTestResults);
    }

    [Fact]
    public async Task Results_the_database_refuses_leave_the_execution_finished_with_a_report_error()
    {
        var run = NewRun();
        var store = _services.CreateScope().ServiceProvider.GetRequiredService<ICheckExecutionStore>();
        var queued = await store.QueueAsync(run, "all", "tree", "def", Ct);
        await store.StartAsync(queued.Id, "tree", Ct);

        var finished = await store.FinishAsync(queued.Id, CheckExecutionState.Passed, 0, Ct,
            [new CheckTestResult { Name = null!, Outcome = CheckTestOutcome.Passed }], null);

        Assert.Equal(CheckExecutionState.Passed, finished!.State);
        Assert.Contains("Could not store the test report", finished.ReportError);
        var stored = await _db.Context.CheckExecutions.AsNoTracking().SingleAsync(c => c.Id == queued.Id, Ct);
        Assert.Equal(CheckExecutionState.Passed, stored.State);
        Assert.Contains("Could not store the test report", stored.ReportError);
        Assert.Empty(_db.Context.CheckTestResults);
    }

    [Fact]
    public async Task The_summary_uses_the_newest_definition_of_the_check_at_a_tree()
    {
        var run = NewRun();
        var store = _services.CreateScope().ServiceProvider.GetRequiredService<ICheckExecutionStore>();
        foreach (var (definition, state) in new[] { ("old", CheckExecutionState.Failed), ("new", CheckExecutionState.Passed), ("new", CheckExecutionState.Passed) })
        {
            var execution = await store.QueueAsync(run, "all", "tree", definition, Ct);
            await store.StartAsync(execution.Id, "tree", Ct);
            await store.FinishAsync(execution.Id, state, state == CheckExecutionState.Passed ? 0 : 1, Ct);
            await Task.Delay(5, Ct);
        }

        var summary = await Service().GetSummaryAsync(run, "all", "tree", Ct);

        Assert.Equal("passed 2/2", summary.Description);
    }

    [Fact]
    public async Task Attempts_at_one_tree_show_up_in_the_summary_and_the_comparison_needs_both_trees_run()
    {
        var run = NewRun();
        var checks = Service();
        var first = await checks.RunAsync(run, "junit-report", ct: Ct);
        await checks.RunAsync(run, "junit-report", rerun: true, ct: Ct);

        var summary = await checks.GetSummaryAsync(run, "junit-report", first.TreeHash, Ct);

        Assert.Equal("passed 0/2", summary.Description);
        Assert.All(summary.Tests, t => Assert.NotEqual(CheckTestStatus.Flaky, t.Status));
        Assert.Contains(summary.Tests, t => t.Status == CheckTestStatus.Failing);
        var error = await Assert.ThrowsAsync<CheckNotTestedException>(() => checks.CompareAsync(run, "junit-report", first.TreeHash, "0000", Ct));
        Assert.Contains("no finished execution at tree 0000", error.Message);
        var same = await checks.CompareAsync(run, "junit-report", first.TreeHash, first.TreeHash, Ct);
        Assert.Equal(["src/sample.test.ts.math > fails on purpose"], same.FailingInBoth);
    }

    [Fact]
    public async Task A_failing_check_is_stored_with_its_exit_code_and_served_as_a_hit()
    {
        var run = NewRun();
        var checks = Service();

        var first = await checks.RunAsync(run, "failing", ct: Ct);
        var second = await checks.RunAsync(run, "failing", ct: Ct);

        Assert.Equal(CheckExecutionState.Failed, first.State);
        Assert.Equal(3, first.ExitCode);
        Assert.NotNull(first.EndedAt);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(1, Count("failing"));
        Assert.Contains("broken", await checks.ReadLogAsync(run, first.Id, Ct));
    }

    [Fact]
    public async Task An_edit_misses_and_the_earlier_tree_is_a_hit_again_after_reverting()
    {
        var run = NewRun();
        var checks = Service();
        var original = await checks.RunAsync(run, "all", ct: Ct);

        Edit("src/code.txt", "edited\n");
        var edited = await checks.RunAsync(run, "all", ct: Ct);
        Edit("src/code.txt", "code\n");
        var reverted = await checks.RunAsync(run, "all", ct: Ct);

        Assert.NotEqual(original.Id, edited.Id);
        Assert.NotEqual(original.TreeHash, edited.TreeHash);
        Assert.Equal(original.Id, reverted.Id);
        Assert.Equal(2, Count("all"));
        Assert.Equal(2, (await checks.ListAsync(run, "all", Ct)).Count);
    }

    [Fact]
    public async Task An_untracked_file_changes_the_tree_and_an_ignored_one_does_not()
    {
        var run = NewRun();
        var checks = Service();
        var original = await checks.RunAsync(run, "all", ct: Ct);

        Edit("ignored/cache.bin", "warm");
        var afterIgnored = await checks.RunAsync(run, "all", ct: Ct);
        Edit("new.txt", "new");
        var afterUntracked = await checks.RunAsync(run, "all", ct: Ct);

        Assert.Equal(original.Id, afterIgnored.Id);
        Assert.NotEqual(original.Id, afterUntracked.Id);
    }

    [Fact]
    public async Task A_check_with_paths_is_still_a_hit_after_an_edit_outside_them()
    {
        var run = NewRun();
        var checks = Service();
        var first = await checks.RunAsync(run, "scoped", ct: Ct);

        Edit("docs/readme.txt", "unrelated\n");
        var afterUnrelated = await checks.RunAsync(run, "scoped", ct: Ct);
        Edit("src/code.txt", "related\n");
        var afterRelated = await checks.RunAsync(run, "scoped", ct: Ct);

        Assert.Equal(first.Id, afterUnrelated.Id);
        Assert.NotEqual(first.Id, afterRelated.Id);
        Assert.Equal(2, Count("scoped"));
    }

    [Fact]
    public async Task A_changed_definition_never_reuses_a_result()
    {
        var run = NewRun();
        var checks = Service();
        var first = await checks.RunAsync(run, "all", ct: Ct);

        var config = Path.Combine(_worktree, PreviewConfigLoader.ConfigFileName);
        File.WriteAllText(config, File.ReadAllText(config).Replace("echo out;", "echo changed;"));
        var second = await checks.RunAsync(run, "all", ct: Ct);

        Assert.NotEqual(first.DefinitionHash, second.DefinitionHash);
        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public async Task Rerun_adds_an_attempt_at_the_same_tree_and_keeps_both()
    {
        var run = NewRun();
        var checks = Service();
        var first = await checks.RunAsync(run, "all", ct: Ct);

        var again = await checks.RunAsync(run, "all", rerun: true, ct: Ct);
        var afterwards = await checks.RunAsync(run, "all", ct: Ct);

        Assert.Equal(2, again.Attempt);
        Assert.Equal(first.TreeHash, again.TreeHash);
        Assert.NotEqual(first.Id, again.Id);
        Assert.Equal(again.Id, afterwards.Id);
        Assert.Equal([1, 2], (await checks.ListAsync(run, "all", Ct)).Select(e => e.Attempt).Order());
        Assert.NotNull(await checks.ReadLogAsync(run, first.Id, Ct));
    }

    [Fact]
    public async Task Results_are_never_shared_between_runs()
    {
        var checks = Service();
        var first = await checks.RunAsync(NewRun(), "all", ct: Ct);
        var second = await checks.RunAsync(NewRun(), "all", ct: Ct);

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(first.TreeHash, second.TreeHash);
        Assert.Equal(2, Count("all"));
    }

    private async Task WaitUntilFinishedAsync(RunChecks checks, Guid run, Guid executionId)
        => await WaitForAsync(() => checks.ListAsync(run, ct: Ct).GetAwaiter().GetResult()
            .Any(e => e.Id == executionId && e.State is CheckExecutionState.Passed or CheckExecutionState.Failed));

    [Fact]
    public async Task Starting_a_check_at_a_tree_with_a_stored_result_returns_it_as_cached_and_runs_nothing()
    {
        var run = NewRun();
        var checks = Service();
        var first = await checks.RunAsync(run, "all", ct: Ct);

        var start = await checks.StartAsync(run, "all", ct: Ct);

        Assert.True(start.Cached);
        Assert.False(start.Joined);
        Assert.Equal(first.Id, Assert.Single(start.Executions).Id);
        Assert.Equal(1, Count("all"));
    }

    [Fact]
    public async Task Starting_a_check_that_is_running_joins_it_and_returns_its_id_at_once()
    {
        var run = NewRun();
        var checks = Service();

        var first = await checks.StartAsync(run, "gated", ct: Ct);
        await WaitForAsync(() => Count("gated") == 1);
        var second = await checks.StartAsync(run, "gated", ct: Ct);

        // Both returned while the check was still blocked on its go file.
        Assert.False(File.Exists(Path.Combine(_outside, "go")));
        Assert.False(first.Joined);
        Assert.True(second.Joined);
        Assert.False(second.Cached);
        Assert.Equal(first.Executions[0].Id, second.Executions[0].Id);
        Assert.Single(await checks.ListAsync(run, "gated", Ct));
        File.WriteAllText(Path.Combine(_outside, "go"), "");
        await WaitUntilFinishedAsync(checks, run, first.Executions[0].Id);
        Assert.Equal(1, Count("gated"));
    }

    [Fact]
    public async Task Repeat_queues_more_attempts_at_the_same_tree_which_run_one_after_another_and_expose_a_flaky_test()
    {
        var run = NewRun();
        var checks = Service();

        var start = await checks.StartAsync(run, "flaky", repeat: 2, ct: Ct);

        Assert.Equal(3, start.Executions.Count);
        Assert.Equal(3, start.Executions.Select(e => e.Id).Distinct().Count());
        await WaitUntilFinishedAsync(checks, run, start.Executions[^1].Id);
        var attempts = await checks.ListAsync(run, "flaky", Ct);
        Assert.Equal([1, 2, 3], attempts.Select(a => a.Attempt));
        // One after another: each started only once the one before had ended.
        Assert.Equal(attempts.Select(a => a.Id), start.Executions.Select(e => e.Id));
        for (var i = 1; i < attempts.Count; i++)
            Assert.True(attempts[i].StartedAt >= attempts[i - 1].EndedAt, "An attempt started before the one before it ended.");
        Assert.All(attempts, a => Assert.Equal(start.TreeHash, a.TreeHash));
        Assert.Equal(3, Count("flaky"));
        var summary = await checks.GetSummaryAsync(run, "flaky", start.TreeHash, Ct);
        Assert.Equal("passed 1/3", summary.Description);
        Assert.Equal(CheckTestStatus.Flaky, Assert.Single(summary.Tests).Status);
    }

    [Fact]
    public async Task Cancelling_the_run_marks_the_queued_repeats_cancelled_too()
    {
        var run = NewRun();
        var checks = Service();
        var start = await checks.StartAsync(run, "hanging", repeat: 2, ct: Ct);
        await WaitForAsync(() => Count("hanging") == 1);

        await checks.CancelRunAsync(run);

        await WaitForAsync(() => checks.ListAsync(run, "hanging", Ct).GetAwaiter().GetResult().All(e => e.State == CheckExecutionState.Cancelled));
        Assert.Equal(3, (await checks.ListAsync(run, "hanging", Ct)).Count);
        Assert.Equal(1, Count("hanging"));
    }

    private void Commit(string relativePath, string text)
    {
        Edit(relativePath, text);
        Git("add", "-A");
        Git("-c", "user.name=t", "-c", "user.email=t@t", "commit", "--quiet", "-m", "next");
    }

    private static readonly TimeSpan QuickWatch = TimeSpan.FromMilliseconds(100);

    private async Task<IReadOnlyList<CheckExecution>> EndedAsync(RunChecks checks, Guid run, string check, int count)
    {
        await WaitForAsync(() => checks.ListAsync(run, check, Ct).GetAwaiter().GetResult() is var rows
            && rows.Count == count && rows.All(e => e.State is not (CheckExecutionState.Queued or CheckExecutionState.Running)));
        return await checks.ListAsync(run, check, Ct);
    }

    [Fact]
    public async Task A_commit_cancels_the_repeats_still_running_and_queued_at_the_previous_tree()
    {
        var run = NewRun();
        var checks = Service(treeWatch: QuickWatch);
        var start = await checks.StartAsync(run, "hangs-after-first", repeat: 2, ct: Ct);
        await WaitForAsync(() => Count("hangs-after-first") == 2);

        Commit("src/code.txt", "moved\n");

        var rows = (await EndedAsync(checks, run, "hangs-after-first", 3)).ToDictionary(r => r.Id);
        Assert.Equal(
            [CheckExecutionState.Passed, CheckExecutionState.Cancelled, CheckExecutionState.Cancelled],
            start.Executions.Select(e => rows[e.Id].State));
        Assert.All(rows.Values, r => Assert.Null(r.Error));
        // The repeat killed was the one running; nothing was started at the new tree.
        Assert.Equal(2, Count("hangs-after-first"));
    }

    [Fact]
    public async Task A_commit_kills_a_check_running_at_the_previous_tree_and_runs_the_same_execution_at_the_new_one()
    {
        var run = NewRun();
        var checks = Service(treeWatch: QuickWatch);
        var start = await checks.StartAsync(run, "gated", ct: Ct);
        await WaitForAsync(() => Count("gated") == 1);

        Commit("src/code.txt", "moved\n");

        await WaitForAsync(() => Count("gated") == 2);
        var current = await checks.CurrentTreeHashAsync(run, "gated", Ct);
        Assert.NotEqual(start.TreeHash, current);
        await File.WriteAllTextAsync(Path.Combine(_outside, "go"), "", Ct);
        var row = Assert.Single(await EndedAsync(checks, run, "gated", 1));
        Assert.Equal(start.Executions[0].Id, row.Id);
        Assert.Equal(CheckExecutionState.Passed, row.State);
        Assert.Equal(current, row.TreeHash);
        Assert.Equal(2, Count("gated"));
    }

    [Fact]
    public async Task A_stopped_check_has_ended_what_it_started_in_a_process_group_of_its_own_before_it_runs_again()
    {
        if (!OperatingSystem.IsLinux()) return;
        var run = NewRun();
        var checks = Service(treeWatch: QuickWatch);
        await checks.StartAsync(run, "serving", ct: Ct);
        var pidFile = Path.Combine(_outside, "server.pid");
        await WaitForAsync(() => File.Exists(pidFile) && File.ReadAllText(pidFile).EndsWith('\n'));
        var server = int.Parse(File.ReadAllText(pidFile));

        try
        {
            Commit("src/code.txt", "moved\n");

            await WaitForAsync(() => Count("serving") == 2);
            Assert.False(LocalRunHostAgentTerminalTests.Alive(server));
        }
        finally
        {
            if (LocalRunHostAgentTerminalTests.Alive(server)) Process.GetProcessById(server).Kill();
        }
    }

    [Fact]
    public async Task A_file_git_ignores_written_while_a_check_runs_does_not_kill_it()
    {
        var run = NewRun();
        var checks = Service(treeWatch: QuickWatch);
        var start = await checks.StartAsync(run, "gated", ct: Ct);
        await WaitForAsync(() => Count("gated") == 1);

        // Ignored by git, so the tree stays the same.
        Edit("ignored/scratch.txt", "x");
        await Task.Delay(QuickWatch * 5, Ct);
        await File.WriteAllTextAsync(Path.Combine(_outside, "go"), "", Ct);

        var row = Assert.Single(await EndedAsync(checks, run, "gated", 1));
        Assert.Equal(CheckExecutionState.Passed, row.State);
        Assert.Equal(start.TreeHash, row.TreeHash);
        Assert.Equal(1, Count("gated"));
    }

    [Fact]
    public async Task A_file_that_keeps_changing_and_is_removed_again_does_not_restart_the_check()
    {
        var run = NewRun();
        var scratch = new ChurningFile(_worktree);
        var checks = ServiceWith(treeWatch: QuickWatch, commands: scratch.Commands(_services.GetRunCommands()));
        var start = await checks.StartAsync(run, "gated", ct: Ct);
        await WaitForAsync(() => Count("gated") == 1);

        scratch.Start();
        await WaitForAsync(() => scratch.Readings >= 5);
        // Gone before the check may end: the reading after its end would see the file and run the check again.
        scratch.Stop();
        await File.WriteAllTextAsync(Path.Combine(_outside, "go"), "", Ct);

        var row = Assert.Single(await EndedAsync(checks, run, "gated", 1));
        Assert.Equal(CheckExecutionState.Passed, row.State);
        Assert.Equal(start.TreeHash, row.TreeHash);
        Assert.Equal(1, Count("gated"));
    }

    [Fact]
    public async Task A_lasting_edit_restarts_a_check_whose_temporary_file_keeps_changing()
    {
        var run = NewRun();
        var scratch = new ChurningFile(_worktree);
        var checks = ServiceWith(treeWatch: QuickWatch, commands: scratch.Commands(_services.GetRunCommands()));
        await checks.StartAsync(run, "gated", ct: Ct);
        await WaitForAsync(() => Count("gated") == 1);
        scratch.Start();
        await WaitForAsync(() => scratch.Readings >= 2);

        Edit("src/code.txt", "moved\n");

        await WaitForAsync(() => Count("gated") == 2);
        scratch.Stop();
        await File.WriteAllTextAsync(Path.Combine(_outside, "go"), "", Ct);
        var row = Assert.Single(await EndedAsync(checks, run, "gated", 1));
        Assert.Equal(CheckExecutionState.Passed, row.State);
        Assert.Equal(await checks.CurrentTreeHashAsync(run, "gated", Ct), row.TreeHash);
        // The restarted process began with the temporary file in its tree, and it was removed since: one more run.
        Assert.Equal(3, Count("gated"));
    }

    [Fact]
    public async Task A_change_too_large_to_list_restarts_the_check()
    {
        var run = NewRun();
        var checks = ServiceWith(treeWatch: QuickWatch, commands: TooManyChangesToList());
        await checks.StartAsync(run, "gated", ct: Ct);
        await WaitForAsync(() => Count("gated") == 1);

        Edit("src/code.txt", "moved\n");

        await WaitForAsync(() => Count("gated") == 2);
        await File.WriteAllTextAsync(Path.Combine(_outside, "go"), "", Ct);
        var row = Assert.Single(await EndedAsync(checks, run, "gated", 1));
        Assert.Equal(CheckExecutionState.Passed, row.State);
    }

    [Fact]
    public async Task A_change_to_a_submodule_git_is_told_to_ignore_restarts_the_check()
    {
        void CommitInSubmodule(string message)
            => Git("-C", "sub", "-c", "user.name=t", "-c", "user.email=t@t", "commit", "--quiet", "--allow-empty", "-m", message);
        Git("init", "--quiet", "sub");
        CommitInSubmodule("first");
        Edit(".gitmodules", "[submodule \"sub\"]\n\tpath = sub\n\turl = ./sub\n\tignore = all\n");
        // Newer git stages such a submodule only when forced to, as someone does who means to commit it.
        Git("add", "-f", "sub", ".gitmodules");
        var run = NewRun();
        var checks = Service(treeWatch: QuickWatch);
        await checks.StartAsync(run, "gated", ct: Ct);
        await WaitForAsync(() => Count("gated") == 1);

        CommitInSubmodule("second");
        Git("add", "-f", "sub");

        await WaitForAsync(() => Count("gated") == 2);
        await File.WriteAllTextAsync(Path.Combine(_outside, "go"), "", Ct);
        Assert.Equal(CheckExecutionState.Passed, Assert.Single(await EndedAsync(checks, run, "gated", 1)).State);
    }

    [Fact]
    public async Task Cancelling_the_repeats_ends_the_running_and_queued_ones_and_keeps_the_finished_attempts()
    {
        var run = NewRun();
        var checks = Service(treeWatch: Timeout.InfiniteTimeSpan);
        var start = await checks.StartAsync(run, "hangs-after-first", repeat: 2, ct: Ct);
        await WaitForAsync(() => Count("hangs-after-first") == 2);

        Assert.Equal(1, await checks.CancelRepeatsAsync(run, "HANGS-AFTER-FIRST"));

        var rows = (await checks.ListAsync(run, "hangs-after-first", Ct)).ToDictionary(r => r.Id);
        Assert.Equal(
            [CheckExecutionState.Passed, CheckExecutionState.Cancelled, CheckExecutionState.Cancelled],
            start.Executions.Select(e => rows[e.Id].State));
        Assert.Equal(2, Count("hangs-after-first"));
        Assert.Equal(0, await checks.CancelRepeatsAsync(run, "hangs-after-first"));
        // The finished attempt is still the result at the tree.
        Assert.Equal(start.Executions[0].Id, (await checks.RunAsync(run, "hangs-after-first", ct: Ct)).Id);
    }

    [Fact]
    public async Task A_check_running_at_a_tree_the_worktree_no_longer_holds_is_killed_at_once_when_asked()
    {
        var run = NewRun();
        var checks = Service(treeWatch: Timeout.InfiniteTimeSpan);
        var start = await checks.StartAsync(run, "gated", ct: Ct);
        await WaitForAsync(() => Count("gated") == 1);
        Assert.False(await checks.CancelStaleAsync(run, "gated", Ct));

        Edit("src/code.txt", "moved\n");

        Assert.True(await checks.CancelStaleAsync(run, "gated", Ct));
        await WaitForAsync(() => Count("gated") == 2);
        await File.WriteAllTextAsync(Path.Combine(_outside, "go"), "", Ct);
        var row = Assert.Single(await EndedAsync(checks, run, "gated", 1));
        Assert.Equal(start.Executions[0].Id, row.Id);
        Assert.Equal(await checks.CurrentTreeHashAsync(run, "gated", Ct), row.TreeHash);
        Assert.False(await checks.CancelStaleAsync(run, "gated", Ct));
    }

    [Fact]
    public async Task An_unknown_check_is_refused_naming_the_defined_ones_and_the_defined_ones_are_listed()
    {
        var run = NewRun();
        var checks = Service();

        var error = await Assert.ThrowsAsync<CheckUnavailableException>(() => checks.StartAsync(run, "nope", ct: Ct));

        Assert.Contains("all", error.Message);
        Assert.Contains(new DefinedCheck("gated"), await checks.ListChecksAsync(run, Ct));
    }

    [Fact]
    public async Task The_next_finish_signal_completes_when_an_execution_ends_not_before()
    {
        var run = NewRun();
        var checks = Service();
        var start = await checks.StartAsync(run, "gated", ct: Ct);
        await WaitForAsync(() => Count("gated") == 1);
        var signal = checks.NextFinishAsync(run);

        Assert.False(signal.IsCompleted);
        File.WriteAllText(Path.Combine(_outside, "go"), "");
        await signal.WaitAsync(TestLimits.Wait, Ct);

        await WaitUntilFinishedAsync(checks, run, start.Executions[0].Id);
    }

    [Fact]
    public async Task The_base_tree_is_the_tree_of_origin_base_and_is_tested_only_if_the_run_ran_it()
    {
        var run = NewRun();
        var checks = Service();
        Git("update-ref", "refs/remotes/origin/main", "HEAD");
        var baseTree = await checks.BaseTreeHashAsync(run, "all", Ct);
        Assert.Equal(GitOutput("rev-parse", "HEAD^{tree}").Trim(), baseTree);
        Assert.Equal(baseTree, await checks.CurrentTreeHashAsync(run, "all", Ct));
        var onBase = await checks.RunAsync(run, "all", ct: Ct);

        Edit("src/code.txt", "changed\n");
        var current = await checks.CurrentTreeHashAsync(run, "all", Ct);
        await checks.RunAsync(run, "all", ct: Ct);

        Assert.NotEqual(baseTree, current);
        Assert.Equal(baseTree, await checks.BaseTreeHashAsync(run, "all", Ct));
        var tested = await checks.ListTestedAsync(run, ct: Ct);
        Assert.Equal(["base"], Assert.Single(tested, t => t.TreeHash == baseTree).Labels);
        Assert.Equal(["current"], Assert.Single(tested, t => t.TreeHash == current).Labels);
        Assert.Equal(onBase.Id, Assert.Single(tested, t => t.TreeHash == baseTree).LatestExecutionId);
        // The paths of a check apply to the base tree as they do to the current one.
        Assert.NotEqual(baseTree, await checks.BaseTreeHashAsync(run, "scoped", Ct));
    }

    [Fact]
    public async Task A_base_branch_the_worktree_does_not_know_cannot_be_hashed()
    {
        var run = NewRun();
        var checks = Service();

        await Assert.ThrowsAsync<CheckUnavailableException>(() => checks.BaseTreeHashAsync(run, "all", Ct));
        Assert.Empty(await checks.ListTestedAsync(run, ct: Ct));
    }

    [Theory]
    [MemberData(nameof(UnreachableRunChecks.Failures), MemberType = typeof(UnreachableRunChecks))]
    public async Task A_run_whose_config_cannot_be_reached_is_a_check_that_cannot_be_read(string failure)
    {
        var cause = UnreachableRunChecks.Failure(failure);

        var error = await Assert.ThrowsAsync<CheckUnavailableException>(() => UnreachableRunChecks.Create(cause).ListChecksAsync(Guid.NewGuid(), Ct));

        Assert.Same(cause, error.InnerException);
        Assert.Equal(cause.Message, error.Message);
    }

    [Theory]
    [MemberData(nameof(UnreachableRunChecks.Failures), MemberType = typeof(UnreachableRunChecks))]
    public async Task A_run_whose_worktree_cannot_be_reached_by_git_is_a_check_that_cannot_be_read(string failure)
    {
        var run = NewRun();
        var cause = UnreachableRunChecks.Failure(failure);
        var commands = new Mock<IRunCommands>();
        commands.Setup(c => c.RunToolAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<RunToolStreams?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(cause);
        var services = new ServiceCollection();
        foreach (var descriptor in _collection) ((ICollection<ServiceDescriptor>)services).Add(descriptor);
        services.AddSingleton(commands.Object);
        var checks = new RunChecks(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<RunChecks>.Instance);

        Assert.Same(cause, (await Assert.ThrowsAsync<CheckUnavailableException>(() => checks.CurrentTreeHashAsync(run, "all", Ct))).InnerException);
        Assert.Same(cause, (await Assert.ThrowsAsync<CheckUnavailableException>(() => checks.ReadCurrentAsync(run, ["all"], Ct))).InnerException);
    }

    private async Task<CheckCurrentTree> CurrentAsync(RunChecks checks, Guid run, string check)
        => Assert.Single(await checks.ReadCurrentAsync(run, [check], Ct));

    [Fact]
    public async Task Reading_every_check_takes_as_many_commands_as_reading_one_and_gives_the_same_trees()
    {
        var run = NewRun();
        Git("update-ref", "refs/remotes/origin/main", "HEAD");
        EditConfig(c => c["checks"]!["scoped-docs"] = System.Text.Json.Nodes.JsonNode.Parse("""{ "command": "true", "paths": ["docs/**", "src/**"] }"""));
        EditConfig(c => c["checks"]!["scoped-nothing"] = System.Text.Json.Nodes.JsonNode.Parse("""{ "command": "true", "paths": ["nothing/**"] }"""));
        Edit("src/code.txt", "changed\n");
        var commands = _services.GetRunCommands();
        var files = _services.GetRunFiles();
        var (ran, opened) = (0, 0);
        var checks = ServiceWith(
            new() { [nameof(IRunFiles.OpenFileForReadAsync)] = args => { opened++; return files.OpenFileForReadAsync((string)args[0]!, (CancellationToken)args[1]!); } },
            commands: Overriding(commands, new()
            {
                [nameof(IRunCommands.RunToolAsync)] = args =>
                {
                    ran++;
                    return commands.RunToolAsync((string)args[0]!, (string)args[1]!, (IReadOnlyList<string>)args[2]!, (RunToolStreams?)args[3], (CancellationToken)args[4]!);
                },
            }));

        await checks.ReadCurrentAsync(run, ["scoped"], Ct);
        var one = (ran, opened);
        (ran, opened) = (0, 0);
        var all = await checks.ReadCurrentAsync(run, ct: Ct);

        Assert.Equal(one, (ran, opened));
        // The hash of a check with paths is of its entries as git lists them, which is what stored results are under.
        Git("add", "-A");
        string HashOf(params string[] paths)
            => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(GitOutput(["ls-files", "-s", "--", .. paths]))));
        Assert.Equal(HashOf(":(glob)src/**"), all.Single(c => c.Check == "scoped").TreeHash);
        Assert.Equal(HashOf(":(glob)docs/**", ":(glob)src/**"), all.Single(c => c.Check == "scoped-docs").TreeHash);
        Assert.Equal(HashOf(":(glob)nothing/**"), all.Single(c => c.Check == "scoped-nothing").TreeHash);
        Assert.Equal(GitOutput("write-tree").Trim(), all.Single(c => c.Check == "all").TreeHash);
    }

    [Fact]
    public async Task A_tree_command_that_fails_after_printing_everything_is_a_check_that_cannot_be_read()
    {
        var run = NewRun();
        var checks = ServiceWith(commands: Overriding(_services.GetRunCommands(), new()
        {
            [nameof(IRunCommands.RunToolAsync)] = args =>
            {
                ((RunToolStreams)args[3]!).StandardOutputTo!.Write("0123\n"u8);
                return Task.FromResult(new RunHostOutput(-1, string.Empty, "connection ended"));
            },
        }));

        var ex = await Assert.ThrowsAsync<CheckUnavailableException>(() => checks.ReadCurrentAsync(run, ["all"], Ct));

        Assert.Contains("connection ended", ex.Message);
    }

    private void EditConfig(Action<System.Text.Json.Nodes.JsonObject> edit)
    {
        var path = Path.Combine(_worktree, PreviewConfigLoader.ConfigFileName);
        var config = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        edit(config);
        File.WriteAllText(path, config.ToJsonString());
    }

    [Fact]
    public async Task A_definition_equal_to_the_one_on_the_base_branch_has_not_changed()
    {
        var run = NewRun();
        var checks = Service();
        Git("update-ref", "refs/remotes/origin/main", "HEAD");
        // Other files, and other checks, changing does not touch this definition.
        Edit("src/code.txt", "changed\n");
        EditConfig(c => c["checks"]!["scoped"]!["command"] = "true");

        Assert.False((await CurrentAsync(checks, run, "all")).DefinitionChanged);
    }

    [Fact]
    public async Task A_definition_that_differs_from_the_base_branchs_has_changed_and_one_the_base_lacks_counts_as_changed()
    {
        var run = NewRun();
        var checks = Service();
        Git("update-ref", "refs/remotes/origin/main", "HEAD");
        EditConfig(c =>
        {
            c["checks"]!["scoped"]!["command"] = "true";
            c["checks"]!["added"] = System.Text.Json.Nodes.JsonNode.Parse("""{ "command": "true" }""");
        });

        Assert.True((await CurrentAsync(checks, run, "scoped")).DefinitionChanged);
        Assert.True((await CurrentAsync(checks, run, "added")).DefinitionChanged);
        Assert.False((await CurrentAsync(checks, run, "all")).DefinitionChanged);
    }

    [Fact]
    public async Task Every_check_is_new_when_the_base_branch_has_no_config_file()
    {
        var run = NewRun();
        var checks = Service();
        Git("rm", "--quiet", "--cached", PreviewConfigLoader.ConfigFileName);
        Git("-c", "user.name=t", "-c", "user.email=t@t", "commit", "--quiet", "-m", "remove the config");
        Git("update-ref", "refs/remotes/origin/main", "HEAD");
        Git("reset", "--quiet", "--soft", "HEAD~1");

        Assert.True((await CurrentAsync(checks, run, "all")).DefinitionChanged);
    }

    [Fact]
    public async Task A_base_branch_the_worktree_does_not_know_is_an_error_not_an_answer()
    {
        var run = NewRun();

        var both = await Service().ReadCurrentAsync(run, ["all", "Scoped"], Ct);

        Assert.All(both, c => Assert.False(c.DefinitionChanged));
        Assert.Equal(["all", "Scoped"], both.Select(c => c.Check));
        Assert.Contains("not known", both[0].DefinitionError);
        Assert.Contains("'scoped'", both[1].DefinitionError);
    }

    [Fact]
    public async Task A_worktree_that_is_not_a_git_repository_is_an_error_not_an_answer()
    {
        var run = NewRun();
        Directory.Delete(Path.Combine(_worktree, ".git"), recursive: true);

        var ex = await Assert.ThrowsAsync<CheckUnavailableException>(() => Service().ReadCurrentAsync(run, ["all", "scoped"], Ct));

        Assert.Contains("'all'", ex.Message);
    }

    [Fact]
    public async Task A_check_whose_connection_was_lost_stores_no_result_and_the_next_request_runs_it()
    {
        var run = NewRun();
        var real = _services.GetRunCommands();
        var lost = new Mock<IRunProcess>();
        lost.SetupGet(p => p.StandardOutput).Returns(new StreamReader(Stream.Null));
        lost.SetupGet(p => p.StandardError).Returns(new StreamReader(Stream.Null));
        lost.SetupGet(p => p.ExitCode).Returns(ExecRunProcess.ConnectionLostExitCode);
        var starts = 0;
        var checks = ServiceWith(commands: Overriding(real, new()
        {
            [nameof(IRunCommands.StartCommandAsync)] = args => starts++ == 0
                ? Task.FromResult(lost.Object)
                : real.StartCommandAsync((RunCommand)args[0]!, (CancellationToken)args[1]!),
        }));

        var error = await Assert.ThrowsAsync<CheckUnavailableException>(() => checks.RunAsync(run, "all", ct: Ct));
        var next = await checks.RunAsync(run, "all", ct: Ct);

        Assert.Contains("connection to the run was lost", error.Message);
        Assert.Equal(CheckExecutionState.Passed, next.State);
        Assert.Equal(1, Count("all"));
    }

    [Fact]
    public async Task A_check_that_cannot_be_run_ends_with_the_reason_under_the_id_it_was_given()
    {
        var run = NewRun();
        var checks = Service();

        var start = await checks.StartAsync(run, "bad-cwd", ct: Ct);

        await WaitForAsync(() => checks.ListAsync(run, ct: Ct).GetAwaiter().GetResult() is [{ State: CheckExecutionState.Cancelled }]);
        var row = Assert.Single(await checks.ListAsync(run, ct: Ct));
        Assert.Equal(start.Executions[0].Id, row.Id);
        Assert.Contains("not a directory", row.Error);
        var report = Assert.Single((await new ILD.Api.Services.CheckReports(checks, Mock.Of<IEventLogService>(), NullLogger<ILD.Api.Services.CheckReports>.Instance, TimeProvider.System).WaitAsync(run, [row.Id], null, 0, Ct)).Checks);
        Assert.Equal("error", report.State);
        Assert.Contains("not a directory", report.Error);
    }

    [Fact]
    public async Task A_queued_execution_whose_tree_gets_a_result_meanwhile_is_reported_as_the_execution_that_holds_it()
    {
        var run = NewRun();
        var checks = Service();
        var first = await checks.StartAsync(run, "gated", ct: Ct);
        await WaitForAsync(() => Count("gated") == 1);
        Edit("src/code.txt", "edited\n");
        var second = await checks.StartAsync(run, "gated", ct: Ct);
        // Back at the first tree before the first execution ends: the second one finds that result waiting for it.
        Edit("src/code.txt", "code\n");
        File.WriteAllText(Path.Combine(_outside, "go"), "");

        await WaitUntilFinishedAsync(checks, run, first.Executions[0].Id);
        await WaitForAsync(() => checks.ListAsync(run, ct: Ct).GetAwaiter().GetResult().All(e => e.State != CheckExecutionState.Queued));

        Assert.NotEqual(first.Executions[0].Id, second.Executions[0].Id);
        var row = (await checks.ListAsync(run, ct: Ct)).Single(e => e.Id == second.Executions[0].Id);
        Assert.Equal(CheckExecutionState.Cancelled, row.State);
        Assert.Equal(first.Executions[0].Id, row.SupersededById);
        Assert.Null(row.Error);
        Assert.Equal(1, Count("gated"));
        var report = Assert.Single((await new ILD.Api.Services.CheckReports(checks, Mock.Of<IEventLogService>(), NullLogger<ILD.Api.Services.CheckReports>.Instance, TimeProvider.System).WaitAsync(run, [row.Id], null, 0, Ct)).Checks);
        Assert.Equal((first.Executions[0].Id, "passed"), (report.ExecutionId, report.State));
        Assert.DoesNotContain(await checks.ListTestedAsync(run, ct: Ct), t => t.LatestExecutionId == row.Id);
    }

    [Fact]
    public async Task The_log_of_a_running_check_is_tailed_and_searched_by_line_through_the_reports()
    {
        var run = NewRun();
        var checks = Service();
        var reports = new ILD.Api.Services.CheckReports(checks, Mock.Of<IEventLogService>(), NullLogger<ILD.Api.Services.CheckReports>.Instance, TimeProvider.System);
        var start = await checks.StartAsync(run, "chatty", ct: Ct);
        var id = start.Executions[0].Id;
        await WaitForAsync(() => checks.ReadLogAsync(run, id, Ct).GetAwaiter().GetResult()?.Contains("error: boom") == true);

        var tail = await reports.LogAsync(run, id, 2, null, null, Ct);
        var page = await reports.LogAsync(run, id, null, 3, 2, Ct);
        var search = await reports.SearchAsync(run, id, "^error", 1, 5, Ct);

        Assert.Equal("running", tail.State);
        Assert.Equal("10: line 10\n11: error: boom", tail.Text);
        Assert.Equal("3: line 3\n4: line 4", page.Text);
        Assert.Equal(11, Assert.Single(search.Found).Line);
        Assert.Equal("  10: line 10\n> 11: error: boom", search.Found[0].Context);
        File.WriteAllText(Path.Combine(_outside, "go"), "");
        await WaitUntilFinishedAsync(checks, run, id);
        Assert.EndsWith("12: finished", (await reports.LogAsync(run, id, 1, null, null, Ct)).Text);
    }

    [Fact]
    public async Task Requests_for_a_check_already_running_at_the_same_tree_join_it()
    {
        var run = NewRun();
        var checks = Service();

        var first = checks.RunAsync(run, "gated", ct: Ct);
        await WaitForAsync(() => Count("gated") == 1);
        var second = checks.RunAsync(run, "gated", ct: Ct);
        await Task.Delay(500, Ct);
        // A request that did not join would have queued a row of its own behind the lock.
        Assert.Single(await checks.ListAsync(run, "gated", Ct));
        Assert.False(second.IsCompleted);
        File.WriteAllText(Path.Combine(_outside, "go"), "");

        var executions = await Task.WhenAll(first, second);

        Assert.Equal(executions[0].Id, executions[1].Id);
        Assert.Equal(CheckExecutionState.Passed, executions[0].State);
        Assert.Equal(1, Count("gated"));
    }

    [Fact]
    public async Task A_tree_that_changes_while_the_check_runs_runs_the_same_execution_again_under_its_id()
    {
        var run = NewRun();
        var checks = Service();
        var queued = (await checks.StartAsync(run, "changes-once", ct: Ct)).Executions[0];

        await WaitForAsync(() => checks.ListAsync(run, "changes-once", Ct).GetAwaiter().GetResult() is [{ State: CheckExecutionState.Passed }]);
        var execution = Assert.Single(await checks.ListAsync(run, "changes-once", Ct));

        // The id handed out when the check was started is the one that ends with the result.
        Assert.Equal(queued.Id, execution.Id);
        Assert.Equal(CheckExecutionState.Passed, execution.State);
        Assert.Equal(2, Count("changes-once"));
        Assert.Equal(1, execution.Attempt);
        var kept = Assert.Single(await checks.ListAsync(run, "changes-once", Ct));
        Assert.Equal(execution.Id, kept.Id);
        // It belongs to the tree that holds the file the first process wrote, and the same request now hits it.
        Assert.Equal(execution.Id, (await checks.RunAsync(run, "changes-once", ct: Ct)).Id);
        Assert.Equal(2, Count("changes-once"));
        Assert.True(File.Exists(Path.Combine(_worktree, "changed.txt")));
    }

    [Fact]
    public async Task A_tree_that_never_holds_still_is_given_up_on_and_the_execution_ends_with_the_reason()
    {
        var run = NewRun();
        var checks = Service();

        var error = await Assert.ThrowsAsync<CheckUnavailableException>(() => checks.RunAsync(run, "changes-always", ct: Ct));

        Assert.Contains("kept changing", error.Message);
        Assert.Equal(RunChecks.MaxTreeTries, Count("changes-always"));
        // The id the caller was given stays, ended without a result: it is no hit and says why.
        var row = Assert.Single(await checks.ListAsync(run, ct: Ct));
        Assert.Equal(CheckExecutionState.Cancelled, row.State);
        Assert.Contains("kept changing", row.Error);
        Assert.Contains("churn.txt", row.Error);
        Assert.True(row.TreeKeptChanging);
        Assert.Null(await _services.CreateScope().ServiceProvider.GetRequiredService<ICheckExecutionStore>().FindFinishedAsync(run, "changes-always", row.TreeHash, row.DefinitionHash, Ct));
    }

    [Fact]
    public async Task Giving_up_names_ten_files_the_most_changed_first_and_counts_every_run()
    {
        var run = NewRun();
        var checks = Service(treeWatch: Timeout.InfiniteTimeSpan);
        var attempt = checks.RunAsync(run, "changes-many", ct: Ct);
        await WaitForAsync(() => Count("changes-many") == 1);

        // One kill, then three runs that end at another tree: zz.txt differs in all four, the rest in three.
        Edit("zz.txt", "edit\n");
        Assert.True(await checks.CancelStaleAsync(run, "changes-many", Ct));

        var error = await Assert.ThrowsAsync<CheckUnavailableException>(() => attempt);
        Assert.Contains("(4 runs)", error.Message);
        Assert.EndsWith(
            ": zz.txt, a01.txt, a02.txt, a03.txt, a04.txt, a05.txt, a06.txt, a07.txt, a08.txt, a09.txt, and 2 more.", error.Message);
    }

    [Fact]
    public async Task Giving_up_says_so_when_the_files_cannot_be_listed()
    {
        var run = NewRun();
        var checks = ServiceWith(commands: TooManyChangesToList());

        var error = await Assert.ThrowsAsync<CheckUnavailableException>(() => checks.RunAsync(run, "changes-always", ct: Ct));

        Assert.Contains("could not be listed", error.Message);
    }

    [Fact]
    public async Task Giving_up_says_that_names_are_missing_when_only_some_changes_could_be_listed()
    {
        var run = NewRun();
        var checks = ServiceWith(commands: TooManyChangesToList(times: 1));

        var error = await Assert.ThrowsAsync<CheckUnavailableException>(() => checks.RunAsync(run, "changes-always", ct: Ct));

        Assert.Contains("Some changes could not be listed.", error.Message);
        Assert.EndsWith(": churn.txt.", error.Message);
    }

    [Fact]
    public async Task Cancelling_the_run_kills_the_check_and_a_cancelled_execution_is_not_a_hit()
    {
        var run = NewRun();
        var checks = Service();

        var running = checks.RunAsync(run, "hanging", ct: Ct);
        await WaitForAsync(() => File.Exists(Path.Combine(_outside, "hanging.pid")) && Count("hanging") == 1);
        var pid = int.Parse((await File.ReadAllTextAsync(Path.Combine(_outside, "hanging.pid"), Ct)).Trim());
        await checks.CancelRunAsync(run);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        var execution = Assert.Single(await checks.ListAsync(run, "hanging", Ct));
        Assert.Equal(CheckExecutionState.Cancelled, execution.State);
        Assert.NotNull(execution.EndedAt);
        Assert.False(Directory.Exists($"/proc/{pid}") && !File.ReadAllText($"/proc/{pid}/stat").Contains(") Z "), "The check's process is still alive.");

        File.Delete(Path.Combine(_outside, "hanging.pid"));
        var again = checks.RunAsync(run, "hanging", ct: Ct);
        await WaitForAsync(() => Count("hanging") == 2);
        await checks.CancelRunAsync(run);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => again);
    }

    [Fact]
    public async Task A_check_runs_with_the_check_shim_off_so_that_a_command_it_starts_cannot_ask_for_the_check_again()
    {
        var run = NewRun();

        await Service().RunAsync(run, "shim-off", ct: Ct);

        Assert.Equal("shim=off", (await File.ReadAllTextAsync(Path.Combine(_outside, "shim-off.txt"), Ct)).Trim());
    }

    [Fact]
    public async Task The_head_of_a_running_checks_log_stays_the_same_while_the_whole_log_grows_a_tail()
    {
        var run = NewRun();
        var checks = Service(headChars: 50, tailChars: 50);

        var running = checks.RunAsync(run, "noisy", ct: Ct);
        string? head = null;
        await WaitForAsync(() =>
        {
            var executions = checks.ListAsync(run, "noisy", Ct).GetAwaiter().GetResult();
            if (executions.Count == 0 || executions[0].State != CheckExecutionState.Running) return false;
            // The head is final only once the log has outgrown its cap: read it after that, not before, or an empty head read before the output arrived passes.
            if (checks.ReadLogAsync(run, executions[0].Id, Ct).GetAwaiter().GetResult()?.Contains("omitted") != true) return false;
            head = checks.ReadLogHeadAsync(run, executions[0].Id, Ct).GetAwaiter().GetResult();
            return head is not null;
        });
        File.WriteAllText(Path.Combine(_outside, "go"), "");
        var execution = await running;

        Assert.Equal(new string('A', 50), head);
        Assert.StartsWith(head, (await checks.ReadLogHeadAsync(run, execution.Id, Ct))!);
        Assert.Equal(await checks.ReadLogAsync(run, execution.Id, Ct), await checks.ReadLogHeadAsync(run, execution.Id, Ct));
    }

    [Fact]
    public async Task The_log_keeps_head_and_tail_within_a_cap_and_is_readable_while_the_check_runs()
    {
        var run = NewRun();
        var checks = Service(headChars: 50, tailChars: 50);

        var running = checks.RunAsync(run, "noisy", ct: Ct);
        var live = "";
        string? during = null;
        await WaitForAsync(() =>
        {
            var executions = checks.ListAsync(run, "noisy", Ct).GetAwaiter().GetResult();
            if (executions.Count == 0 || executions[0].State != CheckExecutionState.Running) return false;
            during = live = checks.ReadLogAsync(run, executions[0].Id, Ct).GetAwaiter().GetResult() ?? "";
            return live.Contains("omitted");
        });
        File.WriteAllText(Path.Combine(_outside, "go"), "");
        var execution = await running;

        Assert.StartsWith(new string('A', 50), during);
        var log = (await checks.ReadLogAsync(run, execution.Id, Ct))!;
        Assert.StartsWith(new string('A', 50), log);
        Assert.Contains("omitted", log);
        Assert.EndsWith("END\n", log);
        Assert.InRange(log.Length, 100, 200);
        Assert.Equal(log, await File.ReadAllTextAsync(Path.Combine(CheckLogFiles.CreateDirectory(run), $"{execution.Id:N}.log"), Ct));
    }

    [Fact]
    public async Task Hashing_leaves_the_agents_index_and_branch_alone()
    {
        var run = NewRun();
        var checks = Service();
        Edit("src/code.txt", "edited\n");
        Edit("untracked.txt", "new\n");
        Git("add", "src/code.txt");
        Edit("docs/readme.txt", "unstaged\n");
        var head = GitOutput("rev-parse", "HEAD");
        var status = GitOutput("status", "--porcelain");
        // After `git status`, which may refresh the index itself.
        var index = await File.ReadAllBytesAsync(Path.Combine(_worktree, ".git", "index"), Ct);

        await checks.RunAsync(run, "all", ct: Ct);

        Assert.Equal(index, await File.ReadAllBytesAsync(Path.Combine(_worktree, ".git", "index"), Ct));
        Assert.Equal(head, GitOutput("rev-parse", "HEAD"));
        Assert.Equal(status, GitOutput("status", "--porcelain"));
    }

    /// <summary>Makes <c>git add</c> fail when <paramref name="filter"/> does, run once per try on a new file; its calls count as "add".</summary>
    private void FilterOnAdd(string filter)
    {
        Directory.CreateDirectory(Path.Combine(_worktree, ".git", "info"));
        File.WriteAllText(Path.Combine(_worktree, ".git", "info", "attributes"), "*.flaky filter=flaky\n");
        Git("config", "filter.flaky.required", "true");
        Git("config", "filter.flaky.clean", $"echo x >> {Quote("add.count")}; {filter}");
        Edit("new.flaky", "x\n");
    }

    [Fact]
    public async Task A_git_add_that_fails_once_is_tried_again()
    {
        var run = NewRun();
        FilterOnAdd($"[ $(wc -l < {Quote("add.count")}) -ge 2 ] && cat");

        var execution = await Service().RunAsync(run, "all", ct: Ct);

        Assert.Equal(CheckExecutionState.Passed, execution.State);
        Assert.Equal(1, Count("all"));
    }

    [Fact]
    public async Task A_git_add_that_keeps_failing_fails_the_check_with_the_last_error()
    {
        var run = NewRun();
        FilterOnAdd($"echo try $(wc -l < {Quote("add.count")}) >&2; exit 1");

        var error = await Assert.ThrowsAsync<CheckUnavailableException>(() => Service().RunAsync(run, "all", ct: Ct));

        Assert.Contains("Could not hash the worktree", error.Message);
        Assert.Contains("try 3", error.Message);
        Assert.DoesNotContain("try 1", error.Message);
        Assert.DoesNotContain("try 2", error.Message);
        Assert.Equal(3, Count("add"));
        Assert.Equal(0, Count("all"));
    }

    [Fact]
    public async Task The_logs_of_a_run_are_removed_with_it()
    {
        var run = NewRun();
        var checks = Service();
        var execution = await checks.RunAsync(run, "all", ct: Ct);
        Assert.NotNull(await checks.ReadLogAsync(run, execution.Id, Ct));

        CheckLogFiles.DeleteForRun(run);

        Assert.Null(await checks.ReadLogAsync(run, execution.Id, Ct));
    }

    [Fact]
    public async Task Releasing_a_run_drops_its_locks_and_reading_a_log_makes_no_directory()
    {
        var run = NewRun();
        var checks = Service();
        var execution = await checks.RunAsync(run, "all", ct: Ct);
        Assert.True(checks.HeldStateCount > 0);

        checks.ReleaseRun(run);
        CheckLogFiles.DeleteForRun(run);

        Assert.Equal(0, checks.HeldStateCount);
        Assert.Null(await checks.ReadLogAsync(run, execution.Id, Ct));
        Assert.False(Directory.Exists(Path.GetDirectoryName(CheckLogFiles.PathOf(run, execution.Id))));
    }

    /// <summary>The real cleaner over this database, the given checks service and <paramref name="reclaimer"/>.</summary>
    private IFinishedRunCleaner Cleaner(RunChecks checks, IRunReclaimer reclaimer)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => _db.OnOwnConnection());
        services.AddScoped<ILoopRunStore, LoopRunStore>();
        services.AddScoped<IAdapterSessionSnapshotStore, AdapterSessionSnapshotStore>();
        services.AddSingleton(reclaimer);
        services.AddSingleton<IRunChecks>(checks);
        services.AddRealFinishedRunCleaner();
        return services.BuildServiceProvider().GetRequiredService<IFinishedRunCleaner>();
    }

    private async Task EndRunAsync(Guid run, bool pinned = false)
    {
        await using var db = _db.OnOwnConnection();
        await db.LoopRuns.Where(r => r.Id == run).ExecuteUpdateAsync(
            s => s.SetProperty(r => r.Status, LoopRunStatus.Completed).SetProperty(r => r.Retain, pinned), Ct);
    }

    [Fact]
    public async Task A_run_the_cleaner_removes_lets_go_of_its_locks()
    {
        var run = NewRun();
        var checks = Service();
        await checks.RunAsync(run, "all", ct: Ct);
        Assert.True(checks.HeldStateCount > 0);
        await EndRunAsync(run);

        var removed = await Cleaner(checks, Mock.Of<IRunReclaimer>(r => r.ReclaimLocalStateAsync(It.IsAny<LoopRun>()) == Task.FromResult(true)))
            .RemoveLocalStateAsync(run);

        Assert.True(removed);
        Assert.Equal(0, checks.HeldStateCount);
    }

    [Fact]
    public async Task A_run_that_ends_with_a_check_running_has_the_check_killed_before_its_worktree_goes()
    {
        var run = NewRun();
        var checks = Service();
        var running = checks.RunAsync(run, "hanging", ct: Ct);
        await WaitForAsync(() => Count("hanging") == 1);
        await EndRunAsync(run);
        var reclaimed = new List<CheckExecutionState>();
        var reclaimer = new Mock<IRunReclaimer>();
        reclaimer.Setup(r => r.ReclaimLocalStateAsync(It.IsAny<LoopRun>())).Returns(async () =>
        {
            reclaimed.AddRange((await checks.ListAsync(run, "hanging", Ct)).Select(e => e.State));
            return true;
        });

        Assert.True(await Cleaner(checks, reclaimer.Object).RemoveLocalStateAsync(run));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal([CheckExecutionState.Cancelled], reclaimed);
        Assert.Equal(0, checks.HeldStateCount);
    }

    [Fact]
    public async Task A_pinned_run_that_ends_has_its_check_killed_and_keeps_its_worktree()
    {
        var run = NewRun();
        var checks = Service();
        var running = checks.RunAsync(run, "hanging", ct: Ct);
        await WaitForAsync(() => Count("hanging") == 1);
        await EndRunAsync(run, pinned: true);
        var reclaimer = new Mock<IRunReclaimer>();

        Assert.False(await Cleaner(checks, reclaimer.Object).RemoveLocalStateAsync(run));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(CheckExecutionState.Cancelled, Assert.Single(await checks.ListAsync(run, "hanging", Ct)).State);
        Assert.Equal(0, checks.HeldStateCount);
        reclaimer.Verify(r => r.ReclaimLocalStateAsync(It.IsAny<LoopRun>()), Times.Never);
    }

    [Fact]
    public async Task Stopping_a_run_whose_check_fails_with_an_error_as_it_is_killed_still_releases_and_ends_it()
    {
        var run = NewRun();
        var reached = new TaskCompletionSource();
        var checks = ServiceWith(new()
        {
            ["DirectoryExistsAsync"] = args => Task.Run<bool>(async () =>
            {
                reached.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, (CancellationToken)args[1]!); }
                catch (OperationCanceledException) { }
                throw new IOException("the run's files went away");
            }),
        });
        var start = await checks.StartAsync(run, "all", ct: Ct);
        await reached.Task.WaitAsync(Ct);

        await checks.CancelRunAsync(run);

        Assert.Equal(0, checks.HeldStateCount);
        var execution = Assert.Single(await checks.ListAsync(run, "all", Ct));
        Assert.Equal(start.Executions[0].Id, execution.Id);
        Assert.Equal(CheckExecutionState.Cancelled, execution.State);
    }

    [Fact]
    public async Task A_check_that_is_not_defined_names_the_checks_that_are()
    {
        var error = await Assert.ThrowsAsync<CheckUnavailableException>(() => Service().RunAsync(NewRun(), "nope", ct: Ct));

        Assert.Contains("'nope'", error.Message);
        Assert.Contains("all", error.Message);
    }

    [Fact]
    public async Task Executions_a_dead_process_left_unfinished_are_marked_cancelled()
    {
        var run = NewRun();
        using var db = _db.OnOwnConnection();
        var store = new CheckExecutionStore(db);
        var queued = await store.QueueAsync(run, "all", "t1", "d", Ct);
        var running = await store.QueueAsync(run, "all", "t2", "d", Ct);
        await store.StartAsync(running.Id, "t2", Ct);
        var passed = await store.QueueAsync(run, "all", "t3", "d", Ct);
        await store.StartAsync(passed.Id, "t3", Ct);
        await store.FinishAsync(passed.Id, CheckExecutionState.Passed, 0, Ct);

        Assert.Equal(2, await store.CancelUnfinishedAsync(ct: Ct));

        Assert.Equal(CheckExecutionState.Cancelled, (await store.GetAsync(queued.Id, Ct))!.State);
        Assert.Equal(CheckExecutionState.Cancelled, (await store.GetAsync(running.Id, Ct))!.State);
        Assert.Equal(CheckExecutionState.Passed, (await store.GetAsync(passed.Id, Ct))!.State);
    }
}

public class CheckConfigTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ild-check-config-" + Guid.NewGuid().ToString("N"));

    public CheckConfigTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    private async Task<IReadOnlyDictionary<string, CheckConfig>> LoadAsync(string json)
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, PreviewConfigLoader.ConfigFileName), json, TestContext.Current.CancellationToken);
        return await new PreviewConfigLoader(new ServiceCollection().BuildServiceProvider().GetRunFiles())
            .LoadChecksAsync(_dir, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Checks_load_without_a_preview_section()
    {
        var checks = await LoadAsync("""
            { "checks": { "Unit": { "cwd": "src", "command": "dotnet test", "paths": ["src/**"], "aliases": ["dotnet test"], "report": { "format": "TRX", "path": "r/*.trx" } } } }
            """);

        var unit = checks["unit"];
        Assert.Equal("dotnet test", unit.Command);
        Assert.Equal(["src/**"], unit.Paths);
        Assert.Equal("TRX", unit.Report!.Format);
    }

    [Fact]
    public async Task A_worktree_without_checks_or_config_has_none()
    {
        Assert.Empty(await LoadAsync("""{ "preview": {} }"""));
        File.Delete(Path.Combine(_dir, PreviewConfigLoader.ConfigFileName));
        Assert.Empty(await new PreviewConfigLoader(new ServiceCollection().BuildServiceProvider().GetRunFiles()).LoadChecksAsync(_dir, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("""{ "checks": { "a/b": { "command": "x" } } }""", "Check name 'a/b'")]
    [InlineData("""{ "checks": { "t": { "command": " " } } }""", "Check 't' has no command")]
    [InlineData("""{ "checks": { "t": { "command": "x", "cwd": "/abs" } } }""", "Check 't' has cwd '/abs'")]
    [InlineData("""{ "checks": { "t": { "command": "x", "cwd": "../up" } } }""", "Check 't' has cwd '../up'")]
    [InlineData("""{ "checks": { "t": { "command": "x", "paths": ["a/../../b"] } } }""", "Check 't' has paths entry")]
    [InlineData("""{ "checks": { "t": { "command": "x", "paths": [""] } } }""", "Check 't' has an empty paths entry")]
    [InlineData("""{ "checks": { "t": { "command": "x", "aliases": ["ok", " "] } } }""", "Check 't' has an empty alias")]
    [InlineData("""{ "checks": { "t": { "command": "x", "report": { "format": "tap", "path": "r.xml" } } } }""", "Check 't' has report format 'tap': it must be one of junit, trx")]
    [InlineData("""{ "checks": { "t": { "command": "x", "report": { "format": "junit", "path": "/tmp/r.xml" } } } }""", "Check 't' has report path '/tmp/r.xml'")]
    [InlineData("""{ "checks": { "t": { "command": "x", "report": { "format": "junit", "path": "" } } } }""", "Check 't' has an empty report path")]
    [InlineData("""{ "checks": { "t": { "command": "x", "report": { "format": "junit", "path": "out/*/r.xml" } } } }""", "Check 't' has report path 'out/*/r.xml': only its last segment")]
    [InlineData("""{ "checks": { "t": { "command": 5 } } }""", "ild.config.json is not valid")]
    [InlineData("""{ "checks": { "t": null } }""", "Check 't' is not an object")]
    [InlineData("""{ "checks": { "Unit": { "command": "x" }, "unit": { "command": "y" } } }""", "Check name 'unit' is defined twice")]
    public async Task An_invalid_check_is_refused_with_an_error_naming_it(string json, string expected)
    {
        var error = await Assert.ThrowsAsync<CheckUnavailableException>(() => LoadAsync(json));

        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public async Task A_name_longer_than_the_column_that_stores_it_is_refused()
    {
        var name = new string('a', CheckExecution.MaxCheckLength + 1);

        var error = await Assert.ThrowsAsync<CheckUnavailableException>(() => LoadAsync($"{{ \"checks\": {{ \"{name}\": {{ \"command\": \"x\" }} }} }}"));

        Assert.Contains($"Check name '{name}' is longer than 128", error.Message);
    }

    [Fact]
    public async Task This_repositorys_own_checks_are_valid()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "ILD.sln"))) root = Path.GetDirectoryName(root)!;

        var checks = await new PreviewConfigLoader(new ServiceCollection().BuildServiceProvider().GetRunFiles())
            .LoadChecksAsync(root, TestContext.Current.CancellationToken);

        Assert.Equal(["docs", "dotnet", "e2e", "explore", "frontend", "lint", "storybook"], checks.Keys.Order());
        Assert.Equal(["explore"], checks.Where(check => check.Value.OnDemand).Select(check => check.Key));
    }
}
