using ILD.Api.Services;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
public class AiAgentsController : ControllerBase
{
    internal const string OnlyDefault = "Choose another default first.";

    private readonly IAgentAdapterRegistry _adapterRegistry;
    private readonly AppDbContext _db;
    private readonly IProviderStore _providerStore;

    public AiAgentsController(IAgentAdapterRegistry adapterRegistry, AppDbContext db, IProviderStore providerStore)
    {
        _adapterRegistry = adapterRegistry;
        _db = db;
        _providerStore = providerStore;
    }

    private static object ToResponse(AiAgent a) => new
    {
        id = a.Id,
        aiProviderId = a.AiProviderId,
        name = a.Name,
        isDefault = a.IsDefault,
        parallelism = a.Parallelism,
        model = a.Model,
        customMcpServersJson = a.CustomMcpServersJson,
        extraArgs = a.ExtraArgs,
        opencodeConfigJson = a.OpencodeConfigJson,
        tags = a.Tags.Select(t => t.Name).Order(StringComparer.OrdinalIgnoreCase).ToList(),
        createdAt = a.CreatedAt,
        updatedAt = a.UpdatedAt,
    };

    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] int skip = 0, [FromQuery] int take = 100)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;
        var items = await _db.AiAgents.AsNoTracking().Include(a => a.Tags).OrderBy(a => a.Name).ThenBy(a => a.Id).Skip(skip).Take(take).ToListAsync();
        return Ok(items.Select(ToResponse));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id)
        => await _providerStore.GetAiAgentByIdAsync(id) is { } agent ? Ok(ToResponse(agent)) : NotFound();

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] AiAgentDto request)
    {
        if (request.AiProviderId is not { } providerId
            || await _providerStore.GetAiProviderByIdAsync(providerId) is not { } provider)
            return BadRequest(new { error = "An existing aiProviderId is required." });
        var (tags, tagsError) = AiAgentTagSaving.Normalize(request.Tags, "An agent");
        if (tagsError is not null)
            return BadRequest(new { error = tagsError });

        var agent = new AiAgent
        {
            Id = Guid.NewGuid(),
            AiProviderId = provider.Id,
            IsDefault = request.IsDefault || !await _db.AiAgents.AnyAsync(a => a.IsDefault),
            CreatedAt = DateTime.UtcNow,
        };
        Apply(agent, request);
        if (Problem(provider, agent) is { } problem)
            return BadRequest(new { error = problem });
        if (await AiAgentTagSaving.SaveReportingConflictAsync(_db, agent.Id, agent.IsDefault, tags, "agent", () => _providerStore.CreateAiAgentAsync(agent, tags)) is { } conflict)
            return Conflict(new { error = conflict });
        return CreatedAtAction(nameof(GetById), new { id = agent.Id }, ToResponse(agent));
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] AiAgentDto request)
    {
        var agent = await _providerStore.GetAiAgentByIdAsync(id);
        if (agent is null) return NotFound();
        if (request.AiProviderId is { } providerId && providerId != agent.AiProviderId)
            return BadRequest(new { error = "An agent cannot be moved to another provider." });
        if (agent.IsDefault && !request.IsDefault)
            return BadRequest(new { error = OnlyDefault });
        var (tags, tagsError) = AiAgentTagSaving.Normalize(request.Tags, "An agent");
        if (tagsError is not null)
            return BadRequest(new { error = tagsError });

        // The tracked agent is only changed once the result is known to be fine.
        var changed = new AiAgent();
        Apply(changed, request);
        if (Problem(agent.AiProvider!, changed) is { } problem)
            return BadRequest(new { error = problem });
        Apply(agent, request);
        agent.IsDefault = request.IsDefault;
        agent.UpdatedAt = DateTime.UtcNow;
        if (await AiAgentTagSaving.SaveReportingConflictAsync(_db, agent.Id, agent.IsDefault, tags, "agent", () => _providerStore.UpdateAiAgentAsync(agent, tags)) is { } conflict)
            return Conflict(new { error = conflict });
        return Ok(ToResponse(agent));
    }

    [HttpPost("{id:guid}/set-default")]
    public async Task<IActionResult> SetDefault(Guid id)
    {
        var agent = await _providerStore.GetAiAgentByIdAsync(id);
        if (agent is null) return NotFound();
        if (agent.IsDefault) return Ok(ToResponse(agent));
        agent.IsDefault = true;
        agent.UpdatedAt = DateTime.UtcNow;
        if (await AiAgentTagSaving.SaveReportingConflictAsync(_db, agent.Id, setsDefault: true, tags: null, "agent", () => _providerStore.UpdateAiAgentAsync(agent)) is { } conflict)
            return Conflict(new { error = conflict });
        return Ok(ToResponse(agent));
    }

    private static void Apply(AiAgent agent, AiAgentDto request)
    {
        agent.Name = request.Name;
        agent.Parallelism = request.Parallelism is > 0 ? request.Parallelism : null;
        agent.Model = AiAgentSettings.Own(request.Model);
        agent.CustomMcpServersJson = AiAgentSettings.Own(request.CustomMcpServersJson);
        agent.ExtraArgs = AiAgentSettings.Own(request.ExtraArgs);
        agent.OpencodeConfigJson = AiAgentSettings.Own(request.OpencodeConfigJson);
    }

    private string? Problem(AiProvider provider, AiAgent agent)
        => AiAgentSettings.Problem(provider.Config, agent, _adapterRegistry.GetTraits(provider.Type).ExtraCliArgs);
}
