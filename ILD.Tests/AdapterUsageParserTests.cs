using ILD.Data;
using ILD.Data.DTOs;
using ILD.Core.Services.Implementations.Adapters;

namespace ILD.Tests;

public class AdapterUsageParserTests
{
    [Fact]
    public void Parses_claude_result_usage_and_cost()
    {
        // claude-code stream-json: a terminal `result` event carries the
        // cumulative usage and the dollar cost.
        var stdout = string.Join('\n',
            "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"s1\"}",
            "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"hi\"}],\"usage\":{\"input_tokens\":10,\"output_tokens\":2}}}",
            "{\"type\":\"result\",\"subtype\":\"success\",\"session_id\":\"s1\",\"total_cost_usd\":0.0123,\"usage\":{\"input_tokens\":100,\"cache_read_input_tokens\":50,\"cache_creation_input_tokens\":5,\"output_tokens\":40}}");

        var usage = AdapterUsageParser.ParseClaude(stdout, ClaudeSessionTotals.None);

        Assert.NotNull(usage);
        // input = 100 + 50 + 5 (cache fields fold into input); result event wins
        // over the earlier partial assistant usage.
        Assert.Equal(155, usage!.InputTokens);
        Assert.Equal(40, usage.OutputTokens);
        Assert.Equal(0.0123m, usage.CostUsd);
    }

    // Shapes from @earendil-works/pi-coding-agent 1.0.4 docs/json.md and
    // docs/message-types.md: every assistant message carries its own usage, which
    // pi repeats on message_update, turn_end and agent_end.
    private static string PiUsage(int input, int output, int cacheRead, int cacheWrite, decimal cost)
        => $"{{\"input\":{input},\"output\":{output},\"cacheRead\":{cacheRead},\"cacheWrite\":{cacheWrite},"
            + $"\"totalTokens\":{input + output + cacheRead + cacheWrite},"
            + $"\"cost\":{{\"input\":0,\"output\":0,\"cacheRead\":0,\"cacheWrite\":0,\"total\":{cost.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}}}";

    private static string PiAssistant(string usage)
        => $"{{\"role\":\"assistant\",\"content\":[{{\"type\":\"text\",\"text\":\"hi\"}}],\"usage\":{usage}}}";

    private static string PiRunStream(decimal firstCost, decimal secondCost)
    {
        var first = PiUsage(100, 10, 20, 5, firstCost);
        var second = PiUsage(200, 30, 40, 0, secondCost);
        return string.Join('\n',
            "{\"type\":\"session\",\"version\":3,\"id\":\"s1\",\"cwd\":\"/w\"}",
            "{\"type\":\"agent_start\"}",
            "{\"type\":\"message_end\",\"message\":{\"role\":\"user\",\"content\":\"go\",\"timestamp\":1}}",
            $"{{\"type\":\"message_update\",\"usage\":{first},\"message\":{PiAssistant(first)},\"assistantMessageEvent\":{{\"type\":\"text_delta\",\"contentIndex\":0,\"delta\":\"hi\"}}}}",
            $"{{\"type\":\"message_end\",\"message\":{PiAssistant(first)}}}",
            $"{{\"type\":\"turn_end\",\"message\":{PiAssistant(first)},\"toolResults\":[]}}",
            $"{{\"type\":\"message_update\",\"usage\":{second},\"message\":{PiAssistant(second)},\"assistantMessageEvent\":{{\"type\":\"text_delta\",\"contentIndex\":0,\"delta\":\"hi\"}}}}",
            $"{{\"type\":\"message_end\",\"message\":{PiAssistant(second)}}}",
            $"{{\"type\":\"turn_end\",\"message\":{PiAssistant(second)},\"toolResults\":[]}}",
            $"{{\"type\":\"agent_end\",\"messages\":[{PiAssistant(first)},{PiAssistant(second)}]}}");
    }

    [Fact]
    public void Pi_usage_sums_assistant_message_ends_not_their_repeats_and_reports_no_cost_for_an_unpriced_model()
    {
        var usage = AdapterUsageParser.ParsePi(PiRunStream(0m, 0m));

        Assert.NotNull(usage);
        Assert.Equal((100 + 20 + 5) + (200 + 40 + 0), usage!.InputTokens);
        Assert.Equal(10 + 30, usage.OutputTokens);
        Assert.Null(usage.CostUsd);
    }

    [Fact]
    public void Pi_usage_sums_the_cost_of_every_assistant_message()
    {
        var usage = AdapterUsageParser.ParsePi(PiRunStream(0.0125m, 0.5m));

        Assert.NotNull(usage);
        Assert.Equal(365, usage!.InputTokens);
        Assert.Equal(40, usage.OutputTokens);
        Assert.Equal(0.5125m, usage.CostUsd);
    }

