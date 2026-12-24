using System.Text;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Data.DTOs;

namespace ILD.Tests;

/// <summary>
/// The Claude stream reader against real launches that ended a turn with work still running (<c>Fixtures/claude-streams</c>, whose
/// README records how they were captured): a launch is one or more turns, and the CLI itself waits for the work the agent registered.
/// </summary>
public class ClaudeBackgroundWorkStreamTests
{
    private const string InitLine = "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"s\"}";
    private const string ResultLine = "{\"type\":\"result\",\"session_id\":\"s\",\"is_error\":false,\"result\":\"\"}";
    private const string TasksLine = "{\"type\":\"system\",\"subtype\":\"background_tasks_changed\",\"session_id\":\"s\",\"tasks\":[]}";
    private const string Findings = "Review of the branch:\n1. First finding\n2. Second finding\n3. Third finding\n\nCHANGES_REQUESTED";

    private static string SayLine(string text, string? parentToolUseId = null)
    {
        var parent = parentToolUseId is null ? "" : $"\"parent_tool_use_id\":{System.Text.Json.JsonSerializer.Serialize(parentToolUseId)},";
        return $"{{\"type\":\"assistant\",{parent}\"session_id\":\"s\",\"message\":{{\"content\":[{{\"type\":\"text\",\"text\":{System.Text.Json.JsonSerializer.Serialize(text)}}}]}}}}";
    }

    private static string[] WakeUpStream(string wakeUp)
        => [InitLine, SayLine(Findings), TasksLine, ResultLine, InitLine, SayLine(wakeUp), ResultLine];

    private static StreamReader Fixture(string name)
        => new(new MemoryStream(Encoding.UTF8.GetBytes(RepositoryFiles.ReadAllText(Path.Combine("ILD.Tests", "Fixtures", "claude-streams", name + ".jsonl")))));

    private static async Task<(StreamResult Result, List<IReadOnlyList<RunBackgroundTask>> Tasks, List<string> Progress)> ReadAsync(string name)
    {
        var tasks = new List<IReadOnlyList<RunBackgroundTask>>();
        var progress = new List<string>();
        var result = await ClaudeCodeAdapter.ReadStreamJsonAsync(
            Fixture(name), line => { progress.Add(line); return Task.CompletedTask; }, onSessionId: null, TestContext.Current.CancellationToken,
            live => { tasks.Add(live); return Task.CompletedTask; });
        return (result, tasks, progress);
    }

    [Theory]
    [InlineData("registered-background-command")]
    [InlineData("registered-background-command-stdin-open")]
    public async Task A_registered_command_that_outlives_the_turn_gives_a_launch_that_answers_with_the_follow_up_turn(string fixture)
    {
        var (result, _, progress) = await ReadAsync(fixture);

        Assert.Equal("STARTED\n\nFINISHED", result.Text);
        Assert.Null(result.ProviderError);
        Assert.NotNull(result.SessionId);
        // Both turns were shown live; the answer is both, in order.
        Assert.Contains("STARTED", progress);
        Assert.Contains("FINISHED", progress);
    }

    [Fact]
    public async Task The_live_task_list_appears_while_the_command_runs_and_clears_when_it_ends()
    {
        var (_, tasks, _) = await ReadAsync("registered-background-command");

        Assert.Equal(2, tasks.Count);
        var live = Assert.Single(tasks[0]);
        Assert.Equal("local_bash", live.Kind);
        Assert.Equal("Sleep for 20 seconds in background", live.Description);
        Assert.Null(live.SubagentType);
        Assert.Empty(tasks[1]);
    }

    [Fact]
    public async Task A_background_subagent_is_listed_with_its_type_and_its_own_foreground_command_is_not()
    {
        var (result, tasks, _) = await ReadAsync("background-subagent");

        Assert.Equal("STARTED\n\nFINISHED", result.Text);
        Assert.Equal(2, tasks.Count);
        var agent = Assert.Single(tasks[0]);
        Assert.Equal("local_agent", agent.Kind);
        Assert.Equal("general-purpose", agent.SubagentType);
        Assert.Empty(tasks[1]);
    }

    [Fact]
    public async Task An_unregistered_leftover_process_is_one_turn_with_no_task_to_show()
    {
        var (result, tasks, _) = await ReadAsync("unregistered-leftover-process");

        Assert.Equal("STARTED", result.Text);
        Assert.Null(result.ProviderError);
        Assert.Empty(tasks);
    }

