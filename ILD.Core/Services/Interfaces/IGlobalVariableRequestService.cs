using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// The rules of a change to a global variable (ADR-0027, ADR-0048) as an agent makes it: what may be set for a global
/// variable. Under Allow it is written; under Ask a person decides it on the request.
/// </summary>
public interface IGlobalVariableRequestService
{
    /// <summary>Asks for the change: stores a request a person decides.</summary>
    Task<GlobalVariableRequestResult> AskAsync(AgentGlobalVariableRequest request, AgentRequester proposer, CancellationToken ct);

    /// <summary>Makes the change at once, and makes the variable's pending requests stale. Who made it and why is logged.</summary>
    Task<GlobalVariableRequestResult> ChangeAsync(AgentGlobalVariableRequest request, AgentRequester? changedBy, CancellationToken ct);
}

public enum GlobalVariableRequestOutcome
{
    /// <summary>A request was stored, waiting for a person.</summary>
    Created,

    /// <summary>The variable was written.</summary>
    Changed,

    /// <summary>The change breaks a rule; the result's error says which.</summary>
    Invalid,

    /// <summary>The variable changed while it was being written; nothing was written.</summary>
    Conflict,

    /// <summary>The run's work item already has as many pending requests as it may.</summary>
    TooManyPending,
}

public sealed record GlobalVariableRequestResult(GlobalVariableRequestOutcome Outcome, Request? Request = null, string? Error = null, GlobalVariable? Variable = null);
