using ILD.Core.Services.Implementations;
using ILD.Data.Security;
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
                return new("baseUrl", "Base URL is required for this provider type.");
            if (!Uri.TryCreate(request.BaseUrl, UriKind.Absolute, out _))
                return new("baseUrl", "Base URL must be an absolute URL.");
        }

        return null;
    }

    private static string? ApplyManagedConfigFields(string? configJson, AiProviderDto request)
        => AiProviderConfig.WithField(configJson, "extraArgs", request.ExtraArgs);

    /// <summary>What is wrong with <paramref name="settings"/> of a provider of <paramref name="type"/> as they would be stored.</summary>
    private static SettingProblem? SettingsProblem(string type, string? settings)
    {
        if (settings is null || SecretProtector.IsSealed(settings)) return null;
        if (CliSettingsJson.TryParse(settings) is not { } parsed)
            return new(AiAgentSettings.SettingsKey, "Settings must be a JSON object.");
        return AiAgentSettings.CliProblem(type, parsed) is { } problem ? new(AiAgentSettings.SettingsKey, problem) : null;
    }

    /// <summary>
    /// Why saving <paramref name="changed"/> would break one of the
    /// provider's agents, naming it; null when it breaks none.
    /// </summary>
    private async Task<SettingProblem?> BrokenAgentAsync(AiProvider changed)
    {
        var rules = _adapterRegistry.GetTraits(changed.Type).ExtraCliArgs;
        foreach (var agent in await _providerStore.GetAiAgentsOfProviderAsync(changed.Id))
            if (AiAgentSettings.Problem(changed, agent, rules) is { } problem)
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
            model = AiAgentSettings.EffectiveModel(new AiAgent(), p),
            parallelism = p.Parallelism,
            inUse = _leases.IsProviderInUse(p.Id),
            apiKey = string.IsNullOrEmpty(p.ApiKey) ? null : "***",
            hasApiKey = !string.IsNullOrEmpty(p.ApiKey),
            hasConfig = !string.IsNullOrEmpty(p.Config),
            settings = SecretProtector.IsSealed(p.Settings) ? null : p.Settings,
            notUsed = CliSettingsJson.NotUsedNames(p, CliSettingsJson.Parse(p.Settings)),
            settingsProblem = LegacySettingsConversion.Problem(p),
            launchProblem = LaunchRefusal.Of(p),
            // The config blob is never returned whole — it can embed a secret (e.g.
            // a Pi provider's apiKey, read by PiAdapter).
            extraArgs = AiProviderConfig.Parse(p.Config).ExtraArgs,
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
            Settings = CliSettingsJson.Stored(request.Type, request.Settings),
            ApiKey = string.IsNullOrEmpty(request.ApiKey) ? null : request.ApiKey,
            Parallelism = request.Parallelism,
            Config = config,
            CreatedAt = DateTime.UtcNow,
        };
        if (SettingsProblem(p.Type, p.Settings) is { } settingsProblem)
            return Refused(settingsProblem);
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

    /// <summary>The entries of these unsaved settings no launch would be given, by the launch's own rule.</summary>
    [HttpPost("not-used")]
    public async Task<IActionResult> NotUsed([FromBody] AiProviderNotUsedDto request)
    {
        // Only the stored provider has a config, which can name the model provider.
        var stored = request.Id is { } id ? await _providerStore.GetAiProviderByIdAsync(id) : null;
        var provider = new AiProvider
        {
            // Pi's name for a provider is made from its id.
            Id = stored?.Id ?? Guid.Empty,
            Name = request.Name,
            Type = request.Type,
            BaseUrl = request.BaseUrl ?? string.Empty,
            Config = stored?.Config,
        };
        var settings = CliSettingsJson.Parse(CliSettingsJson.Stored(request.Type, request.Settings));
        // Under a new name, checked as the save will rewrite it.
        if (stored is not null && IsOpenCodeKept(stored, provider))
            CliSettingsJson.RenameOpenCodeProvider(settings, CliSettingsJson.ModelProvider(stored)!, CliSettingsJson.ModelProvider(provider)!);
        return Ok(new { notUsed = CliSettingsJson.NotUsedNames(provider, settings) });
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
        var (changes, refusal) = CliReviewResults.ToSave(reviews, target, reviewId, p.Type, SettingsAtOpen.Of(p));
        if (refusal is not null) return refusal;

        // Checked on a copy before the tracked provider is changed.
        var changed = Copy(p);
        CliSave.ToProvider(changes!, changed);
        if ((SettingsProblem(changed.Type, changed.Settings) ?? await BrokenAgentAsync(changed)) is { } broken)
            return Refused(broken);
        p.Settings = changed.Settings;
        p.UpdatedAt = DateTime.UtcNow;
        if (await SaveAsync(p) is { } conflict) return conflict;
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
        var changed = Copy(p);
        changed.Name = request.Name;
        changed.Type = request.Type;
        changed.BaseUrl = request.BaseUrl;
        changed.Config = config;
        if (request.Settings is not null)
            changed.Settings = CliSettingsJson.Stored(request.Type, request.Settings);
        if (await OtherTypesSettingsAsync(p, changed, settingsSent: request.Settings is not null) is { } leftOver)
            return Refused(leftOver);
        var renamed = await RenameOpenCodeProviderAsync(p, changed);
        if ((SettingsProblem(changed.Type, changed.Settings) ?? await BrokenAgentAsync(changed)) is { } broken)
            return Refused(broken);
        foreach (var (agent, settings) in renamed)
            agent.Settings = settings;
        p.Name = request.Name;
        p.Type = request.Type;
        p.BaseUrl = request.BaseUrl;
        p.Settings = changed.Settings;
        if (!string.IsNullOrEmpty(request.ApiKey)) p.ApiKey = request.ApiKey;
        p.Parallelism = request.Parallelism;
        p.Config = config;
        // Saving the settings is what answers a value the update could not convert.
        if (request.Settings is not null) LegacySettingsConversion.Answered(p);
        p.UpdatedAt = DateTime.UtcNow;
        if (await SaveAsync(p) is { } conflict) return conflict;
        // If the type was changed to a managed agent, make sure it is installed.
        _agentProvisioner.EnsureInstalledForProviderType(p.Type);
        return Ok(ToResponse(p));
    }

    // A rename writes the provider's agents too, so the row that is gone or moved can be one of theirs.
    private async Task<ConflictObjectResult?> SaveAsync(AiProvider provider)
    {
        try
        {
            await _providerStore.UpdateAiProviderAsync(provider);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { error = "The provider or one of its agents was moved or deleted at the same time. Reload and try again." });
        }
    }

    private static AiProvider Copy(AiProvider p)
        => new() { Id = p.Id, Name = p.Name, Type = p.Type, BaseUrl = p.BaseUrl, Config = p.Config, Settings = p.Settings };

    // The settings are one CLI's own, under its names: another would ignore them or read them as something else.
    private async Task<SettingProblem?> OtherTypesSettingsAsync(AiProvider stored, AiProvider changed, bool settingsSent)
    {
        if (string.Equals(stored.Type, changed.Type, StringComparison.OrdinalIgnoreCase)) return null;
        var agents = await _providerStore.GetAiAgentsOfProviderAsync(stored.Id);
        // Sending the provider's settings answers what it has not converted; what is left would be converted as the new type's.
        var waiting = agents
            .Where(a => LegacySettingsConversion.Problem(a) is not null)
            .Select(a => $"agent '{a.Name}'")
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!settingsSent && LegacySettingsConversion.Problem(stored) is not null) waiting.Insert(0, "the provider");
        if (waiting.Count > 0)
            return new("type", $"The type cannot change from {stored.Type} to {changed.Type} while settings from before the update are not converted: save or dismiss the message of {string.Join(", ", waiting)}, then change the type.");
        var holders = agents
            .Where(a => AiAgentSettings.Own(a.Settings) is not null)
            .Select(a => $"agent '{a.Name}'")
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (changed.Settings is not null) holders.Insert(0, "the provider");
        return holders.Count == 0
            ? null
            : new("type", $"The type cannot change from {stored.Type} to {changed.Type} while there are settings written for {stored.Type}: empty the settings JSON of {string.Join(", ", holders)}, then change the type and add the settings of {changed.Type}.");
    }

    private static bool IsOpenCodeKept(AiProvider stored, AiProvider changed)
        => string.Equals(changed.Type, "opencode", StringComparison.OrdinalIgnoreCase) && string.Equals(stored.Type, changed.Type, StringComparison.OrdinalIgnoreCase);

    // OpenCode names a model by an id made from the provider's name, so a rename rewrites what refers to the old one.
    private async Task<IReadOnlyList<(AiAgent Agent, string? Settings)>> RenameOpenCodeProviderAsync(AiProvider stored, AiProvider changed)
    {
        if (!IsOpenCodeKept(stored, changed))
            return [];
        var (from, to) = (CliSettingsJson.ModelProvider(stored)!, CliSettingsJson.ModelProvider(changed)!);
        if (from == to) return [];
        string? Renamed(string? settings)
            => CliSettingsJson.TryParse(settings) is { } parsed
                ? CliSettingsJson.Serialize(CliSettingsJson.RenameOpenCodeProvider(parsed, from, to))
                : settings;
        changed.Settings = Renamed(changed.Settings);
        return (await _providerStore.GetAiAgentsOfProviderAsync(stored.Id)).Select(agent => (agent, Renamed(agent.Settings))).ToList();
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
