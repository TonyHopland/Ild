using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Checks;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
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
        public readonly Dictionary<string, string> DefinitionErrors = new();
        /// <summary>The tree the worktree holds for a check, asked at every read.</summary>
        public Func<string, string> TreeOf = _ => Tree;
        public readonly List<string> Started = [];
        public readonly List<EventLog> Events = [];
        public readonly Dictionary<Guid, string> Logs = [];
        public readonly Mock<IEventLogStore> EventStore = new();
        public TaskCompletionSource Finished = new();

        public Fixture(params string[] defined)
        {
            Checks.Setup(c => c.ListChecksAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(defined.Select(name => new DefinedCheck(name)).ToList());
            Checks.Setup(c => c.ReadCurrentAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, IReadOnlyList<string>? names, CancellationToken _) => (names ?? defined)
                    .Select(name => new CheckCurrentTree(name, TreeOf(name), Changed.Contains(name), DefinitionErrors.GetValueOrDefault(name)))
                    .ToList());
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
            Checks.Setup(c => c.ReadLogAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, Guid id, CancellationToken _) => Logs.GetValueOrDefault(id));
            EventStore.Setup(e => e.GetByRunIdAfterAsync(It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<IReadOnlyCollection<EventType>>()))
                .ReturnsAsync(() => Events.ToList());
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
        Fixture fixture, object? config = null, IEventLogService? events = null, LoopNode? node = null, TimeProvider? time = null, LoopRun? run = null)
    {
        node ??= new LoopNode { Id = Guid.NewGuid(), NodeType = NodeType.Check, Config = JsonSerializer.Serialize(config ?? new { }) };
        run ??= new LoopRun { Id = Guid.NewGuid(), WorkItemId = "WI-1", PreviousNodeOutput = "developer summary" };
        var runs = new Mock<ILoopRunStore>();
        runs.Setup(r => r.GetRunNodesAsync(It.IsAny<Guid>())).ReturnsAsync([]);
        var services = new ServiceCollection()
            .AddSingleton(runs.Object)
            .AddSingleton(fixture.Checks.Object)
            .AddSingleton(fixture.EventStore.Object)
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

    [Theory]
    [InlineData(new string[0], new[] { "unit" })]
    [InlineData(new[] { "explore" }, new[] { "explore" })]
    public async Task An_on_demand_check_runs_only_when_the_node_names_it(string[] named, string[] started)
    {
        var fixture = new Fixture("unit", "explore")
            .Ended("unit", CheckExecutionState.Passed)
            .Ended("explore", CheckExecutionState.Passed);
        fixture.Checks.Setup(c => c.ListChecksAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DefinedCheck("unit"), new DefinedCheck("explore", OnDemand: true)]);

        Succeeded(await RunAsync(fixture, new { checks = named }));

        Assert.Equal(started, fixture.Started);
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
        Assert.DoesNotContain("lint", fail.Output);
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
        fixture.Summaries["unit"] = new CheckSummary(5, 4, fixture.Summaries["unit"].Tests, Passed: 1);

        var output = Succeeded(await RunAsync(fixture)).Output;

        Assert.Contains("Checks: passed", output);
        Assert.Contains("(1 test: 1 passed, 1 flaky; attempts: passed 4/5; tree", output);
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

        var fail = Failed(await running.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken));

        Assert.Equal("Check 'unit' has no command.", fail.Reason);
        Assert.Contains("- lint: passed", fail.Output);
    }

    [Fact]
    public async Task A_definition_that_cannot_be_compared_with_the_base_warns_and_keeps_every_result()
    {
        var fixture = new Fixture("unit", "lint")
            .Ended("unit", CheckExecutionState.Passed)
            .Ended("lint", CheckExecutionState.Passed);
        fixture.DefinitionErrors["unit"] = "The base branch is not known to the worktree.";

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
        fixture.TreeOf = _ => throw new CheckUnavailableException("The run's container cannot be reached.");

        var fail = Failed(await RunAsync(fixture));

        Assert.Equal("The results of the checks could not be read: The run's container cannot be reached.", fail.Reason);
    }

    [Fact]
    public async Task A_check_that_cannot_be_started_says_so_when_the_results_of_the_others_cannot_be_read_either()
    {
        var fixture = new Fixture("lint", "unit").Ended("lint", CheckExecutionState.Passed);
        fixture.Checks.Setup(c => c.StartAsync(It.IsAny<Guid>(), "unit", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CheckUnavailableException("Check 'unit' has no command."));
        fixture.TreeOf = _ => throw new CheckUnavailableException("The run's container cannot be reached.");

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

        Succeeded(await running.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken));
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

        Succeeded(await running.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken));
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

        Succeeded(await running.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken));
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
    private static CheckExecution Attempt(Fixture fixture, string check, CheckExecutionState state, int secondsAgo, string tree = Tree, string? error = null)
    {
        var row = new CheckExecution
        {
            Id = Guid.NewGuid(), Check = check, TreeHash = tree, State = state, Attempt = 1, Error = error,
            StartedAt = DateTime.UtcNow.AddSeconds(-secondsAgo),
        };
        fixture.Executions[$"{check}#{row.Id}"] = row;
        return row;
    }

    [Fact]
    public async Task A_stored_pass_with_repeats_still_running_at_the_current_tree_passes_once_the_repeats_are_cancelled()
    {
        // Run #102: an agent's run_checks with repeat left a repeat running at the tree, and the node read it as the check's state.
        var fixture = new Fixture("dotnet").Ended("dotnet", CheckExecutionState.Passed);
        fixture.Executions["dotnet"].StartedAt = DateTime.UtcNow.AddMinutes(-10);
        fixture.Summaries["dotnet"] = new CheckSummary(7, 7, []);
        var repeat = Attempt(fixture, "dotnet", CheckExecutionState.Running, 30);
        var queued = Attempt(fixture, "dotnet", CheckExecutionState.Queued, 20);
        fixture.Checks.Setup(c => c.StartAsync(It.IsAny<Guid>(), "dotnet", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new CheckStart([fixture.Executions["dotnet"]], Tree, Cached: true, Joined: false));
        fixture.Checks.Setup(c => c.CancelRepeatsAsync(It.IsAny<Guid>(), "dotnet"))
            .ReturnsAsync(() =>
            {
                repeat.State = queued.State = CheckExecutionState.Cancelled;
                return 1;
            });

        var output = Succeeded(await RunAsync(fixture)).Output!;

        Assert.Contains("Checks: passed", output);
        Assert.Contains("- dotnet: passed", output);
        var order = fixture.Checks.Invocations.Select(i => i.Method.Name).ToList();
        Assert.True(order.IndexOf(nameof(IRunChecks.CancelRepeatsAsync)) < order.IndexOf(nameof(IRunChecks.StartAsync)));
    }

    [Fact]
    public async Task A_check_running_at_an_older_tree_is_killed_before_the_check_is_started_at_the_current_tree()
    {
        var fixture = new Fixture("unit", "lint")
            .Ended("unit", CheckExecutionState.Passed)
            .Ended("lint", CheckExecutionState.Passed);
        var order = new List<string>();
        fixture.Checks.Setup(c => c.CancelStaleAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string name, CancellationToken _) => { order.Add($"cancel {name}"); return true; });
        fixture.Checks.Setup(c => c.StartAsync(It.IsAny<Guid>(), It.IsAny<string>(), 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, string name, int _, CancellationToken _) =>
            {
                order.Add($"start {name}");
                return new CheckStart([fixture.Executions[name]], Tree, Cached: false, Joined: false);
            });

        Succeeded(await RunAsync(fixture));

        Assert.Equal(["cancel unit", "cancel lint", "start unit", "start lint"], order);
    }

    [Fact]
    public async Task A_check_left_without_a_result_is_started_again_instead_of_failing_the_node()
    {
        // Stopped (no reason given): the tree moved under it, or something cancelled it. That is no result, so no failure.
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Cancelled);
        var starts = 0;
        fixture.Checks.Setup(c => c.StartAsync(It.IsAny<Guid>(), "unit", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (++starts == 2)
                {
                    fixture.Ended("unit", CheckExecutionState.Passed);
                }
                return new CheckStart([fixture.Executions["unit"]], Tree, Cached: false, Joined: false);
            });

        var output = Succeeded(await RunAsync(fixture)).Output;

        Assert.Equal(2, starts);
        Assert.Contains("- unit: passed", output);
    }

    [Fact]
    public async Task A_check_that_never_gets_a_result_at_the_current_tree_stops_for_a_person_and_never_fails_the_node()
    {
        var fixture = new Fixture("unit", "lint")
            .Ended("unit", CheckExecutionState.Passed)
            .Ended("lint", CheckExecutionState.Passed);
        fixture.Executions["lint"].Error = "Check 'lint' was not reported: add scratch.tmp to .gitignore.";
        // The tree moves on every read: lint's attempts are never at the tree the worktree holds.
        var reads = 0;
        fixture.TreeOf = name => name == "lint" ? $"moved-{++reads}" : Tree;

        var outcomes = await RunAsync(fixture);

        var wait = Assert.IsType<NodeOutcome.WaitingAction>(outcomes[^1]);
        Assert.Equal(HumanFeedbackReasons.ChecksWithoutResult, wait.Reason);
        Assert.Contains($"lint ({CheckResultFields.NotRun})", wait.Output);
        Assert.Contains(fixture.Executions["lint"].Error!, wait.Output);
        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.Fail);
        Assert.Equal(CheckNodeExecutor.MaxRounds * 2, fixture.Started.Count);
    }

    [Fact]
    public async Task A_check_given_up_on_because_the_tree_kept_changing_is_not_started_again()
    {
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Cancelled);
        fixture.Executions["unit"].Error = "Check 'unit' was not reported: add churn.txt to .gitignore.";
        fixture.Executions["unit"].TreeKeptChanging = true;
        fixture.TreeOf = _ => "moved";

        var outcomes = await RunAsync(fixture);

        var wait = Assert.IsType<NodeOutcome.WaitingAction>(outcomes[^1]);
        Assert.Equal(HumanFeedbackReasons.ChecksWithoutResult, wait.Reason);
        Assert.Contains(fixture.Executions["unit"].Error!, wait.Output);
        Assert.Single(fixture.Started);
    }

    [Fact]
    public async Task The_failure_output_lists_only_the_checks_that_failed_at_the_current_tree_with_the_end_of_their_logs()
    {
        var fixture = new Fixture("frontend", "lint", "dotnet")
            .Ended("frontend", CheckExecutionState.Passed)
            .Ended("lint", CheckExecutionState.Failed)
            .Ended("dotnet", CheckExecutionState.Cancelled);
        fixture.Executions["dotnet"].Error = "Check 'dotnet' has cwd 'x', which is not a directory in the worktree.";
        fixture.Logs[fixture.Executions["lint"].Id] = string.Join('\n', Enumerable.Range(1, 100).Select(i => $"lint line {i}")) + "\nsrc/a.ts: 'x' is unused\n";

        var fail = Failed(await RunAsync(fixture));

        Assert.Equal("The checks did not all pass.", fail.Reason);
        var output = fail.Output!;
        Assert.StartsWith("Checks: failed\n- lint: failed", output);
        Assert.DoesNotContain("frontend", output);
        Assert.Contains("- dotnet: error", output);
        Assert.Contains("Error: Check 'dotnet' has cwd 'x'", output);
        Assert.Contains("    src/a.ts: 'x' is unused", output);
        Assert.Contains($"Log (last {CheckNodeResults.LogTailLines} lines; read the whole log of execution {fixture.Executions["lint"].Id} with get_check_log):", output);
        Assert.DoesNotContain("lint line 1\n", output);
        Assert.DoesNotContain("running", output);
        Assert.DoesNotContain(CheckResultFields.NotRun, output);
    }

    private static void Logged(Fixture fixture, Guid nodeId, EventType type, string data = "")
        => fixture.Events.Add(new EventLog { Id = fixture.Events.Count + 1, EventType = type, NodeId = nodeId, Data = data });

    /// <summary>A visit of a Check node that recorded its request and was cut off before it ended, as the event log holds it.</summary>
    private static void InterruptedVisit(Fixture fixture, Guid nodeId, params (string Check, string Tree, CheckExecution Execution)[] checks)
    {
        Logged(fixture, nodeId, EventType.NodeStarted);
        Logged(fixture, nodeId, EventType.ChecksRequested, JsonSerializer.Serialize(
            new CheckRequest(CheckRequest.Node, checks.Select(c => new CheckRequestEntry(c.Check, c.Tree, false, false, [c.Execution.Id])).ToList()),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    /// <summary>An earlier visit of a Check node that ended, as the event log holds it.</summary>
    private static void PreviousVisit(Fixture fixture, Guid nodeId, params (string Check, string Tree, CheckExecution Execution)[] checks)
    {
        InterruptedVisit(fixture, nodeId, checks);
        Logged(fixture, nodeId, EventType.NodeFailed);
    }

    private static LoopNode CheckNode() => new() { Id = Guid.NewGuid(), NodeType = NodeType.Check, Config = "{}" };

    [Fact]
    public async Task The_same_checks_failing_again_at_an_unchanged_tree_stop_the_run_for_a_person_instead_of_looping()
    {
        var node = CheckNode();
        var fixture = new Fixture("unit", "lint")
            .Ended("unit", CheckExecutionState.Failed)
            .Ended("lint", CheckExecutionState.Passed);
        PreviousVisit(fixture, node.Id, ("unit", Tree, fixture.Executions["unit"]), ("lint", Tree, fixture.Executions["lint"]));

        var outcomes = await RunAsync(fixture, node: node);

        var wait = Assert.IsType<NodeOutcome.WaitingAction>(outcomes[^1]);
        Assert.Equal(HumanFeedbackReasons.ChecksFailingUnchanged, wait.Reason);
        Assert.Contains("The same checks (unit) failed again and no file has changed", wait.Output);
        Assert.Contains("- unit: failed", wait.Output);
        Assert.DoesNotContain(outcomes, o => o is NodeOutcome.Fail);
    }

    [Fact]
    public async Task A_visit_cut_off_after_the_last_one_that_ended_neither_counts_nor_hides_it()
    {
        var node = CheckNode();
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Failed);
        PreviousVisit(fixture, node.Id, ("unit", Tree, fixture.Executions["unit"]));
        var cutOff = Attempt(fixture, "unit", CheckExecutionState.Failed, 600, tree: "older");
        InterruptedVisit(fixture, node.Id, ("unit", "older", cutOff));
        // This visit's own start, which the engine logs before the node looks back.
        Logged(fixture, node.Id, EventType.NodeStarted);

        var outcomes = await RunAsync(fixture, node: node);

        Assert.Equal(HumanFeedbackReasons.ChecksFailingUnchanged, Assert.IsType<NodeOutcome.WaitingAction>(outcomes[^1]).Reason);
    }

    [Fact]
    public async Task A_first_visit_cut_off_by_a_restart_after_a_check_failed_follows_on_failure_when_run_again()
    {
        var fixture = new Fixture("unit", "lint")
            .Ended("unit", CheckExecutionState.Failed)
            .Ended("lint", CheckExecutionState.Running);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Checks.Setup(c => c.NextFinishAsync(It.IsAny<Guid>())).Returns(() =>
        {
            waiting.TrySetResult();
            return fixture.Finished.Task;
        });
        using var h = new LoopEngineHarness(configure: services => services
            .AddSingleton(fixture.Checks.Object)
            .AddSingleton<ILogger<CheckNodeExecutor>>(NullLogger<CheckNodeExecutor>.Instance)
            .AddSingleton<TimeProvider>(new FakeTimeProvider()));
        h.AddNode("check", NodeType.Check, "Run checks");
        h.AddNode("fix", NodeType.AI);
        h.AddEdge("check", "fix", EdgeType.OnFailure);
        var fix = new ScriptedExecutor(NodeType.AI,
            new NodeOutcome.NodeStarting("fix"), new NodeOutcome.WaitingAction(HumanFeedbackReasons.NodeFailed, "stop here"));
        h.Registry.Register(fix);
        h.Registry.Register(new CheckNodeExecutor());
        h.SeedRun("check");

        await h.LaunchAsync();
        await waiting.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        await h.Engine.DrainForShutdownAsync(TestLimits.Wait);

        Assert.Equal(LoopRunNodeStatus.Interrupted, Assert.Single(h.ReloadRunNodes()).Status);
        Assert.Equal(LoopRunStatus.Running, h.ReloadRun().Status);

        fixture.Executions["lint"].State = CheckExecutionState.Passed;
        fixture.Summaries["lint"] = new CheckSummary(1, 1, []);
        await h.RunAsync();

        Assert.NotEqual(HumanFeedbackReasons.ChecksFailingUnchanged, h.ReloadRun().HumanFeedbackReason);
        Assert.Equal(1, fix.Invocations);
    }

    [Fact]
    public async Task A_failure_after_the_tree_changed_goes_round_again()
    {
        var node = CheckNode();
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Failed);
        var before = Attempt(fixture, "unit", CheckExecutionState.Failed, 600, tree: "older");
        PreviousVisit(fixture, node.Id, ("unit", "older", before));

        Failed(await RunAsync(fixture, node: node));
    }

    [Fact]
    public async Task Other_checks_failing_at_the_same_tree_go_round_again()
    {
        var node = CheckNode();
        var fixture = new Fixture("unit", "lint")
            .Ended("unit", CheckExecutionState.Failed)
            .Ended("lint", CheckExecutionState.Failed);
        var lintBefore = Attempt(fixture, "lint", CheckExecutionState.Passed, 600);
        // The earlier lint attempt passed and a later one failed: lint has started failing, which is news to send back.
        PreviousVisit(fixture, node.Id, ("unit", Tree, fixture.Executions["unit"]), ("lint", Tree, lintBefore));

        Failed(await RunAsync(fixture, node: node));
    }

    [Fact]
    public async Task Another_nodes_failure_at_the_same_tree_is_not_this_nodes_last_visit()
    {
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Failed);
        PreviousVisit(fixture, Guid.NewGuid(), ("unit", Tree, fixture.Executions["unit"]));

        Failed(await RunAsync(fixture));
    }

    [Fact]
    public async Task A_persons_answer_to_the_stop_routes_without_running_the_checks_again()
    {
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Failed);
        var run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = "WI-1",
            ExternalActionResult = "The test is wrong; fix the test, not the code.", ExternalActionResultType = ExternalActionResultType.Reject,
        };

        var outcomes = await RunAsync(fixture, run: run);

        var fail = Assert.IsType<NodeOutcome.Fail>(Assert.Single(outcomes));
        Assert.Equal(EdgeType.OnFailure, fail.Edge);
        Assert.Equal("The test is wrong; fix the test, not the code.", fail.Output);
        Assert.Empty(fixture.Started);
    }

    public static TheoryData<string, string> Answers()
    {
        var data = new TheoryData<string, string>();
        foreach (var reason in new[] { HumanFeedbackReasons.ChecksFailingUnchanged, HumanFeedbackReasons.ChecksWithoutResult })
            // A Check node has no named outputs, so these two are every answer it offers.
            foreach (var output in new[] { "OnSuccess", "OnFailure" })
                data.Add(reason, output);
        return data;
    }

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task Answering_a_stopped_check_node_follows_the_chosen_output(string reason, string output)
    {
        var fixture = new Fixture("unit").Ended("unit", CheckExecutionState.Failed);
        // Without a result: the tree moves on every read, so no attempt is ever at the one the worktree holds.
        if (reason == HumanFeedbackReasons.ChecksWithoutResult)
        {
            var reads = 0;
            fixture.TreeOf = _ => $"moved-{++reads}";
        }
        using var h = new LoopEngineHarness(configure: services => services
            .AddSingleton(fixture.Checks.Object)
            .AddSingleton<ILogger<CheckNodeExecutor>>(NullLogger<CheckNodeExecutor>.Instance)
            .AddSingleton<TimeProvider>(new FakeTimeProvider()));
        h.AddNode("check", NodeType.Check, "Run checks");
        h.AddNode("fix", NodeType.AI);
        h.AddNode("approved", NodeType.Cmd);
        h.AddEdge("check", "approved", EdgeType.OnSuccess);
        // The first failure goes round through "fix", which changes nothing, so the second stops for a person.
        h.AddEdge("check", "fix", EdgeType.OnFailure);
        h.AddEdge("fix", "check", EdgeType.OnSuccess);
        NodeOutcome[] fix = [new NodeOutcome.NodeStarting("fix"), new NodeOutcome.Success(EdgeType.OnSuccess, "no change")];
        h.Registry.Register(new ScriptedExecutor(NodeType.AI, fix).Then(fix));
        h.Registry.Register(new CheckNodeExecutor());
        var reached = new BlockingExecutor(NodeType.Cmd);
        h.Registry.Register(reached);
        h.SeedRun("check");

        await h.RunAsync();

        var parked = h.ReloadRun();
        Assert.Equal(LoopRunStatus.WaitingHuman, parked.Status);
        Assert.Equal(reason, parked.HumanFeedbackReason);
        var waiting = ParkedNode.WaitingVisitOf(parked, h.ReloadRunNodes());
        Assert.NotNull(waiting);
        Assert.Contains("- unit:", waiting.Output);
        var started = fixture.Started.Count;

        var approve = output == "OnSuccess";
        var signal = approve ? NodeSignal.Success("carry on") : NodeSignal.Reject(NodeSignal.RejectedByUser, "carry on");
        await h.Engine.DeliverHumanFeedbackAsync(h.RunId, waiting.Id, signal, "carry on", null, null);
        if (approve)
            await reached.Entered.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        else
            await h.WaitUntilIdleAsync();

        var visited = h.ReloadRunNodes();
        Assert.Contains(visited, n => n.LoopNodeId == h.NodesById[approve ? "approved" : "fix"].Id && n.StartedAt > waiting.StartedAt);
        var answered = approve ? LoopRunNodeStatus.Succeeded : LoopRunNodeStatus.Failed;
        var answeredOutput = visited.Single(n => n.Id == waiting.Id).Output;
        if (!approve && reason == HumanFeedbackReasons.ChecksFailingUnchanged)
        {
            Assert.StartsWith("carry on\n\n", answeredOutput);
            Assert.Contains("- unit:", answeredOutput);
        }
        else
            Assert.Equal("carry on", answeredOutput);
        Assert.Equal(answered, visited.Single(n => n.Id == waiting.Id).Status);
        if (approve)
        {
            // The answer routes without the checks running again; stop the node it led to.
            Assert.Equal(started, fixture.Started.Count);
            await h.Engine.CancelRunAsync(h.RunId);
        }
    }
}
