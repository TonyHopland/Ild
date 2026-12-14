using System.Text.Json;
using System.Text.Json.Serialization;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

public sealed class LoopTemplateRequestService : ILoopTemplateRequestService
{
    /// <summary>
    /// Upper bound on a pushed loop document (~1 MB). A real ild-loop-template/v2 is a few KB; this stops a rogue
    /// agent from shoving megabytes over the chat hub.
    /// </summary>
    public const int MaxLoopDocumentChars = 1_000_000;

    /// <summary>
    /// The Edit List as stored: the edits as the server parsed them, re-serialised without null members. Not the
    /// document format, so not <see cref="LoopTemplateDocument.Render()"/>.
    /// </summary>
    private static readonly JsonSerializerOptions EditListJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly IRequestAsker _requests;
    private readonly IRequestEvents _events;
    private readonly ILoopTemplateManager _templates;
    private readonly ILoopTemplateLookup _lookup;
    private readonly ILogger<LoopTemplateRequestService>? _logger;

    public LoopTemplateRequestService(
        IRequestAsker requests, IRequestEvents events, ILoopTemplateManager templates, ILoopTemplateLookup lookup,
        ILogger<LoopTemplateRequestService>? logger = null)
    {
        _requests = requests;
        _events = events;
        _templates = templates;
        _lookup = lookup;
        _logger = logger;
    }

    public async Task<LoopTemplateRequestResult> AskAsync(
        AgentLoopTemplateRequest request, AgentRequester proposer, CancellationToken ct)
    {
        var (prepared, refused) = await PrepareAsync(request);
        if (prepared is not { } change)
            return refused!;

        var created = await _requests.AskAsync(
            RequestKinds.LoopTemplate, null, RequestTargets.LoopTemplate(change.Template.Id),
            new RequestPayloads.LoopTemplate(change.Template.Id, change.BaseVersion, change.Document, change.Edits, change.Rationale).ToJson(),
            new RequestPayloads.LoopTemplateSnapshot(change.BaseVersion).ToJson(), proposer, ct);
        if (created.Request is not { } stored)
            return new(LoopTemplateRequestOutcome.TooManyPending);

        // A save of the template that landed between the check above and the request made it stale already: it
        // cleared the pending requests before this one existed, so it is cleared here.
        var now = await _templates.GetLatestDocumentAsync(change.Template);
        if (now is not { } current || current.Version != change.BaseVersion)
        {
            await _events.StaleAsync(RequestKinds.LoopTemplate, stored.WorkItemId, r => r.Id == stored.Id, "The loop template changed.", ct);
            return NotLatest(change.Template, change.BaseVersion, now?.Version);
        }
        return new(LoopTemplateRequestOutcome.Created, stored, change.Template.Id);
    }

    public async Task<LoopTemplateRequestResult> ChangeAsync(AgentLoopTemplateRequest request, AgentRequester? changedBy, CancellationToken ct)
    {
        var (prepared, refused) = await PrepareAsync(request);
        if (prepared is not { } change)
            return refused!;

        // Saved as the next version only while the template is still at the version the change was made against.
        var saved = await _templates.SaveRequestAsync(new Request
        {
            Payload = new RequestPayloads.LoopTemplate(change.Template.Id, change.BaseVersion, change.Document, change.Edits, change.Rationale).ToJson(),
        });
        foreach (var staled in saved.Staled)
            await _events.DecidedAsync(staled);
        if (saved.Outcome == LoopTemplateVersionSaveOutcome.Saved)
            await RecordDirectChangeAsync(change, saved.VersionNumber!.Value, changedBy, ct);
        if (saved.Outcome == LoopTemplateVersionSaveOutcome.Saved)
            _logger?.LogInformation("Loop template {Template} saved as version {Version} by {ChangedBy}: {Rationale}", change.Template.Name, saved.VersionNumber, changedBy?.Describe() ?? "an unknown session", change.Rationale);
        return saved.Outcome switch
        {
            LoopTemplateVersionSaveOutcome.Saved => new(LoopTemplateRequestOutcome.Changed, TemplateId: change.Template.Id, Version: saved.VersionNumber),
            LoopTemplateVersionSaveOutcome.Conflict => NotLatest(change.Template, change.BaseVersion, (await _templates.GetLatestDocumentAsync(change.Template))?.Version),
            _ => new(LoopTemplateRequestOutcome.TemplateNotFound, Error: "The loop template no longer exists."),
        };
    }

