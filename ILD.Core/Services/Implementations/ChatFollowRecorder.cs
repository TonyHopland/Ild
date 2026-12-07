using ILD.Core.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Turns the changes the <see cref="IWorkItemChangeFeed"/> publishes into queued wake-ups for the chats that follow the
/// item (ADR-0043). The wake-up is a database row written before the publisher is told it is done, so a restart
/// loses none.
/// </summary>
public sealed class ChatFollowRecorder : IHostedService
{
    private readonly IWorkItemChangeFeed _feed;
    private readonly IServiceScopeFactory _scopes;
    private IDisposable? _subscription;

    public ChatFollowRecorder(IWorkItemChangeFeed feed, IServiceScopeFactory scopes)
    {
        _feed = feed;
        _scopes = scopes;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Attach();
        return Task.CompletedTask;
    }

    /// <summary>Subscribes to the feed; harmless when already subscribed. Startup recovery calls it before it resumes any run, so what recovery publishes is recorded.</summary>
    public void Attach() => _subscription ??= _feed.Subscribe(RecordAsync);

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        _subscription = null;
        return Task.CompletedTask;
    }

    private async Task RecordAsync(WorkItemChange change)
    {
        using var scope = _scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IChatFollowService>().RecordAsync(change);
    }
}
