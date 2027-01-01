using ILD.Core.Services.RunHosts.Local;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Core.Services.Implementations.Checks;
using ILD.Data.Enums;
using Moq;

namespace ILD.Tests;

public class PromptRenderingServiceTests
{
    private static readonly WorkItemView WorkItem = new()
    {
        Id = "WI-1",
        Title = "Title",
        Description = "Body",
    };

    /// <summary>A run whose event log a test writes, and the renderer that reads it.</summary>
    private sealed class Run : IDisposable
    {
        private readonly TestDb _db = new();
        private readonly EventLogService _events;
        private readonly Guid _versionId;
        public Guid Id { get; }
        public PromptRenderingService Renderer { get; }

        public Run(IRunChecks? checks = null, IIssueTracker? issues = null)
        {
            _events = new EventLogService(_db.EventLogs, new NoopRunNotifier());
            _versionId = RunTimeline.SeedVersion(_db);
            Id = RunTimeline.SeedRun(_db, "WI-1", _versionId, LoopRunStatus.Running).Id;
            Renderer = new PromptRenderingService(new PromptTemplateResolver(host: LocalRunHost.Shared), _db.EventLogs,
                new RunConversationService(_db.EventLogs, _db.LoopRuns), _db.LoopRuns, _db.GlobalVariables, checks: checks, issues: issues);
        }

        /// <summary>One execution of a fresh node of <paramref name="type"/> completing with <paramref name="output"/>.</summary>
        public Task Completed(NodeType type, string label, string output)
        {
            var node = RunTimeline.SeedNode(_db, _versionId, type, label);
            var runNode = RunTimeline.SeedRunNode(_db, Id, node, LoopRunNodeStatus.Succeeded);
            return _events.AppendAsync(Id, EventType.NodeCompleted, output, node.Id, runNode.Id);
        }

        public Task Event(EventType type, string data) => _events.AppendAsync(Id, type, data);

        public Task SetLoopVariable(string name, string value) => _db.LoopRuns.SetVariableAsync(Id, name, value);

        /// <summary>A variable row written directly, as a build that stored names case-sensitively could leave it.</summary>
        public void SeedLegacyVariable(string name, string value, DateTime updatedAt)
        {
            _db.Context.LoopRunVariables.Add(new LoopRunVariable { LoopRunId = Id, Name = name, Value = value, CreatedAt = updatedAt, UpdatedAt = updatedAt });
            _db.Context.SaveChanges();
        }

        /// <summary>Creates or changes a global variable, as Settings → Global variables does.</summary>
        public void SetGlobal(string name, string value)
        {
            var db = _db.Context;
            var existing = db.Set<GlobalVariable>().FirstOrDefault(g => g.NormalizedName == name.ToUpperInvariant());
            if (existing is null)
                db.Set<GlobalVariable>().Add(new GlobalVariable
                {
                    Id = Guid.NewGuid(),
                    Name = name,
                    NormalizedName = name.ToUpperInvariant(),
                    Value = value,
                    UpdatedAt = DateTime.UtcNow,
                });
            else
                existing.Value = value;
            db.SaveChanges();
        }

        public Task<string> RenderAsync(string template, WorkItemView workItem) => Renderer.RenderAsync(template, Id, workItem, null);

        public Task<string> RenderAsync(string template) => Renderer.RenderAsync(template, Id, WorkItem, null);

        public void Dispose() => _db.Dispose();
    }

    private static readonly WorkItemView Linked = new()
    {
        Id = "WI-1",
        Title = "Title",
        RepositoryId = Guid.NewGuid(),
        IssueUrl = "https://github.com/o/r/issues/12",
    };

    [Fact]
    public async Task The_issue_placeholders_render_what_the_tracker_describes_for_the_stored_link()
    {
        var tracker = new Mock<IIssueTracker>();
        tracker.Setup(t => t.DescribeAsync(Linked.RepositoryId, Linked.IssueUrl))
            .ReturnsAsync(new IssuePlaceholders("https://github.com/o/r/issues/12", "12", "#12"));
        using var run = new Run(issues: tracker.Object);

        var result = await run.RenderAsync("{{WorkItem.IssueUrl}}|{{WorkItem.IssueNumber}}|Closes {{WorkItem.IssueRef}}", Linked);

        Assert.Equal("https://github.com/o/r/issues/12|12|Closes #12", result);
    }

