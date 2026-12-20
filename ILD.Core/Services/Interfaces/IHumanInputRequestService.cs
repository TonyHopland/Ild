using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// The rules of a human input request (ADR-0030, ADR-0048): what may be suggested for a work item parked at a Human or PR
/// node. A person approves or rejects it on the request.
/// </summary>
public interface IHumanInputRequestService
{
    /// <summary>
    /// Store a request from the given run, chat or external-agent grant for the work item, if it is parked for human input
    /// at a visit of <paramref name="runId"/> and <paramref name="output"/> is one of the parked node's outputs.
    /// </summary>
    Task<HumanInputRequestResult> AskAsync(
        string workItemId, Guid runId, string output, string text, string rationale, AgentRequester proposer, CancellationToken ct);
}

public enum HumanInputRequestOutcome
{
    Created,
    NotFound,

    /// <summary>The work item is not waiting for human input at a Human or PR node.</summary>
    NotParked,

    /// <summary>The run the answer names is not the one parked now: the answer is late.</summary>
    OtherRun,

    OutputNotOffered,

    /// <summary>The work item already has as many pending requests as it may.</summary>
    TooManyPending,
}

/// <param name="OfferedOutputs">The connected outputs the parked node offers; set when the output was not one of them.</param>
/// <param name="Refusal">Why the output was refused: names the node and lists the connected outputs with where each leads.</param>
public sealed record HumanInputRequestResult(
    HumanInputRequestOutcome Outcome,
    Request? Request = null,
    IReadOnlyList<string>? OfferedOutputs = null,
    string? Refusal = null);
