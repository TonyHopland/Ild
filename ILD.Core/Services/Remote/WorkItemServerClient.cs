using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Core.Services.Remote;

/// <summary>
/// Typed HTTP client for the standalone WorkItem server. Stateless — the
/// caller supplies <see cref="WorkItemServerOptions"/> per call so a single
/// ILD instance can talk to multiple remote providers without rebuilding the
/// HttpClient.
/// </summary>
public interface IWorkItemServerClient
{
    Task<RemoteWorkItem> CreateAsync(WorkItemServerOptions opts, RemoteCreateWorkItemRequest req, WorkItemActor actor, CancellationToken ct = default);
    Task<RemoteWorkItem?> GetAsync(WorkItemServerOptions opts, string id, CancellationToken ct = default);
    /// <summary>The title and repository of each given item that exists, in one call; an id with no item is left out.</summary>
    Task<IReadOnlyList<RemoteWorkItemBrief>> GetBriefsAsync(WorkItemServerOptions opts, IReadOnlyList<string> ids, CancellationToken ct = default);
    Task<IReadOnlyList<RemoteWorkItemDependent>> GetDependentsAsync(WorkItemServerOptions opts, string id, CancellationToken ct = default);

    Task<IReadOnlyList<RemoteWorkItem>> ListAsync(WorkItemServerOptions opts, RemoteWorkItemStatus? status, IReadOnlyList<string>? tags, CancellationToken ct = default);
    Task<RemoteWorkItem?> UpdateAsync(WorkItemServerOptions opts, string id, RemoteUpdateWorkItemRequest req, WorkItemActor actor, CancellationToken ct = default);
    /// <summary>Deletes the item. One that is gone already is no failure; anything else but success throws.</summary>
    Task DeleteAsync(WorkItemServerOptions opts, string id, WorkItemActor actor, CancellationToken ct = default);

    /// <summary>
    /// Gives each item what its Ild block lacks of the one given, in one call: it overwrites nothing, and leaves
    /// <c>UpdatedAt</c> and the history alone, since defaults are not an edit a person made. Returns how many it wrote.
    /// </summary>
    Task<int> WriteIldDefaultsAsync(WorkItemServerOptions opts, IReadOnlyList<RemoteIldDefault> defaults, WorkItemActor actor, CancellationToken ct = default);

    Task<RemoteTransitionResponse> TransitionAsync(WorkItemServerOptions opts, string id, RemoteTransitionRequest req, WorkItemActor actor, CancellationToken ct = default);

    /// <summary>
    /// Place an item at a drop spot on the board, moving it to a target status
    /// with it, in one server transaction.
    /// </summary>
    Task<RemoteReorderWorkItemResponse> ReorderAsync(WorkItemServerOptions opts, string id, RemoteReorderWorkItemRequest req, WorkItemActor actor, CancellationToken ct = default);

    Task<bool> AddDependencyAsync(WorkItemServerOptions opts, string id, string dependencyId, WorkItemActor actor, CancellationToken ct = default);
    Task<bool> RemoveDependencyAsync(WorkItemServerOptions opts, string id, string dependencyId, WorkItemActor actor, CancellationToken ct = default);

    /// <summary>
    /// Record a PR against a work item on the server, keyed by URL — reporting
    /// the same PR again updates it in place instead of duplicating it, so
    /// callers can report freely (on creation, on merge, or while reconciling).
    /// <paramref name="createdAt"/> is the start of the run that opened it, so
    /// the server keeps the item's PRs in the runs' order.
    ///
    /// False means only that this attempt did not record it — a server that is
    /// unreachable, too old to know the endpoint, missing the work item, or
    /// busy with a competing writer (409). None of them is worth special-casing
    /// here: the caller reports the PR again on its next pass.
    /// </summary>
    Task<bool> RecordPullRequestAsync(WorkItemServerOptions opts, string id, string url, Guid? loopRunId, bool merged, DateTime? createdAt, WorkItemActor actor, CancellationToken ct = default);

    Task<RemotePollResponse> PollAsync(WorkItemServerOptions opts, IReadOnlyList<string> activeIds, WorkItemActor actor, CancellationToken ct = default);

