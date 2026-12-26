using ILD.Data.Security;
using ILD.Api.Services;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.CliConfigure;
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
    private readonly IAiUsageLeases _leases;
    private readonly ILocalNameChanges _nameChanges;

    public AiAgentsController(
        IAgentAdapterRegistry adapterRegistry, AppDbContext db, IProviderStore providerStore, IAiUsageLeases leases, ILocalNameChanges nameChanges)
    {
        _nameChanges = nameChanges;
        _leases = leases;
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
            effectiveModel = AiAgentSettings.EffectiveModel(a, p),
            settings = SecretProtector.IsSealed(a.Settings) ? null : a.Settings,
            notUsed = CliSettingsJson.NotUsedNames(p, AiAgentSettings.MergedSettings(p, a)),
            settingsProblem = LegacySettingsConversion.Problem(a),
            launchProblem = LaunchRefusal.Of(p, a),
            extraArgs = a.ExtraArgs,
            inUse = _leases.IsAgentInUse(a.Id),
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
        var (tags, tagsError) = AiAgentTagSaving.Normalize(request.Tags);
        if (tagsError is not null)
            return BadRequest(new { error = tagsError, field = "tags" });

        var agent = new AiAgent
        {
            Id = Guid.NewGuid(),
            AiProviderId = provider.Id,
            IsDefault = request.IsDefault == true || !await _db.AiAgents.AnyAsync(a => a.IsDefault),
            CreatedAt = DateTime.UtcNow,
        };
        Apply(agent, request, provider.Type);
        if (Problem(provider, agent) is { } problem)
            return BadRequest(new { error = problem.Message, field = problem.Field });
        if (await AiAgentTagSaving.SaveReportingConflictAsync(_db, agent.Id, agent.IsDefault, tags, () => _providerStore.CreateAiAgentAsync(agent, tags)) is { } conflict)
            return Conflict(new { error = conflict.Error, field = conflict.Field });
        await _nameChanges.AnnounceAsync();
        return CreatedAtAction(nameof(GetById), new { id = agent.Id }, ToResponse(agent, provider));
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] AiAgentDto request)
    {
        var agent = await _providerStore.GetAiAgentByIdAsync(id);
        if (agent is null) return NotFound();
        if (request.AiProviderId is { } providerId && providerId != agent.AiProviderId)
            return BadRequest(new { error = "An agent cannot be moved to another provider by saving it. Use the move." });
        if (agent.IsDefault && request.IsDefault == false)
            return BadRequest(new { error = OnlyDefault });
        var (tags, tagsError) = AiAgentTagSaving.Normalize(request.Tags);
        if (tagsError is not null)
            return BadRequest(new { error = tagsError, field = "tags" });

        // The tracked agent is only changed once the result is known to be fine.
        var changed = new AiAgent { Settings = agent.Settings };
        Apply(changed, request, agent.AiProvider!.Type);
        if (Problem(agent.AiProvider!, changed) is { } problem)
            return BadRequest(new { error = problem.Message, field = problem.Field });
        var nameBefore = agent.Name;
        Apply(agent, request, agent.AiProvider!.Type);
        // Saving the settings is what answers a value the update could not convert.
        if (request.Settings is not null) LegacySettingsConversion.Answered(agent);
        agent.UpdatedAt = DateTime.UtcNow;
        if (await AiAgentTagSaving.SaveReportingConflictAsync(_db, agent.Id, request.IsDefault == true, tags, () => _providerStore.UpdateAiAgentAsync(agent, tags, request.IsDefault == true)) is { } conflict)
            return Conflict(new { error = conflict.Error, field = conflict.Field });
        await _nameChanges.AgentRenamedAsync(nameBefore, agent.Name);
        return Ok(ToResponse(agent, agent.AiProvider!));
    }

    /// <summary>The agent's CLI with its provider's settings and its own on top, to change its own there.</summary>
    [HttpGet("{id:guid}/configure")]
    public async Task<IActionResult> Configure(
        Guid id, [FromServices] CliConfigureService configure, [FromQuery] int cols = 120, [FromQuery] int rows = 30)
    {
        if (!HttpContext.WebSockets.IsWebSocketRequest)
            return BadRequest(new { error = "Expected WebSocket upgrade request." });
        if (await _providerStore.GetAiAgentByIdAsync(id) is not { } agent) return NotFound();

        using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync();
        if (CliSave.Unreadable(agent.AiProvider!, agent) is { } unreadable)
        {
            await PtyWebSocketBridge.RefuseAsync(socket, unreadable.Message, HttpContext.RequestAborted);
            return new EmptyResult();
        }
        await configure.RunAsync(
            socket, new CliTarget(true, id), AiAgentSettings.Merge(agent, RulesOf(agent)), cols, rows, HttpContext.RequestAborted);
        return new EmptyResult();
    }

    [HttpGet("{id:guid}/configure/review")]
    public IActionResult Review(Guid id, [FromServices] CliReviewStore reviews)
        => CliReviewResults.Show(reviews, new CliTarget(true, id));

    [HttpDelete("{id:guid}/configure/review/{reviewId:guid}")]
    public IActionResult DiscardReview(Guid id, Guid reviewId, [FromServices] CliReviewStore reviews)
        => CliReviewResults.Discard(reviews, new CliTarget(true, id), reviewId);

    [HttpPost("{id:guid}/configure/review/{reviewId:guid}/save")]
    public async Task<IActionResult> SaveReview(Guid id, Guid reviewId, [FromServices] CliReviewStore reviews)
    {
        if (await _providerStore.GetAiAgentByIdAsync(id) is not { } agent) return NotFound();
        if (CliSave.Unreadable(agent.AiProvider!, agent) is { } unreadable)
            return BadRequest(new { error = unreadable.Message, field = unreadable.Field });

        var target = new CliTarget(true, id);
        var (changes, refusal) = CliReviewResults.ToSave(reviews, target, reviewId, agent.AiProvider!.Type, SettingsAtOpen.Of(AiAgentSettings.Merge(agent, RulesOf(agent))));
        if (refusal is not null) return refusal;

        // Checked on a copy before the tracked agent is changed.
        var changed = new AiAgent
        {
            AiProvider = agent.AiProvider,
            Settings = agent.Settings,
            ExtraArgs = agent.ExtraArgs,
        };
        CliSave.ToAgent(changes!, changed);
        if (Problem(agent.AiProvider!, changed) is { } problem)
            return BadRequest(new { error = problem.Message, field = problem.Field });
        agent.Settings = changed.Settings;
        agent.UpdatedAt = DateTime.UtcNow;
        if (await AiAgentTagSaving.SaveReportingConflictAsync(_db, agent.Id, setsDefault: false, tags: null, () => _providerStore.UpdateAiAgentAsync(agent)) is { } conflict)
            return Conflict(new { error = conflict.Error, field = conflict.Field });
        reviews.Remove(target, reviewId);
        return Ok(ToResponse(agent, agent.AiProvider!));
    }

    private ExtraCliArgsRules RulesOf(AiAgent agent) => _adapterRegistry.GetTraits(agent.AiProvider!.Type).ExtraCliArgs;

    [HttpPost("{id:guid}/set-default")]
    public async Task<IActionResult> SetDefault(Guid id)
    {
        var agent = await _providerStore.GetAiAgentByIdAsync(id);
        if (agent is null) return NotFound();
        if (agent.IsDefault) return Ok(ToResponse(agent, agent.AiProvider!));
        agent.UpdatedAt = DateTime.UtcNow;
        if (await AiAgentTagSaving.SaveReportingConflictAsync(_db, agent.Id, setsDefault: true, tags: null, () => _providerStore.UpdateAiAgentAsync(agent, makeDefault: true)) is { } conflict)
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
            Settings = CliSettingsJson.Stored(provider.Type, request.Settings),
            ExtraArgs = request.ExtraArgs,
        };
        var rules = _adapterRegistry.GetTraits(provider.Type).ExtraCliArgs;
        var merged = AiAgentSettings.Merge(agent, rules);
        // Nothing can be merged over what cannot be read.
        var unread = LaunchRefusal.CannotRead(provider);
        var problems = AiAgentSettings.Problems(provider, agent, rules);
        if (unread is not null)
            problems = problems.Prepend(new(AiAgentSettings.SettingsKey, unread));
        return Ok(new
        {
            model = merged.Model,
            settings = unread is null ? merged.Settings : null,
            notUsed = CliSettingsJson.NotUsedNames(provider, AiAgentSettings.MergedSettings(provider, agent)),
            extraArgs = AiProviderConfig.Parse(merged.Config).ExtraArgs,
            problems = problems.Select(p => new { field = p.Field, message = p.Message }),
        });
    }

    [HttpPost("{id:guid}/move/preview")]
    public async Task<IActionResult> PreviewMove(Guid id, [FromBody] MoveAiAgentDto request, [FromServices] INetworkPolicyStore network)
    {
        var (move, refusal) = await PlanMoveAsync(id, request.TargetProviderId, network);
        return refusal ?? Ok(new { changes = move!.Changes });
    }

    [HttpPost("{id:guid}/move")]
    public async Task<IActionResult> Move(Guid id, [FromBody] MoveAiAgentDto request, [FromServices] INetworkPolicyStore network)
    {
        var (move, refusal) = await PlanMoveAsync(id, request.TargetProviderId, network);
        if (refusal is not null) return refusal;
        if (!move!.Changes.SequenceEqual(request.Changes))
            return Conflict(new { error = "What the move changes is no longer what was shown. Check it again.", changes = move.Changes });

        var agent = (await _providerStore.GetAiAgentByIdAsync(id))!;
        var target = move.Moved.AiProvider!;
        agent.AiProvider = target;
        agent.AiProviderId = target.Id;
        agent.Settings = move.Moved.Settings;
        agent.ExtraArgs = move.Moved.ExtraArgs;
        agent.UpdatedAt = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            return Conflict(new { error = "The agent or the provider was changed or deleted meanwhile." });
        }
        return Ok(ToResponse(agent, target));
    }

    private async Task<(AiAgentMove? Move, IActionResult? Refusal)> PlanMoveAsync(
        Guid id, Guid targetId, INetworkPolicyStore network)
    {
        if (await _providerStore.GetAiAgentByIdAsync(id) is not { } agent) return (null, NotFound());
        if (await _providerStore.GetAiProviderByIdAsync(targetId) is not { } target)
            return (null, BadRequest(new { error = "An existing targetProviderId is required." }));
        if (target.Id == agent.AiProviderId)
            return (null, BadRequest(new { error = "The agent is already under this provider." }));
        if (!string.Equals(target.Type, agent.AiProvider!.Type, StringComparison.OrdinalIgnoreCase))
            return (null, BadRequest(new { error = "An agent can only move to a provider of the same type." }));

        var move = AiAgentMove.Plan(agent, target, _adapterRegistry.GetTraits(target.Type).ExtraCliArgs, await network.GetEntriesAsync());
        return move.Problem is { } problem
            ? (null, BadRequest(new { error = $"The agent cannot move to '{target.Name}'. {problem.Message}" }))
            : (move, null);
    }

    [HttpGet("{id:guid}/usage")]
    public async Task<IActionResult> Usage(Guid id, [FromServices] AiAgentUses uses, CancellationToken ct)
        => await _providerStore.GetAiAgentByIdAsync(id) is { } agent
            ? Ok(await uses.OfAsync(agent, User?.Identity?.Name ?? string.Empty, ct))
            : NotFound();

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        if (await _providerStore.GetAiAgentByIdAsync(id) is not { } agent) return NotFound();
        if (agent.IsDefault) return Conflict(new { error = OnlyDefault });
        using var reserved = _leases.TryReserveAgent(id);
        if (reserved is null) return Conflict(new { error = "A run or chat turn is using this agent." });
        // Conditional, so a default mark given meanwhile is never deleted with its agent.
        if (await _db.AiAgents.Where(a => a.Id == id && !a.IsDefault).ExecuteDeleteAsync() == 0)
            return Conflict(new { error = OnlyDefault });
        await _nameChanges.AnnounceAsync();
        return NoContent();
    }

    private static void Apply(AiAgent agent, AiAgentDto request, string providerType)
    {
        agent.Name = request.Name;
        agent.Parallelism = request.Parallelism is > 0 ? request.Parallelism : null;
        if (request.Settings is not null) agent.Settings = CliSettingsJson.Stored(providerType, request.Settings);
        agent.ExtraArgs = AiAgentSettings.Own(request.ExtraArgs);
    }

    private SettingProblem? Problem(AiProvider provider, AiAgent agent)
        => AiAgentSettings.Problem(provider, agent, _adapterRegistry.GetTraits(provider.Type).ExtraCliArgs);
}
