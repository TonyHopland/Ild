using ILD.Api.Services;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Core.Services.Implementations.CliConfigure;
using ILD.Core.Services.Implementations.Network;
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
public class AiProvidersController : ControllerBase
{
    private readonly IAgentAdapterRegistry _adapterRegistry;
    private readonly HashSet<string> _supportedProviderTypes;
    private readonly AppDbContext _db;
    private readonly IProviderStore _providerStore;
    private readonly InteractiveProviderSessionService _interactiveSessions;
    private readonly IManagedAgentProvisioner _agentProvisioner;
    private readonly IAiUsageLeases _leases;

    public AiProvidersController(
        IAgentAdapterRegistry adapterRegistry,
        AppDbContext db,
        IProviderStore providerStore,
        InteractiveProviderSessionService interactiveSessions,
        IManagedAgentProvisioner agentProvisioner,
        IAiUsageLeases leases)
    {
        _leases = leases;
        _adapterRegistry = adapterRegistry;
        _supportedProviderTypes = adapterRegistry.GetAllSupportedProviderTypes()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _db = db;
        _providerStore = providerStore;
        _interactiveSessions = interactiveSessions;
        _agentProvisioner = agentProvisioner;
    }

    /// <summary>
    /// A type whose CLI handles its own sign-in (<see cref="AgentAdapterTraits.CliAuth"/>,
    /// e.g. a session the CLI stores under its home directory) needs no BaseUrl or
    /// ApiKey on the AiProvider record. A type that requires a model may be saved without
    /// one, to pick it in the CLI; its launches say what is missing.
    /// </summary>
    private SettingProblem? ValidateConnectionFields(AiProviderDto request)
    {
        if (_adapterRegistry.GetTraits(request.Type).CliAuth is null)
        {
            if (string.IsNullOrWhiteSpace(request.BaseUrl))
                return new("baseUrl", "BaseUrl is required for this provider type.");
            if (!Uri.TryCreate(request.BaseUrl, UriKind.Absolute, out _))
                return new("baseUrl", "BaseUrl must be an absolute URL.");
        }

        return null;
    }

    private static string? ApplyManagedConfigFields(string? configJson, AiProviderDto request)
        => AiProviderConfig.WithField(
            AiProviderConfig.WithField(
                AiProviderConfig.WithField(configJson, "customMcpServersJson", request.CustomMcpServersJson),
                "extraArgs", request.ExtraArgs),
            "opencodeConfigJson", request.OpencodeConfigJson);

    /// <summary>
    /// Why saving <paramref name="config"/> for <paramref name="type"/> would break one of the
    /// provider's agents, naming it; null when it breaks none.
    /// </summary>
    private async Task<SettingProblem?> BrokenAgentAsync(Guid providerId, string type, string? config)
    {
        var rules = _adapterRegistry.GetTraits(type).ExtraCliArgs;
        foreach (var agent in await _providerStore.GetAiAgentsOfProviderAsync(providerId))
            if (AiAgentSettings.Problem(config, agent, rules) is { } problem)
                return new(problem.Field, $"Agent '{agent.Name}' would break. {problem.Message}");
        return null;
    }

    private static BadRequestObjectResult Refused(SettingProblem problem)
        => new(new { error = problem.Message, field = problem.Field });

