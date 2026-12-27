using System.ComponentModel.DataAnnotations;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace ILD.Api.Controllers;

/// <summary>
/// Global WorkItem server connection settings. Previously these lived on each
/// <see cref="ILD.Data.Entities.RemoteProvider"/>; they are now a single
/// app-wide configuration stored in the AppSettings table. The API key is
/// redacted on read, mirroring the RemoteProviders contract.
/// </summary>
[ApiController]
[Route("api/v1/workitemserver")]
public class WorkItemServerController : ControllerBase
{
    public const string RunsAreLive =
        "Runs are live, and their work items are on the server ILD uses now. Finish or cancel them before changing the address. "
        + "If you moved that server, enter its new address once it answers there.";

    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(10);

    private readonly IAppSettingStore _store;
    private readonly ILoopRunStore _runs;
    private readonly IWorkItemServerClient _server;
    private readonly ReadyClaimGate _claimGate;
    private readonly IOptionsMonitorCache<WorkItemSchedulerOptions> _options;
    private readonly IWorkItemScheduler _scheduler;
    private readonly BootstrapCredentials _instance;

    public WorkItemServerController(
        IAppSettingStore store, ILoopRunStore runs, IWorkItemServerClient server, ReadyClaimGate claimGate,
        IOptionsMonitorCache<WorkItemSchedulerOptions> options, IWorkItemScheduler scheduler, BootstrapCredentials instance)
    {
        _store = store;
        _runs = runs;
        _server = server;
        _claimGate = claimGate;
        _options = options;
        _scheduler = scheduler;
        _instance = instance;
    }

    public sealed class WorkItemServerConfigRequest
    {
        [Url]
        [StringLength(1024)]
        public string? Url { get; set; }

        [StringLength(1024)]
        public string? ApiKey { get; set; }

        [Range(1, 86400)]
        public int PollIntervalSeconds { get; set; } = AppSettingKeys.DefaultPollIntervalSeconds;

        [Range(1, 3600)]
        public int GraceIntervalSeconds { get; set; } = AppSettingKeys.DefaultGraceIntervalSeconds;
    }

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var url = (await _store.GetByKeyAsync(AppSettingKeys.WorkItemServerUrl, ct))?.Value;
        var apiKey = (await _store.GetByKeyAsync(AppSettingKeys.WorkItemServerApiKey, ct))?.Value;
        var pollRaw = (await _store.GetByKeyAsync(AppSettingKeys.WorkItemServerPollIntervalSeconds, ct))?.Value;
        var graceRaw = (await _store.GetByKeyAsync(AppSettingKeys.WorkItemServerGraceIntervalSeconds, ct))?.Value;

        return Ok(new
        {
            url = string.IsNullOrEmpty(url) ? null : url,
            apiKey = string.IsNullOrEmpty(apiKey) ? null : "***",
            hasApiKey = !string.IsNullOrEmpty(apiKey),
            pollIntervalSeconds = int.TryParse(pollRaw, out var p) ? p : AppSettingKeys.DefaultPollIntervalSeconds,
            graceIntervalSeconds = int.TryParse(graceRaw, out var g) ? g : AppSettingKeys.DefaultGraceIntervalSeconds,
        });
    }

    [HttpPut]
    public async Task<IActionResult> Put([FromBody] WorkItemServerConfigRequest request, CancellationToken ct)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var url = request.Url ?? string.Empty;
        // No pass claims an item while the address it claims from is being changed.
        using var turn = await _claimGate.EnterAsync(ct);
        var previous = (await _store.GetByKeyAsync(AppSettingKeys.WorkItemServerUrl, ct))?.Value ?? string.Empty;
        var moved = url.TrimEnd('/') != previous.TrimEnd('/');
        var known = (await _store.GetByKeyAsync(AppSettingKeys.WorkItemServerId, ct))?.Value;
        Guid? answered = null;
        if (moved)
        {
            answered = await ServerAtAsync(url, request.ApiKey, ct);
            // The same server at a new address says it is the one the runs are on.
            if (!string.IsNullOrEmpty(previous) && (answered is null || answered.ToString() != known) && (await _runs.GetActiveRunsAsync()).Count > 0)
                return Conflict(new { error = RunsAreLive });
        }

        await _store.UpsertAsync(AppSettingKeys.WorkItemServerUrl, url, ct);
        if (answered is { } server)
        {
            // What no server was known for belongs to the first one that says which it is.
            if (known is null) await _runs.SetRunsServerAsync(server);
            await _store.UpsertAsync(AppSettingKeys.WorkItemServerId, server.ToString(), ct);
            await _store.UpsertAsync(AppSettingKeys.WorkItemServerAnsweredUrl, url, ct);
        }
        else if (moved && known is not null)
        {
            // Which server is there is not known, so nothing recorded for the earlier one may count until one answers.
            await _store.UpsertAsync(AppSettingKeys.WorkItemServerId, Guid.NewGuid().ToString(), ct);
        }

        // Only overwrite the secret when a new value is supplied so the UI can
        // submit without re-entering it.
        if (!string.IsNullOrEmpty(request.ApiKey))
            await _store.UpsertAsync(AppSettingKeys.WorkItemServerApiKey, request.ApiKey, ct);

        await _store.UpsertAsync(
            AppSettingKeys.WorkItemServerPollIntervalSeconds,
            request.PollIntervalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ct);
        await _store.UpsertAsync(
            AppSettingKeys.WorkItemServerGraceIntervalSeconds,
            request.GraceIntervalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ct);

        // Everything reads the address anew from here on.
        _options.TryRemove(Options.DefaultName);
        _scheduler.Pulse();
        return await Get(ct);
    }

    /// <summary>Which server answers at <paramref name="url"/>, or null when none that says so does.</summary>
    private async Task<Guid?> ServerAtAsync(string url, string? apiKey, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(url)) return null;
        if (string.IsNullOrEmpty(apiKey))
            apiKey = (await _store.GetByKeyAsync(AppSettingKeys.WorkItemServerApiKey, ct))?.Value ?? string.Empty;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AnswerTimeout);
        try
        {
            var answer = await _server.HeartbeatAsync(new WorkItemServerOptions { BaseUrl = url, ApiKey = apiKey }, [],
                WorkItemActor.System(_instance.Username, "settings"), timeout.Token);
            return answer?.ServerId;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or System.Text.Json.JsonException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }
}
