using System.Text.Json;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace ILD.Tests;

/// <summary>
/// The Check node starts the repository's checks through the check service, waits, routes on whether every one
/// passed, and reports the checks at the current tree with the flaky tests and changed definitions as warnings.
/// </summary>
public class CheckNodeExecutorTests
{
    private const string Tree = "0123456789abcdef0123456789abcdef01234567";

    /// <summary>A check service holding a few checks whose executions, summaries and definitions the test sets.</summary>
    private sealed class Fixture
    {
        public readonly Mock<IRunChecks> Checks = new();
        public readonly Dictionary<string, CheckExecution> Executions = new();
        public readonly Dictionary<string, CheckSummary> Summaries = new();
        public readonly HashSet<string> Changed = new();
        public readonly List<string> Started = [];
        public TaskCompletionSource Finished = new();

        public Fixture(params string[] defined)
        {
            Checks.Setup(c => c.ListChecksAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(defined);
            Checks.Setup(c => c.CurrentTreeHashAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Tree);
            Checks.Setup(c => c.NextFinishAsync(It.IsAny<Guid>())).Returns(() => Finished.Task);
            Checks.Setup(c => c.StartAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, string name, int _, CancellationToken _) =>
                {
                    Started.Add(name);
                    return new CheckStart([Executions[name]], Tree, Cached: false, Joined: false);
                });
            Checks.Setup(c => c.ListAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, string? name, CancellationToken _) =>
                    (IReadOnlyList<CheckExecution>)Executions.Values.Where(e => name is null || e.Check == name).ToList());
            Checks.Setup(c => c.GetSummaryAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, string name, string _, CancellationToken _) => Summaries.GetValueOrDefault(name) ?? new CheckSummary(0, 0, []));
            Checks.Setup(c => c.DefinitionChangedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, string name, CancellationToken _) => Changed.Contains(name));
        }

        public Fixture Ended(string check, CheckExecutionState state, params CheckTestSummary[] tests)
        {
            Executions[check] = new CheckExecution { Id = Guid.NewGuid(), Check = check, TreeHash = Tree, State = state, Attempt = 1, StartedAt = DateTime.UtcNow };
            var attempts = state is CheckExecutionState.Passed or CheckExecutionState.Failed ? 1 : 0;
            Summaries[check] = new CheckSummary(attempts, state == CheckExecutionState.Passed ? 1 : 0, tests);
            return this;
        }
    }

    private static async Task<List<NodeOutcome>> RunAsync(
        Fixture fixture, object? config = null, IEventLogService? events = null, LoopNode? node = null, TimeProvider? time = null)
    {
        node ??= new LoopNode { Id = Guid.NewGuid(), NodeType = NodeType.Check, Config = JsonSerializer.Serialize(config ?? new { }) };
        var run = new LoopRun { Id = Guid.NewGuid(), WorkItemId = "WI-1", PreviousNodeOutput = "developer summary" };
        var services = new ServiceCollection()
            .AddSingleton(fixture.Checks.Object)
            .AddSingleton(events ?? Mock.Of<IEventLogService>())
            .AddSingleton<ILogger<CheckNodeExecutor>>(NullLogger<CheckNodeExecutor>.Instance)
            .AddSingleton(time ?? new FakeTimeProvider())
            .BuildServiceProvider();
        var outcomes = new List<NodeOutcome>();
        await foreach (var o in new CheckNodeExecutor().ExecuteAsync(new NodeExecutionContext(run, node, services, CancellationToken.None)))
            outcomes.Add(o);
        return outcomes;
    }

    private static NodeOutcome.Success Succeeded(List<NodeOutcome> outcomes)
    {
        var success = Assert.IsType<NodeOutcome.Success>(outcomes[^1]);
        Assert.Equal(EdgeType.OnSuccess, success.Edge);
        return success;
    }

    private static NodeOutcome.Fail Failed(List<NodeOutcome> outcomes)
    {
        var fail = Assert.IsType<NodeOutcome.Fail>(outcomes[^1]);
        Assert.Equal(EdgeType.OnFailure, fail.Edge);
        return fail;
    }

    [Fact]
    public async Task Green_checks_route_success_with_a_summary_of_each()
    {
        var fixture = new Fixture("unit", "lint")
            .Ended("unit", CheckExecutionState.Passed)
            .Ended("lint", CheckExecutionState.Passed);

        var outcomes = await RunAsync(fixture);

        Assert.Equal("developer summary", Assert.IsType<NodeOutcome.NodeStarting>(outcomes[0]).EffectiveInput);
        var output = Succeeded(outcomes).Output;
        Assert.Contains("Checks: passed", output);
        Assert.Contains($"- unit: passed (tree {Tree[..12]})", output);
        Assert.Contains("- lint: passed", output);
        Assert.DoesNotContain("Warning", output);
        Assert.Equal(["unit", "lint"], fixture.Started);
    }

    [Fact]
    public async Task A_red_check_routes_failure_and_lists_its_failed_tests()
    {
        var fixture = new Fixture("unit", "lint")
            .Ended("unit", CheckExecutionState.Failed, new CheckTestSummary("Calc.Adds", CheckTestStatus.Failing, 1, 1), new CheckTestSummary("Calc.Subtracts", CheckTestStatus.Passing, 1, 0))
            .Ended("lint", CheckExecutionState.Passed);

        var fail = Failed(await RunAsync(fixture));

        Assert.Contains("Checks: failed", fail.Output);
        Assert.Contains("- unit: failed", fail.Output);
        Assert.Contains("Failed tests: Calc.Adds", fail.Output);
        Assert.DoesNotContain("Calc.Subtracts", fail.Output);
        Assert.Contains("- lint: passed", fail.Output);
    }

    [Fact]
    public async Task A_check_that_could_not_run_routes_failure_as_an_error()
    {
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Cancelled);
        fixture.Executions["unit"].Error = "The working directory 'missing' does not exist.";

        var fail = Failed(await RunAsync(fixture));

        Assert.Contains("- unit: error", fail.Output);
    }

    [Fact]
    public async Task Flaky_tests_warn_but_do_not_fail_the_node()
    {
        var fixture = new Fixture("unit")
            .Ended("unit", CheckExecutionState.Passed, new CheckTestSummary("Calc.Rounds", CheckTestStatus.Flaky, 5, 1));
        fixture.Summaries["unit"] = new CheckSummary(5, 4, fixture.Summaries["unit"].Tests);

        var output = Succeeded(await RunAsync(fixture)).Output;

        Assert.Contains("Checks: passed", output);
        Assert.Contains("(1 test: 0 passed, 1 flaky; attempts: passed 4/5; tree", output);
        Assert.Contains("Flaky tests: Calc.Rounds (failed 1/5)", output);
    }

    [Fact]
    public async Task A_changed_definition_warns_but_does_not_fail_the_node()
    {
        var fixture = new Fixture("unit", "brand-new")
            .Ended("unit", CheckExecutionState.Passed)
            .Ended("brand-new", CheckExecutionState.Passed);
        fixture.Changed.Add("brand-new");

        var output = Succeeded(await RunAsync(fixture)).Output!;

        var lines = output.Split('\n');
        Assert.Equal("  Warning: definition changed in this branch", lines[Array.FindIndex(lines, l => l.StartsWith("- brand-new")) + 1]);
        Assert.Single(lines, l => l.Contains("Warning"));
    }

    [Fact]
    public async Task Only_the_named_checks_run_in_the_spelling_the_repository_gives_them()
    {
        var fixture = new Fixture("unit", "lint", "e2e")
            .Ended("unit", CheckExecutionState.Passed)
            .Ended("lint", CheckExecutionState.Failed)
            .Ended("e2e", CheckExecutionState.Failed);

        var output = Succeeded(await RunAsync(fixture, new { checks = new[] { "UNIT" } })).Output;

        Assert.Equal(["unit"], fixture.Started);
        Assert.DoesNotContain("lint", output);
    }

    [Fact]
    public async Task A_named_check_the_repository_does_not_define_fails_before_anything_runs()
    {
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Passed);

        var fail = Failed(await RunAsync(fixture, new { checks = new[] { "unit", "typo" } }));

        Assert.Contains("'typo'", fail.Reason);
        Assert.Contains("unit", fail.Reason);
        Assert.Empty(fixture.Started);
    }

    [Fact]
    public async Task A_repository_without_checks_passes_and_says_so()
    {
        var fixture = new Fixture();

        var output = Succeeded(await RunAsync(fixture)).Output;

        Assert.Contains("No checks are defined", output);
        Assert.Empty(fixture.Started);
    }

    [Fact]
    public async Task A_check_that_cannot_be_started_fails_with_the_reason_after_the_ones_already_started_end()
    {
        var fixture = new Fixture("lint", "unit")
            .Ended("lint", CheckExecutionState.Running)
            .Ended("unit", CheckExecutionState.Passed);
        fixture.Checks.Setup(c => c.StartAsync(It.IsAny<Guid>(), "unit", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CheckUnavailableException("Check 'unit' has no command."));

        var running = RunAsync(fixture);
        await Task.Delay(150, TestContext.Current.CancellationToken);
        Assert.False(running.IsCompleted);
        fixture.Executions["lint"].State = CheckExecutionState.Passed;
        fixture.Summaries["lint"] = new CheckSummary(1, 1, []);
        fixture.Finished.SetResult();

        var fail = Failed(await running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.Equal("Check 'unit' has no command.", fail.Reason);
        Assert.Contains("- lint: passed", fail.Output);
    }

    [Fact]
    public async Task A_definition_that_cannot_be_compared_with_the_base_warns_and_keeps_every_result()
    {
        var fixture = new Fixture("unit", "lint")
            .Ended("unit", CheckExecutionState.Passed)
            .Ended("lint", CheckExecutionState.Passed);
        fixture.Checks.Setup(c => c.DefinitionChangedAsync(It.IsAny<Guid>(), "unit", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CheckUnavailableException("The base branch is not known to the worktree."));

        var output = Succeeded(await RunAsync(fixture)).Output!;

        Assert.Contains("- unit: passed", output);
        Assert.Contains("- lint: passed", output);
        Assert.Contains("Warning: definition could not be compared with the base: The base branch is not known to the worktree.", output);
    }

    [Fact]
    public async Task A_check_that_cannot_be_started_fails_with_the_reason()
    {
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Passed);
        fixture.Checks.Setup(c => c.StartAsync(It.IsAny<Guid>(), "unit", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CheckUnavailableException("Check 'unit' has no command."));

        var fail = Failed(await RunAsync(fixture));

        Assert.Equal("Check 'unit' has no command.", fail.Reason);
    }

    [Fact]
    public async Task Results_that_cannot_be_read_once_the_checks_end_fail_the_node_with_the_reason()
    {
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Passed);
        fixture.Checks.Setup(c => c.CurrentTreeHashAsync(It.IsAny<Guid>(), "unit", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CheckUnavailableException("The run's container cannot be reached."));

        var fail = Failed(await RunAsync(fixture));

        Assert.Equal("The results of the checks could not be read: The run's container cannot be reached.", fail.Reason);
    }

    [Fact]
    public async Task A_check_that_cannot_be_started_says_so_when_the_results_of_the_others_cannot_be_read_either()
    {
        var fixture = new Fixture("lint", "unit").Ended("lint", CheckExecutionState.Passed);
        fixture.Checks.Setup(c => c.StartAsync(It.IsAny<Guid>(), "unit", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CheckUnavailableException("Check 'unit' has no command."));
        fixture.Checks.Setup(c => c.CurrentTreeHashAsync(It.IsAny<Guid>(), "lint", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CheckUnavailableException("The run's container cannot be reached."));

        var fail = Failed(await RunAsync(fixture));

        Assert.Equal("Check 'unit' has no command.", fail.Reason);
        Assert.Equal(
            "Check 'unit' has no command.\n\nThe results of the checks could not be read: The run's container cannot be reached.",
            fail.Output);
    }

    [Fact]
    public async Task A_check_that_ends_without_a_finish_signal_is_seen_at_the_next_recheck()
    {
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Running);
        var clock = new FakeTimeProvider();

        // Every call the node makes before it waits completes at once, so its recheck timer is set by the time this returns.
        var running = RunAsync(fixture, time: clock);
        Assert.False(running.IsCompleted);
        fixture.Executions["unit"].State = CheckExecutionState.Passed;
        fixture.Summaries["unit"] = new CheckSummary(1, 1, []);
        clock.Advance(CheckWaits.Recheck - TimeSpan.FromMilliseconds(1));
        Assert.False(running.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));

        Succeeded(await running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_fault_in_starting_a_check_is_not_reported_as_the_check_failing()
    {
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Passed);
        fixture.Checks.Setup(c => c.StartAsync(It.IsAny<Guid>(), "unit", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Sequence contains no elements"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(fixture));

        Assert.Equal("Sequence contains no elements", error.Message);
    }

    [Fact]
    public async Task Waits_for_a_running_check_to_end_before_it_routes()
    {
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Running);

        var running = RunAsync(fixture);
        await Task.Delay(150, TestContext.Current.CancellationToken);
        Assert.False(running.IsCompleted);

        // The same execution, now ended: the wait is over because it reached Passed, not because it vanished.
        fixture.Executions["unit"].State = CheckExecutionState.Passed;
        fixture.Summaries["unit"] = new CheckSummary(1, 1, []);
        fixture.Finished.SetResult();

        Succeeded(await running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task An_execution_passed_over_for_a_stored_result_is_waited_for_through_the_one_that_holds_it()
    {
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Passed);
        var holder = new CheckExecution { Id = Guid.NewGuid(), Check = "unit", TreeHash = Tree, State = CheckExecutionState.Running, Attempt = 1, StartedAt = DateTime.UtcNow };
        var passedOver = fixture.Executions["unit"];
        passedOver.State = CheckExecutionState.Cancelled;
        passedOver.SupersededById = holder.Id;
        fixture.Executions["holder"] = holder;

        var running = RunAsync(fixture);
        await Task.Delay(150, TestContext.Current.CancellationToken);
        Assert.False(running.IsCompleted);

        holder.State = CheckExecutionState.Passed;
        fixture.Finished.SetResult();

        Succeeded(await running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Records_the_checks_it_started_as_one_request_of_the_node()
    {
        var fixture = new Fixture("unit", "lint")
            .Ended("unit", CheckExecutionState.Passed)
            .Ended("lint", CheckExecutionState.Failed);
        var events = new Mock<IEventLogService>();
        var node = new LoopNode { Id = Guid.NewGuid(), NodeType = NodeType.Check, Config = "{}" };

        await RunAsync(fixture, events: events.Object, node: node);

        var data = Assert.Single(events.Invocations.Where(i => i.Method.Name == nameof(IEventLogService.AppendAsync)), i => (EventType)i.Arguments[1]! == EventType.ChecksRequested);
        Assert.Equal(node.Id, data.Arguments[3]);
        var request = CheckRequest.Parse((string)data.Arguments[2]!)!;
        Assert.Equal(CheckRequest.Node, request.Source);
        Assert.Equal(["unit", "lint"], request.Checks.Select(c => c.Check));
        Assert.Equal([fixture.Executions["unit"].Id], request.Checks[0].ExecutionIds);
        Assert.All(request.Checks, c => Assert.Equal(Tree, c.TreeHash));
    }

    [Fact]
    public async Task A_start_that_fails_records_only_the_checks_already_started()
    {
        var fixture = new Fixture("lint", "unit")
            .Ended("lint", CheckExecutionState.Passed)
            .Ended("unit", CheckExecutionState.Passed);
        fixture.Checks.Setup(c => c.StartAsync(It.IsAny<Guid>(), "unit", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CheckUnavailableException("Check 'unit' has no command."));
        var events = new Mock<IEventLogService>();

        Failed(await RunAsync(fixture, events: events.Object));

        var data = Assert.Single(events.Invocations, i => i.Method.Name == nameof(IEventLogService.AppendAsync));
        Assert.Equal(["lint"], CheckRequest.Parse((string)data.Arguments[2]!)!.Checks.Select(c => c.Check));
    }

    [Fact]
    public async Task A_request_that_cannot_be_recorded_still_runs_the_checks()
    {
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Passed);
        var events = new Mock<IEventLogService>();
        events.Setup(e => e.AppendAsync(It.IsAny<Guid>(), It.IsAny<EventType>(), It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .ThrowsAsync(new DbUpdateException("store down"));

        Succeeded(await RunAsync(fixture, events: events.Object));
    }

    [Fact]
    public async Task A_record_that_fails_for_a_reason_other_than_the_database_is_not_hidden()
    {
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Passed);
        var events = new Mock<IEventLogService>();
        events.Setup(e => e.AppendAsync(It.IsAny<Guid>(), It.IsAny<EventType>(), It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .ThrowsAsync(new InvalidOperationException("a bug"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(fixture, events: events.Object));
        Assert.Equal("a bug", error.Message);
    }
}
