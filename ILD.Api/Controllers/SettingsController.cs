using System.ComponentModel.DataAnnotations;
using ILD.Core.Services.Attachments;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Migrations;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

/// <summary>
/// Runtime-configurable key/value settings (e.g. scheduler max concurrent,
/// paused flag). Keys are validated against an allow-list so the surface is
/// auditable and typo-resistant.
/// </summary>
[ApiController]
[Route("api/v1/settings")]
public class SettingsController : ControllerBase
{
    private readonly IAppSettingStore _store;
    private readonly IWorkItemNotifier _notifier;
    private readonly IWorkItemScheduler _scheduler;
    private readonly ISchedulerSettingsService _schedulerSettings;
    private readonly ILD.Core.Services.Remote.IPrStatusPoller _prPoller;
    private readonly NetworkPolicyEdits _networkEdits;
    private readonly AttachmentLimits _attachmentLimits;
    private readonly IRunHostOperator _runHost;
    private readonly IWorkItemClaims _claims;

    /// <summary>Only read: why this ILD takes no new work from its WorkItem Server. Left out when it does.</summary>
    private const string SchedulerProblem = "scheduler.problem";

    private static readonly HashSet<string> KnownKeys = new(StringComparer.Ordinal)
    {
        AppSettingKeys.SchedulerMaxConcurrent,
        AppSettingKeys.SchedulerIsPaused,
        AppSettingKeys.RunRetentionDays,
        AppSettingKeys.PrHeartbeatSeconds,
        AppSettingKeys.MaxAiTraversals,
        AppSettingKeys.ThrottleAutoResume,
        AppSettingKeys.ThrottleRetryDelayMinutes,
        AppSettingKeys.ThrottleMaxRetries,
        AppSettingKeys.SessionIdleDays,
        AppSettingKeys.SessionMaxDays,
        AppSettingKeys.NetworkMode,
        AppSettingKeys.NetworkLogRetentionDays,
        AppSettingKeys.ChatSmartTitles,
        AppSettingKeys.ChatTitleProviderTag,
        AppSettingKeys.ChatTitleMaxAttempts,
        AppSettingKeys.ChatAutoDeleteInactive,
        AppSettingKeys.ChatAutoDeleteInactiveDays,
        AppSettingKeys.GlobalVariableMaxLength,
        AppSettingKeys.AgentInstructionsCreateWorkItem,
        AppSettingKeys.AgentInstructionsUpdateWorkItem,
        AppSettingKeys.AgentInstructionsComment,
        AppSettingKeys.AgentInstructionsChatTitle,
        AppSettingKeys.ToolsAutoUpdate,
        AppSettingKeys.ToolsWaitDays,
        AppSettingKeys.AgentsAutoUpdate,
        AppSettingKeys.AgentsWaitDays,
        AppSettingKeys.LanguagesWaitDays,
        AppSettingKeys.ToolsUnusedDays,
    };

    private readonly ToolSettings _toolSettings;
    private readonly AutoInstallForecast _forecast;

    public SettingsController(
        IAppSettingStore store,
        IWorkItemNotifier notifier,
        IWorkItemScheduler scheduler,
        ISchedulerSettingsService schedulerSettings,
        ILD.Core.Services.Remote.IPrStatusPoller prPoller,
        NetworkPolicyEdits networkEdits,
        AttachmentLimits attachmentLimits,
        IRunHostOperator runHost,
        IWorkItemClaims claims,
        ToolSettings toolSettings,
        AutoInstallForecast forecast)
    {
        _toolSettings = toolSettings;
        _forecast = forecast;
        _store = store;
        _notifier = notifier;
        _scheduler = scheduler;
        _schedulerSettings = schedulerSettings;
        _prPoller = prPoller;
        _networkEdits = networkEdits;
        _attachmentLimits = attachmentLimits;
        _runHost = runHost;
        _claims = claims;
    }

