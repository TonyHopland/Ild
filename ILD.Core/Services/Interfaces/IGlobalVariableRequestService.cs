using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// The rules of a change to a global variable (ADR-0027, ADR-0048, ADR-0051) as an agent asks for it: what may be set for a global
/// variable. A person decides it on the request, whatever the actor's switches say.
/// </summary>
public interface IGlobalVariableRequestService
{
    /// <summary>Asks for the change: stores a request a person decides.</summary>
    Task<GlobalVariableRequestResult> AskAsync(AgentGlobalVariableRequest request, AgentRequester proposer, CancellationToken ct);
}

public enum GlobalVariableRequestOutcome
{
    /// <summary>A request was stored, waiting for a person.</summary>
    Created,

    /// <summary>The change breaks a rule; the result's error says which.</summary>
    Invalid,

    /// <summary>The run's work item already has as many pending requests as it may.</summary>
    TooManyPending,
}

public sealed record GlobalVariableRequestResult(GlobalVariableRequestOutcome Outcome, Request? Request = null, string? Error = null);
