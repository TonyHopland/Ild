using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// The rules of a global variable request (ADR-0027, ADR-0048) as an agent makes it: what may be asked for a global
/// variable. A person decides it on the request.
/// </summary>
public interface IGlobalVariableRequestService
{
    Task<GlobalVariableRequestResult> AskAsync(AgentGlobalVariableProposalRequest request, AgentProposer proposer, CancellationToken ct);
}

public enum GlobalVariableRequestOutcome
{
    Created,

    /// <summary>The request breaks a rule; the result's error says which.</summary>
    Invalid,

    /// <summary>The run's work item already has as many pending requests as it may.</summary>
    TooManyPending,
}

public sealed record GlobalVariableRequestResult(GlobalVariableRequestOutcome Outcome, Request? Request = null, string? Error = null);