    /// <summary>
    /// Keeps this ILD's claims on the items it works on alive, and says of each whether it still has it. Null when the
    /// server is older than claims.
    /// </summary>
    Task<RemoteHeartbeatResponse?> HeartbeatAsync(WorkItemServerOptions opts, IReadOnlyList<RemoteHeldItem> held, WorkItemActor actor, CancellationToken ct = default);

    /// <summary>Takes an item back that this ILD held last and nobody touched since, under the same claim number.</summary>
    Task<RemoteTransitionResponse> ResumeClaimAsync(WorkItemServerOptions opts, string id, RemoteResumeClaimRequest req, WorkItemActor actor, CancellationToken ct = default);

    /// <summary>The ILDs that use the server. Empty when the server is older than claims.</summary>
    Task<IReadOnlyList<RemoteInstance>> ListInstancesAsync(WorkItemServerOptions opts, CancellationToken ct = default);

    /// <summary>What others changed since <paramref name="after"/>; without it only where to read on from. Null when the server is older than claims.</summary>
    Task<RemoteWorkItemChanges?> GetChangesAsync(WorkItemServerOptions opts, long? after, CancellationToken ct = default);

    /// <summary>
    /// The work item's history, newest first, each entry paired with the value it
    /// replaced. Null when there is no such work item.
    /// </summary>
    Task<IReadOnlyList<RemoteWorkItemHistoryEntry>?> GetHistoryAsync(WorkItemServerOptions opts, string id, CancellationToken ct = default);

    /// <summary>The work item's attachments, metadata only. Null when there is no such work item.</summary>
    Task<IReadOnlyList<RemoteWorkItemAttachment>?> ListAttachmentsAsync(WorkItemServerOptions opts, string workItemId, CancellationToken ct = default);

    /// <summary>
    /// Store files against a work item. The server enforces the size, count and
    /// per-item total limits, so a refusal comes back as an outcome carrying its
    /// message rather than as the exception every other call here throws — see
    /// <see cref="AttachmentUploadResult"/>.
    /// </summary>
    Task<AttachmentUploadResult> UploadAttachmentsAsync(WorkItemServerOptions opts, string workItemId, IReadOnlyList<RemoteAttachmentUpload> files, WorkItemActor actor, CancellationToken ct = default);

    /// <summary>The bytes of one attachment, with the content type to serve it as. Null when either id is unknown.</summary>
    Task<(byte[] Content, string ContentType, string FileName)?> GetAttachmentAsync(WorkItemServerOptions opts, string workItemId, Guid attachmentId, CancellationToken ct = default);

    Task<bool> DeleteAttachmentAsync(WorkItemServerOptions opts, string workItemId, Guid attachmentId, WorkItemActor actor, CancellationToken ct = default);

    /// <summary>
    /// The edit requests the server still holds from the time it kept them as proposals (HTTP <c>/handover/edit-requests</c>),
    /// to be imported as requests. Empty once every one was acknowledged.
    /// </summary>
    Task<IReadOnlyList<RemoteEditRequestHandover>> ListEditRequestHandoverAsync(WorkItemServerOptions opts, CancellationToken ct = default);

    /// <summary>Tells the server these handed-over edit requests are imported, so it drops them. Ids it does not hold are ignored.</summary>
    Task AcknowledgeEditRequestHandoverAsync(WorkItemServerOptions opts, IReadOnlyList<Guid> ids, WorkItemActor actor, CancellationToken ct = default);
}

/// <remarks>
/// Every item and brief it returns names its repository by this ILD's own id, found by the item's address (ADR-0057). An item
/// also says which AI agent it is pinned to and what stops this ILD from starting it, by the names it stores (ADR-0058).
/// Repositories and names are read once per answer, only when an item needs them, and in a scope of the client's own:
/// singletons hold a client, and callers use one in parallel.
/// </remarks>
public sealed class WorkItemServerClient : IWorkItemServerClient
{
    private readonly HttpClient _http;
    private readonly IServiceScopeFactory _scopes;
    private readonly IInstanceIdentity? _identity;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public WorkItemServerClient(HttpClient http, IServiceScopeFactory scopes, IInstanceIdentity? identity = null)
    {
        _http = http;
        _scopes = scopes;
        _identity = identity;
    }

