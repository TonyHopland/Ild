using System.Data;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ILD.Api.Controllers;

public class AgentRepositoriesController : AgentControllerBase
{
    private readonly AppDbContext _db;

    public AgentRepositoriesController(
        IWorkItemManager workItems,
        ILoopRunStore runs,
        AppDbContext db,
        IAgentSessionResolver sessions,
        IActorPolicy actors)
        : base(workItems, runs, sessions, actors)
    {
        _db = db;
    }

    [HttpGet("repositories")]
    public async Task<IActionResult> ListRepositories([FromQuery] int skip = 0, [FromQuery] int take = 100)
    {
        if (skip < 0) skip = 0;
        if (take <= 0) take = 100;
        if (take > 500) take = 500;
        var repos = await _db.Repositories.AsNoTracking()
            .OrderBy(r => r.Name)
            .Skip(skip).Take(take)
            .Select(r => new
            {
                id = r.Id,
                name = r.Name,
                cloneUrl = r.CloneUrl,
                defaultBranch = r.DefaultBranch,
                defaultIntakeStatus = r.DefaultIntakeStatus.ToString(),
            })
            .ToListAsync();
        // Stripped after the query: a clone URL may carry credentials an agent must not read.
        return Ok(repos.Select(r => new { r.id, r.name, cloneUrl = RepositoryManager.WithoutUserInfo(r.cloneUrl), r.defaultBranch, r.defaultIntakeStatus }));
    }
}