    [Fact]
    public async Task The_issue_of_an_item_whose_repository_is_unknown_here_is_read_through_the_repository_of_its_run()
    {
        var item = new WorkItemView
        {
            Id = "WI-1", IssueUrl = "https://example.com/o/r/issues/12", RunRepositoryId = Guid.NewGuid(),
            StartBlock = new WorkItemStartBlock(WorkItemStartBlockKind.NoRepositoryAddress),
        };
        var tracker = new Mock<IIssueTracker>();
        tracker.Setup(t => t.DescribeAsync(item.RunRepositoryId, item.IssueUrl)).ReturnsAsync(new IssuePlaceholders(item.IssueUrl, "12", "#12"));
        using var run = new Run(issues: tracker.Object);

        Assert.Equal("Closes #12", await run.RenderAsync("Closes {{WorkItem.IssueRef}}", item));
    }

    [Fact]
    public async Task The_issue_placeholders_render_empty_for_a_work_item_without_a_link()
    {
        var unlinked = new WorkItemView { Id = "WI-1", Title = "Title", RepositoryId = Guid.NewGuid() };
        var tracker = new Mock<IIssueTracker>();
        tracker.Setup(t => t.DescribeAsync(unlinked.RepositoryId, null)).ReturnsAsync((IssuePlaceholders?)null);
        using var run = new Run(issues: tracker.Object);

        Assert.Equal("[][][]", await run.RenderAsync("[{{WorkItem.IssueUrl}}][{{WorkItem.IssueNumber}}][{{WorkItem.IssueRef}}]", unlinked));
    }

    [Fact]
    public async Task The_issue_placeholders_render_empty_when_no_tracker_is_available()
    {
        using var run = new Run();

        Assert.Equal("Closes ", await run.RenderAsync("Closes {{WorkItem.IssueRef}}", Linked));
    }

    [Fact]
    public async Task A_failed_issue_read_fails_the_render_instead_of_rendering_empty()
    {
        var tracker = new Mock<IIssueTracker>();
        tracker.Setup(t => t.DescribeAsync(It.IsAny<Guid?>(), It.IsAny<string?>())).ThrowsAsync(new InvalidOperationException("db down"));
        using var run = new Run(issues: tracker.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.RenderAsync("Closes {{WorkItem.IssueRef}}", Linked));
    }