    [Fact]
    public void Pi_usage_counts_each_compaction_once_alongside_the_assistant_messages()
    {
        // docs/json.md: a successful compaction_end carries the summarizing call's
        // usage under result; an aborted one has no result.
        var stdout = string.Join('\n',
            PiRunStream(0.0125m, 0.5m),
            "{\"type\":\"compaction_start\",\"reason\":\"threshold\"}",
            $"{{\"type\":\"compaction_end\",\"reason\":\"threshold\",\"result\":{{\"summary\":\"s\",\"firstKeptEntryId\":\"e1\",\"tokensBefore\":150000,\"usage\":{PiUsage(1000, 50, 0, 7, 0.25m)},\"details\":{{}}}},\"aborted\":false,\"willRetry\":false}}",
            "{\"type\":\"compaction_end\",\"reason\":\"manual\",\"aborted\":true,\"willRetry\":false}");

        var usage = AdapterUsageParser.ParsePi(stdout);

        Assert.NotNull(usage);
        Assert.Equal(365 + 1007, usage!.InputTokens);
        Assert.Equal(40 + 50, usage.OutputTokens);
        Assert.Equal(0.7625m, usage.CostUsd);
    }

    [Fact]
    public void Pi_usage_is_null_without_an_assistant_message_usage()
    {
        // Usage only on a user message and on streaming updates is not a recorded figure.
        var stdout = string.Join('\n',
            "{\"type\":\"session\",\"version\":3,\"id\":\"s1\",\"cwd\":\"/w\"}",
            $"{{\"type\":\"message_end\",\"message\":{{\"role\":\"user\",\"content\":\"go\",\"usage\":{PiUsage(5, 5, 0, 0, 0m)}}}}}",
            $"{{\"type\":\"message_update\",\"usage\":{PiUsage(7, 7, 0, 0, 0m)},\"assistantMessageEvent\":{{\"type\":\"text_delta\",\"delta\":\"hi\"}}}}",
            "{\"type\":\"message_end\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"hi\"}]}}",
            "not json");

        Assert.Null(AdapterUsageParser.ParsePi(stdout));
        Assert.Null(AdapterUsageParser.ParsePi(null));
    }

    [Fact]
    public void Returns_null_when_no_usage_present()
    {
        var stdout = string.Join('\n',
            "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"hi\"}]}}",
            "not json at all",
            "{\"type\":\"result\",\"subtype\":\"success\"}");

        Assert.Null(AdapterUsageParser.ParseClaude(stdout, ClaudeSessionTotals.None));
    }

    [Fact]
    public void Returns_null_for_empty_input()
    {
        Assert.Null(AdapterUsageParser.ParseClaude(null, ClaudeSessionTotals.None));
        Assert.Null(AdapterUsageParser.ParseClaude("", ClaudeSessionTotals.None));
        Assert.Null(AdapterUsageParser.ParseClaude("   ", ClaudeSessionTotals.None));
    }

    [Fact]
    public void Claude_tokens_of_a_launch_of_several_turns_are_the_sum_of_its_results()
    {
        // A launch that waited for background work has one result per turn, each with that turn's own tokens
        // (Fixtures/claude-streams): the launch used their sum. Cost is the running total of the last result.
        var stdout = string.Join('\n',
            "{\"type\":\"result\",\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}",
            "{\"type\":\"result\",\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}",
            "{\"type\":\"result\",\"usage\":{\"input_tokens\":500,\"output_tokens\":250}}");

        var usage = AdapterUsageParser.ParseClaude(stdout, ClaudeSessionTotals.None);

        Assert.NotNull(usage);
        Assert.Equal(502, usage!.InputTokens);
        Assert.Equal(252, usage.OutputTokens);
    }

    [Fact]
    public void Claude_tokens_come_from_the_launchs_model_usage_with_sub_agents_the_turns_and_the_model()
    {
        var result = ReadFixtureStdout("background-subagent");

        var usage = AdapterUsageParser.ParseClaude(result, ClaudeSessionTotals.None)!;

        Assert.Equal(352, usage.OutputTokens);
        Assert.Equal(12 + 95179 + 31357, usage.InputTokens);
        Assert.Equal(95179, usage.CacheReadTokens);
        Assert.Equal(31357, usage.CacheWriteTokens);
        Assert.Equal(2, usage.Turns);
        Assert.Equal("claude-haiku-5-5", usage.Model);
    }