    private object ToResponse(AiProvider p)
    {
        return new
        {
            id = p.Id,
            name = p.Name,
            type = p.Type,
            baseUrl = p.BaseUrl,
            model = p.Model,
            parallelism = p.Parallelism,
            inUse = _leases.IsProviderInUse(p.Id),
            apiKey = string.IsNullOrEmpty(p.ApiKey) ? null : "***",
            hasApiKey = !string.IsNullOrEmpty(p.ApiKey),
            hasConfig = !string.IsNullOrEmpty(p.Config),
            // The config blob is never returned whole — it can embed a secret (e.g.
            // a Pi provider's apiKey, read by PiAdapter). Surface only the non-secret,
            // user-editable Custom MCP servers and Extra CLI arguments values so the AI
            // Providers form can seed and round-trip them without leaking the rest of
            // the blob.
            customMcpServersJson = AiProviderConfig.Parse(p.Config).CustomMcpServersJson,
            extraArgs = AiProviderConfig.Parse(p.Config).ExtraArgs,
            opencodeConfigJson = AiProviderConfig.Parse(p.Config).OpencodeConfigJson,
            // How a run reaches its model credential, from the adapter; absent when it does not say.
            credentialPath = _adapterRegistry.GetCredentialPath(p) switch
            {
                CredentialPath.Gateway => "gateway",
                CredentialPath.ReadOnlyCopy => "read-only-copy",
                _ => null,
            },
            createdAt = p.CreatedAt,
            updatedAt = p.UpdatedAt,
        };
    }

    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] int skip = 0, [FromQuery] int take = 100)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;
        var items = await _db.AiProviders.AsNoTracking().OrderBy(p => p.Name).ThenBy(p => p.Id).Skip(skip).Take(take).ToListAsync();
        return Ok(items.Select(ToResponse));
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(string id)
    {
        if (!Guid.TryParse(id, out var guid)) return BadRequest();
        var p = await _providerStore.GetAiProviderByIdAsync(guid);
        return p == null ? NotFound() : Ok(ToResponse(p));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] AiProviderDto request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);
        if (!_supportedProviderTypes.Contains(request.Type))
            return BadRequest(new { error = $"Unsupported AI provider type '{request.Type}'." });
        if (ValidateConnectionFields(request) is { } validationError)
            return Refused(validationError);
        var (tags, tagsError) = AiAgentTagSaving.Normalize(request.Tags);
        if (tagsError is not null)
            return BadRequest(new { error = tagsError, field = "tags" });
        var config = ApplyManagedConfigFields(request.Config, request);
        if (ExtraCliArgs.Validate(_adapterRegistry.GetTraits(request.Type).ExtraCliArgs, AiProviderConfig.Parse(config).ExtraArgs) is { } extraArgsError)
            return Refused(new("extraArgs", extraArgsError));

        var p = new AiProvider
        {
            Id = Guid.NewGuid(),
            Name = request.Name,
            Type = request.Type,
            BaseUrl = request.BaseUrl,
            Model = request.Model,
            ApiKey = string.IsNullOrEmpty(request.ApiKey) ? null : request.ApiKey,
            Parallelism = request.Parallelism,
            Config = config,
            CreatedAt = DateTime.UtcNow,
        };
        // The first agent takes the provider's id, as the ones made from older providers did (ADR-0054).
        var agent = new AiAgent
        {
            Id = p.Id,
            AiProviderId = p.Id,
            Name = string.IsNullOrWhiteSpace(request.AgentName) ? p.Name : request.AgentName,
            // The first agent is the default: a run with no agent to pick would have nothing to start on.
            IsDefault = request.IsDefault || !await _db.AiAgents.AnyAsync(a => a.IsDefault),
            CreatedAt = p.CreatedAt,
        };
        if (await AiAgentTagSaving.SaveReportingConflictAsync(_db, agent.Id, agent.IsDefault, tags, () => _providerStore.CreateAiProviderAsync(p, agent, tags)) is { } conflict)
            return Conflict(new { error = conflict.Error, field = conflict.Field });
        // Agents aren't baked into the image; if this provider uses a managed
        // agent that isn't installed yet, install it in the background so the
        // first run doesn't fail on a missing CLI.
        _agentProvisioner.EnsureInstalledForProviderType(p.Type);
        return CreatedAtAction(nameof(GetById), new { id = p.Id }, ToResponse(p));
    }

    [HttpGet("{id}/interactive")]
    public async Task<IActionResult> OpenInteractiveSession(string id, [FromQuery] int cols = 120, [FromQuery] int rows = 30)
    {
        if (!HttpContext.WebSockets.IsWebSocketRequest)
            return BadRequest(new { error = "Expected WebSocket upgrade request." });
        if (!Guid.TryParse(id, out var guid))
            return BadRequest();

        var provider = await _db.AiProviders.AsNoTracking().FirstOrDefaultAsync(p => p.Id == guid);
        if (provider is null) return NotFound();

        using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync();
        await _interactiveSessions.RunAsync(socket, provider, cols, rows, HttpContext.RequestAborted);
        return new EmptyResult();
    }

    /// <summary>The provider's own CLI with its settings loaded, to change them there.</summary>
    [HttpGet("{id:guid}/configure")]
    public async Task<IActionResult> Configure(
        Guid id, [FromServices] CliConfigureService configure, [FromQuery] int cols = 120, [FromQuery] int rows = 30)
    {
        if (!HttpContext.WebSockets.IsWebSocketRequest)
            return BadRequest(new { error = "Expected WebSocket upgrade request." });
        var provider = await _db.AiProviders.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
        if (provider is null) return NotFound();

        using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync();
        if (CliSave.Unreadable(provider) is { } unreadable)
        {
            await PtyWebSocketBridge.RefuseAsync(socket, unreadable.Message, HttpContext.RequestAborted);
            return new EmptyResult();
        }
        await configure.RunAsync(socket, new CliTarget(false, id), provider, cols, rows, HttpContext.RequestAborted);
        return new EmptyResult();
    }

    [HttpGet("{id:guid}/configure/review")]
    public IActionResult Review(Guid id, [FromServices] CliReviewStore reviews)
        => CliReviewResults.Show(reviews, new CliTarget(false, id));

    [HttpDelete("{id:guid}/configure/review/{reviewId:guid}")]
    public IActionResult DiscardReview(Guid id, Guid reviewId, [FromServices] CliReviewStore reviews)
        => CliReviewResults.Discard(reviews, new CliTarget(false, id), reviewId);

    [HttpPost("{id:guid}/configure/review/{reviewId:guid}/save")]
    public async Task<IActionResult> SaveReview(Guid id, Guid reviewId, [FromServices] CliReviewStore reviews)
    {
        if (await _providerStore.GetAiProviderByIdAsync(id) is not { } p) return NotFound();
        if (CliSave.Unreadable(p) is { } unreadable)
            return Refused(unreadable);

        var target = new CliTarget(false, id);
        var (changes, refusal) = CliReviewResults.ToSave(reviews, target, reviewId, SettingsAtOpen.Of(p));
        if (refusal is not null) return refusal;

        if (CliSave.ModelTooLong(changes!) is { } tooLong)
            return Refused(tooLong);

        // Checked on a copy before the tracked provider is changed.
        var changed = new AiProvider { Type = p.Type, Model = p.Model, Config = p.Config };
        CliSave.ToProvider(changes!, changed);
        if (await BrokenAgentAsync(p.Id, p.Type, changed.Config) is { } broken)
            return Refused(broken);
        p.Model = changed.Model;
        p.Config = changed.Config;
        p.UpdatedAt = DateTime.UtcNow;
        await _providerStore.UpdateAiProviderAsync(p);
        reviews.Remove(target, reviewId);
        return Ok(ToResponse(p));
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> Update(string id, [FromBody] AiProviderDto request)
    {
        if (!Guid.TryParse(id, out var guid)) return BadRequest();
        var p = await _providerStore.GetAiProviderByIdAsync(guid);
        if (p == null) return NotFound();
        if (!_supportedProviderTypes.Contains(request.Type))
            return BadRequest(new { error = $"Unsupported AI provider type '{request.Type}'." });
        if (ValidateConnectionFields(request) is { } validationError)
            return Refused(validationError);
        // Advanced callers may replace the whole blob via Config; otherwise keep the
        // stored blob as the base so keys the UI never sees (e.g. a Pi provider's
        // embedded apiKey) survive an edit. The UI-managed fields are then folded in
        // on top, and the result is checked before the tracked provider is changed.
        var config = ApplyManagedConfigFields(request.Config ?? p.Config, request);
        if (ExtraCliArgs.Validate(_adapterRegistry.GetTraits(request.Type).ExtraCliArgs, AiProviderConfig.Parse(config).ExtraArgs) is { } extraArgsError)
            return Refused(new("extraArgs", extraArgsError));
        if (await BrokenAgentAsync(p.Id, request.Type, config) is { } broken)
            return Refused(broken);
        p.Name = request.Name;
        p.Type = request.Type;
        p.BaseUrl = request.BaseUrl;
        p.Model = request.Model;
        if (!string.IsNullOrEmpty(request.ApiKey)) p.ApiKey = request.ApiKey;
        p.Parallelism = request.Parallelism;
        p.Config = config;
        p.UpdatedAt = DateTime.UtcNow;
        await _providerStore.UpdateAiProviderAsync(p);
        // If the type was changed to a managed agent, make sure it is installed.
        _agentProvisioner.EnsureInstalledForProviderType(p.Type);
        return Ok(ToResponse(p));
    }

    /// <summary>
    /// Takes the stored token and, with it in the database, the provider's network rules; network log entries stay.
    /// A CLI's own login is shared by every provider of its type and is left where it is.
    /// </summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromServices] NetworkPolicyEdits network)
    {
        if (await _providerStore.GetAiProviderByIdAsync(id) is not { } provider) return NotFound();
        // A moved agent's launch may still be using the login it started with.
        using var reserved = _leases.TryReserveProvider(id);
        if (reserved is null) return Conflict(new { error = "A run or chat turn is still using this provider." });
        const string hasAgents = "Move or delete its agents first.";
        if ((await _providerStore.GetAiAgentsOfProviderAsync(id)).Count > 0)
            return Conflict(new { error = hasAgents });
        try
        {
            await _providerStore.DeleteAiProviderAsync(provider);
        }
        catch (DbUpdateException)
        {
            // An agent was created or moved here since the check.
            return Conflict(new { error = hasAgents });
        }
        await network.ProviderDeletedAsync();
        return NoContent();
    }
}