    public sealed class UpdateSettingRequest
    {
        // Missing is refused here; empty gets through to the per-key check, where it
        // clears the title provider tag and the agent instructions and every other key refuses it.
        [Required(AllowEmptyStrings = true)]
        public string? Value { get; set; }
    }

    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        var all = await _store.GetAllAsync(ct);
        // Always return the canonical keys (with defaults if missing) so the
        // frontend never has to special-case absence.
        var map = all.Where(s => KnownKeys.Contains(s.Key))
            .ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal);
        if (!map.ContainsKey(AppSettingKeys.SchedulerMaxConcurrent))
            map[AppSettingKeys.SchedulerMaxConcurrent] = AppSettingKeys.DefaultMaxConcurrent.ToString();
        if (!map.ContainsKey(AppSettingKeys.SchedulerIsPaused))
            map[AppSettingKeys.SchedulerIsPaused] = AppSettingKeys.DefaultIsPaused.ToString().ToLowerInvariant();
        if (!map.ContainsKey(AppSettingKeys.RunRetentionDays))
            map[AppSettingKeys.RunRetentionDays] = AppSettingKeys.DefaultRunRetentionDays.ToString();
        if (!map.ContainsKey(AppSettingKeys.PrHeartbeatSeconds))
            map[AppSettingKeys.PrHeartbeatSeconds] = AppSettingKeys.DefaultPrHeartbeatSeconds.ToString();
        if (!map.ContainsKey(AppSettingKeys.MaxAiTraversals))
            map[AppSettingKeys.MaxAiTraversals] = AppSettingKeys.DefaultMaxAiTraversals.ToString();
        if (!map.ContainsKey(AppSettingKeys.ThrottleAutoResume))
            map[AppSettingKeys.ThrottleAutoResume] = AppSettingKeys.DefaultThrottleAutoResume.ToString().ToLowerInvariant();
        if (!map.ContainsKey(AppSettingKeys.ThrottleRetryDelayMinutes))
            map[AppSettingKeys.ThrottleRetryDelayMinutes] = AppSettingKeys.DefaultThrottleRetryDelayMinutes.ToString();
        if (!map.ContainsKey(AppSettingKeys.ThrottleMaxRetries))
            map[AppSettingKeys.ThrottleMaxRetries] = AppSettingKeys.DefaultThrottleMaxRetries.ToString();
        if (!map.ContainsKey(AppSettingKeys.SessionIdleDays))
            map[AppSettingKeys.SessionIdleDays] = AppSettingKeys.DefaultSessionIdleDays.ToString();
        if (!map.ContainsKey(AppSettingKeys.SessionMaxDays))
            map[AppSettingKeys.SessionMaxDays] = AppSettingKeys.DefaultSessionMaxDays.ToString();
        if (!map.ContainsKey(AppSettingKeys.NetworkMode))
            map[AppSettingKeys.NetworkMode] = AppSettingKeys.DefaultNetworkMode;
        if (!map.ContainsKey(AppSettingKeys.NetworkLogRetentionDays))
            map[AppSettingKeys.NetworkLogRetentionDays] = AppSettingKeys.DefaultNetworkLogRetentionDays.ToString();
        if (!map.ContainsKey(AppSettingKeys.ChatSmartTitles))
            map[AppSettingKeys.ChatSmartTitles] = AppSettingKeys.DefaultChatSmartTitles.ToString().ToLowerInvariant();
        if (!map.ContainsKey(AppSettingKeys.ChatTitleProviderTag))
            map[AppSettingKeys.ChatTitleProviderTag] = AppSettingKeys.DefaultChatTitleProviderTag;
        if (!map.ContainsKey(AppSettingKeys.ChatTitleMaxAttempts))
            map[AppSettingKeys.ChatTitleMaxAttempts] = AppSettingKeys.DefaultChatTitleMaxAttempts.ToString();
        if (!map.ContainsKey(AppSettingKeys.ChatAutoDeleteInactive))
            map[AppSettingKeys.ChatAutoDeleteInactive] = AppSettingKeys.DefaultChatAutoDeleteInactive.ToString().ToLowerInvariant();
        if (!map.ContainsKey(AppSettingKeys.ChatAutoDeleteInactiveDays))
            map[AppSettingKeys.ChatAutoDeleteInactiveDays] = AppSettingKeys.DefaultChatAutoDeleteInactiveDays.ToString();
        if (!map.ContainsKey(AppSettingKeys.GlobalVariableMaxLength))
            map[AppSettingKeys.GlobalVariableMaxLength] = AppSettingKeys.DefaultGlobalVariableMaxLength.ToString();
        if (!map.ContainsKey(AppSettingKeys.AgentInstructionsCreateWorkItem))
            map[AppSettingKeys.AgentInstructionsCreateWorkItem] = string.Empty;
        if (!map.ContainsKey(AppSettingKeys.AgentInstructionsUpdateWorkItem))
            map[AppSettingKeys.AgentInstructionsUpdateWorkItem] = string.Empty;
        if (!map.ContainsKey(AppSettingKeys.AgentInstructionsComment))
            map[AppSettingKeys.AgentInstructionsComment] = string.Empty;
        if (!map.ContainsKey(AppSettingKeys.AgentInstructionsChatTitle))
            map[AppSettingKeys.AgentInstructionsChatTitle] = string.Empty;
        foreach (var key in ToolSettings.Keys)
            map.TryAdd(key, DefaultFor(key));
        if (_claims.ServerProblem is { } problem)
            map[SchedulerProblem] = problem;
        return Ok(map.Select(kv => new { key = kv.Key, value = kv.Value }));
    }

    /// <summary>
    /// The attachment limits a client has to enforce before it starts uploading.
    /// Read-only and not part of <see cref="KnownKeys"/>: they come from the
    /// environment of both containers, not from the settings store, so there is
    /// nothing here to write.
    /// </summary>
    [HttpGet("attachments")]
    public IActionResult GetAttachmentLimits() => Ok(new
    {
        maxBytesPerFile = _attachmentLimits.MaxBytesPerFile,
        maxFilesPerRequest = _attachmentLimits.MaxFilesPerRequest,
        maxTotalBytesPerWorkItem = _attachmentLimits.MaxTotalBytesPerWorkItem,
    });

    /// <summary>
    /// Where loop runs execute (<see cref="RunHostOptions.Detect"/>), and a warning when that is set up in a way the operator should fix,
    /// such as a container socket that is root on the machine. Read-only: the host follows from how ILD runs, and the
    /// warning is absent whenever the engine cannot say.
    /// </summary>
    [HttpGet("run-host")]
    public async Task<IActionResult> GetRunHost(CancellationToken ct) => Ok(new
    {
        kind = _runHost.Kind.ToString().ToLowerInvariant(),
        warning = await _runHost.WarningAsync(ct),
    });

    public sealed class CommitIdentityRequest
    {
        public string? Name { get; set; }

        public string? Email { get; set; }
    }

    /// <summary>What runs commit under: the saved pair, empty when none is, and the one used instead.</summary>
    [HttpGet("commit-identity")]
    public async Task<IActionResult> GetCommitIdentity([FromServices] IConfiguration configuration, CancellationToken ct)
        => Ok(CommitIdentityResponse(CommitIdentity.Parse((await _store.GetByKeyAsync(AppSettingKeys.CommitIdentity, ct))?.Value), configuration));

    /// <summary>Saves the pair, or clears it when both are empty. Not one of <see cref="KnownKeys"/>, as the two are validated together.</summary>
    [HttpPut("commit-identity")]
    public async Task<IActionResult> PutCommitIdentity([FromBody] CommitIdentityRequest request, [FromServices] IConfiguration configuration, CancellationToken ct)
    {
        if (!CommitIdentity.TryRead(request.Name, request.Email, out var identity, out var error)) return BadRequest(new { error });
        await _store.UpsertAsync(AppSettingKeys.CommitIdentity, identity?.ToString() ?? string.Empty, ct);
        return Ok(CommitIdentityResponse(identity, configuration));
    }

    private static object CommitIdentityResponse(CommitIdentity? saved, IConfiguration configuration)
    {
        var fallback = GitIdentity.From(name => configuration[name]);
        return new
        {
            name = saved?.Name ?? string.Empty,
            email = saved?.Email ?? string.Empty,
            fallback = new { name = fallback["GIT_AUTHOR_NAME"], email = fallback["GIT_AUTHOR_EMAIL"] },
        };
    }

    [HttpGet("{key}")]
    public async Task<IActionResult> Get(string key, CancellationToken ct)
    {
        if (!KnownKeys.Contains(key)) return NotFound();
        var setting = await _store.GetByKeyAsync(key, ct);
        var value = setting?.Value ?? DefaultFor(key);
        return Ok(new { key, value });
    }

    [HttpPut("{key}")]
    public async Task<IActionResult> Put(string key, [FromBody] UpdateSettingRequest request, CancellationToken ct)
    {
        if (!KnownKeys.Contains(key)) return NotFound(new { error = $"Unknown setting key '{key}'" });
        if (request.Value is not { } sent) return BadRequest(new { error = "A value is required." });
        if (!TryCanonicalize(key, sent, out var value, out var error)) return BadRequest(new { error });

        // The network mode is stored by the network policy module, which also tells the proxy: it judges the agent's next connection
        // by the new mode and re-judges the tunnels already open under the old one.
        if (key == AppSettingKeys.NetworkMode) await _networkEdits.SetModeAsync(value, ct);
        else await _store.UpsertAsync(key, value, ct);

        // Settings drive scheduler behaviour: wake it so the change takes
        // effect immediately and broadcast so the UI can sync.
        if (key == AppSettingKeys.SchedulerIsPaused || key == AppSettingKeys.SchedulerMaxConcurrent)
        {
            _scheduler.Pulse();
            var isPaused = await _schedulerSettings.GetIsPausedAsync(ct);
            var max = await _schedulerSettings.GetMaxConcurrentAsync(ct);
            await _notifier.SchedulerStateChangedAsync(isPaused, max);
        }
        else if (key is AppSettingKeys.AgentsAutoUpdate or AppSettingKeys.AgentsWaitDays)
        {
            // What was foretold under the old setting no longer holds; the next check tells it again.
            _forecast.ClearAll();
        }
        else if (key == AppSettingKeys.PrHeartbeatSeconds)
        {
            // Wake the poller so a shortened heartbeat takes effect now rather
            // than after the previous (possibly long) interval elapses.
            _prPoller.Pulse();
        }

        return Ok(new { key, value });
    }

    private string DefaultFor(string key) => ToolSettings.Keys.Contains(key) ? _toolSettings.Value(key, new SavedToolSettings()) : key switch
    {
        AppSettingKeys.SchedulerMaxConcurrent => AppSettingKeys.DefaultMaxConcurrent.ToString(),
        AppSettingKeys.SchedulerIsPaused => AppSettingKeys.DefaultIsPaused.ToString().ToLowerInvariant(),
        AppSettingKeys.RunRetentionDays => AppSettingKeys.DefaultRunRetentionDays.ToString(),
        AppSettingKeys.PrHeartbeatSeconds => AppSettingKeys.DefaultPrHeartbeatSeconds.ToString(),
        AppSettingKeys.MaxAiTraversals => AppSettingKeys.DefaultMaxAiTraversals.ToString(),
        AppSettingKeys.ThrottleAutoResume => AppSettingKeys.DefaultThrottleAutoResume.ToString().ToLowerInvariant(),
        AppSettingKeys.ThrottleRetryDelayMinutes => AppSettingKeys.DefaultThrottleRetryDelayMinutes.ToString(),
        AppSettingKeys.ThrottleMaxRetries => AppSettingKeys.DefaultThrottleMaxRetries.ToString(),
        AppSettingKeys.SessionIdleDays => AppSettingKeys.DefaultSessionIdleDays.ToString(),
        AppSettingKeys.SessionMaxDays => AppSettingKeys.DefaultSessionMaxDays.ToString(),
        AppSettingKeys.NetworkMode => AppSettingKeys.DefaultNetworkMode,
        AppSettingKeys.NetworkLogRetentionDays => AppSettingKeys.DefaultNetworkLogRetentionDays.ToString(),
        AppSettingKeys.ChatSmartTitles => AppSettingKeys.DefaultChatSmartTitles.ToString().ToLowerInvariant(),
        AppSettingKeys.ChatTitleProviderTag => AppSettingKeys.DefaultChatTitleProviderTag,
        AppSettingKeys.ChatTitleMaxAttempts => AppSettingKeys.DefaultChatTitleMaxAttempts.ToString(),
        AppSettingKeys.ChatAutoDeleteInactive => AppSettingKeys.DefaultChatAutoDeleteInactive.ToString().ToLowerInvariant(),
        AppSettingKeys.ChatAutoDeleteInactiveDays => AppSettingKeys.DefaultChatAutoDeleteInactiveDays.ToString(),
        AppSettingKeys.GlobalVariableMaxLength => AppSettingKeys.DefaultGlobalVariableMaxLength.ToString(),
        _ => string.Empty,
    };

    /// <summary>
    /// Validates a value and hands back the form to persist. The boolean
    /// settings are stored as "true"/"false": <c>bool.TryParse</c> also accepts
    /// padding and any casing, which readers comparing against the literal
    /// would not.
    /// </summary>
    private static bool TryCanonicalize(string key, string value, out string canonical, out string error)
    {
        canonical = value;
        switch (key)
        {
            case AppSettingKeys.SchedulerMaxConcurrent:
                if (!int.TryParse(value, out var n) || n < 1 || n > 1000)
                {
                    error = $"'Max concurrent running work items' ({key}) must be an integer between 1 and 1000";
                    return false;
                }
                break;
            case AppSettingKeys.SchedulerIsPaused:
                if (!bool.TryParse(value, out var paused))
                {
                    error = $"'Scheduler paused' ({key}) must be 'true' or 'false'";
                    return false;
                }
                canonical = paused ? "true" : "false";
                break;
            case AppSettingKeys.RunRetentionDays:
                if (!int.TryParse(value, out var days) || days < 0 || days > 3650)
                {
                    error = $"'Keep finished runs for' ({key}) must be an integer between 0 (delete at the next cleanup) and 3650";
                    return false;
                }
                break;
            case AppSettingKeys.PrHeartbeatSeconds:
                if (!int.TryParse(value, out var secs) || secs < 5 || secs > 3600)
                {
                    error = $"'Poll PR state every' ({key}) must be an integer between 5 and 3600";
                    return false;
                }
                break;
            case AppSettingKeys.MaxAiTraversals:
                if (!int.TryParse(value, out var aiSteps) || aiSteps < 1 || aiSteps > 1000)
                {
                    error = $"'Max AI steps without a person answering' ({key}) must be an integer between 1 and 1000";
                    return false;
                }
                break;
            case AppSettingKeys.ThrottleAutoResume:
                if (!bool.TryParse(value, out var autoResume))
                {
                    error = $"'Resume throttled runs automatically' ({key}) must be 'true' or 'false'";
                    return false;
                }
                canonical = autoResume ? "true" : "false";
                break;
            case AppSettingKeys.ThrottleRetryDelayMinutes:
                if (!int.TryParse(value, out var retryMins) || retryMins < 1 || retryMins > 1440)
                {
                    error = $"'Wait between attempts' ({key}) must be an integer between 1 and 1440 (24 hours)";
                    return false;
                }
                break;
            case AppSettingKeys.ThrottleMaxRetries:
                if (!int.TryParse(value, out var retries) || retries < 1 || retries > 100)
                {
                    error = $"'Attempts before asking you' ({key}) must be an integer between 1 and 100";
                    return false;
                }
                break;
            case AppSettingKeys.SessionIdleDays:
                if (!int.TryParse(value, out var idle) || idle < 0 || idle > 3650)
                {
                    error = $"'Sign out after inactivity' ({key}) must be an integer between 0 (never) and 3650";
                    return false;
                }
                break;
            case AppSettingKeys.SessionMaxDays:
                if (!int.TryParse(value, out var maxDays) || maxDays < 0 || maxDays > 3650)
                {
                    error = $"'Sign out after, however active' ({key}) must be an integer between 0 (never) and 3650";
                    return false;
                }
                break;
            case AppSettingKeys.NetworkMode:
                if (!EgressRules.TryParseMode(value, out _))
                {
                    error = $"'Network mode' ({key}) must be 'off', 'monitor', 'whitelist' or 'blacklist'";
                    return false;
                }
                break;
            case AppSettingKeys.NetworkLogRetentionDays:
                if (!int.TryParse(value, out var logDays) || logDays < 0 || logDays > AppSettingKeys.MaxNetworkLogRetentionDays)
                {
                    error = $"'Delete log entries after' ({key}) must be an integer between 0 (never) and {AppSettingKeys.MaxNetworkLogRetentionDays}";
                    return false;
                }
                break;
            case AppSettingKeys.ChatSmartTitles:
                if (!bool.TryParse(value, out var smartTitles))
                {
                    error = $"'Smart chat titles' ({key}) must be 'true' or 'false'";
                    return false;
                }
                canonical = smartTitles ? "true" : "false";
                break;
            case AppSettingKeys.ChatTitleMaxAttempts:
                if (!int.TryParse(value, out var attempts) || attempts < 1 || attempts > AppSettingKeys.MaxChatTitleMaxAttempts)
                {
                    error = $"'Stop trying after (messages)' ({key}) must be an integer between 1 and {AppSettingKeys.MaxChatTitleMaxAttempts}";
                    return false;
                }
                break;
            case AppSettingKeys.ChatAutoDeleteInactive:
                if (!bool.TryParse(value, out var autoDelete))
                {
                    error = $"'Delete inactive chats' ({key}) must be 'true' or 'false'";
                    return false;
                }
                canonical = autoDelete ? "true" : "false";
                break;
            case AppSettingKeys.ChatAutoDeleteInactiveDays:
                if (!int.TryParse(value, out var inactiveDays) || inactiveDays < 1 || inactiveDays > AppSettingKeys.MaxChatAutoDeleteInactiveDays)
                {
                    error = $"'Delete chats inactive for' ({key}) must be an integer between 1 and {AppSettingKeys.MaxChatAutoDeleteInactiveDays}";
                    return false;
                }
                break;
            case AppSettingKeys.GlobalVariableMaxLength:
                if (!int.TryParse(value, out var maxLength) || maxLength < 1 || maxLength > AppSettingKeys.MaxGlobalVariableMaxLength)
                {
                    error = $"'Longest global variable value' ({key}) must be an integer between 1 and {AppSettingKeys.MaxGlobalVariableMaxLength}";
                    return false;
                }
                break;
            case AppSettingKeys.ChatTitleProviderTag:
                canonical = value.Trim();
                if (AiAgentTag.Problem(canonical) is { } tagProblem)
                {
                    error = $"The agent tag for chat titles ({key}) {tagProblem}";
                    return false;
                }
                break;
            case AppSettingKeys.ToolsAutoUpdate:
            case AppSettingKeys.AgentsAutoUpdate:
                if (!bool.TryParse(value, out var autoUpdate))
                {
                    error = $"'Update automatically' ({key}) must be 'true' or 'false'";
                    return false;
                }
                canonical = autoUpdate ? "true" : "false";
                break;
            case AppSettingKeys.ToolsWaitDays:
            case AppSettingKeys.AgentsWaitDays:
            case AppSettingKeys.LanguagesWaitDays:
                return TryCanonicalizeDays("Wait before installing a new release", key, value, AppSettingKeys.MaxToolWaitDays, "", out canonical, out error);
            case AppSettingKeys.ToolsUnusedDays:
                return TryCanonicalizeDays("Remove what has not been used for", key, value, AppSettingKeys.MaxToolsUnusedDays, " (never)", out canonical, out error);
            case AppSettingKeys.AgentInstructionsCreateWorkItem:
            case AppSettingKeys.AgentInstructionsUpdateWorkItem:
            case AppSettingKeys.AgentInstructionsComment:
            case AppSettingKeys.AgentInstructionsChatTitle:
                canonical = value.Trim();
                if (canonical.Length > AppSettingKeys.MaxAgentInstructionsLength)
                {
                    error = $"Agent instructions ({key}) must be at most {AppSettingKeys.MaxAgentInstructionsLength} characters";
                    return false;
                }
                break;
        }
        error = string.Empty;
        return true;
    }

    private static bool TryCanonicalizeDays(string name, string key, string value, int max, string never, out string canonical, out string error)
    {
        var ok = int.TryParse(value, out var days) && days >= 0 && days <= max;
        canonical = ok ? days.ToString(System.Globalization.CultureInfo.InvariantCulture) : value;
        error = ok ? string.Empty : $"'{name}' ({key}) must be an integer between 0{never} and {max}";
        return ok;
    }
}
