using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
public class RemoteProvidersController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IRemoteProviderTypeCatalog _providerTypes;
    private readonly IConnectionTester _connectionTester;

    public RemoteProvidersController(AppDbContext db, IRemoteProviderTypeCatalog providerTypes, IConnectionTester connectionTester)
    {
        _db = db;
        _providerTypes = providerTypes;
        _connectionTester = connectionTester;
    }

    private static object ToResponse(ILD.Data.Entities.RemoteProvider p) => new
    {
        id = p.Id,
        name = p.Name,
        type = p.Type,
        baseUrl = p.Url,
        apiKey = string.IsNullOrEmpty(p.ApiKey) ? null : "***",
        hasApiKey = !string.IsNullOrEmpty(p.ApiKey),
        isDefault = p.IsDefault,
        commitName = p.CommitName,
        commitEmail = p.CommitEmail,
        createdAt = p.CreatedAt,
        updatedAt = p.UpdatedAt,
    };

    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] int skip = 0, [FromQuery] int take = 100)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;
        var items = await _db.RemoteProviders.AsNoTracking().OrderBy(p => p.Name).ThenBy(p => p.Id).Skip(skip).Take(take).ToListAsync();
        return Ok(items.Select(ToResponse));
    }

    [HttpGet("types")]
    public IActionResult GetTypes()
        => Ok(_providerTypes.GetAvailableTypes().Select(type => new { type }));

    [HttpGet("{id}")]
    public async Task<IActionResult> GetById(string id)
    {
        if (!Guid.TryParse(id, out var guid)) return BadRequest();
        var p = await _db.RemoteProviders.FindAsync(guid);
        return p == null ? NotFound() : Ok(ToResponse(p));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] RemoteProviderDto request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        if (!_providerTypes.IsSupported(request.Type))
            return BadRequest(new { error = $"Unsupported remote provider type '{request.Type}'." });

        if (!CommitIdentity.TryRead(request.CommitName, request.CommitEmail, out var identity, out var error))
            return BadRequest(new { error });

        var p = new ILD.Data.Entities.RemoteProvider
        {
            Id = Guid.NewGuid(),
            Name = request.Name,
            Type = request.Type,
            Url = request.BaseUrl,
            ApiKey = string.IsNullOrEmpty(request.ApiKey) ? null : request.ApiKey,
            IsDefault = request.IsDefault,
            CommitName = identity?.Name,
            CommitEmail = identity?.Email,
            CreatedAt = DateTime.UtcNow,
        };
        _db.RemoteProviders.Add(p);
        await _db.SaveChangesAsync();
        return CreatedAtAction(nameof(GetById), new { id = p.Id }, ToResponse(p));
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> Update(string id, [FromBody] RemoteProviderDto request)
    {
        if (!Guid.TryParse(id, out var guid)) return BadRequest();
        var p = await _db.RemoteProviders.FindAsync(guid);
        if (p == null) return NotFound();
        if (!_providerTypes.IsSupported(request.Type))
            return BadRequest(new { error = $"Unsupported remote provider type '{request.Type}'." });
        if (!CommitIdentity.TryRead(request.CommitName ?? p.CommitName, request.CommitEmail ?? p.CommitEmail, out var identity, out var error))
            return BadRequest(new { error });
        p.CommitName = identity?.Name;
        p.CommitEmail = identity?.Email;
        p.Name = request.Name;
        p.Type = request.Type;
        p.Url = request.BaseUrl;
        if (!string.IsNullOrEmpty(request.ApiKey)) p.ApiKey = request.ApiKey;
        p.IsDefault = request.IsDefault;
        p.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(ToResponse(p));
    }

    [HttpPost("{id}/test")]
    public async Task<IActionResult> Test(string id, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(id, out var guid)) return BadRequest();
        var p = await _db.RemoteProviders.AsNoTracking().FirstOrDefaultAsync(x => x.Id == guid, cancellationToken);
        if (p == null) return NotFound();
        return Ok(await _connectionTester.TestRemoteProviderAsync(p, cancellationToken));
    }
}