    [Fact]
    public async Task The_tracker_is_not_asked_when_the_template_has_no_issue_placeholder()
    {
        var tracker = new Mock<IIssueTracker>();
        using var run = new Run(issues: tracker.Object);

        await run.RenderAsync("{{WorkItem.Title}}", Linked);

        tracker.Verify(t => t.DescribeAsync(It.IsAny<Guid?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task Conversation_AI_contains_only_AI_node_outputs()
    {
        using var run = new Run();
        await run.Completed(NodeType.AI, "Implementer", "did the work");
        await run.Completed(NodeType.Prompt, "Prompt", "rendered prompt");
        await run.Completed(NodeType.Cmd, "Cmd", "command output");
        await run.Event(EventType.HumanFeedbackReceived, "human note");

        var result = await run.RenderAsync("{{Conversation.AI}}");

        Assert.Equal("[AI · Implementer] did the work", result);
        Assert.DoesNotContain("rendered prompt", result);
        Assert.DoesNotContain("command output", result);
        Assert.DoesNotContain("human note", result);
    }

    [Fact]
    public async Task Conversation_Human_is_verbatim_HumanFeedback_only()
    {
        using var run = new Run();
        await run.Completed(NodeType.AI, "Reviewer", "Reject: do it differently");
        await run.Event(EventType.HumanFeedbackRequested, "please review");
        await run.Event(EventType.HumanFeedbackReceived, "Store the token in the header instead");
        await run.Completed(NodeType.Cmd, "Cmd", "node done");

        var result = await run.RenderAsync("{{Conversation.Human}}");

        Assert.Equal("Store the token in the header instead", result);
        Assert.DoesNotContain("please review", result);
        Assert.DoesNotContain("Reject", result);
    }

    [Fact]
    public async Task Conversation_Full_interleaves_AI_and_Human_in_the_order_they_were_written()
    {
        using var run = new Run();
        await run.Completed(NodeType.AI, "Implementer", "first AI message");
        await run.Event(EventType.HumanFeedbackReceived, "second message from a human");
        await run.Event(EventType.RunParked, "Run Halted");
        await run.Completed(NodeType.AI, "Reviewer", "third message, also AI");

        var result = await run.RenderAsync("{{Conversation.Full}}");

        var expected =
            "[AI · Implementer] first AI message\n\n" +
            "[Human] second message from a human\n\n" +
            "[AI · Reviewer] third message, also AI";
        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task Empty_history_renders_all_conversation_placeholders_as_empty()
    {
        using var run = new Run();

        var result = await run.RenderAsync(
            "F:[{{Conversation.Full}}] A:[{{Conversation.AI}}] H:[{{Conversation.Human}}]");

        Assert.Equal("F:[] A:[] H:[]", result);
    }

    [Fact]
    public async Task A_global_renders_its_value_as_it_is_at_each_render_whatever_the_case_of_the_name()
    {
        using var run = new Run();
        run.SetGlobal("Rules", "be brief");

        Assert.Equal("Rules: be brief / be brief", await run.RenderAsync("Rules: {{Global.Rules}} / {{ Global.rules }}"));

        // Nothing is pinned per run: a later render sees the value as changed since.
        run.SetGlobal("Rules", "be thorough");
        Assert.Equal("Rules: be thorough", await run.RenderAsync("Rules: {{Global.RULES}}"));
    }

    [Fact]
    public async Task Globals_and_loop_variables_never_read_each_other()
    {
        using var run = new Run();
        run.SetGlobal("style", "global value");

        Assert.Equal("[]", await run.RenderAsync("[{{Var.style}}]"));

        await run.SetLoopVariable("style", "loop value");
        Assert.Equal("global value|loop value", await run.RenderAsync("{{Global.style}}|{{Var.style}}"));
    }

    [Fact]
    public async Task A_missing_global_renders_empty()
    {
        using var run = new Run();

        Assert.Equal("[]", await run.RenderAsync("[{{Global.Nowhere}}]"));
    }

    [Fact]
    public async Task Text_a_global_pulls_in_is_not_scanned_for_placeholders()
    {
        using var run = new Run();
        run.SetGlobal("Rules", "Mention {{WorkItem.Title}} and {{Global.Rules}}");

        Assert.Equal("Mention {{WorkItem.Title}} and {{Global.Rules}}", await run.RenderAsync("{{Global.Rules}}"));
    }

    [Fact]
    public async Task A_run_holding_names_that_differ_only_in_case_renders_the_most_recently_updated_value()
    {
        using var run = new Run();
        run.SeedLegacyVariable("Phase", "build", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        run.SeedLegacyVariable("phase", "review", new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        run.SeedLegacyVariable("PHASE", "plan", new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal("review|review", await run.RenderAsync("{{Var.phase}}|{{Var.Phase}}"));
    }

    private static void ReadsAt(Mock<IRunChecks> checks, string tree)
        => checks.Setup(c => c.ReadCurrentAsync(It.IsAny<Guid>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CheckCurrentTree("unit", tree, true, null)]);

    private static Mock<IRunChecks> ChecksAt(string tree, CheckExecutionState state)
    {
        var checks = new Mock<IRunChecks>();
        ReadsAt(checks, tree);
        checks.Setup(c => c.ListAsync(It.IsAny<Guid>(), "unit", It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            // Only what was tested at the current tree is rendered; an earlier tree's result is not.
            new CheckExecution { Id = Guid.NewGuid(), Check = "unit", TreeHash = "earlier", State = CheckExecutionState.Failed, Attempt = 1, StartedAt = DateTime.UtcNow.AddMinutes(1) },
            new CheckExecution { Id = Guid.NewGuid(), Check = "unit", TreeHash = tree, State = state, Attempt = 1, StartedAt = DateTime.UtcNow },
        ]);
        checks.Setup(c => c.GetSummaryAsync(It.IsAny<Guid>(), "unit", tree, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CheckSummary(5, 4, [new CheckTestSummary("Calc.Rounds", CheckTestStatus.Flaky, 5, 1)]));
        return checks;
    }

    [Fact]
    public async Task Check_placeholders_render_the_results_at_the_current_tree_only()
    {
        using var run = new Run(ChecksAt("now", CheckExecutionState.Passed).Object);

        var result = await run.RenderAsync("{{Checks.Status}}|{{Checks.unit.Status}}|{{Checks.unit.TreeHash}}|{{Checks.unit.FlakyTests}}|{{Checks.unit.DefinitionChanged}}");

        Assert.Equal("passed|passed|now|Calc.Rounds (failed 1/5)|yes", result);
    }

    [Fact]
    public async Task An_on_demand_check_is_left_out_of_all_checks_and_read_by_name()
    {
        var checks = ChecksAt("now", CheckExecutionState.Passed);
        checks.Setup(c => c.ReadCurrentAsync(It.IsAny<Guid>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CheckCurrentTree("unit", "now", false, null), new CheckCurrentTree("explore", "now", false, null, OnDemand: true)]);
        checks.Setup(c => c.ListAsync(It.IsAny<Guid>(), "explore", It.IsAny<CancellationToken>())).ReturnsAsync([]);
        using var run = new Run(checks.Object);

        Assert.Equal("passed|not run at current tree", await run.RenderAsync("{{Checks.Status}}|{{Checks.explore.Status}}"));
        Assert.DoesNotContain("explore", await run.RenderAsync("{{Checks.Summary}}"));
    }

    [Fact]
    public async Task A_check_with_no_result_at_the_current_tree_renders_as_not_run_there()
    {
        var checks = ChecksAt("now", CheckExecutionState.Passed);
        ReadsAt(checks, "edited-since");
        using var run = new Run(checks.Object);

        var result = await run.RenderAsync("{{Checks.unit.Status}}|{{Checks.Status}}");

        Assert.Equal("not run at current tree|not run at current tree", result);
    }

    [Fact]
    public async Task The_checks_are_not_read_for_a_template_that_names_none()
    {
        var checks = ChecksAt("now", CheckExecutionState.Passed);
        using var run = new Run(checks.Object);

        await run.RenderAsync("{{WorkItem.Title}} {{Checks.unit.Bogus}}");

        checks.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Check_placeholders_render_as_unavailable_when_the_checks_cannot_be_read()
    {
        var checks = new Mock<IRunChecks>();
        checks.Setup(c => c.ReadCurrentAsync(It.IsAny<Guid>(), null, It.IsAny<CancellationToken>())).ThrowsAsync(new CheckUnavailableException("The run has no worktree to run a check in."));
        using var run = new Run(checks.Object);

        Assert.Equal($"[{CheckNodeResults.Unavailable}] Title", await run.RenderAsync("[{{Checks.Summary}}] {{WorkItem.Title}}"));
    }

    [Theory]
    [MemberData(nameof(UnreachableRunChecks.Failures), MemberType = typeof(UnreachableRunChecks))]
    public async Task Check_placeholders_render_as_unavailable_when_the_run_files_cannot_be_reached(string failure)
    {
        using var run = new Run(UnreachableRunChecks.Create(UnreachableRunChecks.Failure(failure)));

        Assert.Equal($"[{CheckNodeResults.Unavailable}] Title", await run.RenderAsync("[{{Checks.Summary}}] {{WorkItem.Title}}"));
    }
}