    private async Task<T> LocatedAsync<T>(T answer, IEnumerable<RemoteWorkItem> items, CancellationToken ct)
    {
        var all = items.ToList();
        var addresses = await AddressesAsync(all.Select(w => w.Ild?.RepositoryAddress), ct);
        var names = await NamesAsync(all, ct);
        foreach (var item in all)
            WorkItemMatch.Apply(item, addresses, names);
        return answer;
    }

    private Task<RemoteWorkItem> LocatedAsync(RemoteWorkItem item, CancellationToken ct) => LocatedAsync(item, [item], ct);

    private async Task<RepositoryAddresses> AddressesAsync(IEnumerable<string?> named, CancellationToken ct)
    {
        if (named.All(address => address is null)) return new RepositoryAddresses([]);
        await using var scope = _scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IRepositoryAddressBook>().ReadAsync(ct);
    }

    private async Task<LocalNames> NamesAsync(IEnumerable<RemoteWorkItem> items, CancellationToken ct)
    {
        if (!items.Any(WorkItemMatch.ReadsNames)) return new LocalNames([], []);
        await using var scope = _scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ILocalNameBook>().ReadAsync(ct);
    }

    private HttpRequestMessage Build(WorkItemServerOptions opts, HttpMethod method, string relative)
    {
        var baseUrl = opts.BaseUrl.TrimEnd('/');
        var msg = new HttpRequestMessage(method, $"{baseUrl}{relative}");
        if (!string.IsNullOrEmpty(opts.ApiKey))
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", opts.ApiKey);
        InstanceHeader.AddTo(msg, _identity);
        return msg;
    }

    /// <summary>A request that changes a work item, naming who it is made for.</summary>
    private HttpRequestMessage Build(WorkItemServerOptions opts, HttpMethod method, string relative, WorkItemActor actor)
    {
        var msg = Build(opts, method, relative);
        msg.Headers.Add(WorkItemActor.HeaderName, actor.ToHeaderValue());
        return msg;
    }

