using System.Globalization;
using System.Text.Json;
using ILD.Data;
using ILD.Data.DTOs;

namespace ILD.Core.Services.Implementations.Adapters;

// What the sessions of an agent terminal used since it opened (ADR-0055), in each CLI's own shape.
public static partial class AdapterUsageParser
{
    /// <summary>
    /// What tells the entries one agent terminal added from those a session already held. A CLI that forks a session
    /// copies the earlier entries, so one from before the terminal opened is not counted, and each id is counted in one
    /// session only: the first to claim it, unless a total another session recorded takes it in. As that may be read
    /// after the session that claimed it, what a session used is asked for once all are read.
    /// </summary>
    public sealed class TerminalEntries(DateTimeOffset openedAt)
    {
        private readonly Dictionary<string, SessionTally> _owners = new(StringComparer.Ordinal);

        private readonly Dictionary<string, HashSet<SessionTally>> _inTotals = new(StringComparer.Ordinal);

        public DateTimeOffset OpenedAt { get; } = openedAt;

        internal bool IsEarlier(JsonElement entry)
            => DateTimeOffset.TryParse(StringProperty(entry, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
               && at < OpenedAt;

        internal bool Claim(string id, SessionTally tally) => _owners.TryAdd(id, tally) || _owners[id] == tally;

        internal void TakeIntoTotal(string id, SessionTally tally)
        {
            if (!_inTotals.TryGetValue(id, out var totals)) _inTotals[id] = totals = [];
            totals.Add(tally);
        }

        /// <summary>Whether <paramref name="tally"/> is the one to count <paramref name="id"/> from the entry itself.</summary>
        internal bool Counts(string id, SessionTally tally)
            => _inTotals.TryGetValue(id, out var totals) ? totals.Contains(tally) : Claim(id, tally);
    }

    /// <summary>What one session used in an agent terminal, from the entries its file gained. An entry read twice counts once.</summary>
    public abstract class SessionTally
    {
        public void AddLine(string line)
        {
            using var doc = ParseJsonObject(line);
            if (doc is not null) Add(doc.RootElement);
        }

        protected abstract void Add(JsonElement entry);

        public abstract TokenUsage? Used { get; }
    }

    /// <summary>
    /// Claude Code: each assistant message's <c>usage</c>, and the <c>cost-state</c> line it writes as it leaves a session,
    /// which alone says the cost and counts sub-agents. Until there is one, the cost is unknown.
    /// </summary>
    public sealed class ClaudeTally(TerminalEntries terminal, string sessionId, ClaudeSessionTotals before) : SessionTally
    {
        private readonly Dictionary<string, ClaudeMessage> _messages = new(StringComparer.Ordinal);
        private readonly HashSet<string> _inCostState = new(StringComparer.Ordinal);
        private (decimal Total, ModelTotals? Models)? _costState;

        protected override void Add(JsonElement entry)
        {
            if (ReadClaudeCostState(entry, sessionId) is { } state)
            {
                _costState = state;
                _inCostState.UnionWith(_messages.Keys);
                // A fork left before it did anything records an empty total, which takes in nothing.
                if (state.Models?.Models.Values.Any(t => t != default) == true)
                    foreach (var id in _messages.Keys) terminal.TakeIntoTotal(id, this);
            }
            else if (ReadClaudeMessage(entry) is var (id, message) && !terminal.IsEarlier(entry))
            {
                terminal.Claim(id, this);
                _messages[id] = message;
            }
        }

        public override TokenUsage? Used
        {
            get
            {
                var counted = _messages.Where(m => terminal.Counts(m.Key, this)).ToList();
                var used = ClaudeUsageOf(
                    counted.Select(m => m.Value).ToList(), counted.Where(m => !_inCostState.Contains(m.Key)).Select(m => m.Value).ToList(),
                    _costState?.Models, _costState?.Total, before);
                // Nothing, rather than silence, once all its messages turned out to be another session's.
                return used ?? (_messages.Count > 0 ? new TokenUsage(0, 0, null) : null);
            }
        }
    }

    /// <summary>Pi: the <c>usage</c> of each assistant message, compaction, branch summary and usage entry.</summary>
    public sealed class PiTally(TerminalEntries terminal) : SessionTally
    {
        private readonly Dictionary<string, (TokenUsage Used, string? Model)> _entries = new(StringComparer.Ordinal);

        protected override void Add(JsonElement entry)
        {
            var message = StringProperty(entry, "type") == "message" ? ObjectProperty(entry, "message") : null;
            var owner = StringProperty(entry, "type") switch
            {
                "message" when message is { } m && StringProperty(m, "role") == "assistant" => m,
                "compaction" or "branch_summary" or "usage" => entry,
                _ => (JsonElement?)null,
            };
            if (owner is not { } holder || ObjectProperty(holder, "usage") is not { } usage || terminal.IsEarlier(entry))
                return;
            // Pi's entry ids are short, so two sessions may use one; a copied entry keeps its time too.
            var id = $"{StringProperty(entry, "id")}@{StringProperty(entry, "timestamp")}";
            if (!terminal.Claim(id, this)) return;

            var cost = ObjectProperty(usage, "cost") is { } costs && costs.TryGetProperty("total", out var total) && TryGetDecimal(total, out var spent)
                ? spent : 0m;
            _entries[id] = (new TokenUsage(
                SumLongs(usage, "input", "cacheRead", "cacheWrite"), SumLongs(usage, "output"), cost,
                CacheReadTokens: SumLongs(usage, "cacheRead"), CacheWriteTokens: SumLongs(usage, "cacheWrite")),
                StringProperty(holder, "model"));
        }

        public override TokenUsage? Used
        {
            get
            {
                if (_entries.Count == 0) return null;
                var used = _entries.Values.Select(e => e.Used).ToList();
                var cost = used.Sum(u => u.CostUsd ?? 0m);
                // As for a step: Pi reports a zero cost for a model it has no price for.
                return new TokenUsage(used.Sum(u => u.InputTokens), used.Sum(u => u.OutputTokens), cost > 0 ? cost : null,
                    CacheReadTokens: used.Sum(u => u.CacheReadTokens), CacheWriteTokens: used.Sum(u => u.CacheWriteTokens),
                    Model: ModelIds.Join(_entries.Values.Select(e => e.Model).OfType<string>().Distinct()));
            }
        }
    }

    /// <summary>
    /// Codex: what the session's running total gained over <paramref name="before"/>. A forked session starts on the
    /// total of the one it was forked from, so there it counts on from the first total that one never had, less that
    /// call's own. Codex reports no cost.
    /// </summary>
    public sealed class CodexTally(TerminalEntries terminal, TokenUsage? before, IReadOnlySet<(long, long)>? parentTotals) : SessionTally
    {
        private TokenUsage? _before = parentTotals is null ? before ?? new TokenUsage(0, 0, null) : null;
        private TokenUsage? _total;
        private string? _model;

        protected override void Add(JsonElement entry)
        {
            if (StringProperty(entry, "type") == "turn_context" && ObjectProperty(entry, "payload") is { } context)
                _model = StringProperty(context, "model") ?? _model;
            if (CodexEvent(entry) is not { } payload || CodexTokenCountTotal(payload) is not { } total)
                return;

            if (_before is null)
            {
                if (parentTotals!.Contains((total.InputTokens, total.OutputTokens))) return;
                var last = ObjectProperty(payload, "info") is { } info && ObjectProperty(info, "last_token_usage") is { } usage
                    ? usage : (JsonElement?)null;
                _before = last is { } call
                    ? new TokenUsage(total.InputTokens - SumLongs(call, "input_tokens"), total.OutputTokens - SumLongs(call, "output_tokens"), null)
                    : total;
            }
            else if (parentTotals is null && terminal.IsEarlier(entry))
            {
                _before = total;
                return;
            }
            _total = total;
        }

        public override TokenUsage? Used
            => _before is { } start && _total is { } total
               && total.InputTokens >= start.InputTokens && total.OutputTokens >= start.OutputTokens
                ? new TokenUsage(total.InputTokens - start.InputTokens, total.OutputTokens - start.OutputTokens, null, Model: _model)
                : null;
    }

    /// <summary>
    /// Copilot: the <c>modelMetrics</c> of the last <c>session.shutdown</c> event, all it keeps of what was used. Its
    /// request cost counts premium requests, not money.
    /// </summary>
    public sealed class CopilotTally(TerminalEntries terminal) : SessionTally
    {
        private TokenUsage? _used;

        protected override void Add(JsonElement entry)
        {
            if (StringProperty(entry, "type") != "session.shutdown" || terminal.IsEarlier(entry)
                || ObjectProperty(entry, "data") is not { } data
                || ObjectProperty(data, "modelMetrics") is not { } metrics)
                return;

            long input = 0, output = 0, cacheRead = 0, cacheWrite = 0;
            var models = new List<string>();
            foreach (var model in metrics.EnumerateObject())
            {
                if (model.Value.ValueKind != JsonValueKind.Object || ObjectProperty(model.Value, "usage") is not { } usage) continue;
                models.Add(model.Name);
                input += SumLongs(usage, "inputTokens");
                output += SumLongs(usage, "outputTokens");
                cacheRead += SumLongs(usage, "cacheReadTokens");
                cacheWrite += SumLongs(usage, "cacheWriteTokens");
            }
            _used = new TokenUsage(input, output, null, CacheReadTokens: cacheRead, CacheWriteTokens: cacheWrite, Model: ModelIds.Join(models));
        }

        public override TokenUsage? Used => _used;
    }

    /// <summary>The session a codex rollout was forked from, as its first line says; null for one that was not.</summary>
    public static string? CodexForkedFrom(string firstLine)
    {
        using var doc = ParseJsonObject(firstLine);
        return doc?.RootElement is { } root && StringProperty(root, "type") == "session_meta" && ObjectProperty(root, "payload") is { } meta
            ? StringProperty(meta, "forked_from_id")
            : null;
    }

    /// <summary>Every running total a codex rollout holds.</summary>
    public static async Task<IReadOnlySet<(long, long)>> CodexTotalsAsync(IAsyncEnumerable<string> lines)
    {
        var totals = new HashSet<(long, long)>();
        await foreach (var line in lines)
        {
            using var doc = ParseJsonObject(line, lineMustContain: "token_count");
            if (doc?.RootElement is { } root && CodexEvent(root) is { } payload && CodexTokenCountTotal(payload) is { } total)
                totals.Add((total.InputTokens, total.OutputTokens));
        }
        return totals;
    }

    /// <summary>What an <c>opencode session export</c> says the session has used in all; null when it does not say.</summary>
    public static TokenUsage? ParseOpenCodeExportTotal(string json)
    {
        using var doc = ParseJsonObject(json);
        return doc?.RootElement is { } root && ObjectProperty(root, "info") is { } info ? OpenCodeUsage(info) : null;
    }

    /// <summary>
    /// What a session of an opencode export used since <paramref name="openedAt"/>: all of its total when it was created
    /// since then (a fork too starts at zero), what the total gained over <paramref name="atOpen"/> where that was read,
    /// and otherwise the sum of the assistant messages created since then.
    /// </summary>
    public static TokenUsage? ParseOpenCodeExport(string json, DateTimeOffset openedAt, TokenUsage? atOpen)
    {
        using var doc = ParseJsonObject(json);
        if (doc?.RootElement is not { } root || ObjectProperty(root, "info") is not { } info) return null;

        var since = openedAt.ToUnixTimeMilliseconds();
        var messages = root.TryGetProperty("messages", out var all) && all.ValueKind == JsonValueKind.Array
            ? all.EnumerateArray()
                .Where(m => m.ValueKind == JsonValueKind.Object && StringProperty(m, "type") == "assistant" && CreatedAt(m) >= since)
                .ToList()
            : [];
        var model = ModelIds.Join(messages
            .Select(m => ObjectProperty(m, "model") is { } used ? StringProperty(used, "id") : null)
            .OfType<string>().Distinct());

        if (CreatedAt(info) >= since)
            return OpenCodeUsage(info) is { } own ? own with { Model = model } : null;
        if (atOpen is not null)
            return OpenCodeUsage(info) is { } total && total.InputTokens >= atOpen.InputTokens && total.OutputTokens >= atOpen.OutputTokens
                ? total with
                {
                    InputTokens = total.InputTokens - atOpen.InputTokens,
                    OutputTokens = total.OutputTokens - atOpen.OutputTokens,
                    CostUsd = total.CostUsd - atOpen.CostUsd,
                    CacheReadTokens = total.CacheReadTokens - atOpen.CacheReadTokens,
                    CacheWriteTokens = total.CacheWriteTokens - atOpen.CacheWriteTokens,
                    Model = model,
                }
                : null;

        var gained = messages.Select(OpenCodeUsage).OfType<TokenUsage>().ToList();
        return gained.Count == 0
            ? null
            : new TokenUsage(
                gained.Sum(u => u.InputTokens), gained.Sum(u => u.OutputTokens),
                gained.Any(u => u.CostUsd is not null) ? gained.Sum(u => u.CostUsd ?? 0m) : null,
                CacheReadTokens: gained.Sum(u => u.CacheReadTokens), CacheWriteTokens: gained.Sum(u => u.CacheWriteTokens), Model: model);

        static long CreatedAt(JsonElement owner)
            => ObjectProperty(owner, "time") is { } time && time.TryGetProperty("created", out var created)
               && created.ValueKind == JsonValueKind.Number && created.TryGetInt64(out var at) ? at : 0;
    }

    // The export's session and each of its assistant messages carry the same `tokens` and `cost`.
    private static TokenUsage? OpenCodeUsage(JsonElement owner)
    {
        if (ObjectProperty(owner, "tokens") is not { } tokens) return null;
        var cache = ObjectProperty(tokens, "cache");
        var cacheRead = cache is { } read ? SumLongs(read, "read") : 0;
        var cacheWrite = cache is { } write ? SumLongs(write, "write") : 0;
        return new TokenUsage(
            SumLongs(tokens, "input") + cacheRead + cacheWrite, SumLongs(tokens, "output"),
            owner.TryGetProperty("cost", out var cost) && TryGetDecimal(cost, out var spent) ? spent : null,
            CacheReadTokens: cacheRead, CacheWriteTokens: cacheWrite);
    }
}
