using System.Text;
using ILD.Data.Entities;
using ILD.Core.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Controllers;

[ApiController]
[Route("api/v1/webhooks")]
// The caller is a git host, which proves itself with the webhook secret of one of its providers and with nothing else:
// a token of ILD's own in a forge's webhook settings would be an operator's session, readable there and in every proxy log.
[AllowAnonymous]
public class WebhooksController : ControllerBase
{
    private readonly IPrSyncService _prSync;
    private readonly AppDbContext _db;
    private readonly IReadOnlyDictionary<string, IRemoteGitProviderAdapter> _adapters;

    public WebhooksController(IPrSyncService prSync, AppDbContext db, IEnumerable<IRemoteGitProviderAdapter> adapters)
    {
        _prSync = prSync;
        _db = db;
        _adapters = adapters.ToDictionary(a => a.WebhookRouteSegment, StringComparer.OrdinalIgnoreCase);
    }

    [HttpPost("forgejo")]
    public Task<IActionResult> Forgejo()
        => HandleAsync("forgejo");

    [HttpPost("github")]
    public Task<IActionResult> GitHub()
        => HandleAsync("github");

    [HttpPost("azuredevops")]
    public Task<IActionResult> AzureDevOps()
        => HandleAsync("azuredevops");

    private async Task<IActionResult> HandleAsync(string routeSegment)
    {
        if (!_adapters.TryGetValue(routeSegment, out var adapter))
            return NotFound();

        Request.EnableBuffering();
        using var reader = new StreamReader(Request.Body, Encoding.UTF8, leaveOpen: true);
        var body = await reader.ReadToEndAsync();
        Request.Body.Position = 0;

        var headers = Request.Headers.ToDictionary(
            header => header.Key,
            header => header.Value.ToString(),
            StringComparer.OrdinalIgnoreCase);

        var providers = await _db.RemoteProviders.AsNoTracking()
            .Where(p => p.Type == adapter.ProviderType && p.WebhookSecret != null && p.WebhookSecret != "")
            .Select(p => new { p.Id, p.WebhookSecret })
            .ToListAsync();

        var signedBy = providers
            .Where(p => adapter.VerifyWebhookSignature(body, headers, p.WebhookSecret!))
            .Select(p => p.Id)
            .ToList();
        if (signedBy.Count == 0)
            return Unauthorized();

        var payload = adapter.ParseWebhookPayload(body, headers);
        if (payload == null)
            return Ok();

        await _prSync.HandleWebhookAsync(payload, signedBy);
        return Ok();
    }
}
