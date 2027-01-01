using System.Security.Cryptography;
using System.Text;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Security;
using ILD.Data.Stores.Interfaces;
using ILD.Core.Services.Interfaces;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Password check plus the lifecycle of a <see cref="UserSession"/>.
///
/// Sessions are plural and independent: a sign-in inserts a row, a sign-out
/// revokes that row, and neither touches the user's other devices. The bearer
/// token is minted here and immediately forgotten — only <see cref="SessionTokenHasher"/>
/// output is stored, and every lookup hashes the presented token to find its row.
///
/// A session dies three ways: revoked (<see cref="UserSession.RevokedAt"/>),
/// idle past <see cref="AppSettingKeys.SessionIdleDays"/>, or older than the
/// <see cref="AppSettingKeys.SessionMaxDays"/> cap stamped into
/// <see cref="UserSession.ExpiresAt"/> when it was created.
/// </summary>
public class AuthService : IAuthService
{
    public const int MinimumPasswordLength = 12;

    private const int Pbkdf2Iterations = 100_000;

    /// <summary>Test-only: replaces the production iteration count for passwords hashed afterwards. Verifying always uses the count stored in the hash.</summary>
    internal static int? Pbkdf2IterationsOverride { get; set; }

    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    /// <summary>
    /// How stale <see cref="UserSession.LastSeenAt"/> has to be before a request
    /// writes it back. Every authenticated request would otherwise be a write.
    /// </summary>
    private static readonly TimeSpan LastSeenWriteInterval = TimeSpan.FromMinutes(1);

    private readonly IAuthStore _authStore;
    private readonly IAppSettingStore _settings;

    private readonly BootstrapCredentials _bootstrap;
    private readonly SessionConnections _connections;

    // Credentials stay env vars — they are secrets. Expiry lives in AppSettings
    // because it is a preference an operator changes from the Settings page
    // without restarting.
    public AuthService(IAuthStore authStore, IAppSettingStore settings, BootstrapCredentials bootstrap, SessionConnections connections)
    {
        _authStore = authStore;
        _settings = settings;
        _bootstrap = bootstrap;
        _connections = connections;
    }

    public async Task<AuthResult> LoginAsync(
        string username,
        string password,
        string? userAgent = null,
        string? createdFromIp = null)
    {
        var user = await _authStore.GetByUsernameAsync(username);

        if (user == null && username == _bootstrap.Username && !string.IsNullOrEmpty(_bootstrap.Password))
        {
            user = new User
            {
                Id = Guid.NewGuid(),
                Username = _bootstrap.Username,
                PasswordHash = HashPassword(_bootstrap.Password),
                CreatedAt = DateTime.UtcNow,
            };
            await _authStore.CreateUserAsync(user);
        }

        if (user == null || !VerifyPassword(password, user.PasswordHash))
            return new AuthResult(false, null, null, "Invalid credentials");

        var usesEnvironmentPassword = HasEnvironmentPassword && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(_bootstrap.Password!));
        var now = DateTime.UtcNow;
        var maxDays = await ReadDaysAsync(AppSettingKeys.SessionMaxDays, AppSettingKeys.DefaultSessionMaxDays);
        var token = GenerateToken();

