using ILD.Core.Services.Implementations.Checks;
using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Tests;

public class CheckResultAnalysisTests
{
    private const CheckTestOutcome P = CheckTestOutcome.Passed;
    private const CheckTestOutcome F = CheckTestOutcome.Failed;
    private const CheckTestOutcome S = CheckTestOutcome.Skipped;

    private static CheckExecution Attempt(params (string Name, CheckTestOutcome Outcome)[] tests)
        => new()
        {
            State = tests.Any(t => t.Outcome == F) ? CheckExecutionState.Failed : CheckExecutionState.Passed,
            TestResults = tests.Select(t => new CheckTestResult { Name = t.Name, Outcome = t.Outcome }).ToList(),
        };

    /// <summary>The attempts in the order given, the last one latest.</summary>
    private static CheckSummary Summary(params CheckExecution[] attempts)
    {
        for (var i = 0; i < attempts.Length; i++)
            attempts[i].Attempt = i + 1;
        return CheckResultAnalysis.Summarize(attempts);
    }

    private static CheckTestSummary Test(CheckSummary summary, string name) => summary.Tests.Single(t => t.Name == name);

    [Fact]
    public void Attempts_are_summarised_as_passed_over_total()
    {
        var summary = Summary(Attempt(("a", P)), Attempt(("a", F)), Attempt(("a", P)), Attempt(("a", P)), Attempt(("a", P)));

        Assert.Equal("passed 4/5", summary.Description);
    }

    [Fact]
    public void Executions_that_did_not_finish_are_not_attempts()
    {
        var cancelled = new CheckExecution { State = CheckExecutionState.Cancelled };

        Assert.Equal("passed 1/1", Summary(Attempt(("a", P)), cancelled).Description);
    }

    [Fact]
    public void A_test_that_always_passes_is_passing()
    {
        var summary = Summary(Attempt(("a", P)), Attempt(("a", P)));

        Assert.Equal(CheckTestStatus.Passing, Test(summary, "a").Status);
    }

    [Fact]
    public void A_test_that_fails_in_every_attempt_is_failing()
    {
        var summary = Summary(Attempt(("a", F)), Attempt(("a", F)));

        Assert.Equal(CheckTestStatus.Failing, Test(summary, "a").Status);
    }

    [Fact]
    public void A_test_that_both_passed_and_failed_is_flaky_with_its_failure_count()
    {
        var summary = Summary(Attempt(("a", P)), Attempt(("a", P)), Attempt(("a", F)), Attempt(("a", P)), Attempt(("a", P)));

        var a = Test(summary, "a");
        Assert.Equal(CheckTestStatus.Flaky, a.Status);
        Assert.Equal("failed 1/5", a.Description);
        Assert.Same(a, Assert.Single(summary.Tests, t => t.Status == CheckTestStatus.Flaky));
    }

    [Fact]
    public void A_test_missing_from_some_attempts_is_judged_on_the_attempts_that_ran_it()
    {
        var summary = Summary(Attempt(("a", F), ("b", P)), Attempt(("a", F)), Attempt(("a", F), ("b", F)));

        Assert.Equal(CheckTestStatus.Failing, Test(summary, "a").Status);
        var b = Test(summary, "b");
        Assert.Equal(CheckTestStatus.Flaky, b.Status);
        Assert.Equal("failed 1/2", b.Description);
    }

    [Fact]
    public void A_skip_is_not_a_run_and_a_test_that_only_skipped_is_left_out()
    {
        var summary = Summary(Attempt(("a", F), ("s", S)), Attempt(("a", S)), Attempt(("a", F)));

        Assert.Equal(CheckTestStatus.Failing, Test(summary, "a").Status);
        Assert.Equal(2, Test(summary, "a").Ran);
        Assert.DoesNotContain(summary.Tests, t => t.Name == "s");
    }

    [Fact]
    public void Counts_are_the_latest_attempts_results_with_flaky_tests_beside_them()
    {
        var summary = Summary(
            Attempt(("ok", P), ("bad", F), ("sometimes", P), ("skip", S), ("ranonce", S)),
            Attempt(("ok", P), ("bad", F), ("sometimes", F), ("skip", S), ("ranonce", P)));

        Assert.Equal((5, 2, 2, 1, 1), (summary.Total, summary.Passed, summary.Failed, summary.Flaky, summary.Skipped));
    }

