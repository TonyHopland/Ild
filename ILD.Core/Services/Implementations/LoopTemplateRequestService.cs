using System.Text.Json;
using System.Text.Json.Serialization;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;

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

    public LoopTemplateRequestService(
        IRequestAsker requests, IRequestEvents events, ILoopTemplateManager templates, ILoopTemplateLookup lookup)
    {
        _requests = requests;
        _events = events;
        _templates = templates;
        _lookup = lookup;
    }

    public async Task<LoopTemplateRequestResult> AskAsync(
        AgentLoopTemplateProposalRequest request, AgentProposer proposer, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.NameOrId))
            return Invalid("nameOrId is required: the loop template's id or name, as get_loop_template takes it.");
        if (request.BaseVersion is not { } baseVersion || baseVersion < 1)
            return Invalid("baseVersion is required: the version get_loop_template returned with the document, 1 or greater.");
        JsonElement? edits = null;
        if (request.Edits is not null)
        {
            if (request.Document is not null)
                return Invalid("Send either document or edits, not both: edits for most changes, a whole document only for a rewrite.");
            if (request.Edits.Count == 0)
                return Invalid("edits is empty: send at least one edit, or a whole document.");
            var serialized = JsonSerializer.Serialize(request.Edits, EditListJson);
            if (serialized.Length > MaxLoopDocumentChars)
                return TooLarge("edits", serialized.Length);
            edits = JsonSerializer.Deserialize<JsonElement>(serialized);
        }
        else if (string.IsNullOrWhiteSpace(request.Document))
            return Invalid("document or edits is required: an Edit List to apply to the latest version, or the complete ild-loop-template/v2 document, as JSON text.");
        else if (request.Document.Length > MaxLoopDocumentChars)
            return TooLarge("document", request.Document.Length);
        // Checked as it will be stored: the save drops NUL characters.
        var rationale = AppDbContext.WithoutNul(request.Rationale ?? string.Empty).Trim();
        if (rationale.Length == 0)
            return Invalid("Give a rationale: why the loop should change this way.");
        if (rationale.Length > Request.MaxRationaleLength)
            return Invalid($"The rationale is {rationale.Length} characters; keep it to {Request.MaxRationaleLength}.");

        var found = await _lookup.FindAsync(request.NameOrId);
        if (found.Template is not { } template)
            return found.Outcome == LoopTemplateLookupOutcome.Ambiguous
                ? new(LoopTemplateRequestOutcome.AmbiguousName, Error: found.Error, Candidates: found.Candidates)
                : new(LoopTemplateRequestOutcome.TemplateNotFound, Error: found.Error);

        var latest = await _templates.GetLatestDocumentAsync(template);
        if (latest is not { Version: var latestVersion } || latestVersion != baseVersion)
            return NotLatest(template, baseVersion, latest?.Version ?? 0);

        string document;
        if (request.Edits is null)
            document = request.Document!;
        else
        {
            var applied = LoopDocumentEditor.ApplyEditList(latest.Value.Document, request.Edits);
            if (applied.Failure is { } failure)
                return new(LoopTemplateRequestOutcome.Invalid, Error: EditListFailureMessage(failure), EditIndex: failure.Index);
            document = applied.Document!;
            if (document.Length > MaxLoopDocumentChars)
                return TooLarge("document", document.Length);
        }

        var proposed = _templates.CheckProposedDocument(document);
        if (proposed.Error is { } documentError)
            return Invalid(documentError);
        if (proposed.ValidationErrors.Count > 0)
            return new(LoopTemplateRequestOutcome.Invalid,
                Error: "A save would refuse this loop. Fix every error listed and propose again.",
                ValidationErrors: proposed.ValidationErrors);

        var created = await _requests.AskAsync(
            RequestKinds.LoopTemplate, null, RequestTargets.LoopTemplate(template.Id),
            new RequestPayloads.LoopTemplate(template.Id, baseVersion, proposed.Document!, edits, rationale).ToJson(),
            new RequestPayloads.LoopTemplateSnapshot(baseVersion).ToJson(), proposer, ct);
        if (created.Request is not { } stored)
            return new(LoopTemplateRequestOutcome.TooManyPending);

        // A save of the template that landed between the check above and the request made it stale already: it
        // cleared the pending requests before this one existed, so it is cleared here.
        var now = await _templates.GetLatestDocumentAsync(template);
        if (now is not { } current || current.Version != baseVersion)
        {
            await _events.StaleAsync(RequestKinds.LoopTemplate, stored.WorkItemId, r => r.Id == stored.Id, "The loop template changed.", ct);
            return NotLatest(template, baseVersion, now?.Version);
        }
        return new(LoopTemplateRequestOutcome.Created, stored, template.Id);
    }

    private static LoopTemplateRequestResult Invalid(string error) => new(LoopTemplateRequestOutcome.Invalid, Error: error);

    private static LoopTemplateRequestResult TooLarge(string member, int length)
        => Invalid($"{member} is too large ({length} chars); the limit is {MaxLoopDocumentChars}.");

    private static LoopTemplateRequestResult NotLatest(LoopTemplate template, int baseVersion, int? latestVersion)
        => new(LoopTemplateRequestOutcome.NotLatest,
            Error: $"Version {baseVersion} is not the latest version of loop template '{template.Name}'; the latest is version {latestVersion}. "
                + "Read it with get_loop_template, make your change to that document and propose again.",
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
