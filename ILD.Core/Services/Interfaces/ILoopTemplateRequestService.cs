using ILD.Data.DTOs;
using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// The rules of a change to a loop template (ADR-0028, ADR-0048, ADR-0051) as an agent asks for it: a whole document, or an Edit List
/// applied to the latest version, checked as a save would check it. A person saves or rejects the request elsewhere, whatever the
/// actor's switches say.
/// </summary>
public interface ILoopTemplateRequestService
{
    /// <summary>Asks for the change: stores a request a person decides.</summary>
    Task<LoopTemplateRequestResult> AskAsync(AgentLoopTemplateRequest request, AgentRequester proposer, CancellationToken ct);
}

public enum LoopTemplateRequestOutcome
{
    /// <summary>A request was stored, waiting for a person.</summary>
    Created,

    /// <summary>The change breaks a rule; the result's error says which.</summary>
    Invalid,

    TemplateNotFound,

    /// <summary>More than one template has the name; the result lists them.</summary>
    AmbiguousName,

    /// <summary>The base version is not the template's latest; the result names the latest.</summary>
    NotLatest,

    /// <summary>The run's work item already has as many pending requests as it may.</summary>
    TooManyPending,
}

/// <param name="EditIndex">The Edit List entry that failed to apply, when that is why it was refused.</param>
/// <param name="ValidationErrors">Every rule the changed graph breaks, when that is why it was refused.</param>
/// <param name="Candidates">The templates sharing the name; set when it was ambiguous.</param>
/// <param name="LatestVersion">The template's latest version; set when the base version was not it.</param>
public sealed record LoopTemplateRequestResult(
    LoopTemplateRequestOutcome Outcome,
    Request? Request = null,
    Guid? TemplateId = null,
    string? Error = null,
    int? EditIndex = null,
    IReadOnlyList<string>? ValidationErrors = null,
    IReadOnlyList<LoopTemplate>? Candidates = null,
    int? LatestVersion = null);
