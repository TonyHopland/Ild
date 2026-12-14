using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Makes a pending request to open a pull request, to merge one, or to send a queued write to it stale when the run it is
/// about ends (ADR-0048): the run has nothing left to open, merge or send. Listens to the <see cref="IWorkItemChangeFeed"/> like the chats that follow an item.
/// </summary>
public sealed class RequestChangeRecorder : IHostedService
{
    private readonly IWorkItemChangeFeed _feed;
    private readonly IServiceScopeFactory _scopes;
    private IDisposable? _subscription;

    public RequestChangeRecorder(IWorkItemChangeFeed feed, IServiceScopeFactory scopes)
    {
        _feed = feed;
        _scopes = scopes;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _subscription ??= _feed.Subscribe(RecordAsync);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        _subscription = null;
        return Task.CompletedTask;
    }

    private async Task RecordAsync(WorkItemChange change)
    {
        if (!EndsRun(change)) return;
        using var scope = _scopes.CreateScope();
        var events = scope.ServiceProvider.GetRequiredService<IRequestEvents>();
        await events.StaleAsync(
            RequestKinds.OpenPr, change.WorkItemId,
            r => change.RunId is not { } runId || r.RequesterId == runId,
            "The run ended before the pull request was opened.");
        var comments = await events.StaleAsync(
            RequestKinds.PrComment, change.WorkItemId,
            r => change.RunId is not { } runId || RequestPayloads.PrComment.Read(r.Payload).RunId == runId,
            "The run ended, so the write will not be sent.");
        // A held write whose request went stale is dropped, with its finding put back: nothing else would send or clear it.
        if (comments.Count > 0)
        {
            var queue = new PrWriteQueueEditor(scope.ServiceProvider.GetRequiredService<ILoopRunStore>(), scope.ServiceProvider.GetService<IRunNotifier>());
            foreach (var request in comments)
            {
                var payload = RequestPayloads.PrComment.Read(request.Payload);
                await queue.RemoveAsync(payload.RunId, payload.WriteId, onlyHeldBy: request.Id);
            }
        }
        var endedPr = change.RunId is { } ended
            ? (await scope.ServiceProvider.GetRequiredService<ILoopRunStore>().GetByIdAsync(ended))?.PrUrl
            : null;
        await events.StaleAsync(
            RequestKinds.Merge, change.WorkItemId,
            r => change.RunId is null || (endedPr is not null && RequestPayloads.Merge.Read(r.Payload).PrUrl == endedPr),
            "The run that held the pull request ended, so there is nothing to merge.");
    }

    private static bool EndsRun(WorkItemChange change) => change switch
    {
        { Kind: WorkItemChangeKind.Completed or WorkItemChangeKind.Failed or WorkItemChangeKind.Deleted } => true,
        // A stop carries no status. A move to WaitingForIld is the capacity gate holding a node: the run still visits, so its requests stand.
        { Kind: WorkItemChangeKind.StatusChanged, Status: null or RemoteWorkItemStatus.Backlog or RemoteWorkItemStatus.WorkQueue or RemoteWorkItemStatus.Ready or RemoteWorkItemStatus.Done } => true,
        _ => false,
    };
}