    [Fact]
    public void Claude_model_usage_that_spans_the_sessions_earlier_launches_is_not_used_when_the_earlier_models_are_unknown()
    {
        // Total 5.00 on a session that had 3.00 before: the launch cost 2.00, but modelUsage costs 5.00, so it is session-wide.
        var stdout = string.Join('\n',
            "{\"type\":\"result\",\"total_cost_usd\":5.0,\"usage\":{\"input_tokens\":10,\"output_tokens\":4},\"modelUsage\":{\"m\":{\"inputTokens\":900,\"outputTokens\":400,\"costUSD\":5.0}}}");

        var usage = AdapterUsageParser.ParseClaude(stdout, Earlier(3m))!;

        Assert.Equal(10, usage.InputTokens);
        Assert.Equal(4, usage.OutputTokens);
        Assert.Equal(2.0m, usage.CostUsd);
        Assert.Equal(1, usage.Turns);
        Assert.Null(usage.Model);
    }

    [Fact]
    public void Claude_model_usage_of_a_resumed_launch_is_used_when_its_cost_matches_the_launchs()
    {
        var stdout = "{\"type\":\"result\",\"total_cost_usd\":5.0,\"modelUsage\":{\"a\":{\"inputTokens\":9,\"outputTokens\":4,\"costUSD\":1.5},\"b\":{\"outputTokens\":6,\"costUSD\":0.5}}}";

        var before = new ClaudeSessionTotals(3m, new Dictionary<string, ClaudeModelTokens>
        {
            ["a"] = new(2, 1, 0, 0),
            ["b"] = new(0, 2, 0, 0),
        });

        var usage = AdapterUsageParser.ParseClaude(stdout, before)!;

        Assert.Equal(9, usage.InputTokens);
        Assert.Equal(10, usage.OutputTokens);
        Assert.Equal(new[] { "a", "b" }, ModelIds.Split(usage.Model));
    }

    private static string ModelTokens(string id, long input, long output, long cacheRead, long cacheWrite, string costUsd)
        => $"\"{id}\":{{\"inputTokens\":{input},\"outputTokens\":{output},\"cacheReadInputTokens\":{cacheRead},\"cacheCreationInputTokens\":{cacheWrite},\"costUSD\":{costUsd}}}";

    [Fact]
    public async Task Claude_continued_session_records_what_each_model_gained_with_sub_agents()
    {
        // "idle" did not run in this launch, "sub" is a sub-agent's model, which `usage` leaves out.
        var before = await TotalsBefore(
            "{\"type\":\"cost-state\",\"sessionId\":\"s1\",\"totalCostUSD\":3.0,\"modelUsage\":{"
            + ModelTokens("main", 100, 200, 3000, 400, "2.5") + "," + ModelTokens("idle", 7, 8, 9, 10, "0.5") + "}}", "s1");
        var stdout = "{\"type\":\"result\",\"total_cost_usd\":5.0,\"usage\":{\"input_tokens\":10,\"output_tokens\":4},\"modelUsage\":{"
            + ModelTokens("main", 110, 250, 3600, 470, "3.5") + "," + ModelTokens("idle", 7, 8, 9, 10, "0.5") + ","
            + ModelTokens("sub", 5, 30, 800, 90, "1.0") + "}}";

        var usage = AdapterUsageParser.ParseClaude(stdout, before)!;

        Assert.Equal(15 + 1400 + 160, usage.InputTokens);
        Assert.Equal(80, usage.OutputTokens);
        Assert.Equal(1400, usage.CacheReadTokens);
        Assert.Equal(160, usage.CacheWriteTokens);
        Assert.Equal(new[] { "main", "sub" }, ModelIds.Split(usage.Model));
        Assert.Equal(2.0m, usage.CostUsd);
    }

    [Theory]
    // A count that is missing.
    [InlineData("{\"m\":{\"inputTokens\":1,\"outputTokens\":1,\"cacheReadInputTokens\":1}}")]
    // A count above the session's new total.
    [InlineData("{\"m\":{\"inputTokens\":901,\"outputTokens\":1,\"cacheReadInputTokens\":0,\"cacheCreationInputTokens\":0}}")]
    // A model the session's new totals no longer have.
    [InlineData("{\"gone\":{\"inputTokens\":1,\"outputTokens\":1,\"cacheReadInputTokens\":0,\"cacheCreationInputTokens\":0}}")]
    public async Task Claude_continued_session_with_unusable_earlier_model_usage_records_the_usage_objects(string earlier)
    {
        var before = await TotalsBefore(
            $"{{\"type\":\"cost-state\",\"sessionId\":\"s1\",\"totalCostUSD\":3.0,\"modelUsage\":{earlier}}}", "s1");
        var stdout = "{\"type\":\"result\",\"total_cost_usd\":5.0,\"usage\":{\"input_tokens\":10,\"output_tokens\":4},\"modelUsage\":{"
            + ModelTokens("m", 900, 400, 0, 0, "5.0") + "}}";

        var usage = AdapterUsageParser.ParseClaude(stdout, before)!;

        Assert.Equal(10, usage.InputTokens);
        Assert.Equal(4, usage.OutputTokens);
        Assert.Null(usage.Model);
        Assert.Equal(2.0m, usage.CostUsd);
    }

