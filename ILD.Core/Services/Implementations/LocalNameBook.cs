using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace ILD.Core.Services.Implementations;

public sealed class LocalNameBook(AppDbContext db) : ILocalNameBook
{
    public async Task<LocalNames> ReadAsync(CancellationToken ct = default)
        => new(
            await db.LoopTemplates.AsNoTracking().Where(t => !t.IsArchived).Select(t => new LocalName(t.Id, t.Name)).ToListAsync(ct),
            await db.AiAgents.AsNoTracking().Select(a => new LocalName(a.Id, a.Name)).ToListAsync(ct));
}
