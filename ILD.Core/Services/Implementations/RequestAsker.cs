using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

public sealed class RequestAsker : IRequestAsker
{
    private readonly IRequestService _requests;
    private readonly IAgentSessionResolver _sessions;
    private readonly ILoopRunStore _runs;

    public RequestAsker(IRequestService requests, IAgentSessionResolver sessions, ILoopRunStore runs)
    {
        _requests = requests;
        _sessions = sessions;
        _runs = runs;
    }

    public async Task<RequestCreateResult> AskAsync(
        string kind, string? workItemId, string targetKey, string payload, string? snapshot, AgentRequester requester, CancellationToken ct)
        => await _requests.CreateAsync(await StampedAsync(kind, workItemId, targetKey, payload, snapshot, requester), ct);

    public async Task<Request> RecordApprovedAsync(
        string kind, string? workItemId, string targetKey, string payload, string? snapshot, AgentRequester requester, string outcome, CancellationToken ct)
        => await _requests.RecordApprovedAsync(await StampedAsync(kind, workItemId, targetKey, payload, snapshot, requester), outcome, ct);

    /// <summary>The request as the requester's session makes it: where it asked from, and the work item a run's request with none is filed under.</summary>
    private async Task<NewRequest> StampedAsync(
        string kind, string? workItemId, string targetKey, string payload, string? snapshot, AgentRequester requester)
    {
        var stamp = await _sessions.StampAsync(requester);
        var (requesterKind, requesterId) = RequesterOf(requester);
        if (workItemId is null && requester.RunId is { } runId)
            workItemId = (await _runs.GetByIdAsync(runId))?.WorkItemId;
        return new NewRequest(
            kind, workItemId, targetKey, payload, snapshot, requesterKind, requesterId, $"{requesterKind} {requesterId}",
            stamp.RunNodeId, stamp.ChatReplySequence);
    }

    public static (string Kind, Guid Id) RequesterOf(AgentRequester requester)
        => requester.RunId is { } run ? (RequesterKinds.Run, run)
            : requester.ChatSessionId is { } chat ? (RequesterKinds.Chat, chat)
            : (RequesterKinds.Grant, requester.GrantId!.Value);
}