    /// <summary>
    /// The server's answer. A 404 it did not give itself, such as that of a proxy while the server is down, is no answer and
    /// throws as an unreachable server does, so that no caller takes it for "no such item".
    /// </summary>
    /// <remarks>
    /// Called around where a 404 may also come from a server that lacks the endpoint, and reading a proxy's as that does no
    /// harm.
    /// </remarks>
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage msg, CancellationToken ct)
    {
        var resp = await _http.SendAsync(msg, ct);
        if (resp.StatusCode != HttpStatusCode.NotFound || resp.Headers.Contains("X-WorkItem-Server")) return resp;
        resp.Dispose();
        // Without a status code, as when nothing answers: a caller takes a 4xx for a refusal.
        throw new HttpRequestException($"{msg.Method} {msg.RequestUri} got a 404 that is not the WorkItem Server's, so the server did not answer.");
    }

    /// <summary>
    /// Same contract as <see cref="HttpResponseMessage.EnsureSuccessStatusCode"/>
    /// — an <see cref="HttpRequestException"/>, which every caller already treats
    /// as "server unreachable" — but naming the server that answered. Which
    /// WorkItem Server a refusal came from is the whole diagnosis when more than
    /// one is running (a worktree preview of ILD runs its own alongside the host's),
    /// and the framework message says only "401 (Unauthorized)".
    /// </summary>
    private static void EnsureSuccess(HttpResponseMessage resp, HttpRequestMessage msg)
    {
        if (resp.IsSuccessStatusCode)
            return;

        var detail = resp.StatusCode == HttpStatusCode.Unauthorized
            ? " The configured API key is not one of that server's WORKITEM_API_KEYS."
            : string.Empty;

        throw new HttpRequestException(
            $"{msg.Method} {msg.RequestUri} was refused: {(int)resp.StatusCode} {resp.ReasonPhrase}.{detail}",
            inner: null,
            statusCode: resp.StatusCode);
    }

    public async Task<RemoteWorkItem> CreateAsync(WorkItemServerOptions opts, RemoteCreateWorkItemRequest req, WorkItemActor actor, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Post, "/workitems", actor);
        if (req.IdempotencyKey is { } key)
            msg.Headers.Add("Idempotency-Key", key);
        msg.Content = JsonContent.Create(req, options: JsonOpts);
        using var resp = await SendAsync(msg, ct);
        EnsureSuccess(resp, msg);
        return await LocatedAsync((await resp.Content.ReadFromJsonAsync<RemoteWorkItem>(JsonOpts, ct))!, ct);
    }

    public async Task<RemoteWorkItem?> GetAsync(WorkItemServerOptions opts, string id, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Get, $"/workitems/{id}");
        using var resp = await SendAsync(msg, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        EnsureSuccess(resp, msg);
        return await LocatedAsync((await resp.Content.ReadFromJsonAsync<RemoteWorkItem>(JsonOpts, ct))!, ct);
    }

    public async Task<IReadOnlyList<RemoteWorkItemBrief>> GetBriefsAsync(WorkItemServerOptions opts, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return [];
        var msg = Build(opts, HttpMethod.Get, "/workitems/brief?ids=" + Uri.EscapeDataString(string.Join(',', ids)));
        using var resp = await SendAsync(msg, ct);
        EnsureSuccess(resp, msg);
        var briefs = (await resp.Content.ReadFromJsonAsync<List<RemoteWorkItemBrief>>(JsonOpts, ct))!;
        var addresses = await AddressesAsync(briefs.Select(b => b.RepositoryAddress), ct);
        return briefs.Select(b => WorkItemMatch.Brief(b, addresses)).ToList();
    }

    public async Task<IReadOnlyList<RemoteWorkItemDependent>> GetDependentsAsync(WorkItemServerOptions opts, string id, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Get, $"/workitems/{id}/dependents");
        using var resp = await SendAsync(msg, ct);
        EnsureSuccess(resp, msg);
        return (await resp.Content.ReadFromJsonAsync<List<RemoteWorkItemDependent>>(JsonOpts, ct))!;
    }

    public async Task<IReadOnlyList<RemoteWorkItem>> ListAsync(WorkItemServerOptions opts, RemoteWorkItemStatus? status, IReadOnlyList<string>? tags, CancellationToken ct = default)
    {
        var qs = new List<string>();
        if (status.HasValue) qs.Add($"status={(int)status.Value}");
        if (tags is { Count: > 0 }) qs.Add($"tags={Uri.EscapeDataString(string.Join(',', tags))}");
        var query = qs.Count == 0 ? string.Empty : "?" + string.Join('&', qs);

        var msg = Build(opts, HttpMethod.Get, $"/workitems{query}");
        using var resp = await SendAsync(msg, ct);
        EnsureSuccess(resp, msg);
        var items = (await resp.Content.ReadFromJsonAsync<List<RemoteWorkItem>>(JsonOpts, ct))!;
        return await LocatedAsync(items, items, ct);
    }

    public async Task<RemoteWorkItem?> UpdateAsync(WorkItemServerOptions opts, string id, RemoteUpdateWorkItemRequest req, WorkItemActor actor, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Put, $"/workitems/{id}", actor);
        msg.Content = JsonContent.Create(req, options: JsonOpts);
        using var resp = await SendAsync(msg, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        await ThrowIfClaimedAsync(resp, ct);
        if (resp.StatusCode == HttpStatusCode.Conflict && await ReadStringAsync(resp, "refusal", ct) == RemoteTransitionResponse.BranchInUse)
            throw new WorkItemBranchInUseException(await ReadErrorAsync(resp, "The branch is in use by another work item.", ct));
        if (resp.StatusCode == HttpStatusCode.Conflict)
            throw req.Expected is not null ? new WorkItemEditConflictException(id) : new WorkItemIldConflictException(id);
        EnsureSuccess(resp, msg);
        return await LocatedAsync((await resp.Content.ReadFromJsonAsync<RemoteWorkItem>(JsonOpts, ct))!, ct);
    }

    public async Task<int> WriteIldDefaultsAsync(WorkItemServerOptions opts, IReadOnlyList<RemoteIldDefault> defaults, WorkItemActor actor, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Post, "/workitems/ild/defaults", actor);
        msg.Content = JsonContent.Create(defaults, options: JsonOpts);
        using var resp = await SendAsync(msg, ct);
        EnsureSuccess(resp, msg);
        return (await resp.Content.ReadFromJsonAsync<RemoteIldDefaultsResponse>(JsonOpts, ct))?.Written
            ?? throw new InvalidOperationException("The WorkItem Server answered the default permissions with nothing.");
    }

    public async Task DeleteAsync(WorkItemServerOptions opts, string id, WorkItemActor actor, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Delete, $"/workitems/{id}", actor);
        using var resp = await SendAsync(msg, ct);
        await ThrowIfClaimedAsync(resp, ct);
        if (resp.StatusCode != HttpStatusCode.NotFound) EnsureSuccess(resp, msg);
    }

    public async Task<RemoteTransitionResponse> TransitionAsync(WorkItemServerOptions opts, string id, RemoteTransitionRequest req, WorkItemActor actor, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Post, $"/workitems/{id}/transition", actor);
        msg.Content = JsonContent.Create(req, options: JsonOpts);
        using var resp = await SendAsync(msg, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return new RemoteTransitionResponse { Success = false, ActualStatus = RemoteWorkItemStatus.Backlog, Reason = "Not found" };
        EnsureSuccess(resp, msg);
        return (await resp.Content.ReadFromJsonAsync<RemoteTransitionResponse>(JsonOpts, ct))!;
    }

    public async Task<RemoteReorderWorkItemResponse> ReorderAsync(WorkItemServerOptions opts, string id, RemoteReorderWorkItemRequest req, WorkItemActor actor, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Post, $"/workitems/{id}/reorder", actor);
        msg.Content = JsonContent.Create(req, options: JsonOpts);
        using var resp = await SendAsync(msg, ct);
        EnsureSuccess(resp, msg);
        var placed = (await resp.Content.ReadFromJsonAsync<RemoteReorderWorkItemResponse>(JsonOpts, ct))!;
        return await LocatedAsync(placed, placed.Item is { } item ? [item] : [], ct);
    }

    public async Task<bool> AddDependencyAsync(WorkItemServerOptions opts, string id, string dependencyId, WorkItemActor actor, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Post, $"/workitems/{id}/dependencies", actor);
        msg.Content = JsonContent.Create(new { dependencyId }, options: JsonOpts);
        using var resp = await SendAsync(msg, ct);
        await ThrowIfClaimedAsync(resp, ct);
        return resp.IsSuccessStatusCode;
    }

    public async Task<bool> RemoveDependencyAsync(WorkItemServerOptions opts, string id, string dependencyId, WorkItemActor actor, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Delete, $"/workitems/{id}/dependencies/{dependencyId}", actor);
        using var resp = await SendAsync(msg, ct);
        await ThrowIfClaimedAsync(resp, ct);
        return resp.IsSuccessStatusCode;
    }

    public async Task<bool> RecordPullRequestAsync(WorkItemServerOptions opts, string id, string url, Guid? loopRunId, bool merged, DateTime? createdAt, WorkItemActor actor, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Post, $"/workitems/{id}/pull-requests", actor);
        msg.Content = JsonContent.Create(new { url, loopRunId, merged, createdAt }, options: JsonOpts);
        using var resp = await _http.SendAsync(msg, ct);
        return resp.IsSuccessStatusCode;
    }

    public async Task<RemotePollResponse> PollAsync(WorkItemServerOptions opts, IReadOnlyList<string> activeIds, WorkItemActor actor, CancellationToken ct = default)
    {
        var query = activeIds.Count == 0
            ? string.Empty
            : "?activeIds=" + Uri.EscapeDataString(string.Join(',', activeIds));
        var msg = Build(opts, HttpMethod.Get, $"/workitems/poll{query}", actor);
        using var resp = await SendAsync(msg, ct);
        EnsureSuccess(resp, msg);
        var poll = (await resp.Content.ReadFromJsonAsync<RemotePollResponse>(JsonOpts, ct))!;
        return await LocatedAsync(poll, poll.ActiveItems.Concat(poll.ReadyItems), ct);
    }

    public async Task<RemoteHeartbeatResponse?> HeartbeatAsync(WorkItemServerOptions opts, IReadOnlyList<RemoteHeldItem> held, WorkItemActor actor, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Post, "/workitems/heartbeat", actor);
        msg.Content = JsonContent.Create(new { held }, options: JsonOpts);
        using var resp = await _http.SendAsync(msg, ct);
        // A server from before claims reads the path as the item "heartbeat", which takes no POST.
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return null;
        EnsureSuccess(resp, msg);
        return (await resp.Content.ReadFromJsonAsync<RemoteHeartbeatResponse>(JsonOpts, ct))!;
    }

    public async Task<RemoteTransitionResponse> ResumeClaimAsync(WorkItemServerOptions opts, string id, RemoteResumeClaimRequest req, WorkItemActor actor, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Post, $"/workitems/{id}/claim/resume", actor);
        msg.Content = JsonContent.Create(req, options: JsonOpts);
        using var resp = await SendAsync(msg, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return new RemoteTransitionResponse { Success = false, ActualStatus = RemoteWorkItemStatus.Backlog, Reason = "Not found" };
        if (resp.StatusCode == HttpStatusCode.Conflict)
            return new RemoteTransitionResponse { Success = false, Reason = await ReadErrorAsync(resp, "The claim could not be taken back.", ct), ClaimedBy = await ReadClaimedByAsync(resp, ct) };
        EnsureSuccess(resp, msg);
        return (await resp.Content.ReadFromJsonAsync<RemoteTransitionResponse>(JsonOpts, ct))!;
    }

    public async Task<IReadOnlyList<RemoteInstance>> ListInstancesAsync(WorkItemServerOptions opts, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Get, "/instances");
        using var resp = await _http.SendAsync(msg, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return [];
        EnsureSuccess(resp, msg);
        return (await resp.Content.ReadFromJsonAsync<List<RemoteInstance>>(JsonOpts, ct))!;
    }

    public async Task<RemoteWorkItemChanges?> GetChangesAsync(WorkItemServerOptions opts, long? after, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Get, after is { } id ? $"/workitems/changes?after={id}" : "/workitems/changes");
        using var resp = await _http.SendAsync(msg, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        EnsureSuccess(resp, msg);
        return (await resp.Content.ReadFromJsonAsync<RemoteWorkItemChanges>(JsonOpts, ct))!;
    }

    public async Task<IReadOnlyList<RemoteWorkItemHistoryEntry>?> GetHistoryAsync(WorkItemServerOptions opts, string id, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Get, $"/workitems/{Uri.EscapeDataString(id)}/history");
        using var resp = await SendAsync(msg, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        EnsureSuccess(resp, msg);
        return (await resp.Content.ReadFromJsonAsync<List<RemoteWorkItemHistoryEntry>>(JsonOpts, ct))!;
    }

    public async Task<IReadOnlyList<RemoteWorkItemAttachment>?> ListAttachmentsAsync(WorkItemServerOptions opts, string workItemId, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Get, AttachmentsPath(workItemId));
        using var resp = await SendAsync(msg, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        EnsureSuccess(resp, msg);
        return (await resp.Content.ReadFromJsonAsync<List<RemoteWorkItemAttachment>>(JsonOpts, ct))!;
    }

    public async Task<AttachmentUploadResult> UploadAttachmentsAsync(WorkItemServerOptions opts, string workItemId, IReadOnlyList<RemoteAttachmentUpload> files, WorkItemActor actor, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Post, AttachmentsPath(workItemId), actor);
        using var body = new MultipartFormDataContent();
        foreach (var file in files)
        {
            var part = new ByteArrayContent(file.Content);
            // Without validation: the server is the one that decides what a
            // usable content type is, and it answers for an unusable one by
            // storing application/octet-stream.
            if (!string.IsNullOrWhiteSpace(file.ContentType))
                part.Headers.TryAddWithoutValidation("Content-Type", file.ContentType);
            body.Add(part, AttachmentFieldName, HeaderSafeFileName(file.FileName));
        }
        msg.Content = body;

        using var resp = await SendAsync(msg, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return new AttachmentUploadResult(AttachmentUploadOutcome.NotFound, "No such work item.", Array.Empty<RemoteWorkItemAttachment>());
        await ThrowIfClaimedAsync(resp, ct);
        if (resp.StatusCode == HttpStatusCode.BadRequest)
            return new AttachmentUploadResult(
                AttachmentUploadOutcome.Rejected, await ReadErrorAsync(resp, "The upload was refused.", ct), Array.Empty<RemoteWorkItemAttachment>());

        EnsureSuccess(resp, msg);
        return new AttachmentUploadResult(
            AttachmentUploadOutcome.Created,
            null,
            (await resp.Content.ReadFromJsonAsync<List<RemoteWorkItemAttachment>>(JsonOpts, ct))!);
    }

    public async Task<(byte[] Content, string ContentType, string FileName)?> GetAttachmentAsync(WorkItemServerOptions opts, string workItemId, Guid attachmentId, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Get, $"{AttachmentsPath(workItemId)}/{attachmentId}");
        using var resp = await SendAsync(msg, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        EnsureSuccess(resp, msg);

        var content = await resp.Content.ReadAsByteArrayAsync(ct);
        var contentType = resp.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        var fileName = resp.Content.Headers.ContentDisposition?.FileNameStar
            ?? resp.Content.Headers.ContentDisposition?.FileName?.Trim('"')
            ?? attachmentId.ToString();
        return (content, contentType, fileName);
    }

    public async Task<bool> DeleteAttachmentAsync(WorkItemServerOptions opts, string workItemId, Guid attachmentId, WorkItemActor actor, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Delete, $"{AttachmentsPath(workItemId)}/{attachmentId}", actor);
        using var resp = await SendAsync(msg, ct);
        // False means the attachment is not there. Anything else the server says
        // is a failure of the server, and reporting it as "already gone" would
        // tell a user their file was deleted when it is still sitting in a
        // database that happens to be unreachable.
        if (resp.StatusCode == HttpStatusCode.NotFound) return false;
        await ThrowIfClaimedAsync(resp, ct);
        EnsureSuccess(resp, msg);
        return true;
    }

    public async Task<IReadOnlyList<RemoteEditRequestHandover>> ListEditRequestHandoverAsync(WorkItemServerOptions opts, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Get, "/handover/edit-requests");
        using var resp = await SendAsync(msg, ct);
        EnsureSuccess(resp, msg);
        return (await resp.Content.ReadFromJsonAsync<List<RemoteEditRequestHandover>>(JsonOpts, ct))!;
    }

    public async Task AcknowledgeEditRequestHandoverAsync(WorkItemServerOptions opts, IReadOnlyList<Guid> ids, WorkItemActor actor, CancellationToken ct = default)
    {
        var msg = Build(opts, HttpMethod.Post, "/handover/edit-requests/ack", actor);
        msg.Content = JsonContent.Create(new { ids }, options: JsonOpts);
        using var resp = await SendAsync(msg, ct);
        EnsureSuccess(resp, msg);
    }

    /// <summary>The form field the server's attachment endpoint reads files from.</summary>
    private const string AttachmentFieldName = "files";

    /// <summary>
    /// A name <see cref="MultipartFormDataContent"/> will put in a header. It
    /// refuses a blank one and one holding a quote or a newline, and the name is
    /// the user's — <c>my "photo".png</c> is an ordinary file, not a bad request —
    /// so those characters are replaced rather than the upload refused.
    /// </summary>
    private static string HeaderSafeFileName(string? fileName)
    {
        var trimmed = (fileName ?? string.Empty).Trim();
        if (trimmed.Length == 0) return "attachment";

        var safe = new string(trimmed.Select(c => c == '"' || char.IsControl(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(safe) ? "attachment" : safe;
    }

    private static string AttachmentsPath(string workItemId)
        => $"/workitems/{Uri.EscapeDataString(workItemId)}/attachments";

    /// <summary>
    /// The <c>{ error }</c> a refusal carries, so the reason a file or a proposal
    /// was turned away survives the trip back to whoever sent it. Falls back to
    /// the raw body, which is all an older server might send.
    /// </summary>
    private static async Task<string> ReadErrorAsync(HttpResponseMessage resp, string fallback, CancellationToken ct)
    {
        var raw = await resp.Content.ReadAsStringAsync(ct);
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("error", out var error) && error.GetString() is { Length: > 0 } message)
                return message;
        }
        catch (JsonException) { /* not JSON — the raw body is the best answer there is */ }
        return string.IsNullOrWhiteSpace(raw) ? fallback : raw;
    }

    private static async Task ThrowIfClaimedAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.StatusCode == HttpStatusCode.Conflict && await ReadClaimedByAsync(resp, ct) is { } claimedBy)
            throw new WorkItemClaimedException(claimedBy);
    }

    private static Task<string?> ReadClaimedByAsync(HttpResponseMessage resp, CancellationToken ct)
        => ReadStringAsync(resp, "claimedBy", ct);

    private static async Task<string?> ReadStringAsync(HttpResponseMessage resp, string property, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(property, out var value)
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
