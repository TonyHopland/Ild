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
public class AiProvidersController : ControllerBase
{
    private readonly IAgentAdapterRegistry _adapterRegistry;
    private readonly HashSet<string> _supportedProviderTypes;
    private readonly AppDbContext _db;
    private readonly IProviderStore _providerStore;
    private readonly InteractiveProviderSessionService _interactiveSessions;
    private readonly IManagedAgentProvisioner _agentProvisioner;

    public AiProvidersController(
        IAgentAdapterRegistry adapterRegistry,
        AppDbContext db,
        IProviderStore providerStore,
        InteractiveProviderSessionService interactiveSessions,
        IManagedAgentProvisioner agentProvisioner)
    {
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
    /// ApiKey on the AiProvider record. Whether a Model is required is a separate
    /// question, answered by the adapter's declared <see cref="AdapterModelSupport"/>.
    /// </summary>
    private string? ValidateConnectionFields(AiProviderDto request)
    {
        if (_adapterRegistry.GetTraits(request.Type).CliAuth is null)
        {
            if (string.IsNullOrWhiteSpace(request.BaseUrl))
                return "BaseUrl is required for this provider type.";
            if (!Uri.TryCreate(request.BaseUrl, UriKind.Absolute, out _))
                return "BaseUrl must be an absolute URL.";
        }

        if (_adapterRegistry.GetModelSupport(request.Type) == AdapterModelSupport.Required
            && string.IsNullOrWhiteSpace(request.Model))
            return "Model is required for this provider type.";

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
    private async Task<string?> BrokenAgentAsync(Guid providerId, string type, string? config)
    {
        var rules = _adapterRegistry.GetTraits(type).ExtraCliArgs;
        foreach (var agent in await _providerStore.GetAiAgentsOfProviderAsync(providerId))
            if (AiAgentSettings.Problem(config, agent, rules) is { } problem)
                return $"Agent '{agent.Name}' would break. {problem}";
        return null;
    }

    /// <param name="agent">The agent sharing the provider's id, which holds the name, tags and default mark shown here.</param>
    private object ToResponse(AiProvider p, AiAgent? agent)
    {
        var traits = _adapterRegistry.GetTraits(p.Type);
        return new
        {
            id = p.Id,
            name = agent?.Name ?? p.Name,
            type = p.Type,
            baseUrl = p.BaseUrl,
            model = p.Model,
            isDefault = agent?.IsDefault ?? false,
            parallelism = p.Parallelism,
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
            tags = agent?.Tags.Select(t => t.Name).Order(StringComparer.OrdinalIgnoreCase).ToList() ?? [],
            // What the type declares about tools, so the loop editor and the chat
            // titles card read the same answer as the backend.
            supportedTools = traits.SupportedTools,
            emptyToolSelectionMeansNone = traits.EmptyToolSelectionMeansNone,
            supportsNoTools = traits.SupportsNoTools,
            typeDisplayName = traits.DisplayName,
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
        var ids = items.Select(p => p.Id).ToList();
        var agents = await _db.AiAgents.AsNoTracking().Include(a => a.Tags).Where(a => ids.Contains(a.Id)).ToDictionaryAsync(a => a.Id);
        return Ok(items.Select(p => ToResponse(p, agents.GetValueOrDefault(p.Id))));
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(string id)
    {
        if (!Guid.TryParse(id, out var guid)) return BadRequest();
        var p = await _providerStore.GetAiProviderByIdAsync(guid);
        return p == null ? NotFound() : Ok(ToResponse(p, await _providerStore.GetAiAgentByIdAsync(guid)));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] AiProviderDto request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);
        if (!_supportedProviderTypes.Contains(request.Type))
            return BadRequest(new { error = $"Unsupported AI provider type '{request.Type}'." });
        if (ValidateConnectionFields(request) is { } validationError)
            return BadRequest(new { error = validationError });
        var (tags, tagsError) = AiAgentTagSaving.Normalize(request.Tags, "A provider");
        if (tagsError is not null)
            return BadRequest(new { error = tagsError });
        var config = ApplyManagedConfigFields(request.Config, request);
        if (ExtraCliArgs.Validate(_adapterRegistry.GetTraits(request.Type).ExtraCliArgs, AiProviderConfig.Parse(config).ExtraArgs) is { } extraArgsError)
            return BadRequest(new { error = extraArgsError });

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
        // The app picks what to run on by this id until it lists agents, so the two share it.
        var agent = new AiAgent
        {
            Id = p.Id,
            AiProviderId = p.Id,
            Name = p.Name,
            // The first agent is the default: a run with no agent to pick would have nothing to start on.
            IsDefault = request.IsDefault || !await _db.AiAgents.AnyAsync(a => a.IsDefault),
            CreatedAt = p.CreatedAt,
        };
        if (await AiAgentTagSaving.SaveReportingConflictAsync(_db, agent.Id, agent.IsDefault, tags, "provider", () => _providerStore.CreateAiProviderAsync(p, agent, tags)) is { } conflict)
            return Conflict(new { error = conflict });
        // Agents aren't baked into the image; if this provider uses a managed
        // agent that isn't installed yet, install it in the background so the
        // first run doesn't fail on a missing CLI.
        _agentProvisioner.EnsureInstalledForProviderType(p.Type);
        return CreatedAtAction(nameof(GetById), new { id = p.Id }, ToResponse(p, agent));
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

    [HttpPost("{id}/set-default")]
    public async Task<IActionResult> SetDefault(string id)
    {
        if (!Guid.TryParse(id, out var guid)) return BadRequest();
        var p = await _providerStore.GetAiProviderByIdAsync(guid);
        var agent = await _providerStore.GetAiAgentByIdAsync(guid);
        if (p == null || agent == null) return NotFound();
        if (agent.IsDefault) return Ok(ToResponse(p, agent));
        agent.IsDefault = true;
        agent.UpdatedAt = DateTime.UtcNow;
        if (await AiAgentTagSaving.SaveReportingConflictAsync(_db, agent.Id, setsDefault: true, tags: null, "provider", () => _providerStore.UpdateAiAgentAsync(agent)) is { } conflict)
            return Conflict(new { error = conflict });
        return Ok(ToResponse(p, agent));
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
            return BadRequest(new { error = validationError });
        var (tags, tagsError) = AiAgentTagSaving.Normalize(request.Tags, "A provider");
        if (tagsError is not null)
            return BadRequest(new { error = tagsError });
        // Advanced callers may replace the whole blob via Config; otherwise keep the
        // stored blob as the base so keys the UI never sees (e.g. a Pi provider's
        // embedded apiKey) survive an edit. The UI-managed fields are then folded in
        // on top, and the result is checked before the tracked provider is changed.
        var config = ApplyManagedConfigFields(request.Config ?? p.Config, request);
        if (ExtraCliArgs.Validate(_adapterRegistry.GetTraits(request.Type).ExtraCliArgs, AiProviderConfig.Parse(config).ExtraArgs) is { } extraArgsError)
            return BadRequest(new { error = extraArgsError });
        if (await BrokenAgentAsync(p.Id, request.Type, config) is { } broken)
            return BadRequest(new { error = broken });
        var agent = await _providerStore.GetAiAgentByIdAsync(guid);
        if (agent is { IsDefault: true } && !request.IsDefault)
            return BadRequest(new { error = AiAgentsController.OnlyDefault });
        p.Name = request.Name;
        p.Type = request.Type;
        p.BaseUrl = request.BaseUrl;
        p.Model = request.Model;
        if (!string.IsNullOrEmpty(request.ApiKey)) p.ApiKey = request.ApiKey;
        p.Parallelism = request.Parallelism;
        p.Config = config;
        p.UpdatedAt = DateTime.UtcNow;
        if (agent is not null)
        {
            agent.Name = request.Name;
            agent.IsDefault = request.IsDefault;
            agent.UpdatedAt = p.UpdatedAt;
        }
        if (await AiAgentTagSaving.SaveReportingConflictAsync(_db, guid, agent is { IsDefault: true }, tags, "provider", () => _providerStore.UpdateAiProviderAsync(p, agent, tags)) is { } conflict)
            return Conflict(new { error = conflict });
        // If the type was changed to a managed agent, make sure it is installed.
        _agentProvisioner.EnsureInstalledForProviderType(p.Type);
        return Ok(ToResponse(p, agent));
    }
}
