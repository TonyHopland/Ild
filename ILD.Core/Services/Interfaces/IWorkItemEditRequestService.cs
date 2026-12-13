using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// The rules of a work item edit request (ADR-0022, ADR-0048) as an agent makes it: what is checked before it is stored, so
/// an edit that could never be applied is refused now rather than when a person approves it. A person decides it elsewhere.
/// An unreachable WorkItem server surfaces as <see cref="HttpRequestException"/>.
/// </summary>
public interface IWorkItemEditRequestService
{
    Task<WorkItemEditRequestResult> AskAsync(string workItemId, AgentWorkItemEditProposalRequest edit, AgentProposer proposer, CancellationToken ct);
}

public enum WorkItemEditRequestOutcome
{
    Created,

    /// <summary>The edit breaks a rule; the result's error says which.</summary>
    Invalid,

    NotFound,

    TooManyPending,
}

public sealed record WorkItemEditRequestResult(WorkItemEditRequestOutcome Outcome, string? Error = null, Request? Request = null);
