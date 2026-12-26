using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace ILD.Core.Services.Implementations;

public sealed class RepositoryAddressBook(AppDbContext db) : IRepositoryAddressBook
{
    public async Task<RepositoryAddresses> ReadAsync(CancellationToken ct = default)
    {
        var repositories = await db.Repositories.AsNoTracking()
            .Select(r => new { r.Id, r.CloneUrl, r.OtherAddresses })
            .ToListAsync(ct);
        return new RepositoryAddresses(repositories.Select(r => (r.Id, r.CloneUrl, (IReadOnlyList<string>)r.OtherAddresses)));
    }
}