    [Theory]
    [InlineData("registered-background-command")]
    [InlineData("registered-background-command-stdin-open")]
    [InlineData("registered-command-and-unregistered-leftover")]
    public void Claude_model_usage_of_a_real_two_turn_launch_equals_the_sum_of_its_turns_usage(string fixture)
    {
        // Captured with Claude Code 2.1.326 (Fixtures/claude-streams/README.md): the last result's modelUsage is the
        // launch's running total, so it matches the per-turn usage objects summed when no sub-agent ran.
        var stdout = ReadFixtureStdout(fixture);
        var withoutModelUsage = stdout.Replace("\"modelUsage\":", "\"unread\":", StringComparison.Ordinal);

        var fromModelUsage = AdapterUsageParser.ParseClaude(stdout, ClaudeSessionTotals.None)!;
        var fromUsageSum = AdapterUsageParser.ParseClaude(withoutModelUsage, ClaudeSessionTotals.None)!;

        Assert.Equal(2, fromModelUsage.Turns);
        Assert.Equal("claude-haiku-5-5", fromModelUsage.Model);
        Assert.Null(fromUsageSum.Model);
        Assert.Equal(fromUsageSum.InputTokens, fromModelUsage.InputTokens);
        Assert.Equal(fromUsageSum.OutputTokens, fromModelUsage.OutputTokens);
        Assert.Equal(fromUsageSum.CacheReadTokens, fromModelUsage.CacheReadTokens);
        Assert.Equal(fromUsageSum.CacheWriteTokens, fromModelUsage.CacheWriteTokens);
    }

    [Fact]
    public void Claude_model_usage_of_a_real_sub_agent_launch_counts_the_sub_agents_tokens_the_usage_sum_misses()
    {
        var stdout = ReadFixtureStdout("background-subagent");
        var withoutModelUsage = stdout.Replace("\"modelUsage\":", "\"unread\":", StringComparison.Ordinal);

        var withSubAgent = AdapterUsageParser.ParseClaude(stdout, ClaudeSessionTotals.None)!;
        var mainAgentOnly = AdapterUsageParser.ParseClaude(withoutModelUsage, ClaudeSessionTotals.None)!;

        Assert.True(withSubAgent.OutputTokens > mainAgentOnly.OutputTokens);
        Assert.True(withSubAgent.InputTokens > mainAgentOnly.InputTokens);
    }

    private static string ReadFixtureStdout(string name)
        => RepositoryFiles.ReadAllText(Path.Combine("ILD.Tests", "Fixtures", "claude-streams", name + ".jsonl"));

    [Fact]
    public void Claude_cost_comes_only_from_the_results_total_never_from_a_cost_elsewhere_in_the_stream()
    {
        var stdout = string.Join('\n',
            "{\"type\":\"user\",\"message\":{\"content\":[{\"type\":\"tool_result\",\"content\":{\"cost\":9.5,\"costUSD\":7.25}}]}}",
            "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"hi\"}],\"cost\":4.5}}",
            "{\"type\":\"result\",\"subtype\":\"success\",\"costUSD\":3.25,\"modelUsage\":{\"m\":{\"costUSD\":2.5}},\"usage\":{\"input_tokens\":100,\"output_tokens\":40}}");

        var usage = AdapterUsageParser.ParseClaude(stdout, ClaudeSessionTotals.None);

        Assert.NotNull(usage);
        Assert.Equal(100, usage!.InputTokens);
        Assert.Equal(40, usage.OutputTokens);
        Assert.Null(usage.CostUsd);
    }

    // Claude Code 2.1.x appends one cost-state line per invocation to the session
    // transcript and restores the last one on --resume, so the result event's
    // total_cost_usd is the session's running total.
    private static string ClaudeCostState(string sessionId, string total)
        => $"{{\"type\":\"cost-state\",\"sessionId\":\"{sessionId}\",\"totalCostUSD\":{total},\"totalAPIDuration\":11774,\"modelUsage\":{{}}}}";

    private static string ClaudeResultStream(string sessionId, string totalCostUsd)
        => string.Join('\n',
            $"{{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"{sessionId}\"}}",
            $"{{\"type\":\"assistant\",\"session_id\":\"{sessionId}\",\"message\":{{\"content\":[{{\"type\":\"text\",\"text\":\"b\"}}],\"usage\":{{\"input_tokens\":3,\"output_tokens\":1}}}}}}",
            $"{{\"type\":\"result\",\"subtype\":\"success\",\"session_id\":\"{sessionId}\",\"total_cost_usd\":{totalCostUsd},\"usage\":{{\"input_tokens\":100,\"cache_creation_input_tokens\":5,\"cache_read_input_tokens\":50,\"output_tokens\":40}}}}");

