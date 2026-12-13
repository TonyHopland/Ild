using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

public sealed class RequestEvents : IRequestEvents
{
    private readonly IRequestStore _requests;
    private readonly IWorkItemNotifier _notifier;
    private readonly IWorkItemChangeFeed? _changeFeed;

    public RequestEvents(IRequestStore requests, IWorkItemNotifier notifier, IWorkItemChangeFeed? changeFeed = null)
    {
        _requests = requests;
        _notifier = notifier;
        _changeFeed = changeFeed;
    }

    public Task CreatedAsync(Request request)
        => _notifier.RequestCreatedAsync(request.Id, request.Kind, request.WorkItemId);

    public Task SupersededAsync(Request request)
        => _notifier.RequestDecidedAsync(request.Id, request.Kind, request.WorkItemId, request.State);

    public async Task DecidedAsync(Request request)
    {
        await _notifier.RequestDecidedAsync(request.Id, request.Kind, request.WorkItemId, request.State);
        if (_changeFeed is null || request.State is RequestStates.Pending or RequestStates.Withdrawn) return;

        await _changeFeed.PublishAsync(new WorkItemChange(
            request.WorkItemId ?? string.Empty, request.RequesterKind == RequesterKinds.Run ? request.RequesterId : null,
            WorkItemChangeKind.RequestDecided,
            request.FailureMessage ?? request.Reason,
            RequestId: request.Id,
            RequestKind: request.Kind,
            RequestState: request.State,
            RequestOutcome: request.Outcome,
            RequestChatSessionId: request.RequesterKind == RequesterKinds.Chat ? request.RequesterId : null));
        await _requests.MarkDeliveredAsync(request.Id, CancellationToken.None);
    }

    public async Task StaleAsync(string kind, string? workItemId, Func<Request, bool> movedOn, string reason, CancellationToken ct = default)
    {
        foreach (var request in await _requests.StalePendingAsync(kind, workItemId, movedOn, reason, ct))
            await DecidedAsync(request);
    }
}
