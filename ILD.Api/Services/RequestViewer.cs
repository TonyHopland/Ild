using ILD.Api.Contracts;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ILD.Api.Services;

/// <summary>
/// Shows requests to a person with what they are read against (ADR-0048): where each came from while that still exists, and what
/// the kind needs beside its payload: a loop template request's changes against the base version, an edit's dependency titles, a deletion's
/// current status.
/// </summary>
public sealed class RequestViewer
{
    private readonly AppDbContext _db;
    private readonly ILoopTemplateStore _templates;
    private readonly IWorkItemManager _workItems;

    private readonly ILogger<RequestViewer> _log;

    public RequestViewer(AppDbContext db, ILoopTemplateStore templates, IWorkItemManager workItems, ILogger<RequestViewer> log)
    {
        _db = db;
        _templates = templates;
        _workItems = workItems;
        _log = log;
    }

    /// <param name="reader">The signed-in user, who may open a chat only when it is their own.</param>
    public async Task<IReadOnlyList<object>> ViewAsync(
        IReadOnlyList<Request> requests, string? reader, bool includeDocument, CancellationToken ct)
    {
        var runIds = requests.Where(r => r.RequesterKind == RequesterKinds.Run).Select(r => r.RequesterId).Distinct().ToList();
        var chatIds = requests.Where(r => r.RequesterKind == RequesterKinds.Chat).Select(r => r.RequesterId).Distinct().ToList();
        var grantIds = requests.Where(r => r.RequesterKind == RequesterKinds.Grant).Select(r => r.RequesterId).Distinct().ToList();
        var server = await _db.WorkItemServerIdAsync(ct);
        var asking = _db.LoopRuns.AsNoTracking().Where(r => runIds.Contains(r.Id));
        var runs = await asking.OfServer(server).ToDictionaryAsync(r => r.Id, r => r.WorkItemId, ct);
        var runsElsewhere = (await asking.Select(r => r.Id).ToListAsync(ct)).Where(id => !runs.ContainsKey(id)).ToHashSet();
        var chats = await _db.ChatSessions.AsNoTracking().Where(c => chatIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.UserId, ct);
        var grants = await _db.ExternalAgentGrants.AsNoTracking().Where(g => grantIds.Contains(g.Id)).ToDictionaryAsync(g => g.Id, g => g.Name, ct);

        // A request of another server is shown without what the item with its number is called here.
        var briefs = await BriefsAsync(WorkItemIdsOf([.. requests.Where(r => !r.IsOfAnotherServer(server))]));
        var templates = new TemplateReads(_templates);
        var views = new List<object>(requests.Count);
        foreach (var request in requests)
        {
            var requester = request.RequesterKind switch
            {
                RequesterKinds.Run => new RequesterInfo(runs.GetValueOrDefault(request.RequesterId), null, null, runs.ContainsKey(request.RequesterId), runsElsewhere.Contains(request.RequesterId)),
                RequesterKinds.Chat => new RequesterInfo(null, chats.GetValueOrDefault(request.RequesterId), null, chats.GetValueOrDefault(request.RequesterId) == reader && reader is not null),
                _ => new RequesterInfo(null, null, grants.GetValueOrDefault(request.RequesterId), false),
            };
            var here = !request.IsOfAnotherServer(server);
            var brief = here && request.WorkItemId is { } workItemId ? briefs.GetValueOrDefault(workItemId) : null;
            views.Add(RequestView.Of(request, requester, await DetailsAsync(request, templates, here ? briefs : new Dictionary<string, WorkItemBrief>()), includeDocument, brief?.RepositoryId, brief?.Title, brief?.UnconfirmedRepositoryId));
        }
        return views;
    }

