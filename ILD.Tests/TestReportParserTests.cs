using System.Text;
using ILD.Core.Services.Implementations.Checks;
using ILD.Data.Entities;
using ILD.Data.Enums;

namespace ILD.Tests;

public class TestReportParserTests
{
    private static FileStream Fixture(string name) => File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "reports", name));

    private static MemoryStream Text(string xml) => new(Encoding.UTF8.GetBytes(xml));

    [Fact]
    public void Vitest_junit_gives_names_outcomes_durations_and_the_failure()
    {
        using var report = Fixture("vitest-junit.xml");

        var results = TestReportParser.Parse("junit", report);

        Assert.Collection(results,
            adds =>
            {
                Assert.Equal("src/sample.test.ts.math > adds", adds.Name);
                Assert.Equal(CheckTestOutcome.Passed, adds.Outcome);
                Assert.Equal(7, adds.DurationMs);
                Assert.Null(adds.Message);
            },
            fails =>
            {
                Assert.Equal("src/sample.test.ts.math > fails on purpose", fails.Name);
                Assert.Equal(CheckTestOutcome.Failed, fails.Outcome);
                Assert.Equal(27, fails.DurationMs);
                Assert.StartsWith("expected 2 to be 3 // Object.is equality", fails.Message);
                Assert.Contains("src/sample.test.ts:4:48", fails.Message);
            },
            skipped =>
            {
                Assert.Equal("src/sample.test.ts.math > is skipped", skipped.Name);
                Assert.Equal(CheckTestOutcome.Skipped, skipped.Outcome);
                Assert.Equal(0, skipped.DurationMs);
            });
    }

    [Fact]
    public void Dotnet_trx_gives_names_outcomes_durations_and_the_failure_with_its_stack()
    {
        using var report = Fixture("dotnet-test.trx");

        var results = TestReportParser.Parse("trx", report).ToDictionary(r => r.Name);

        Assert.Equal(3, results.Count);
        var adds = results["Sample.MathTests.Adds"];
        Assert.Equal(CheckTestOutcome.Passed, adds.Outcome);
        Assert.Equal(1, adds.DurationMs);
        Assert.Null(adds.Message);

        var fails = results["Sample.MathTests.FailsOnPurpose"];
        Assert.Equal(CheckTestOutcome.Failed, fails.Outcome);
        Assert.Equal(26, fails.DurationMs);
        Assert.Contains("Expected: 3", fails.Message);
        Assert.Contains("at Sample.MathTests.FailsOnPurpose()", fails.Message);

        var skipped = results["Sample.MathTests.IsSkipped"];
        Assert.Equal(CheckTestOutcome.Skipped, skipped.Outcome);
        Assert.Null(skipped.Message);
    }

    [Fact]
    public void Xunit_trx_under_the_testing_platform_gives_names_outcomes_durations_and_the_failure()
    {
        // Written by `dotnet test --project … --report-xunit-trx`, the form the repository's own dotnet check uses.
        using var report = Fixture("xunit-mtp.trx");

        var results = TestReportParser.Parse("trx", report);

        Assert.Collection(results,
            skipped =>
            {
                Assert.Equal("Sample.MathTests.IsSkipped", skipped.Name);
                Assert.Equal(CheckTestOutcome.Skipped, skipped.Outcome);
                Assert.Null(skipped.Message);
            },
            adds =>
            {
                Assert.Equal("Sample.MathTests.Adds", adds.Name);
                Assert.Equal(CheckTestOutcome.Passed, adds.Outcome);
                Assert.Equal(8, adds.DurationMs);
                Assert.Null(adds.Message);
            },
            fails =>
            {
                Assert.Equal("Sample.MathTests.FailsOnPurpose", fails.Name);
                Assert.Equal(CheckTestOutcome.Failed, fails.Outcome);
                Assert.Equal(1, fails.DurationMs);
                Assert.StartsWith("Assert.Equal() Failure: Values differ\nExpected: 3\nActual:   2", fails.Message);
                Assert.Contains("at Sample.MathTests.FailsOnPurpose() in /work/Sample/T.cs:line 11", fails.Message);
            });
    }

    [Fact]
    public void An_error_element_is_a_failure_and_a_long_message_is_trimmed()
    {
        var xml = $"""<testsuite><testcase classname="C" name="t" time="1.5"><error message="boom">{new string('x', 10_000)}</error></testcase></testsuite>""";

        var result = Assert.Single(TestReportParser.Parse("junit", Text(xml)));

        Assert.Equal("C.t", result.Name);
        Assert.Equal(CheckTestOutcome.Failed, result.Outcome);
        Assert.Equal(1500, result.DurationMs);
        Assert.Equal(CheckTestResult.MaxMessageLength, result.Message!.Length);
        Assert.StartsWith("boom\nxxx", result.Message);
    }

    [Theory]
    [InlineData("junit", "not xml at all")]
    [InlineData("junit", "<testsuite><testcase></testsuite>")]
    [InlineData("junit", "<html/>")]
    [InlineData("trx", "<TestRun>")]
    [InlineData("trx", "<testsuite/>")]
    [InlineData("junit", """<!DOCTYPE x [<!ENTITY a SYSTEM "file:///etc/passwd">]><testsuite><testcase name="&a;"/></testsuite>""")]
    public void A_report_that_is_not_valid_is_a_format_error(string format, string xml)
        => Assert.Throws<FormatException>(() => TestReportParser.Parse(format, Text(xml)));
}
