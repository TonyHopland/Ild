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

    private object ToResponse(AiAgent a, AiProvider p)
    {
        var traits = _adapterRegistry.GetTraits(p.Type);
        return new
        {
            id = a.Id,
            aiProviderId = a.AiProviderId,
            providerName = p.Name,
            providerType = p.Type,
            name = a.Name,
            isDefault = a.IsDefault,
            parallelism = a.Parallelism,
            model = a.Model,
            effectiveModel = AiAgentSettings.EffectiveModel(a, p),
            customMcpServersJson = a.CustomMcpServersJson,
            extraArgs = a.ExtraArgs,
            opencodeConfigJson = a.OpencodeConfigJson,
            tags = a.Tags.Select(t => t.Name).Order(StringComparer.OrdinalIgnoreCase).ToList(),
            // What the provider's type declares about tools, for the loop editor and the chat titles card.
            supportedTools = traits.SupportedTools,
            emptyToolSelectionMeansNone = traits.EmptyToolSelectionMeansNone,
            supportsNoTools = traits.SupportsNoTools,
            typeDisplayName = traits.DisplayName,
            createdAt = a.CreatedAt,
            updatedAt = a.UpdatedAt,
        };
    }

    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] int skip = 0, [FromQuery] int take = 100)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;
        var items = await _db.AiAgents.AsNoTracking().Include(a => a.AiProvider).Include(a => a.Tags).OrderBy(a => a.Name).ThenBy(a => a.Id).Skip(skip).Take(take).ToListAsync();
        return Ok(items.Select(a => ToResponse(a, a.AiProvider!)));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id)
        => await _providerStore.GetAiAgentByIdAsync(id) is { } agent ? Ok(ToResponse(agent, agent.AiProvider!)) : NotFound();

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] AiAgentDto request)
    {
        if (request.AiProviderId is not { } providerId
            || await _providerStore.GetAiProviderByIdAsync(providerId) is not { } provider)
            return BadRequest(new { error = "An existing aiProviderId is required." });
        var (tags, tagsError) = AiAgentTagSaving.Normalize(request.Tags, "An agent");
        if (tagsError is not null)
            return BadRequest(new { error = tagsError, field = "tags" });

        var agent = new AiAgent
        {
            Id = Guid.NewGuid(),
            AiProviderId = provider.Id,
            IsDefault = request.IsDefault || !await _db.AiAgents.AnyAsync(a => a.IsDefault),
            CreatedAt = DateTime.UtcNow,
        };
        Apply(agent, request);
        if (Problem(provider, agent) is { } problem)
            return BadRequest(new { error = problem.Message, field = problem.Field });
        if (await AiAgentTagSaving.SaveReportingConflictAsync(_db, agent.Id, agent.IsDefault, tags, "agent", () => _providerStore.CreateAiAgentAsync(agent, tags)) is { } conflict)
            return Conflict(new { error = conflict.Error, field = conflict.Field });
        return CreatedAtAction(nameof(GetById), new { id = agent.Id }, ToResponse(agent, provider));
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
            return BadRequest(new { error = tagsError, field = "tags" });

        // The tracked agent is only changed once the result is known to be fine.
        var changed = new AiAgent();
        Apply(changed, request);
        if (Problem(agent.AiProvider!, changed) is { } problem)
            return BadRequest(new { error = problem.Message, field = problem.Field });
        Apply(agent, request);
        agent.IsDefault = request.IsDefault;
        agent.UpdatedAt = DateTime.UtcNow;
        if (await AiAgentTagSaving.SaveReportingConflictAsync(_db, agent.Id, agent.IsDefault, tags, "agent", () => _providerStore.UpdateAiAgentAsync(agent, tags)) is { } conflict)
            return Conflict(new { error = conflict.Error, field = conflict.Field });
        return Ok(ToResponse(agent, agent.AiProvider!));
    }

    [HttpPost("{id:guid}/set-default")]
    public async Task<IActionResult> SetDefault(Guid id)
    {
        var agent = await _providerStore.GetAiAgentByIdAsync(id);
        if (agent is null) return NotFound();
        if (agent.IsDefault) return Ok(ToResponse(agent, agent.AiProvider!));
        agent.IsDefault = true;
        agent.UpdatedAt = DateTime.UtcNow;
        if (await AiAgentTagSaving.SaveReportingConflictAsync(_db, agent.Id, setsDefault: true, tags: null, "agent", () => _providerStore.UpdateAiAgentAsync(agent)) is { } conflict)
            return Conflict(new { error = conflict.Error, field = conflict.Field });
        return Ok(ToResponse(agent, agent.AiProvider!));
    }

    /// <summary>What an agent with these unsaved own values would launch with, by the launch's own merge.</summary>
    [HttpPost("preview")]
    public async Task<IActionResult> Preview([FromBody] AiAgentPreviewDto request)
    {
        if (await _providerStore.GetAiProviderByIdAsync(request.AiProviderId) is not { } provider)
            return BadRequest(new { error = "An existing aiProviderId is required." });
        var agent = new AiAgent
        {
            AiProvider = provider,
            Model = request.Model,
            CustomMcpServersJson = request.CustomMcpServersJson,
            ExtraArgs = request.ExtraArgs,
            OpencodeConfigJson = request.OpencodeConfigJson,
        };
        var rules = _adapterRegistry.GetTraits(provider.Type).ExtraCliArgs;
        var merged = AiProviderConfig.Parse(AiAgentSettings.Merge(agent, rules).Config);
        return Ok(new
        {
            model = AiAgentSettings.EffectiveModel(agent, provider),
            customMcpServersJson = merged.CustomMcpServersJson,
            extraArgs = merged.ExtraArgs,
            opencodeConfigJson = merged.OpencodeConfigJson,
            problems = AiAgentSettings.Problems(provider.Config, agent, rules).Select(p => new { field = p.Field, message = p.Message }),
        });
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

    private SettingProblem? Problem(AiProvider provider, AiAgent agent)
        => AiAgentSettings.Problem(provider.Config, agent, _adapterRegistry.GetTraits(provider.Type).ExtraCliArgs);
}
