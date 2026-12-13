using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ILD.Api.Configuration;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
public class LoopTemplatesController : ControllerBase
{
    private readonly ILoopTemplateManager _loopTemplateManager;
    private readonly IRequestEvents _events;

    public LoopTemplatesController(ILoopTemplateManager loopTemplateManager, IRequestEvents events)
    {
        _loopTemplateManager = loopTemplateManager;
        _events = events;
    }

    private async Task<object> ToFlatAsync(LoopTemplate t)
    {
        var graph = await _loopTemplateManager.GetLatestGraphAsync(t.Id);
        var versions = await _loopTemplateManager.GetVersionsAsync(t.Id);
        var versionNumber = versions.OrderByDescending(v => v.VersionNumber).FirstOrDefault()?.VersionNumber ?? 0;
        return new
        {
            id = t.Id,
            name = t.Name,
            description = t.Description ?? string.Empty,
            isDefault = t.IsDefault,
            recoveryPolicy = t.RecoveryPolicy.ToString(),
            version = versionNumber,
            nodes = graph?.Nodes ?? new List<LoopNodeDto>(),
            edges = graph?.Edges ?? new List<LoopNodeEdgeDto>(),
            createdAt = t.CreatedAt,
            updatedAt = t.UpdatedAt,
            isArchived = t.IsArchived,
        };
    }

    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] int skip = 0, [FromQuery] int take = 100, [FromQuery] bool includeArchived = false)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;
        var templates = await _loopTemplateManager.GetAllLoopTemplatesAsync(skip, take, includeArchived);
        var results = new List<object>();
        foreach (var t in templates)
            results.Add(await ToFlatAsync(t));
        return Ok(results);
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(string id)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        var template = await _loopTemplateManager.GetLoopTemplateAsync(guid);
        if (template == null)
            return NotFound();

        return Ok(await ToFlatAsync(template));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] LoopTemplateCreateRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        try
        {
            var graph = new LoopTemplateGraph(Guid.Empty, request.Nodes, request.Edges);
            var id = await _loopTemplateManager.CreateLoopTemplateAsync(
                request.Name,
                request.Description,
                graph,
                request.RecoveryPolicy);
            return CreatedAtAction(nameof(GetById), new { id }, new { id });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Saves the next version. Naming the loop template request the loop was
    /// reviewed from approves that request when it still can be (ADR-0028, ADR-0048); either
    /// way the template's other pending requests go stale.
    /// </summary>
    [HttpPut("{id}")]
    public async Task<IActionResult> Update(string id, [FromBody] LoopTemplateUpdateRequest request)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });
        LoopTemplateVersionSave saved;
        try
        {
            var graph = new LoopTemplateGraph(Guid.Empty, request.Nodes, request.Edges);
            saved = await _loopTemplateManager.SaveNewVersionAsync(
                guid,
                request.Name,
                request.Description,
                graph,
                request.RecoveryPolicy,
                request.FromRequestId is { } fromRequest ? new LoopTemplateRequestSave(fromRequest, User.Identity?.Name ?? string.Empty) : null);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        await AnnounceAsync(saved.Approved, saved.Staled);
        return saved.Outcome switch
        {
            LoopTemplateVersionSaveOutcome.Saved => Ok(new { id = guid, version = saved.VersionNumber, requestApplied = saved.Approved is not null }),
            LoopTemplateVersionSaveOutcome.TemplateNotFound => BadRequest(new { error = $"Template {guid} not found" }),
            LoopTemplateVersionSaveOutcome.Conflict => Conflict(new { error = "Someone else saved this template at the same moment; save again." }),
            _ => throw new UnreachableException($"A save that requires no request ended as {saved.Outcome}."),
        };
    }

    [HttpPost("{id}/clone")]
    public async Task<IActionResult> Clone(string id, [FromQuery] string? newName = null)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        var cloned = await _loopTemplateManager.CloneLoopTemplateAsync(guid, newName ?? "Clone");
        return Ok(new { id = cloned });
    }

    [HttpGet("{id}/versions")]
    public async Task<IActionResult> GetVersions(string id)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });
        var versions = await _loopTemplateManager.GetVersionsAsync(guid);
        return Ok(versions);
    }

    [HttpGet("{id}/versions/{versionNumber}")]
    public async Task<IActionResult> GetVersionGraph(string id, int versionNumber)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });

        var graph = await _loopTemplateManager.GetVersionGraphAsync(guid, versionNumber);
        if (graph == null)
            return NotFound(new { error = $"Version {versionNumber} not found" });

        return Ok(new
        {
            nodes = graph.Nodes,
            edges = graph.Edges,
        });
    }

    /// <summary>
    /// The outputs every node type always holds — success/failure, and on a PR
    /// node the reserved outputs — so the editor needs no list of its own.
    /// </summary>
    [HttpGet("node-outputs")]
    public IActionResult GetNodeOutputs()
        => Ok(Enum.GetValues<NodeType>().ToDictionary(
            type => type.ToString(),
            type => LoopOutputs.Fixed(type).Select(name => LoopOutputs.IsReserved(type, name)
                ? (object)new { name, reserved = true }
                : new { name })));

    /// <summary>
    /// Upgrades an imported loop file to the current format with the same
    /// upgrader the server applies to every document it receives. A document
    /// already in the current (or an unknown) format comes back unchanged.
    /// </summary>
    [HttpPost("upgrade-document")]
    public IActionResult UpgradeDocument([FromBody] LoopDocumentUpgradeRequest request)
    {
        try
        {
            if (JsonNode.Parse(request.Document) is not JsonObject)
                return BadRequest(new { error = "The loop file is not a JSON object." });
        }
        catch (JsonException ex)
        {
            return BadRequest(new { error = $"The loop file is not valid JSON: {ex.Message}" });
        }

        return Ok(new { document = LoopDocumentUpgrader.Upgrade(request.Document) });
    }

    [HttpPost("validate")]
    public async Task<IActionResult> ValidateGraph([FromBody] LoopTemplateGraph graph)
    {
        var (valid, errors) = await _loopTemplateManager.ValidateGraphAsync(graph);
        return Ok(new { valid, errors });
    }

    [HttpPost("{id}/archive")]
    public async Task<IActionResult> Archive(string id)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });
        await _loopTemplateManager.ArchiveLoopTemplateAsync(guid);
        return NoContent();
    }

    [HttpPost("{id}/unarchive")]
    public async Task<IActionResult> Unarchive(string id)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });
        await _loopTemplateManager.UnarchiveLoopTemplateAsync(guid);
        return NoContent();
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id)
    {
        if (!Guid.TryParse(id, out var guid))
            return BadRequest(new { error = "Invalid GUID" });
        var staled = await _loopTemplateManager.DeleteLoopTemplateAsync(guid);
        await AnnounceAsync(null, staled);
        return NoContent();
    }

    /// <summary>Tells everyone who needs to know that the save approved a request and made others stale.</summary>
    private async Task AnnounceAsync(Request? approved, IReadOnlyList<Request> staled)
    {
        if (approved is not null)
            await _events.DecidedAsync(approved);
        foreach (var request in staled)
            await _events.DecidedAsync(request);
    }
}