    [Fact]
    public void Results_that_share_a_name_are_counted_each()
    {
        var summary = Summary(Attempt(("a", P), ("a", P), ("b", P), ("b", S), ("c", S), ("c", S)));

        Assert.Equal((6, 3, 0, 3), (summary.Total, summary.Passed, summary.Failed, summary.Skipped));
        Assert.Equal(["a", "b"], summary.Tests.Select(t => t.Name));
    }

    [Fact]
    public void Tests_that_share_a_name_are_still_found_flaky_across_attempts()
    {
        var summary = Summary(Attempt(("a", P), ("a", P)), Attempt(("a", P), ("a", F)));

        Assert.Equal(CheckTestStatus.Flaky, Test(summary, "a").Status);
        Assert.Equal((1, 1, 1), (summary.Passed, summary.Failed, summary.Flaky));
    }

    [Fact]
    public void The_latest_attempt_is_the_one_that_ended_last()
    {
        var later = Attempt(("a", P), ("b", P));
        later.EndedAt = new DateTime(2026, 1, 2);
        var earlier = Attempt(("a", P));
        earlier.EndedAt = new DateTime(2026, 1, 1);

        Assert.Equal(2, CheckResultAnalysis.Summarize([later, earlier]).Passed);
    }

    [Fact]
    public void Test_counts_are_taken_from_the_summary_and_absent_without_tests()
    {
        var summary = Summary(
            Attempt(("ok", P), ("bad", F), ("skip", S)),
            Attempt(("ok", P), ("bad", F), ("skip", S)));

        Assert.Equal(new CheckTestCounts(3, 1, 1, 0, 1), CheckTestCounts.Of(summary));
        Assert.Equal("3 tests: 1 passed, 1 failed, 1 skipped", CheckTestCounts.Of(summary)!.Description);
        Assert.Null(CheckTestCounts.Of(Summary(Attempt())));
    }

    [Fact]
    public void A_name_twice_in_one_attempt_fails_that_attempt_if_either_failed()
    {
        var summary = Summary(Attempt(("a", P), ("a", F)), Attempt(("a", P), ("a", P)));

        Assert.Equal(CheckTestStatus.Flaky, Test(summary, "a").Status);
        Assert.Equal(2, Test(summary, "a").Ran);
    }

    [Fact]
    public void Compare_sorts_every_test_into_its_bucket()
    {
        var from = Summary(
            Attempt(("fixed", F), ("both", F), ("broken", P), ("flaky-before", P), ("flaky-after", P), ("failed-then-flaky", F), ("same", P)),
            Attempt(("fixed", F), ("both", F), ("broken", P), ("flaky-before", F), ("flaky-after", P), ("failed-then-flaky", F), ("same", P)));
        var to = Summary(
            Attempt(("fixed", P), ("both", F), ("broken", F), ("flaky-before", F), ("flaky-after", P), ("failed-then-flaky", P), ("same", P), ("added-red", F)),
            Attempt(("fixed", P), ("both", F), ("broken", F), ("flaky-before", F), ("flaky-after", F), ("failed-then-flaky", F), ("same", P), ("added-red", F)));

        var comparison = CheckResultAnalysis.Compare(from, to);

        Assert.Equal(["added-red", "broken"], comparison.NewlyFailing);
        Assert.Equal(["fixed"], comparison.NewlyPassing);
        Assert.Equal(["both"], comparison.FailingInBoth);
        Assert.Equal(["failed-then-flaky", "flaky-after", "flaky-before"], comparison.FlakyInEither);
    }

    [Fact]
    public void A_test_that_only_fails_sometimes_is_never_newly_failing()
    {
        var from = Summary(Attempt(("a", P)), Attempt(("a", P)));
        var to = Summary(Attempt(("a", F)), Attempt(("a", P)));

        var comparison = CheckResultAnalysis.Compare(from, to);

        Assert.Empty(comparison.NewlyFailing);
        Assert.Equal(["a"], comparison.FlakyInEither);
    }
}