    [Fact]
    public async Task Claude_session_cost_before_is_the_last_valid_cost_state_of_that_session_not_a_sum()
    {
        var transcript = string.Join('\n',
            "{\"type\":\"user\",\"sessionId\":\"s1\",\"message\":{\"role\":\"user\",\"content\":\"go\"}}",
            ClaudeCostState("s1", "1.18"),
            ClaudeCostState("s1", "3.50"),
            ClaudeCostState("other", "9.75"),
            "{\"type\":\"cost-state\",\"sessionId\":\"s1\",\"totalCostUSD\":\"12\"}",
            "{\"type\":\"cost-state\",\"sessionId\":\"s1\"}",
            "{\"type\":\"cost-state\",\"sessionId\":\"s1\",\"totalCostUSD\":",
            "not json");

        Assert.Equal(3.50m, await CostBefore(transcript, "s1"));
        Assert.Equal(9.75m, await CostBefore(transcript, "other"));
    }

    [Fact]
    public async Task Claude_session_cost_before_is_zero_when_the_transcript_restores_nothing_for_that_session()
    {
        Assert.Equal(0m, await CostBefore("", "s1"));
        Assert.Equal(0m, await CostBefore("  \n ", "s1"));
        Assert.Equal(0m, await CostBefore(ClaudeCostState("other", "3.50"), "s1"));
        Assert.Equal(0m, await CostBefore(string.Join('\n',
            "{\"type\":\"user\",\"sessionId\":\"s1\",\"totalCostUSD\":3.5}",
            "{\"type\":\"cost-state\",\"sessionId\":\"s1\",\"totalCostUSD\":\"3.5\"}",
            "{\"type\":\"cost-state\",\"sessionId\":\"s1\",\"totalCostUSD\":null}",
            "{\"type\":\"cost-state\",\"sessionId\":\"s1\",\"totalCostUSD\":3.5",
            "not json"), "s1"));
    }

    [Fact]
    public async Task Claude_session_cost_before_skips_a_cut_off_last_line_and_reads_no_further_than_the_answer()
    {
        IEnumerable<string> FromEnd()
        {
            yield return "{\"type\":\"cost-state\",\"sessionId\":\"s1\",\"totalCostUSD\":";
            yield return ClaudeCostState("s1", "3.50");
            throw new InvalidOperationException("read past the answer");
        }

        Assert.Equal(3.50m, (await AdapterUsageParser.ParseClaudeSessionTotalsBeforeAsync(FromEnd().ToAsyncEnumerable(), "s1")).CostUsd);
    }

