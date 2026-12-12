using System.Data.Common;
using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Data.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations.Checks;

/// <summary>One check of a request: what <see cref="IRunChecks.StartAsync"/> began for it.</summary>
public sealed record CheckRequestEntry(string Check, string TreeHash, bool Cached, bool Joined, IReadOnlyList<Guid> ExecutionIds);

/// <summary>
/// One request to run checks: a Check node starting its checks (<see cref="Node"/>), an agent calling
/// <c>run_checks</c> (<see cref="Agent"/>) or a test command the agent typed that the check shim caught
/// (<see cref="Command"/>), with every check it started and its repeats. Recorded as a
/// <see cref="EventType.ChecksRequested"/> event, so a person sees when the checks ran and which executions answered.
/// </summary>
public sealed record CheckRequest(string Source, IReadOnlyList<CheckRequestEntry> Checks)
{
    public const string Node = "node";
    public const string Agent = "agent";
    public const string Command = "command";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static CheckRequest From(string source, IEnumerable<CheckStart> starts)
        => new(source, starts
            .Select(s => new CheckRequestEntry(
                s.Executions[0].Check, s.TreeHash, s.Cached, s.Joined, s.Executions.Select(e => e.Id).ToList()))
            .ToList());

    /// <summary>The request a <see cref="EventType.ChecksRequested"/> event holds.</summary>
    /// <exception cref="JsonException">The data is not a request; only <see cref="RecordAsync"/> writes it, so that is a fault to report.</exception>
    public static CheckRequest Parse(string? data)
    {
        var request = string.IsNullOrEmpty(data) ? null : JsonSerializer.Deserialize<CheckRequest>(data, Json);
        if (request is not { Source: not null, Checks: not null })
            throw new JsonException("The event holds no request to run checks.");
        return request;
    }

    /// <summary>
    /// Records the request on the run. The checks run whether or not the record is written: a database that
    /// cannot take the event is logged rather than failing the request, and a request that started nothing records nothing.
    /// </summary>
    public async Task RecordAsync(IEventLogService events, Guid runId, Guid? nodeId, ILogger logger)
    {
        if (Checks.Count == 0)
            return;
        try
        {
            await events.AppendAsync(runId, EventType.ChecksRequested, JsonSerializer.Serialize(this, Json), nodeId);
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            logger.LogWarning(ex, "Could not record the checks requested on run {RunId}", runId);
        }
    }
}
