using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Data.Enums;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations.Checks;

/// <summary>One check of a request: what <see cref="IRunChecks.StartAsync"/> began for it.</summary>
public sealed record CheckRequestEntry(string Check, string TreeHash, bool Cached, bool Joined, IReadOnlyList<Guid> ExecutionIds);

/// <summary>
/// One request to run checks: a Check node starting its checks (<see cref="Node"/>) or an agent calling
/// <c>run_checks</c> (<see cref="Agent"/>), with every check it started and its repeats. Recorded as a
/// <see cref="EventType.ChecksRequested"/> event, so a person sees when the checks ran and which executions answered.
/// </summary>
public sealed record CheckRequest(string Source, IReadOnlyList<CheckRequestEntry> Checks)
{
    public const string Node = "node";
    public const string Agent = "agent";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static CheckRequest From(string source, IEnumerable<CheckStart> starts)
        => new(source, starts
            .Select(s => new CheckRequestEntry(
                s.Executions[0].Check, s.TreeHash, s.Cached, s.Joined, s.Executions.Select(e => e.Id).ToList()))
            .ToList());

    /// <summary>The request an event's data holds, or null when it holds none.</summary>
    public static CheckRequest? Parse(string? data)
    {
        if (string.IsNullOrEmpty(data)) return null;
        try { return JsonSerializer.Deserialize<CheckRequest>(data, Json); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Records the request on the run. Best-effort: the checks run whether or not the record is written, and a
    /// request that started nothing records nothing.
    /// </summary>
    public async Task RecordAsync(IEventLogService? events, Guid runId, Guid? nodeId, ILogger logger)
    {
        if (events is null || Checks.Count == 0)
            return;
        try
        {
            await events.AppendAsync(runId, EventType.ChecksRequested, JsonSerializer.Serialize(this, Json), nodeId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record the checks requested on run {RunId}", runId);
        }
    }
}
