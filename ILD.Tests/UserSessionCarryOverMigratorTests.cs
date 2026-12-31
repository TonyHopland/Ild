using ILD.Core.Services.Implementations;
using ILD.Data.Entities;
using ILD.Data.Migrations;
using ILD.Data.Security;
using Microsoft.EntityFrameworkCore;

namespace ILD.Tests;

/// <summary>
/// The carry-across that keeps the deploy from signing everybody out. The
/// current schema has no <c>Users.SessionToken</c>, so each test re-creates the
/// legacy column to stand in for a database that predates the sessions table.
/// </summary>
public class UserSessionCarryOverMigratorTests
{
    [Fact]
    public async Task An_existing_plaintext_token_keeps_working_after_the_carry_across()
    {
        using var db = new TestDb();
        var user = await SeedLegacyUserAsync(db, "legacy-token-from-the-old-column");

        var carried = await UserSessionCarryOverMigrator.CaptureAsync(db.Context, TestContext.Current.CancellationToken);
        var created = await UserSessionCarryOverMigrator.ApplyAsync(
            db.Context, carried, DateTime.UtcNow.AddDays(90), TestContext.Current.CancellationToken);

        Assert.Equal(1, created);

        var svc = new AuthService(db.Auth, db.Settings, new BootstrapCredentials(BootstrapCredentials.DefaultUsername, "secret"), new SessionConnections());
        Assert.NotNull(await svc.AuthenticateSessionAsync("legacy-token-from-the-old-column"));
        Assert.Equal(user.Username, (await svc.AuthenticateSessionAsync("legacy-token-from-the-old-column"))?.Username);
    }

    [Fact]
    public async Task The_carried_token_is_stored_hashed_not_in_plaintext()
    {
        using var db = new TestDb();
        await SeedLegacyUserAsync(db, "legacy-token");

        var carried = await UserSessionCarryOverMigrator.CaptureAsync(db.Context, TestContext.Current.CancellationToken);
        await UserSessionCarryOverMigrator.ApplyAsync(db.Context, carried, null, TestContext.Current.CancellationToken);

        var session = await db.Context.UserSessions.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(SessionTokenHasher.Hash("legacy-token"), session.TokenHash);
        Assert.DoesNotContain("legacy-token", session.TokenHash, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Applying_the_same_capture_twice_creates_one_session()
    {
        using var db = new TestDb();
        await SeedLegacyUserAsync(db, "legacy-token");

        var carried = await UserSessionCarryOverMigrator.CaptureAsync(db.Context, TestContext.Current.CancellationToken);
        Assert.Equal(1, await UserSessionCarryOverMigrator.ApplyAsync(db.Context, carried, null, TestContext.Current.CancellationToken));
        Assert.Equal(0, await UserSessionCarryOverMigrator.ApplyAsync(db.Context, carried, null, TestContext.Current.CancellationToken));
        Assert.Equal(1, await db.Context.UserSessions.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Capture_is_empty_when_the_legacy_column_is_gone()
    {
        using var db = new TestDb();
        await db.Auth.CreateUserAsync(new User
        {
            Id = Guid.NewGuid(),
            Username = "admin",
            PasswordHash = "x",
            CreatedAt = DateTime.UtcNow,
        });

        Assert.Empty(await UserSessionCarryOverMigrator.CaptureAsync(db.Context, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_user_with_no_token_carries_nothing_across()
    {
        using var db = new TestDb();
        await SeedLegacyUserAsync(db, sessionToken: null);

        var carried = await UserSessionCarryOverMigrator.CaptureAsync(db.Context, TestContext.Current.CancellationToken);

        Assert.Empty(carried);
        Assert.Equal(0, await UserSessionCarryOverMigrator.ApplyAsync(db.Context, carried, null, TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Re-creates the dropped <c>Users.SessionToken</c> column and seeds a user
    /// holding <paramref name="sessionToken"/> in it, exactly as a database on
    /// the previous version would.
    /// </summary>
    private static async Task<User> SeedLegacyUserAsync(TestDb db, string? sessionToken)
    {
        await db.Context.Database.ExecuteSqlRawAsync(@"ALTER TABLE ""Users"" ADD COLUMN ""SessionToken"" TEXT");

        var user = new User
        {
            Id = Guid.NewGuid(),
            Username = "admin",
            PasswordHash = "x",
            CreatedAt = DateTime.UtcNow,
        };
        await db.Auth.CreateUserAsync(user);

        if (sessionToken != null)
        {
            await db.Context.Database.ExecuteSqlRawAsync(
                @"UPDATE ""Users"" SET ""SessionToken"" = {0} WHERE ""Username"" = 'admin'",
                sessionToken);
        }

        return user;
    }
}