    [Fact]
    public async Task Of_a_registered_command_and_a_leftover_in_one_turn_only_the_registered_one_is_listed()
    {
        var (result, tasks, _) = await ReadAsync("registered-command-and-unregistered-leftover");

        Assert.Equal("STARTED\n\nFINISHED", result.Text);
        Assert.Equal(2, tasks.Count);
        Assert.Single(tasks[0]);
        Assert.Empty(tasks[1]);
    }

    [Fact]
    public async Task A_launch_without_task_events_lists_nothing_and_needs_no_listener()
    {
        var withListener = await ReadAsync("unregistered-leftover-process");
        var without = await ClaudeCodeAdapter.ReadStreamJsonAsync(
            Fixture("unregistered-leftover-process"), null, null, TestContext.Current.CancellationToken);

        Assert.Empty(withListener.Tasks);
        Assert.Equal("STARTED", without.Text);
    }

    [Fact]
    public async Task A_later_turn_that_went_well_recovers_an_earlier_failed_one()
    {
        const string Init = "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"s\"}";
        static string Result(bool isError, string text) => $"{{\"type\":\"result\",\"session_id\":\"s\",\"is_error\":{(isError ? "true" : "false")},\"result\":\"{text}\"}}";
        static string Say(string text) => $"{{\"type\":\"assistant\",\"session_id\":\"s\",\"message\":{{\"content\":[{{\"type\":\"text\",\"text\":\"{text}\"}}]}}}}";

        var recovered = await ClaudeCodeAdapter.ReadStreamJsonAsync(
            AdapterStreamReaders.Of(Init, Say("bad"), Result(true, "bad"), Say("good"), Result(false, "good")), null, null, TestContext.Current.CancellationToken);
        Assert.Null(recovered.ProviderError);
        Assert.Equal("good", recovered.Text);
    }

    [Fact]
    public async Task A_failed_wake_up_turn_is_cut_when_the_first_result_was_held_back_until_it_had_run()
    {
        const string Init = "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"s\"}";
        const string Ok = "{\"type\":\"result\",\"session_id\":\"s\",\"is_error\":false,\"result\":\"good\"}";
        const string Failed = "{\"type\":\"result\",\"session_id\":\"s\",\"is_error\":true,\"result\":\"API Error: 529\"}";
        static string Say(string text) => $"{{\"type\":\"assistant\",\"session_id\":\"s\",\"message\":{{\"content\":[{{\"type\":\"text\",\"text\":\"{text}\"}}]}}}}";

        var result = await ClaudeCodeAdapter.ReadStreamJsonAsync(
            AdapterStreamReaders.Of(Init, Say("good"), Init, Say("API Error: 529"), Ok, Failed), null, null, TestContext.Current.CancellationToken);

        Assert.Null(result.ProviderError);
        Assert.Equal("good", result.Text);
    }

    [Fact]
    public async Task A_wake_up_turn_that_fails_after_a_complete_reply_keeps_the_reply_and_logs_the_failure()
    {
        const string Init = "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"s\"}";
        const string Ok = "{\"type\":\"result\",\"session_id\":\"s\",\"is_error\":false,\"result\":\"good\"}";
        const string Failed = "{\"type\":\"result\",\"session_id\":\"s\",\"is_error\":true,\"result\":\"API Error: 529\"}";
        const string Say = "{\"type\":\"assistant\",\"session_id\":\"s\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"good\"}]}}";
        const string SayFailure = "{\"type\":\"assistant\",\"session_id\":\"s\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"API Error: 529\"}]}}";
        var progress = new List<string>();

        var result = await ClaudeCodeAdapter.ReadStreamJsonAsync(
            AdapterStreamReaders.Of(Init, Say, Ok, Init, SayFailure, Failed), line => { progress.Add(line); return Task.CompletedTask; }, null, TestContext.Current.CancellationToken);

        Assert.Null(result.ProviderError);
        Assert.Equal("good", result.Text);
        Assert.Contains(progress, p => p.Contains("[claude-warning]") && p.Contains("API Error: 529"));
    }

    [Fact]
    public async Task A_first_turn_that_fails_still_fails_the_launch()
    {
        const string Init = "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"s\"}";
        const string Failed = "{\"type\":\"result\",\"session_id\":\"s\",\"is_error\":true,\"result\":\"API Error: 529\"}";

        var result = await ClaudeCodeAdapter.ReadStreamJsonAsync(
            AdapterStreamReaders.Of(Init, Failed), null, null, TestContext.Current.CancellationToken);

        Assert.Equal("API Error: 529", result.ProviderError);
    }

