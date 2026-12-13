using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Takes over the edit proposals the WorkItem server held before edits became requests (ADR-0048): each is stored as a
/// <c>workItemEdit</c> request under its own id, then the server is told it can drop it. Storing skips ids already stored
/// and the server forgets only what is acknowledged, so a crash anywhere between the two just repeats a harmless import.
/// While the server cannot be reached it tries again, so an upgrade does not need the two to start in order.
/// </summary>
public sealed class EditRequestHandoverImporter : BackgroundService
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<EditRequestHandoverImporter> _log;
    private readonly WorkItemActor _actor;

    public EditRequestHandoverImporter(
        IServiceScopeFactory scopes, BootstrapCredentials instance, ILogger<EditRequestHandoverImporter> log)
    {
        _scopes = scopes;
        _log = log;
        _actor = WorkItemActor.System(instance.Username, "edit request handover");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ImportOnceAsync(stoppingToken);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not import the WorkItem server's edit requests; trying again");
            }

            try { await Task.Delay(RetryInterval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Imports and acknowledges what the server holds; the number of requests it held.</summary>
    internal async Task<int> ImportOnceAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var opts = await sp.GetRequiredService<IWorkItemServerOptionsResolver>().ResolveForRepositoryAsync(null, ct);
        var client = sp.GetRequiredService<IWorkItemServerClient>();

        var handed = await client.ListEditRequestHandoverAsync(opts, ct);
        if (handed.Count == 0)
            return 0;

        await sp.GetRequiredService<IRequestStore>().ImportAsync(handed.Select(RequestOf).ToList(), ct);
        await client.AcknowledgeEditRequestHandoverAsync(opts, handed.Select(h => h.Id).ToList(), _actor, ct);
        _log.LogInformation("Imported {Count} edit requests from the WorkItem server", handed.Count);
        return handed.Count;
    }

    private static Request RequestOf(RemoteEditRequestHandover h) => new()
    {
        Id = h.Id,
        Kind = RequestKinds.WorkItemEdit,
        WorkItemId = h.WorkItemId,
        TargetKey = RequestTargets.WorkItemEdit(h.WorkItemId),
        Payload = h.Payload.GetRawText(),
        Snapshot = h.Snapshot.ValueKind is System.Text.Json.JsonValueKind.Object ? h.Snapshot.GetRawText() : null,
        RequesterKind = h.RequesterKind,
        RequesterId = h.RequesterId,
        RequesterDetail = $"{h.RequesterKind} {h.RequesterId}",
        State = h.State,
        DecidedAt = h.DecidedAt,
        Reason = h.Reason,
        CreatedAt = h.CreatedAt,
        DecisionDeliveredAt = h.DecisionDeliveredAt,
        RunNodeId = h.RunNodeId,
        ChatReplySequence = h.ChatReplySequence,
    };
}
