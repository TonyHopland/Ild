using ILD.Core.Services.Implementations;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests;

/// <summary>A <see cref="WorkItemPermissionCutoff"/> over a test database's settings, recorded at a moment the test picks.</summary>
public static class TestPermissionCutoff
{
    public static WorkItemPermissionCutoff At(TestDb db, DateTime cutoff)
    {
        var scopes = new ServiceCollection().AddSingleton(db.Settings).AddSingleton(db.Providers).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new WorkItemPermissionCutoff(scopes, new FixedClock(cutoff));
    }

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(now, DateTimeKind.Utc));
    }
}
