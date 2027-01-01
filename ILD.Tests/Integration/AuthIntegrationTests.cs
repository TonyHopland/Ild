using System.Net;
using System.Net.Http.Json;

namespace ILD.Tests.Integration;

public class AuthIntegrationTests(SharedApiFactory factory) : IClassFixture<SharedApiFactory>
{
    [Fact]
    public async Task Login_with_valid_admin_password_returns_200_and_token()
    {
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            username = "admin",
            password = factory.AdminPassword,
        }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<LoginResponseBody>(CaseInsensitive, TestContext.Current.CancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(body!.Token));
        Assert.Equal("admin", body.Username);
    }

    [Fact]
    public async Task Login_with_wrong_password_returns_401()
    {
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            username = "admin",
            password = "definitely-wrong",
        }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Me_with_valid_token_returns_200()
    {
        var client = await factory.CreateAuthenticatedClientAsync();

        var response = await client.GetAsync("/api/v1/auth/me", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Login_reports_when_the_session_expires()
    {
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/auth/login", new
        {
            username = "admin",
            password = factory.AdminPassword,
        }, cancellationToken: TestContext.Current.CancellationToken);

        var body = await response.Content.ReadFromJsonAsync<LoginResponseBody>(CaseInsensitive, TestContext.Current.CancellationToken);
        Assert.NotNull(body!.ExpiresAt);
        Assert.True(body.ExpiresAt > DateTime.UtcNow.AddDays(89));
    }

    [Fact]
    public async Task A_second_login_leaves_the_first_device_signed_in()
    {
        var phone = await factory.CreateAuthenticatedClientAsync();

        // The headline bug: this used to overwrite the one session column.
        _ = await factory.CreateAuthenticatedClientAsync();

        Assert.Equal(HttpStatusCode.OK, (await phone.GetAsync("/api/v1/auth/me", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Logout_signs_out_only_the_device_that_called_it()
    {
        var phone = await factory.CreateAuthenticatedClientAsync();
        var desktop = await factory.CreateAuthenticatedClientAsync();

        (await desktop.PostAsync("/api/v1/auth/logout", null, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Unauthorized, (await desktop.GetAsync("/api/v1/auth/me", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await phone.GetAsync("/api/v1/auth/me", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Sessions_lists_every_device_without_leaking_a_token()
    {
        // Own host: it asserts the whole list of the admin's signed-in sessions.
        await using var ownHost = new ApiFactory();
        var phone = await ownHost.CreateAuthenticatedClientAsync();
        var desktopToken = await ownHost.GetAdminTokenAsync();

        var response = await phone.GetAsync("/api/v1/auth/sessions", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var raw = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain(desktopToken, raw, StringComparison.Ordinal);
        Assert.DoesNotContain("tokenHash", raw, StringComparison.OrdinalIgnoreCase);

        var sessions = await response.Content.ReadFromJsonAsync<SessionBody[]>(CaseInsensitive, TestContext.Current.CancellationToken);
        Assert.Equal(2, sessions!.Length);
        Assert.Single(sessions, s => s.IsCurrent);
    }

    [Fact]
    public async Task Revoking_a_session_signs_that_device_out()
    {
        // Own host: the signed-in sessions of the one admin user are host-wide.
        await using var ownHost = new ApiFactory();
        var phone = await ownHost.CreateAuthenticatedClientAsync();
        var desktop = await ownHost.CreateAuthenticatedClientAsync();

        var sessions = await phone.GetFromJsonAsync<SessionBody[]>("/api/v1/auth/sessions", CaseInsensitive, TestContext.Current.CancellationToken);
        var other = sessions!.Single(s => !s.IsCurrent);

        var revoke = await phone.DeleteAsync($"/api/v1/auth/sessions/{other.Id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await desktop.GetAsync("/api/v1/auth/me", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await phone.GetAsync("/api/v1/auth/me", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Revoking_others_keeps_the_calling_device_signed_in()
    {
        // Own host: the signed-in sessions of the one admin user are host-wide.
        await using var ownHost = new ApiFactory();
        var phone = await ownHost.CreateAuthenticatedClientAsync();
        var desktop = await ownHost.CreateAuthenticatedClientAsync();
        var tablet = await ownHost.CreateAuthenticatedClientAsync();

        var response = await phone.PostAsync("/api/v1/auth/sessions/revoke-others", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, (await response.Content.ReadFromJsonAsync<RevokedBody>(CaseInsensitive, TestContext.Current.CancellationToken))!.Revoked);

        Assert.Equal(HttpStatusCode.OK, (await phone.GetAsync("/api/v1/auth/me", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await desktop.GetAsync("/api/v1/auth/me", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await tablet.GetAsync("/api/v1/auth/me", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Changing_the_password_ends_the_warning_and_signs_the_other_device_out()
    {
        // Own host: it changes the admin's password.
        await using var ownHost = new ApiFactory();
        var cancel = TestContext.Current.CancellationToken;
        var phone = await ownHost.CreateAuthenticatedClientAsync();
        var desktop = await ownHost.CreateAuthenticatedClientAsync();
        async Task<bool> WarnedAsync() => (await phone.GetFromJsonAsync<MeBody>("/api/v1/auth/me", CaseInsensitive, cancel))!.UsesEnvironmentPassword;
        Task<HttpResponseMessage> ChangeAsync(string current) => phone.PostAsJsonAsync(
            "/api/v1/auth/change-password", new { currentPassword = current, newPassword = "a-much-longer-password" }, cancel);
        Assert.True(await WarnedAsync());

        var refused = await ChangeAsync("definitely-wrong");
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("current password is wrong", await refused.Content.ReadAsStringAsync(cancel));

        Assert.Equal(HttpStatusCode.NoContent, (await ChangeAsync(ownHost.AdminPassword)).StatusCode);

        Assert.False(await WarnedAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await desktop.GetAsync("/api/v1/auth/me", cancel)).StatusCode);
    }

    [Fact]
    public async Task An_authenticated_request_reads_its_session_once_and_keeps_its_name()
    {
        var sql = new SqlCapture();
        // Own host: it counts every SQL statement the host runs.
        await using var ownHost = new ApiFactory(configureServices: sql.Register);
        var client = await ownHost.CreateAuthenticatedClientAsync();
        int SessionReads() => sql.Commands.Count(c => c.Contains("FROM \"UserSessions\""));

        var before = SessionReads();
        var response = await client.GetAsync("/api/v1/auth/me", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("admin", (await response.Content.ReadFromJsonAsync<MeBody>(CaseInsensitive, TestContext.Current.CancellationToken))!.Username);
        Assert.Equal(1, SessionReads() - before);
    }

    private static readonly System.Text.Json.JsonSerializerOptions CaseInsensitive =
        new() { PropertyNameCaseInsensitive = true };

    private sealed record LoginResponseBody(string Token, string Username, DateTime? ExpiresAt);

    private sealed record SessionBody(Guid Id, DateTime CreatedAt, DateTime LastSeenAt, string? UserAgent, bool IsCurrent);

    private sealed record RevokedBody(int Revoked);

    private sealed record MeBody(string Username, bool UsesEnvironmentPassword);
}