    [Fact]
    public async Task Codex_total_before_the_last_turn_is_the_last_one_before_it_opened()
    {
        IEnumerable<string> FromEnd()
        {
            yield return "{\"type\":\"event_msg\",\"payload\":{\"type\":";
            yield return CodexTokenCount(400, 60);
            yield return CodexTaskStarted;
            yield return "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":null}}";
            yield return CodexTaskStarted;
            yield return CodexTokenCount(250, 45);
            throw new InvalidOperationException("read past the answer");
        }

        var total = await AdapterUsageParser.ParseCodexTotalBeforeLastTurnAsync(FromEnd().ToAsyncEnumerable());

        Assert.Equal(new TokenUsage(250, 45, null), total);
    }

    [Fact]
    public async Task Codex_total_before_a_first_turn_is_zero_and_without_a_turn_is_unknown()
    {
        Assert.Equal(new TokenUsage(0, 0, null), await AdapterUsageParser.ParseCodexTotalBeforeLastTurnAsync(
            new[] { CodexTokenCount(400, 60), CodexTaskStarted }.ToAsyncEnumerable()));
        Assert.Null(await AdapterUsageParser.ParseCodexTotalBeforeLastTurnAsync(new[] { CodexTokenCount(400, 60) }.ToAsyncEnumerable()));
        Assert.Null(await AdapterUsageParser.ParseCodexTotalBeforeLastTurnAsync(Array.Empty<string>().ToAsyncEnumerable()));
    }

    [Fact]
    public void Claude_unknown_earlier_cost_records_an_unknown_cost_and_the_tokens_of_the_usage_objects()
    {
        var stdout = "{\"type\":\"result\",\"total_cost_usd\":68.2,\"usage\":{\"input_tokens\":100,\"output_tokens\":40},"
            + "\"modelUsage\":{\"claude-x\":{\"inputTokens\":9000,\"outputTokens\":800,\"costUSD\":68.2}}}";

        var usage = AdapterUsageParser.ParseClaude(stdout, null)!;

        Assert.Null(usage.CostUsd);
        Assert.Equal(100, usage.InputTokens);
        Assert.Equal(40, usage.OutputTokens);
    }

    private const string CodexTaskStarted = "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_started\"}}";

    private static string CodexTokenCount(long input, long output)
        => $"{{\"type\":\"event_msg\",\"payload\":{{\"type\":\"token_count\",\"info\":{{\"total_token_usage\":{{\"input_tokens\":{input},\"output_tokens\":{output}}}}}}}}}";

    private static async Task<decimal> CostBefore(string transcript, string sessionId)
        => (await TotalsBefore(transcript, sessionId)).CostUsd;

    private static Task<ClaudeSessionTotals> TotalsBefore(string transcript, string sessionId)
        => AdapterUsageParser.ParseClaudeSessionTotalsBeforeAsync(transcript.Split('\n').Reverse().ToAsyncEnumerable(), sessionId);

    private static ClaudeSessionTotals Earlier(decimal costUsd) => new(costUsd, null);

    [Fact]
    public void Claude_new_session_records_the_streams_total_and_its_result_tokens()
    {
        var usage = AdapterUsageParser.ParseClaude(ClaudeResultStream("s1", "0.0123"), ClaudeSessionTotals.None);

        Assert.NotNull(usage);
        Assert.Equal(155, usage!.InputTokens);
        Assert.Equal(40, usage.OutputTokens);
        Assert.Equal(0.0123m, usage.CostUsd);
    }

    [Fact]
    public void Claude_resumed_session_records_what_this_invocation_added_to_the_cumulative_total()
    {
        // WI-270's Q&A run: a one-letter answer took the session from 3.50 to 3.56.
        var usage = AdapterUsageParser.ParseClaude(ClaudeResultStream("s1", "3.56"), Earlier(3.50m));

        Assert.NotNull(usage);
        Assert.Equal(0.06m, usage!.CostUsd);
        Assert.Equal(155, usage.InputTokens);
        Assert.Equal(40, usage.OutputTokens);
    }

    [Fact]
    public void Claude_total_below_the_earlier_total_keeps_the_tokens_with_an_unknown_cost()
    {
        var usage = AdapterUsageParser.ParseClaude(ClaudeResultStream("s1", "3.00"), Earlier(3.50m));

        Assert.NotNull(usage);
        Assert.Null(usage!.CostUsd);
        Assert.Equal(155, usage.InputTokens);
        Assert.Equal(40, usage.OutputTokens);
    }

    [Fact]
    public void Claude_stream_without_a_cost_keeps_its_tokens_and_one_without_usage_records_none()
    {
        Assert.Null(AdapterUsageParser.ParseClaude(null, Earlier(3.50m)));
        Assert.Null(AdapterUsageParser.ParseClaude("{\"type\":\"result\",\"subtype\":\"success\"}", Earlier(3.50m)));

        var noCost = AdapterUsageParser.ParseClaude(
            "{\"type\":\"result\",\"usage\":{\"input_tokens\":10,\"output_tokens\":2}}", Earlier(3.50m));
        Assert.NotNull(noCost);
        Assert.Equal(10, noCost!.InputTokens);
        Assert.Null(noCost.CostUsd);
    }

    // Shape of `opencode run --format json` 1.19.1 (packages/schema/src/v1/session.ts
    // StepFinishPart, emitted by cli/cmd/run.ts as {type, timestamp, sessionID, part});
    // a live run showed each step's tokens and cost are that one model call's.
    private static string OpenCodeStep(long input, long output, long reasoning, long cacheRead, long cacheWrite, string? cost)
        => "{\"type\":\"step_finish\",\"timestamp\":3,\"sessionID\":\"ses_x\",\"part\":{\"id\":\"prt_2\",\"messageID\":\"msg_1\",\"sessionID\":\"ses_x\",\"type\":\"step-finish\",\"reason\":\"stop\""
            + (cost is null ? "" : $",\"cost\":{cost}")
            + $",\"tokens\":{{\"total\":{input + output + reasoning + cacheRead + cacheWrite},\"input\":{input},\"output\":{output},\"reasoning\":{reasoning},\"cache\":{{\"read\":{cacheRead},\"write\":{cacheWrite}}}}}}}}}";

    private const string OpenCodeStepStart =
        "{\"type\":\"step_start\",\"timestamp\":1,\"sessionID\":\"ses_x\",\"part\":{\"id\":\"prt_1\",\"messageID\":\"msg_1\",\"sessionID\":\"ses_x\",\"type\":\"step-start\"}}";

    private const string OpenCodeText =
        "{\"type\":\"text\",\"timestamp\":2,\"sessionID\":\"ses_x\",\"part\":{\"id\":\"prt_3\",\"messageID\":\"msg_1\",\"sessionID\":\"ses_x\",\"type\":\"text\",\"text\":\"hi\"}}";

    [Fact]
    public void OpenCode_sums_every_step_finish_of_a_multi_step_turn()
    {
        var stdout = string.Join('\n',
            OpenCodeStepStart,
            "{\"type\":\"tool_use\",\"timestamp\":2,\"sessionID\":\"ses_x\",\"part\":{\"type\":\"tool\",\"tool\":\"read\",\"state\":{\"status\":\"completed\"}}}",
            OpenCodeStep(6023, 56, 0, 1792, 0, "0.006135"),
            OpenCodeStepStart,
            OpenCodeText,
            OpenCodeStep(6143, 14, 0, 1792, 0, "0.006171"));

        var usage = AdapterUsageParser.ParseOpenCode(stdout);

        Assert.NotNull(usage);
        Assert.Equal(15750, usage!.InputTokens);
        Assert.Equal(70, usage.OutputTokens);
        Assert.Equal(0.012306m, usage.CostUsd);
    }

    [Fact]
    public void OpenCode_single_step_maps_input_with_both_caches_and_output_without_reasoning()
    {
        var usage = AdapterUsageParser.ParseOpenCode(string.Join('\n',
            OpenCodeStepStart, OpenCodeText, OpenCodeStep(200, 80, 33, 20, 10, "0.5")));

        Assert.NotNull(usage);
        Assert.Equal(230, usage!.InputTokens);
        Assert.Equal(80, usage.OutputTokens);
        Assert.Equal(0.5m, usage.CostUsd);
    }

    [Fact]
    public void OpenCode_cost_sums_the_steps_that_report_one_and_is_null_when_none_does()
    {
        var oneCosted = AdapterUsageParser.ParseOpenCode(string.Join('\n',
            OpenCodeStep(100, 10, 0, 0, 0, null),
            OpenCodeStep(50, 5, 0, 0, 0, "0.25"),
            OpenCodeStep(0, 0, 0, 0, 0, "0")));

        Assert.NotNull(oneCosted);
        Assert.Equal(150, oneCosted!.InputTokens);
        Assert.Equal(15, oneCosted.OutputTokens);
        Assert.Equal(0.25m, oneCosted.CostUsd);

        var uncosted = AdapterUsageParser.ParseOpenCode(string.Join('\n',
            OpenCodeStep(100, 10, 0, 0, 0, null),
            OpenCodeStep(50, 5, 0, 0, 0, null)));

        Assert.NotNull(uncosted);
        Assert.Equal(150, uncosted!.InputTokens);
        Assert.Equal(15, uncosted.OutputTokens);
        Assert.Null(uncosted.CostUsd);
    }

    [Fact]
    public void OpenCode_counts_only_step_finish_events_and_each_once()
    {
        // A non-step event carrying a tokens object and a cost (an assistant
        // message summary repeating its steps) must not be added on top of them.
        var stdout = string.Join('\n',
            OpenCodeStepStart,
            OpenCodeStep(6023, 56, 0, 1792, 0, "0.006135"),
            "{\"type\":\"message\",\"timestamp\":4,\"sessionID\":\"ses_x\",\"part\":{\"type\":\"assistant\",\"cost\":0.006135,\"tokens\":{\"input\":6023,\"output\":56,\"reasoning\":0,\"cache\":{\"read\":1792,\"write\":0}}}}",
            "{\"type\":\"step_finish\",\"timestamp\":5,\"sessionID\":\"ses_x\"}",
            "not json");

        var usage = AdapterUsageParser.ParseOpenCode(stdout);

        Assert.NotNull(usage);
        Assert.Equal(7815, usage!.InputTokens);
        Assert.Equal(56, usage.OutputTokens);
        Assert.Equal(0.006135m, usage.CostUsd);
    }

    [Fact]
    public void OpenCode_returns_null_without_step_finish_usage()
    {
        Assert.Null(AdapterUsageParser.ParseOpenCode(null));
        Assert.Null(AdapterUsageParser.ParseOpenCode(""));
        Assert.Null(AdapterUsageParser.ParseOpenCode(string.Join('\n',
            OpenCodeStepStart,
            OpenCodeText,
            "{\"type\":\"step_finish\",\"timestamp\":3,\"sessionID\":\"ses_x\",\"part\":{\"type\":\"step-finish\",\"id\":\"prt_2\",\"messageID\":\"msg_1\",\"sessionID\":\"ses_x\"}}")));
    }

    private static readonly DateTimeOffset Opened = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static TokenUsage? Tally(AdapterUsageParser.SessionTally tally, params string[] lines)
    {
        foreach (var line in lines) tally.AddLine(line);
        return tally.Used;
    }

    [Fact]
    public void A_Pi_terminal_counts_messages_and_compactions_since_it_opened_and_each_entry_once()
    {
        var terminal = new AdapterUsageParser.TerminalEntries(Opened);
        string[] lines =
        [
            """{"type":"message","id":"a","timestamp":"2026-06-01T11:00:00Z","message":{"role":"assistant","usage":{"input":100,"output":100}}}""",
            """{"type":"message","id":"b","timestamp":"2026-06-01T12:01:00Z","message":{"role":"assistant","model":"m","usage":{"input":10,"output":2,"cacheRead":5,"cost":{"total":0.01}}}}""",
            """{"type":"compaction","id":"c","timestamp":"2026-06-01T12:02:00Z","usage":{"input":3,"output":1,"cost":{"total":0.02}}}""",
        ];

        var used = Tally(new AdapterUsageParser.PiTally(terminal), [.. lines, .. lines])!;

        Assert.Equal((18L, 3L, 0.03m, "m"), (used.InputTokens, used.OutputTokens, used.CostUsd, used.Model));
        // A fork copies the entries into another session.
        Assert.Null(Tally(new AdapterUsageParser.PiTally(terminal), lines));
    }

    [Fact]
    public void A_Codex_terminal_counts_on_from_the_total_a_session_or_its_fork_started_with()
    {
        static string Count(int input, int output, int lastInput, int lastOutput) => System.Text.Json.JsonSerializer.Serialize(new
        {
            timestamp = "2026-06-01T12:01:00Z", type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new
                {
                    total_token_usage = new { input_tokens = input, output_tokens = output },
                    last_token_usage = new { input_tokens = lastInput, output_tokens = lastOutput },
                },
            },
        });
        var terminal = new AdapterUsageParser.TerminalEntries(Opened);

        var resumed = Tally(new AdapterUsageParser.CodexTally(terminal, new TokenUsage(100, 10, null), null), Count(160, 15, 60, 5))!;
        var forked = Tally(
            new AdapterUsageParser.CodexTally(terminal, null, new HashSet<(long, long)> { (100, 10) }),
            Count(100, 10, 100, 10), Count(130, 14, 30, 4), Count(150, 20, 20, 6))!;

        Assert.Equal((60L, 5L, (decimal?)null), (resumed.InputTokens, resumed.OutputTokens, resumed.CostUsd));
        Assert.Equal((50L, 10L), (forked.InputTokens, forked.OutputTokens));
    }

    [Fact]
    public void A_Copilot_terminal_takes_the_totals_of_the_last_shutdown()
    {
        var used = Tally(
            new AdapterUsageParser.CopilotTally(new AdapterUsageParser.TerminalEntries(Opened)),
            """{"type":"session.shutdown","timestamp":"2026-06-01T12:00:30Z","data":{"modelMetrics":{"m":{"usage":{"inputTokens":30,"outputTokens":3}}}}}""",
            """{"type":"session.shutdown","timestamp":"2026-06-01T12:01:00Z","data":{"modelMetrics":{"m":{"usage":{"inputTokens":50,"outputTokens":5,"cacheReadTokens":20},"requests":{"cost":3}}}}}""")!;

        Assert.Equal((50L, 5L, 20L, (decimal?)null), (used.InputTokens, used.OutputTokens, used.CacheReadTokens, used.CostUsd));
    }

    [Theory]
    // Created in the terminal: all of it. Read when the terminal opened: what was gained. Otherwise: the messages since.
    [InlineData(true, false, 110, 0.5)]
    [InlineData(false, true, 70, 0.3)]
    [InlineData(false, false, 30, 0.1)]
    public void An_OpenCode_export_says_what_the_terminal_used(bool created, bool readAtOpen, long input, double cost)
    {
        var since = Opened.ToUnixTimeMilliseconds() + 1000;
        var export = $$$$"""
            {"info":{"time":{"created":{{{{(created ? since : 0)}}}}},"cost":0.5,"tokens":{"input":100,"output":9,"cache":{"read":10,"write":0}}},
             "messages":[{"type":"assistant","time":{"created":0},"cost":0.4,"tokens":{"input":80,"output":7}},
                         {"type":"assistant","time":{"created":{{{{since}}}}},"cost":0.1,"tokens":{"input":30,"output":2}}]}
            """.ReplaceLineEndings("");

        var used = AdapterUsageParser.ParseOpenCodeExport(export, Opened, readAtOpen ? new TokenUsage(40, 4, 0.2m, CacheReadTokens: 0, CacheWriteTokens: 0) : null)!;

        Assert.Equal((input, (decimal)cost), (used.InputTokens, used.CostUsd));
    }
}
