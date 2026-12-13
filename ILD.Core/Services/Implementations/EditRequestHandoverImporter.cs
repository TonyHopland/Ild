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
/// While the server cannot be reached or is not configured yet it tries again, so an upgrade does not need the two to start in order;
/// any other failure is logged as an error and ends the import until the next start. Only requests of this instance's own runs, chats and grants are taken: the server may
/// be shared, and the others are left for the instance they belong to.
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
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                _log.LogWarning(ex, "Could not import the WorkItem server's edit requests; trying again");
            }
            catch (Exception ex)
            {
                // Not an outage, so waiting will not mend it; stopping the importer, not the host, and saying so.
                _log.LogError(ex, "Importing the WorkItem server's edit requests failed and will not be retried until Ild restarts");
                return;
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
        var opts = await ServerOptionsAsync(sp, ct);
        var client = sp.GetRequiredService<IWorkItemServerClient>();

        var handed = await client.ListEditRequestHandoverAsync(opts, ct);
        if (handed.Count == 0)
            return 0;

        // Newest first: a requester's later pending edit of an item is the one that stays pending, as when it asked.
        var stored = await sp.GetRequiredService<IRequestStore>()
            .ImportAsync(handed.OrderByDescending(h => h.CreatedAt).Select(RequestOf).ToList(), ct);
        if (stored.Count > 0)
            await client.AcknowledgeEditRequestHandoverAsync(opts, stored, _actor, ct);
        _log.LogInformation("Imported {Count} of the WorkItem server's {Held} edit requests; the rest belong to other instances", stored.Count, handed.Count);
        return handed.Count;
    }

    /// <summary>No server configured yet is the same wait as one that does not answer.</summary>
    private static async Task<WorkItemServerOptions> ServerOptionsAsync(IServiceProvider sp, CancellationToken ct)
    {
        try
        {
            return await sp.GetRequiredService<IWorkItemServerOptionsResolver>().ResolveForRepositoryAsync(null, ct);
        }
        catch (InvalidOperationException ex)
        {
            throw new HttpRequestException(ex.Message, ex);
        }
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