        var session = new UserSession
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = SessionTokenHasher.Hash(token),
            CreatedAt = now,
            LastSeenAt = now,
            ExpiresAt = maxDays > 0 ? now.AddDays(maxDays) : null,
            UserAgent = Truncate(userAgent, 512),
            CreatedFromIp = Truncate(createdFromIp, 64),
            UsesEnvironmentPassword = usesEnvironmentPassword,
        };
        await _authStore.CreateSessionAsync(session);

        return new AuthResult(true, token, user.Username, null, session.ExpiresAt, usesEnvironmentPassword);
    }

    public async Task LogoutAsync(string sessionToken)
    {
        var session = await GetLiveSessionAsync(sessionToken);
        if (session == null) return;
        await RevokeAsync(session.UserId, session.Id);
    }

    public async Task<SessionIdentity?> AuthenticateSessionAsync(string sessionToken)
    {
        var session = await GetLiveSessionAsync(sessionToken);
        if (session == null) return null;

        var now = DateTime.UtcNow;
        if (now - session.LastSeenAt >= LastSeenWriteInterval)
            await _authStore.TouchSessionAsync(session.Id, now);

        // The flag counts only while the variable is set, so removing it and restarting also ends the warning for existing sessions.
        return new SessionIdentity(session.Id, session.User?.Username, session.UsesEnvironmentPassword && HasEnvironmentPassword);
    }

    public async Task<IReadOnlyList<UserSessionInfo>> GetSessionsAsync(string sessionToken)
    {
        var current = await GetLiveSessionAsync(sessionToken);
        if (current == null) return Array.Empty<UserSessionInfo>();

        var now = DateTime.UtcNow;
        var idleDays = await IdleDaysAsync();

        // Un-revoked but timed-out sessions are already dead; showing them would
        // invite the operator to revoke something that cannot be used anyway.
        return (await _authStore.GetUnrevokedSessionsAsync(current.UserId))
            .Where(s => IsLive(s, now, idleDays))
            .Select(s => new UserSessionInfo(
                s.Id,
                s.CreatedAt,
                s.LastSeenAt,
                s.ExpiresAt,
                s.UserAgent,
                s.CreatedFromIp,
                s.Id == current.Id))
            .ToList();
    }

    public async Task<bool> RevokeSessionAsync(string sessionToken, Guid sessionId)
    {
        var current = await GetLiveSessionAsync(sessionToken);
        if (current == null) return false;
        return await RevokeAsync(current.UserId, sessionId);
    }

    public async Task<int> RevokeOtherSessionsAsync(string sessionToken)
    {
        var current = await GetLiveSessionAsync(sessionToken);
        if (current == null) return 0;
        var revoked = await _authStore.RevokeOtherSessionsAsync(current.UserId, current.Id, DateTime.UtcNow);
        foreach (var sessionId in revoked)
            _connections.Close(sessionId);
        return revoked.Count;
    }

    public async Task<ChangePasswordResult> ChangePasswordAsync(string sessionToken, string currentPassword, string newPassword)
    {
        var current = await GetLiveSessionAsync(sessionToken);
        if (current?.User is not { } user) return ChangePasswordResult.NotSignedIn;
        if (!VerifyPassword(currentPassword, user.PasswordHash)) return ChangePasswordResult.WrongCurrentPassword;
        if (newPassword.Length < MinimumPasswordLength) return ChangePasswordResult.TooShort;
        if (newPassword == currentPassword) return ChangePasswordResult.SameAsCurrent;

        await _authStore.ChangePasswordAsync(user.Id, HashPassword(newPassword), current.Id);
        await RevokeOtherSessionsAsync(sessionToken);
        return ChangePasswordResult.Changed;
    }

    private bool HasEnvironmentPassword => !string.IsNullOrWhiteSpace(_bootstrap.Password);

    private async Task<bool> RevokeAsync(Guid userId, Guid sessionId)
    {
        if (!await _authStore.RevokeSessionAsync(userId, sessionId, DateTime.UtcNow)) return false;
        _connections.Close(sessionId);
        return true;
    }

    /// <summary>
    /// The session a token names, or null when there is none, it was revoked, or
    /// it has timed out. The single gate every public method above goes through.
    /// </summary>
    private async Task<UserSession?> GetLiveSessionAsync(string sessionToken)
    {
        if (string.IsNullOrEmpty(sessionToken)) return null;

        var session = await _authStore.GetSessionByTokenHashAsync(SessionTokenHasher.Hash(sessionToken));
        if (session == null) return null;

        return IsLive(session, DateTime.UtcNow, await IdleDaysAsync()) ? session : null;
    }

    private static bool IsLive(UserSession session, DateTime now, int idleDays)
    {
        if (session.RevokedAt != null) return false;
        if (session.ExpiresAt != null && session.ExpiresAt <= now) return false;
        if (idleDays > 0 && session.LastSeenAt.AddDays(idleDays) <= now) return false;
        return true;
    }

    private Task<int> IdleDaysAsync()
        => ReadDaysAsync(AppSettingKeys.SessionIdleDays, AppSettingKeys.DefaultSessionIdleDays);

    private async Task<int> ReadDaysAsync(string key, int fallback)
    {
        var setting = await _settings.GetByKeyAsync(key);
        return setting != null && int.TryParse(setting.Value, out var days) && days >= 0 ? days : fallback;
    }

    private static string? Truncate(string? value, int max)
        => string.IsNullOrWhiteSpace(value) ? null
            : value.Length <= max ? value
            : value[..max];

    private static string HashPassword(string password)
    {
        var iterations = Pbkdf2IterationsOverride ?? Pbkdf2Iterations;
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, HashBytes);
        return $"{iterations}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    }

    private static bool VerifyPassword(string password, string stored)
    {
        var parts = stored.Split('.');
        if (parts.Length != 3) return false;
        if (!int.TryParse(parts[0], out var iters)) return false;
        var salt = Convert.FromBase64String(parts[1]);
        var expected = Convert.FromBase64String(parts[2]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iters, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static string GenerateToken()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace("+", "-").Replace("/", "_").TrimEnd('=');
}
