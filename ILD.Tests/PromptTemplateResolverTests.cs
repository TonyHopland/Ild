using ILD.Core.Services.Implementations.Checks;
using ILD.Data;
using ILD.Tests.Fakes;
using ILD.Core.Services.RunHosts.Local;
using System.Collections.Generic;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;

namespace ILD.Tests;

public class PromptTemplateResolverTests
{
    private static readonly PromptTemplateResolver Resolver = new(host: LocalRunHost.Shared);

    [Fact]
    public void Render_substitutes_the_linked_issue()
    {
        var ctx = new PromptContext(
            WorkItemIssueUrl: "https://github.com/o/r/issues/12", WorkItemIssueNumber: "12", WorkItemIssueRef: "#12");

        var result = Resolver.Render("{{WorkItem.IssueUrl}}|{{WorkItem.IssueNumber}}|Closes {{WorkItem.IssueRef}}", ctx);

        Assert.Equal("https://github.com/o/r/issues/12|12|Closes #12", result);
    }

    [Fact]
    public void Render_leaves_the_issue_placeholders_empty_without_a_linked_issue()
    {
        var result = Resolver.Render("[{{WorkItem.IssueUrl}}][{{WorkItem.IssueNumber}}][{{WorkItem.IssueRef}}]", new PromptContext());

        Assert.Equal("[][][]", result);
    }

    [Fact]
    public void Render_does_not_scan_an_issue_value_again()
    {
        var ctx = new PromptContext(WorkItemTitle: "T", WorkItemIssueRef: "{{WorkItem.Title}}");

        Assert.Equal("{{WorkItem.Title}}", Resolver.Render("{{WorkItem.IssueRef}}", ctx));
    }

    [Theory]
    [InlineData("WorkItem.IssueUrl")]
    [InlineData("WorkItem.IssueNumber")]
    [InlineData("WorkItem.IssueRef")]
    public void The_issue_placeholders_are_known_names(string name)
    {
        Assert.True(PromptPlaceholderRegistry.IsKnown(name));
        Assert.True(PromptPlaceholderRegistry.UsesIssue("x {{" + name + "}}"));
    }

    [Fact]
    public void Render_substitutes_a_loop_variable()
    {
        var ctx = new PromptContext(RunVariables: new Dictionary<string, string>
        {
            ["handoff"] = "ship it",
        });

        var result = Resolver.Render("Note: {{Var.handoff}}", ctx);

        Assert.Equal("Note: ship it", result);
    }

    [Fact]
    public void Render_matches_loop_variable_names_case_insensitively()
    {
        // The renderer builds the variable map with an ordinal-ignore-case
        // comparer, so a template author needn't match the exact casing the
        // agent used when it wrote the variable.
        var ctx = new PromptContext(RunVariables: new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase) { ["Summary"] = "all good" });

        var result = Resolver.Render("{{Var.summary}}", ctx);

