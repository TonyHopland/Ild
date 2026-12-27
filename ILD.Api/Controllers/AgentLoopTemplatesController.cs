using System.Data;
using ILD.Api.Contracts;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Controllers;

public class AgentLoopTemplatesController : AgentControllerBase
{
    private readonly ILoopTemplateManager _templates;
    private readonly AppDbContext _db;

    public AgentLoopTemplatesController(
        IWorkItemManager workItems,
        ILoopTemplateManager templates,
        ILoopRunStore runs,
        AppDbContext db,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
        : base(workItems, runs, sessions, actors)
    {
        _templates = templates;
        _db = db;
    }

    [HttpGet("loop-templates")]
    public async Task<IActionResult> ListLoopTemplates([FromQuery] int skip = 0, [FromQuery] int take = 100, [FromQuery] bool includeArchived = false)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;
        var templates = await _templates.GetAllLoopTemplatesAsync(skip, take, includeArchived);
        return Ok(templates.Select(t => new
        {
            id = t.Id,
            name = t.Name,
            description = t.Description ?? string.Empty,
            isDefault = t.IsDefault,
            isArchived = t.IsArchived,
        }));
    }

    /// <summary>
    /// A saved loop template version as an <c>ild-loop-template/v2</c> document, the
    /// format <c>current-loop</c> reads and takes. <paramref name="nameOrId"/> is a
    /// template id, or else an exact name (case and surrounding whitespace ignored,
    /// archived templates included); a name more than one template has is 409 with
    /// the candidates. No <paramref name="version"/> means the latest.
    /// </summary>
    [HttpGet("loop-templates/document")]
    public async Task<IActionResult> GetLoopTemplateDocument(
        [FromServices] ILoopTemplateLookup lookup, [FromQuery] string? nameOrId = null, [FromQuery] int? version = null)
    {
        if (string.IsNullOrWhiteSpace(nameOrId))
            return BadRequest(new { error = "nameOrId is required: a loop template id or name." });
        if (version < 1)
            return BadRequest(new { error = "version must be 1 or greater." });

        // One snapshot: a save writes the template's name and policy with its new version, so separate reads could mix them.
        await using var snapshot = await _db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        var (template, notFound) = await FindLoopTemplateAsync(lookup, nameOrId);
        if (template == null)
            return notFound!;

        var versions = (await _templates.GetVersionsAsync(template.Id)).ToList();
        var latest = versions.MaxBy(v => v.VersionNumber);
        if (latest == null)
            return NotFound(new { error = $"Loop template {template.Id} has no saved version." });
        var chosen = version is int number ? versions.SingleOrDefault(v => v.VersionNumber == number) : latest;
        if (chosen == null)
            return NotFound(new
            {
                error = $"Loop template {template.Id} has no version {version}; the latest is {latest.VersionNumber}.",
                latestVersion = latest.VersionNumber,
            });

        var graph = await _templates.GetVersionGraphAsync(template.Id, chosen.VersionNumber);
        if (graph == null)
            return NotFound(new { error = $"Loop template {template.Id} has no version {chosen.VersionNumber}." });
        await snapshot.CommitAsync();
        return Ok(new
        {
            templateId = template.Id,
            version = chosen.VersionNumber,
            latestVersion = latest.VersionNumber,
            isLatest = chosen.VersionNumber == latest.VersionNumber,
            versionCreatedAt = chosen.CreatedAt,
            isArchived = template.IsArchived,
            document = new RawJson(LoopTemplateDocument.From(template, graph).Render()),
        });
    }

    private async Task<(LoopTemplate? Template, IActionResult? Error)> FindLoopTemplateAsync(ILoopTemplateLookup lookup, string nameOrId)
    {
        var found = await lookup.FindAsync(nameOrId);
        if (found.Template is { } template)
            return (template, null);
        return found.Outcome == LoopTemplateLookupOutcome.Ambiguous
            ? (null, AmbiguousLoopTemplateName(found.Error!, found.Candidates!))
            : (null, NotFound(new { error = found.Error }));
    }

    private ConflictObjectResult AmbiguousLoopTemplateName(string error, IReadOnlyList<LoopTemplate> candidates)
        => Conflict(new
        {
            error,
            candidates = candidates.OrderBy(t => t.IsArchived).ThenBy(t => t.Name, StringComparer.Ordinal)
                .Select(t => new { id = t.Id, name = t.Name, isArchived = t.IsArchived }),
        });

    // -- Loop templates (ADR-0028, ADR-0048, ADR-0051) --------------------------
    //
    // Agents ask for a change to a saved template with a whole document, or an Edit List, against its latest version. It is always a
    // request a person saves or rejects on RequestsController (saving from review is a LoopTemplatesController save), whatever the
    // actor's switches say.

    [HttpPut("loop-templates/{nameOrId}")]
    public async Task<IActionResult> ChangeLoopTemplate(
        string nameOrId,
        [FromBody] AgentLoopTemplateRequest request,
        [FromServices] ILoopTemplateRequestService requests,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);
        request.NameOrId = nameOrId;

        var (proposer, sessionError) = await ResolveRequestingSessionAsync();
        if (sessionError is not null)
            return sessionError;
        var result = await requests.AskAsync(request, proposer!, cancellationToken);

        switch (result.Outcome)
        {
            case LoopTemplateRequestOutcome.Created:
                return StatusCode(StatusCodes.Status202Accepted, new
                {
                    requestId = result.Request!.Id,
                    kind = result.Request.Kind,
                    templateId = result.TemplateId,
                    state = result.Request.State,
                    note = "request created: nothing was saved, a person approves or rejects it.",
                });
            case LoopTemplateRequestOutcome.TemplateNotFound:
                return NotFound(new { error = result.Error });
            case LoopTemplateRequestOutcome.AmbiguousName:
                return AmbiguousLoopTemplateName(result.Error!, result.Candidates!);
            case LoopTemplateRequestOutcome.NotLatest:
                return Conflict(new { error = result.Error, latestVersion = result.LatestVersion });
            case LoopTemplateRequestOutcome.TooManyPending:
                return Conflict(new { error = result.Error });
            default:
                if (result.EditIndex is { } editIndex)
                    return BadRequest(new { error = result.Error, editIndex });
                if (result.ValidationErrors is { } validationErrors)
                    return BadRequest(new { error = result.Error, validationErrors });
                return BadRequest(new { error = result.Error });
        }
    }
}
