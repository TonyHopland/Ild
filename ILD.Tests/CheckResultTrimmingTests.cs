using System.Text.Json;
using ILD.Api.Controllers;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>What is left of a finished run's test results, over SQLite.</summary>
public sealed class CheckResultTrimmingTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly CheckExecutionStore _store;
    private readonly LoopTemplateVersion _version;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public CheckResultTrimmingTests()
    {
        _store = new CheckExecutionStore(_db.Context);
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        _version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1 };
        _db.Context.AddRange(template, _version);
        _db.Context.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private Guid Run(LoopRunStatus status, string? workItemId = null, int minute = 0, Guid? id = null)
    {
        var run = new LoopRun
        {
            Id = id ?? Guid.NewGuid(), WorkItemId = workItemId ?? Guid.NewGuid().ToString(), LoopTemplateVersionId = _version.Id,
            Status = status, RecoveryPolicy = RecoveryPolicy.AutoResume, StartedAt = new DateTime(2025, 1, 1, 0, minute, 0, DateTimeKind.Utc),
        };
        _db.Context.LoopRuns.Add(run);
        _db.Context.SaveChanges();
        return run.Id;
    }

    private async Task<Guid> Attempt(Guid runId, params (string Name, CheckTestOutcome Outcome)[] tests)
    {
        var row = await _store.QueueAsync(runId, "unit", "tree", "definition", Ct);
        await _store.StartAsync(row.Id, "tree", Ct);
        var failed = tests.Any(t => t.Outcome == CheckTestOutcome.Failed);
        await _store.FinishAsync(row.Id, failed ? CheckExecutionState.Failed : CheckExecutionState.Passed, failed ? 1 : 0, Ct,
            tests.Select(t => new CheckTestResult
            {
                Name = t.Name, Outcome = t.Outcome, Message = t.Outcome == CheckTestOutcome.Failed ? $"{t.Name} broke" : null,
            }).ToList());
        return row.Id;
    }

    private async Task FlakyRun(Guid runId)
    {
        await Attempt(runId, ("Steady", CheckTestOutcome.Passed), ("Flaky", CheckTestOutcome.Passed), ("Later", CheckTestOutcome.Skipped));
        await Attempt(runId, ("Steady", CheckTestOutcome.Passed), ("Flaky", CheckTestOutcome.Failed), ("Later", CheckTestOutcome.Skipped));
    }

    private async Task<List<string>> StoredAsync(Guid runId)
    {
        using var db = _db.Fresh();
        return (await db.CheckTestResults.Where(r => r.CheckExecution!.LoopRunId == runId).ToListAsync(Ct))
            .Select(r => $"{r.Name} {r.Outcome}").Order(StringComparer.Ordinal).ToList();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Trimming_keeps_the_counts_the_failures_and_the_flaky_summary(bool finishedBeforeCountsWereKept)
    {
        var run = Run(LoopRunStatus.Completed);
        await FlakyRun(run);
        if (finishedBeforeCountsWereKept)
            await _db.Context.CheckExecutions.ExecuteUpdateAsync(s => s
                .SetProperty(c => c.PassedTests, (int?)null)
                .SetProperty(c => c.FailedTests, (int?)null)
                .SetProperty(c => c.SkippedTests, (int?)null), Ct);

        async Task AssertKept()
        {
            var rows = await _store.ListSummarizedAsync(run, ct: Ct);
            Assert.DoesNotContain(rows.SelectMany(r => r.TestResults), t => t.Name != "Flaky");
            Assert.Equal("Flaky broke", Assert.Single(rows[1].TestResults).Message);
            var summary = CheckResultAnalysis.SummarizeLatestDefinition(rows);
            Assert.Equal((1, 1, 1), (summary.Passed, summary.Failed, summary.Skipped));
            Assert.Equal("failed 1/2", Assert.Single(summary.Tests).Description);
        }

        await AssertKept();
        foreach (var execution in await _store.ListUntrimmedAsync(Ct))
            await _store.TrimTestResultsAsync(execution.Id, execution.RunStatus, Ct);

        Assert.Equal(["Flaky Failed", "Flaky Passed"], await StoredAsync(run));
        Assert.Empty(await _store.ListUntrimmedAsync(Ct));
        await AssertKept();
    }

    [Fact]
    public async Task The_trimmer_leaves_runs_that_are_active_or_can_be_retried()
    {
        // First by id and by age, so that the trimmer comes to it before the others.
        var timingOut = Run(LoopRunStatus.Failed, "timing-out", id: new Guid("00000000-0000-0000-0000-000000000001"));
        var active = Run(LoopRunStatus.Running);
        var retryable = Run(LoopRunStatus.Failed, "in-play", minute: 2);
        var superseded = Run(LoopRunStatus.Failed, "in-play", minute: 1);
        var completed = Run(LoopRunStatus.Completed);
        var checking = Run(LoopRunStatus.Cancelled);
        foreach (var run in new[] { timingOut, active, retryable, superseded, completed, checking })
            await Attempt(run, ("Steady", CheckTestOutcome.Passed));
        await _store.QueueAsync(checking, "unit", "tree", "definition", Ct);

        var workItems = new Mock<IWorkItemManager>();
        workItems.Setup(w => w.GetWorkItemAsync("in-play"))
            .ReturnsAsync(new WorkItemView { Id = "in-play", Status = RemoteWorkItemStatus.HumanFeedback });
        workItems.Setup(w => w.GetWorkItemAsync("timing-out")).ThrowsAsync(new TaskCanceledException("The request timed out."));
        var services = new ServiceCollection();
        services.AddScoped<ICheckExecutionStore>(_ => new CheckExecutionStore(_db.Fresh()));
        services.AddScoped<ILoopRunStore>(_ => new LoopRunStore(_db.Fresh()));
        services.AddSingleton(workItems.Object);
        using var provider = services.BuildServiceProvider();

        await new CheckResultTrimmer(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<CheckResultTrimmer>.Instance)
            .TrimOnceAsync(Ct);

        foreach (var kept in new[] { timingOut, active, retryable, checking })
            Assert.Single(await StoredAsync(kept));
        foreach (var trimmed in new[] { superseded, completed })
            Assert.Empty(await StoredAsync(trimmed));
    }

    [Fact]
    public async Task A_comparison_with_a_trimmed_tree_is_refused()
    {
        var run = Run(LoopRunStatus.Completed);
        await FlakyRun(run);
        var services = new ServiceCollection();
        services.AddScoped<ICheckExecutionStore>(_ => new CheckExecutionStore(_db.Fresh()));
        using var provider = services.BuildServiceProvider();
        var checks = new RunChecks(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<RunChecks>.Instance);
        await checks.CompareAsync(run, "unit", "tree", "tree", Ct);

        foreach (var execution in await _store.ListUntrimmedAsync(Ct))
            await _store.TrimTestResultsAsync(execution.Id, execution.RunStatus, Ct);

        var error = await Assert.ThrowsAsync<CheckUnavailableException>(() => checks.CompareAsync(run, "unit", "tree", "tree", Ct));
        Assert.Contains("removed", error.Message);
    }

    [Fact]
    public async Task The_run_view_reads_the_same_before_and_after_trimming()
    {
        var run = Run(LoopRunStatus.Completed);
        await FlakyRun(run);
        var checks = new Mock<IRunChecks>();
        checks.Setup(c => c.ReadCurrentAsync(run, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CheckCurrentTree("unit", "tree", false, null)]);
        var events = new Mock<IEventLogStore>();
        events.Setup(e => e.GetByRunIdAfterAsync(run, 0, long.MaxValue, It.IsAny<IReadOnlyCollection<EventType>>())).ReturnsAsync([]);
        var controller = new LoopRunChecksController(checks.Object, _db.LoopRuns, _store, events.Object, NullLogger<LoopRunChecksController>.Instance);

        async Task<string> View() => JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await controller.Get(run.ToString(), Ct)).Value);

        var before = await View();
        foreach (var execution in await _store.ListUntrimmedAsync(Ct))
            await _store.TrimTestResultsAsync(execution.Id, execution.RunStatus, Ct);

        Assert.Equal(before, await View());
        Assert.Contains("Flaky broke", before);
        Assert.Contains("flaky tests: Flaky (failed 1/2)", before);
    }
}