        Assert.Equal("all good", result);
    }

    [Fact]
    public void Render_substitutes_the_work_item_id_without_scanning_it_again()
    {
        var ctx = new PromptContext(WorkItemId: "{{WorkItem.Title}}", WorkItemTitle: "never");

        Assert.Equal("id={{WorkItem.Title}}", Resolver.Render("id={{WorkItem.Id}}", ctx));
    }

    [Fact]
    public void Render_emits_empty_for_a_loop_variable_not_yet_set()
    {
        // The producing node may run after this template is rendered, so an
        // unset loop variable resolves to empty rather than leaking the token.
        var ctx = new PromptContext(RunVariables: new Dictionary<string, string>());

        var result = Resolver.Render("before[{{Var.missing}}]after", ctx);

        Assert.Equal("before[]after", result);
    }

    [Fact]
    public void Render_emits_empty_for_a_loop_variable_when_no_variables_supplied()
    {
        var result = Resolver.Render("[{{Var.handoff}}]", new PromptContext());

        Assert.Equal("[]", result);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(128, true)]
    [InlineData(129, false)]
    public void IsValidVariableName_bounds_length_to_the_name_column(int length, bool expected)
    {
        // Names are capped at 128 chars to match the LoopRunVariable.Name
        // column, so a pattern-shaped but over-long name can never overflow it.
        var name = new string('a', length);

        Assert.Equal(expected, PromptPlaceholderRegistry.IsValidVariableName(name));
    }

    private static readonly CheckNodeResult[] Results =
    [
        new("unit", "failed", "tree-unit", "passed 0/1", ["Calc.Adds", "Calc.Subtracts"], [], false, AttemptCount: 1, TestCounts: new CheckTestCounts(3, 1, 2, 0, 0)),
        new("e2e.web", "passed", "tree-e2e", "passed 4/5", [], ["Login.Redirects (failed 1/5)"], true, AttemptCount: 5, TestCounts: new CheckTestCounts(10, 9, 0, 1, 1)),
        new("lint", CheckResultFields.NotRun, "tree-lint", "", [], [], false),
    ];

    [Theory]
    [InlineData("{{Checks.Status}}", "failed")]
    [InlineData("{{Checks.unit.Status}}", "failed")]
    [InlineData("{{Checks.UNIT.treehash}}", "tree-unit")]
    [InlineData("{{Checks.unit.Attempts}}", "passed 0/1")]
    [InlineData("{{Checks.unit.FailedTests}}", "Calc.Adds, Calc.Subtracts")]
    [InlineData("{{Checks.unit.FlakyTests}}", "none")]
    [InlineData("{{Checks.unit.DefinitionChanged}}", "no")]
    [InlineData("{{Checks.e2e.web.Status}}", "passed")]
    [InlineData("{{Checks.e2e.web.FlakyTests}}", "Login.Redirects (failed 1/5)")]
    [InlineData("{{Checks.e2e.web.DefinitionChanged}}", "yes")]
    [InlineData("{{Checks.lint.Status}}", "not run at current tree")]
    [InlineData("{{Checks.nope.Status}}", "check 'nope' is not defined")]
    public void Render_reads_the_check_results(string template, string expected)
    {
        Assert.Equal(expected, Resolver.Render(template, new PromptContext(Checks: Results)));
    }

    [Fact]
    public void Render_summarizes_every_check_with_its_warnings()
    {
        var summary = Resolver.Render("{{Checks.Summary}}", new PromptContext(Checks: Results));

        Assert.Equal(
            """
            Checks: failed
            - unit: failed (3 tests: 1 passed, 2 failed; tree tree-unit)
              Failed tests: Calc.Adds, Calc.Subtracts
            - e2e.web: passed (10 tests: 9 passed, 1 flaky, 1 skipped; attempts: passed 4/5; tree tree-e2e)
              Flaky tests: Login.Redirects (failed 1/5)
              Warning: definition changed in this branch
            - lint: not run at current tree (tree tree-lint)
            """.Replace("\r\n", "\n"),
            summary);
    }

    [Fact]
    public void Render_leaves_text_a_check_result_pulls_in_unexpanded()
    {
        var results = new[] { new CheckNodeResult("unit", "failed", "t", "", ["{{Var.secret}}"], [], false) };

        var text = Resolver.Render("{{Checks.unit.FailedTests}}", new PromptContext(Checks: results, RunVariables: new Dictionary<string, string> { ["secret"] = "x" }));

        Assert.Equal("{{Var.secret}}", text);
    }

    [Fact]
    public void Summary_shows_counts_only_when_there_are_tests_and_attempts_only_above_one()
    {
        var results = new[]
        {
            new CheckNodeResult("a", "passed", "t", "passed 1/1", [], [], false, AttemptCount: 1, TestCounts: new CheckTestCounts(1, 1, 0, 0, 0)),
            new CheckNodeResult("b", "passed", "t", "passed 1/1", [], [], false, AttemptCount: 1),
            new CheckNodeResult("c", "failed", "t", "passed 4/5", [], [], false, AttemptCount: 5),
        };

        Assert.Equal(
            "Checks: failed\n- a: passed (1 test: 1 passed; tree t)\n- b: passed (tree t)\n- c: failed (attempts: passed 4/5; tree t)",
            CheckNodeResults.Summary(results));
    }

    [Fact]
    public void A_definition_that_could_not_be_compared_is_a_warning_and_renders_as_such()
    {
        var results = new[] { new CheckNodeResult("unit", "passed", "t", "passed 1/1", [], [], false, "no base") };

        Assert.Equal("could not be compared", Resolver.Render("{{Checks.unit.DefinitionChanged}}", new PromptContext(Checks: results)));
        Assert.Equal(["definition could not be compared with the base: no base"], results[0].Warnings);
    }

    [Fact]
    public void Render_marks_check_placeholders_unavailable_when_the_results_could_not_be_read()
    {
        Assert.Equal($"[{CheckNodeResults.Unavailable}][{CheckNodeResults.Unavailable}]", Resolver.Render("[{{Checks.Status}}][{{Checks.unit.Status}}]", new PromptContext()));
    }
}

public class PromptTemplateResolverWorkTreeFileTests
{
    private const string Worktree = "/fake-worktrees/wt";

    private static FakeRunHost Host() => new FakeRunHost()
        .WithFile("/etc/passwd", "root:x:0:0")
        .WithFile("/fake-worktrees/x", "outside")
        .WithFile(Worktree + "/docs/a.md", "inside");

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("../x")]
    [InlineData("a/../../x")]
    [InlineData("a\\..\\..\\x")]
    [InlineData("docs/../docs/a.md")]
    public async Task A_file_named_by_a_rooted_path_or_a_parent_segment_is_never_read(string path)
    {
        var resolver = new PromptTemplateResolver(Host());

        var files = await resolver.ReadWorkTreeFilesAsync($"{{{{WorkTree.File:{path}}}}}", Worktree, TestContext.Current.CancellationToken);

        Assert.Empty(files);
    }

    [Fact]
    public async Task A_file_in_the_worktree_is_read()
    {
        var resolver = new PromptTemplateResolver(Host());

        var files = await resolver.ReadWorkTreeFilesAsync("{{WorkTree.File:docs/a.md}}", Worktree, TestContext.Current.CancellationToken);

        Assert.Equal("inside", files["docs/a.md"]);
    }
}