    /// <summary>The title and repository of each item; none of them when the WorkItem Server cannot be reached, so the requests still list.</summary>
    private async Task<IReadOnlyDictionary<string, WorkItemBrief>> BriefsAsync(List<string> ids)
    {
        try
        {
            return await _workItems.GetBriefsAsync(ids);
        }
        catch (HttpRequestException ex)
        {
            _log.LogWarning(ex, "Could not read the titles and repositories of {Count} work items for a list of requests", ids.Count);
            return new Dictionary<string, WorkItemBrief>();
        }
    }

    private async Task<object?> DetailsAsync(Request request, TemplateReads templates, IReadOnlyDictionary<string, WorkItemBrief> briefs)
        => request.Kind switch
        {
            RequestKinds.LoopTemplate => await LoopTemplateDetailsAsync(request, templates),
            RequestKinds.WorkItemEdit => EditDetails(request, briefs),
            RequestKinds.WorkItemDelete => DeleteDetails(request, briefs),
            _ => null,
        };

    private static async Task<object> LoopTemplateDetailsAsync(Request request, TemplateReads templates)
    {
        var payload = RequestPayloads.LoopTemplate.Read(request.Payload);
        var template = await templates.TemplateAsync(payload.LoopTemplateId);
        var latest = template is null ? null : await templates.LatestVersionNumberAsync(template.Id);
        var baseGraph = template is null ? null : await templates.BaseGraphAsync(template.Id, payload.BaseVersion);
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

    private static object DeleteDetails(Request request, IReadOnlyDictionary<string, WorkItemBrief> briefs)
        => new { status = request.WorkItemId is { } id ? briefs.GetValueOrDefault(id)?.Status?.ToString() : null };

    private static object EditDetails(Request request, IReadOnlyDictionary<string, WorkItemBrief> briefs)
    {
        var edit = RequestPayloads.WorkItemEdit.Read(request.Payload);
        var titles = new Dictionary<string, string?>();
        foreach (var id in DependencyIds(edit))
            titles[id] = briefs.GetValueOrDefault(id)?.Title;
        return new { dependencyTitles = titles };
    }

    private static IEnumerable<string> DependencyIds(RequestPayloads.WorkItemEdit edit)
        => (edit.AddDependencies ?? []).Concat(edit.RemoveDependencies ?? []).Distinct();

    /// <summary>The ids of every work item the requests name: the one each concerns, and each dependency an edit adds or removes.</summary>
    private static List<string> WorkItemIdsOf(IReadOnlyList<Request> requests)
        => requests.Select(r => r.WorkItemId).OfType<string>()
            .Concat(requests.Where(r => r.Kind == RequestKinds.WorkItemEdit).SelectMany(r => DependencyIds(RequestPayloads.WorkItemEdit.Read(r.Payload))))
            .Distinct().ToList();

    /// <summary>What a list of requests reads of loop templates, each read once however many requests ask for it.</summary>
    private sealed class TemplateReads(ILoopTemplateStore store)
    {
        private readonly Dictionary<Guid, LoopTemplate?> _templates = [];
        private readonly Dictionary<Guid, int?> _latest = [];
        private readonly Dictionary<(Guid, int), TemplateGraph?> _graphs = [];

        public async Task<LoopTemplate?> TemplateAsync(Guid id)
        {
            if (!_templates.TryGetValue(id, out var template))
                _templates[id] = template = await store.GetByIdAsync(id);
            return template;
        }

        public async Task<int?> LatestVersionNumberAsync(Guid templateId)
        {
            if (!_latest.TryGetValue(templateId, out var latest))
                _latest[templateId] = latest = (await store.GetLatestVersionAsync(templateId))?.VersionNumber;
            return latest;
        }

        public async Task<TemplateGraph?> BaseGraphAsync(Guid templateId, int version)
        {
            if (!_graphs.TryGetValue((templateId, version), out var graph))
            {
                var found = await store.GetVersionAsync(templateId, version);
                _graphs[(templateId, version)] = graph = found is null ? null : await store.GetTemplateGraphByVersionIdAsync(found.Id);
            }
            return graph;
        }
    }
}