    [Fact]
    public async Task Turns_are_joined_with_a_blank_line_even_when_the_text_ends_in_one_newline()
    {
        const string Init = "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"s\"}";
        const string Ok = "{\"type\":\"result\",\"session_id\":\"s\",\"is_error\":false,\"result\":\"x\"}";
        static string Say(string text) => $"{{\"type\":\"assistant\",\"session_id\":\"s\",\"message\":{{\"content\":[{{\"type\":\"text\",\"text\":\"{text}\"}}]}}}}";

        var result = await ClaudeCodeAdapter.ReadStreamJsonAsync(
            AdapterStreamReaders.Of(Init, Say("first\\n"), Ok, Init, Say("second"), Ok), null, null, TestContext.Current.CancellationToken);

        Assert.Equal("first\n\nsecond", result.Text);
    }

    [Fact]
    public async Task A_follow_up_turn_without_text_leaves_the_earlier_turns_answer()
    {
        var result = await ClaudeCodeAdapter.ReadStreamJsonAsync(
            AdapterStreamReaders.Of(
                "{\"type\":\"assistant\",\"session_id\":\"s\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"first\"}]}}",
                "{\"type\":\"result\",\"session_id\":\"s\",\"is_error\":false,\"result\":\"first\"}",
                "{\"type\":\"result\",\"session_id\":\"s\",\"is_error\":false,\"result\":\"\"}"),
            null, null, TestContext.Current.CancellationToken);

        Assert.Equal("first", result.Text);
    }

    [Fact]
    public async Task Tokens_are_the_sum_of_the_turns_and_cost_is_the_last_running_total()
    {
        var (result, _, _) = await ReadAsync("registered-background-command");

        var usage = AdapterUsageParser.ParseClaude(result.RawStdout, sessionBefore: ClaudeSessionTotals.None)!;

        // Per result: 4 + 12127 + 45288 in and 115 out, then 4 + 383 + 28839 in and 7 out.
        Assert.Equal(4 + 12127 + 45288 + 4 + 383 + 28839, usage.InputTokens);
        Assert.Equal(115 + 7, usage.OutputTokens);
        // total_cost_usd is the launch's running total: the second result's, not the sum of both.
        Assert.Equal(0.0033050700000000002m, usage.CostUsd);
    }

    [Fact]
    public async Task The_cost_of_a_resumed_launch_is_the_last_total_less_the_session_cost_before_it()
    {
        var (result, _, _) = await ReadAsync("registered-background-command");

        var usage = AdapterUsageParser.ParseClaude(result.RawStdout, sessionBefore: new ClaudeSessionTotals(0.001m, null))!;

        Assert.Equal(0.0033050700000000002m - 0.001m, usage.CostUsd);
    }

    [Fact]
    public async Task A_short_wake_up_turn_is_appended_to_the_full_reply_before_it()
    {
        var result = await ClaudeCodeAdapter.ReadStreamJsonAsync(
            AdapterStreamReaders.Of(WakeUpStream("The timer only finished.")), null, null, TestContext.Current.CancellationToken);

        Assert.Equal(Findings + "\n\nThe timer only finished.", result.Text);
    }

    [Fact]
    public async Task A_wake_up_turn_that_repeats_the_verdict_without_the_findings_leaves_the_findings_in_the_text()
    {
        var result = await ClaudeCodeAdapter.ReadStreamJsonAsync(
            AdapterStreamReaders.Of(WakeUpStream("Only the wait timer finished. My review stands: seven blocking findings. CHANGES_REQUESTED")),
            null, null, TestContext.Current.CancellationToken);

        Assert.StartsWith(Findings, result.Text);
        Assert.Contains("2. Second finding", result.Text);
        Assert.EndsWith("seven blocking findings. CHANGES_REQUESTED", result.Text);
    }

    [Fact]
    public async Task A_subagents_own_text_is_shown_live_but_is_not_the_nodes_reply()
    {
        var subagent = SayLine("APPROVED", parentToolUseId: "toolu_1");
        var progress = new List<string>();
        var result = await ClaudeCodeAdapter.ReadStreamJsonAsync(
            AdapterStreamReaders.Of(InitLine, SayLine(Findings), subagent, TasksLine, ResultLine, InitLine, SayLine("The timer only finished."), ResultLine),
            line => { progress.Add(line); return Task.CompletedTask; }, null, TestContext.Current.CancellationToken);

        Assert.DoesNotContain("APPROVED", result.Text);
        Assert.Equal(Findings + "\n\nThe timer only finished.", result.Text);
        Assert.Contains("APPROVED", progress);
    }
}
