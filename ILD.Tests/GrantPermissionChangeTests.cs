using ILD.Core.Services.Implementations;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.EntityFrameworkCore;

namespace ILD.Tests;

/// <summary>A grant's permissions are changed field by field inside one transaction, so two changes made together both land.</summary>
public sealed class GrantPermissionChangeTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Two_changes_to_different_permissions_made_together_both_land()
    {
        var grant = new ExternalAgentGrant
        {
            Id = Guid.NewGuid(), Name = "ext", TokenHash = Guid.NewGuid().ToString(), CreatedBy = "ada", CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(1), Permissions = ActorPermissions.AllOff(),
        };
        _db.Context.ExternalAgentGrants.Add(grant);
        await _db.Context.SaveChangesAsync(Ct);

        for (var round = 0; round < 25; round++)
        {
            var control = round % 2 == 0 ? ActorPermissionState.Allow : ActorPermissionState.Off;
            var answer = round % 2 == 0 ? ActorPermissionState.Off : ActorPermissionState.Allow;
            await using var first = _db.OnOwnConnection();
            await using var second = _db.OnOwnConnection();

            await Task.WhenAll(
                Task.Run(() => new ExternalAgentGrantService(first).ChangePermissionsAsync(grant.Id, new ActorPermissionsPatch(ManageRuns: control), null, null, "ada", Ct), Ct),
                Task.Run(() => new ExternalAgentGrantService(second).ChangePermissionsAsync(grant.Id, new ActorPermissionsPatch(EditWorkItems: answer), null, null, "ada", Ct), Ct));

            await using var read = _db.OnOwnConnection();
            var stored = (await read.ExternalAgentGrants.AsNoTracking().SingleAsync(g => g.Id == grant.Id, Ct)).Permissions;
            Assert.Equal((control, answer), (stored.ManageRuns, stored.EditWorkItems));
        }
    }
}