    /// <summary>Keeps who saved the version and why where an approved request is shown; best-effort, the version is already saved.</summary>
    private async Task RecordDirectChangeAsync(TemplateChange change, int version, AgentRequester? changedBy, CancellationToken ct)
    {
        if (changedBy is not { } requester)
            return;
        try
        {
            await _requests.RecordApprovedAsync(
                RequestKinds.LoopTemplate, null, RequestTargets.LoopTemplate(change.Template.Id),
                new RequestPayloads.LoopTemplate(change.Template.Id, change.BaseVersion, change.Document, change.Edits, change.Rationale).ToJson(),
                new RequestPayloads.LoopTemplateSnapshot(change.BaseVersion).ToJson(),
                requester, LoopTemplateOutcome.Format(version, editedBeforeSave: false), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Loop template {Template} was saved as version {Version}, but who saved it could not be recorded", change.Template.Name, version);
        }
    }

    private readonly record struct TemplateChange(LoopTemplate Template, int BaseVersion, string Document, JsonElement? Edits, string Rationale);

    /// <summary>The rules of a change to a template, whichever way it is made: the document it makes is checked as a save would check it.</summary>
    private async Task<(TemplateChange? Change, LoopTemplateRequestResult? Refused)> PrepareAsync(AgentLoopTemplateRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.NameOrId))
            return (null, Invalid("nameOrId is required: the loop template's id or name, as get_loop_template takes it."));
        if (request.BaseVersion is not { } baseVersion || baseVersion < 1)
            return (null, Invalid("baseVersion is required: the version get_loop_template returned with the document, 1 or greater."));
        JsonElement? edits = null;
        if (request.Edits is not null)
        {
            if (request.Document is not null)
                return (null, Invalid("Send either document or edits, not both: edits for most changes, a whole document only for a rewrite."));
            if (request.Edits.Count == 0)
                return (null, Invalid("edits is empty: send at least one edit, or a whole document."));
            var serialized = JsonSerializer.Serialize(request.Edits, EditListJson);
            if (serialized.Length > MaxLoopDocumentChars)
                return (null, TooLarge("edits", serialized.Length));
            edits = JsonSerializer.Deserialize<JsonElement>(serialized);
        }
        else if (string.IsNullOrWhiteSpace(request.Document))
            return (null, Invalid("document or edits is required: an Edit List to apply to the latest version, or the complete ild-loop-template/v2 document, as JSON text."));
        else if (request.Document.Length > MaxLoopDocumentChars)
            return (null, TooLarge("document", request.Document.Length));
        // Checked as it will be stored: the save drops NUL characters.
        var rationale = AppDbContext.WithoutNul(request.Rationale ?? string.Empty).Trim();
        if (rationale.Length == 0)
            return (null, Invalid("Give a rationale: why the loop should change this way."));
        if (rationale.Length > Request.MaxRationaleLength)
            return (null, Invalid($"The rationale is {rationale.Length} characters; keep it to {Request.MaxRationaleLength}."));

        var found = await _lookup.FindAsync(request.NameOrId);
        if (found.Template is not { } template)
            return (null, found.Outcome == LoopTemplateLookupOutcome.Ambiguous
                ? new(LoopTemplateRequestOutcome.AmbiguousName, Error: found.Error, Candidates: found.Candidates)
                : new(LoopTemplateRequestOutcome.TemplateNotFound, Error: found.Error));

        var latest = await _templates.GetLatestDocumentAsync(template);
        if (latest is not { Version: var latestVersion } || latestVersion != baseVersion)
            return (null, NotLatest(template, baseVersion, latest?.Version ?? 0));

        string document;
        if (request.Edits is null)
            document = request.Document!;
        else
        {
            var applied = LoopDocumentEditor.ApplyEditList(latest.Value.Document, request.Edits);
            if (applied.Failure is { } failure)
                return (null, new(LoopTemplateRequestOutcome.Invalid, Error: EditListFailureMessage(failure), EditIndex: failure.Index));
            document = applied.Document!;
            if (document.Length > MaxLoopDocumentChars)
                return (null, TooLarge("document", document.Length));
        }

        var proposed = _templates.CheckProposedDocument(document);
        if (proposed.Error is { } documentError)
            return (null, Invalid(documentError));
        if (proposed.ValidationErrors.Count > 0)
            return (null, new(LoopTemplateRequestOutcome.Invalid,
                Error: "A save would refuse this loop. Fix every error listed and send your change again.",
                ValidationErrors: proposed.ValidationErrors));

        return (new TemplateChange(template, baseVersion, proposed.Document!, edits, rationale), null);
    }

    private static LoopTemplateRequestResult Invalid(string error) => new(LoopTemplateRequestOutcome.Invalid, Error: error);

    private static LoopTemplateRequestResult TooLarge(string member, int length)
        => Invalid($"{member} is too large ({length} chars); the limit is {MaxLoopDocumentChars}.");

    private static LoopTemplateRequestResult NotLatest(LoopTemplate template, int baseVersion, int? latestVersion)
        => new(LoopTemplateRequestOutcome.NotLatest,
            Error: $"Version {baseVersion} is not the latest version of loop template '{template.Name}'; the latest is version {latestVersion}. "
                + "Read it with get_loop_template, make your change to that document and send it again.",
            LatestVersion: latestVersion);

    private static string EditListFailureMessage(LoopEditListFailure failure)
    {
        var names = new[]
        {
            failure.Op,
            failure.NodeId is null ? null : $"node '{failure.NodeId}'",
            failure.Field is null ? null : $"field '{failure.Field}'",
        }.OfType<string>().ToList();
        var named = names.Count == 0 ? string.Empty : $" ({string.Join(", ", names)})";
        return $"edits[{failure.Index}]{named}: {failure.Message}";
    }
}
