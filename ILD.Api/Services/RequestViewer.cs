using ILD.Api.Contracts;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Services;

/// <summary>
/// Shows requests to a person with what they are read against (ADR-0048): where each came from while that still exists, and what
/// the kind needs beside its payload: a loop template request's changes against the base version, an edit's dependency titles.
/// </summary>
public sealed class RequestViewer
{
    private readonly AppDbContext _db;
    private readonly ILoopTemplateStore _templates;
    private readonly IWorkItemManager _workItems;

    public RequestViewer(AppDbContext db, ILoopTemplateStore templates, IWorkItemManager workItems)
    {
        _db = db;
        _templates = templates;
        _workItems = workItems;
    }

    /// <param name="reader">The signed-in user, who may open a chat only when it is their own.</param>
    public async Task<IReadOnlyList<object>> ViewAsync(
        IReadOnlyList<Request> requests, string? reader, bool includeDocument, CancellationToken ct)
    {
        var runIds = requests.Where(r => r.RequesterKind == RequesterKinds.Run).Select(r => r.RequesterId).Distinct().ToList();
        var chatIds = requests.Where(r => r.RequesterKind == RequesterKinds.Chat).Select(r => r.RequesterId).Distinct().ToList();
        var grantIds = requests.Where(r => r.RequesterKind == RequesterKinds.Grant).Select(r => r.RequesterId).Distinct().ToList();
        var runs = await _db.LoopRuns.AsNoTracking().Where(r => runIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.WorkItemId, ct);
        var chats = await _db.ChatSessions.AsNoTracking().Where(c => chatIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.UserId, ct);
        var grants = await _db.ExternalAgentGrants.AsNoTracking().Where(g => grantIds.Contains(g.Id)).ToDictionaryAsync(g => g.Id, g => g.Name, ct);

        var repositories = await RepositoriesAsync(requests);
        var views = new List<object>(requests.Count);
        foreach (var request in requests)
        {
            var requester = request.RequesterKind switch
            {
                RequesterKinds.Run => new RequesterInfo(runs.GetValueOrDefault(request.RequesterId), null, null, runs.ContainsKey(request.RequesterId)),
                RequesterKinds.Chat => new RequesterInfo(null, chats.GetValueOrDefault(request.RequesterId), null, chats.GetValueOrDefault(request.RequesterId) == reader && reader is not null),
                _ => new RequesterInfo(null, null, grants.GetValueOrDefault(request.RequesterId), false),
            };
            views.Add(RequestView.Of(request, requester, await DetailsAsync(request, ct), includeDocument,
                request.WorkItemId is { } workItemId ? repositories.GetValueOrDefault(workItemId) : null));
        }
        return views;
    }

    /// <summary>The repository of each work item the requests concern; an item that cannot be read has none.</summary>
    private async Task<Dictionary<string, Guid?>> RepositoriesAsync(IReadOnlyList<Request> requests)
    {
        var ids = requests.Select(r => r.WorkItemId).OfType<string>().Distinct().ToList();
        var found = await Task.WhenAll(ids.Select(async id =>
        {
            try
            {
                return await _workItems.GetRepositoryIdAsync(id);
            }
            catch (HttpRequestException)
            {
                return null;
            }
        }));
        return ids.Zip(found).ToDictionary(pair => pair.First, pair => pair.Second);
    }

    private async Task<object?> DetailsAsync(Request request, CancellationToken ct)
        => request.Kind switch
        {
            RequestKinds.LoopTemplate => await LoopTemplateDetailsAsync(request, ct),
            RequestKinds.WorkItemEdit => await EditDetailsAsync(request),
            _ => null,
        };

    private async Task<object> LoopTemplateDetailsAsync(Request request, CancellationToken ct)
    {
        var payload = RequestPayloads.LoopTemplate.Read(request.Payload);
        var template = await _templates.GetByIdAsync(payload.LoopTemplateId);
        var latest = template is null ? null : (await _templates.GetLatestVersionAsync(template.Id))?.VersionNumber;
        var baseVersion = template is null ? null : await _templates.GetVersionAsync(template.Id, payload.BaseVersion);
        var baseGraph = baseVersion is null ? null : await _templates.GetTemplateGraphByVersionIdAsync(baseVersion.Id);
        var (appliedVersion, edited) = LoopTemplateOutcome.Parse(request.State == RequestStates.Approved ? request.Outcome : null);
        return new
        {
            templateName = template?.Name,
            templateExists = template is not null,
            latestVersion = latest,
            changes = baseGraph is null ? null : LoopTemplateChanges.Diff(baseGraph, payload.Document),
            appliedVersion,
            editedBeforeSave = edited,
        };
    }

    private async Task<object> EditDetailsAsync(Request request)
    {
        var edit = RequestPayloads.WorkItemEdit.Read(request.Payload);
        var titles = new Dictionary<string, string?>();
        foreach (var id in (edit.AddDependencies ?? []).Concat(edit.RemoveDependencies ?? []).Distinct())
        {
            try
            {
                titles[id] = (await _workItems.GetWorkItemAsync(id))?.Title;
            }
            catch (HttpRequestException)
            {
                titles[id] = null;
            }
        }
        return new { dependencyTitles = titles };
    }
}
