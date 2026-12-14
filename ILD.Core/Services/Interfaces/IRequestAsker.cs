using ILD.Data.Entities;

namespace ILD.Core.Services.Interfaces;

/// <summary>
/// Makes the request an agent session asks for (ADR-0048): names who asks from the session, and where it asked from (the step a
/// run was at, the chat reply it follows), then hands it to <see cref="IRequestService"/>.
/// </summary>
public interface IRequestAsker
{
    /// <param name="workItemId">What the request concerns; a run's request with none is filed under the work item the run works on.</param>
    Task<RequestCreateResult> AskAsync(
        string kind, string? workItemId, string targetKey, string payload, string? snapshot, AgentRequester requester, CancellationToken ct);

    /// <summary>Records a change an actor made directly under Allow as an approved request of the same kind, with <paramref name="outcome"/> saying what it came to.</summary>
    Task<Request> RecordApprovedAsync(
        string kind, string? workItemId, string targetKey, string payload, string? snapshot, AgentRequester requester, string outcome, CancellationToken ct);
}
