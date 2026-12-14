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
        string kind, string? workItemId, string targetKey, string payload, string? snapshot, AgentRequester proposer, CancellationToken ct)
    {
        var stamp = await _sessions.StampAsync(proposer);
        var (requesterKind, requesterId) = RequesterOf(proposer);
        if (workItemId is null && proposer.RunId is { } runId)
            workItemId = (await _runs.GetByIdAsync(runId))?.WorkItemId;
        return await _requests.CreateAsync(new NewRequest(
            kind, workItemId, targetKey, payload, snapshot, requesterKind, requesterId, $"{requesterKind} {requesterId}",
            stamp.RunNodeId, stamp.ChatReplySequence), ct);
    }

    public static (string Kind, Guid Id) RequesterOf(AgentRequester proposer)
        => proposer.RunId is { } run ? (RequesterKinds.Run, run)
            : proposer.ChatSessionId is { } chat ? (RequesterKinds.Chat, chat)
            : (RequesterKinds.Grant, proposer.GrantId!.Value);
}
