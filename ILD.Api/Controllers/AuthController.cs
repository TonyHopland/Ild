using ILD.Api.Authentication;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Network;
using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
public class AuthController : ControllerBase
{
    private readonly IAuthService _authService;
    private readonly LoginThrottle _throttle;
    private readonly IProtectedDestinationSource _protected;
    private readonly TrustedProxies _proxies;

    public AuthController(IAuthService authService, LoginThrottle throttle, IProtectedDestinationSource protectedSource, TrustedProxies proxies)
    {
        _protected = protectedSource;
        _proxies = proxies;
        _authService = authService;
        _throttle = throttle;
    }

    // The one endpoint that mints the token everything else demands.
    [AllowAnonymous]
    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        // A run container can reach this port, so guessing is slowed per caller address, and per user name for a caller in a run
        // network: a user-name wait for everyone would let a run keep the operator out.
        var (address, fromRun) = await CallerAsync();
        if (_throttle.TryBegin(address, request.Username, fromRun) is { } wait)
            return TooManyAttempts(wait, "Too many failed sign-ins; try again later");

        try
        {
            // The user agent and caller address are labels for the
            // active-sessions list, so the operator can tell one device from
            // another; nothing authenticates against them.
            var result = await _authService.LoginAsync(
                request.Username,
                request.Password,
                Request.Headers.UserAgent.ToString(),
                address);

            if (!result.Success || string.IsNullOrEmpty(result.SessionToken))
            {
                return Unauthorized(new { error = result.ErrorMessage ?? "Invalid username or password" });
            }
            _throttle.Succeeded(address, request.Username, fromRun);
            return Ok(new LoginResponse(result.SessionToken, result.Username, result.ExpiresAt, result.UsesEnvironmentPassword));
        }
        catch
        {
            return Unauthorized(new { error = "Invalid username or password" });
        }
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        var token = BearerToken();
        if (string.IsNullOrEmpty(token))
            return Unauthorized();

        await _authService.LogoutAsync(token);
        return NoContent();
    }

    [HttpGet("me")]
    public IActionResult Me()
    {
        var username = User.Identity?.Name;
        if (string.IsNullOrEmpty(username))
            return Unauthorized();

        var usesEnvironmentPassword = User.HasClaim(c => c.Type == IldAuthentication.UsesEnvironmentPasswordClaim);
        return Ok(new { id = username, username, email = string.Empty, role = "admin", usesEnvironmentPassword });
    }

    /// <summary>
    /// Changes the signed-in user's password. A wrong current password is a 400, as a 401 would tell the client it is signed out.
    /// </summary>
    [HttpPost("change-password")]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request)
    {
        var token = BearerToken();
        if (string.IsNullOrEmpty(token))
            return Unauthorized();

        // By address only: a user-name wait here would let a run's failed sign-ins hold the signed-in operator up.
        var (address, _) = await CallerAsync();
        if (_throttle.TryBegin(address, User.Identity?.Name, byUserName: false) is { } wait)
            return TooManyAttempts(wait, "Too many wrong passwords; try again later");

        var result = await _authService.ChangePasswordAsync(token, request.CurrentPassword, request.NewPassword);
        if (result != ChangePasswordResult.WrongCurrentPassword)
            _throttle.Succeeded(address, User.Identity?.Name, byUserName: false);

        return result switch
        {
            ChangePasswordResult.Changed => NoContent(),
            ChangePasswordResult.WrongCurrentPassword => BadRequest(new { error = "The current password is wrong." }),
            ChangePasswordResult.TooShort => BadRequest(new { error = $"The new password must be at least {AuthService.MinimumPasswordLength} characters." }),
            ChangePasswordResult.SameAsCurrent => BadRequest(new { error = "The new password must differ from the current one." }),
            _ => Unauthorized(),
        };
    }

    /// <summary>
    /// The address a password attempt is counted against, and whether it comes from a run network. A run is judged by the address it
    /// connects from, whatever it writes into a header.
    /// </summary>
    private async Task<(string? Address, bool FromRun)> CallerAsync()
    {
        var remote = HttpContext.Connection.RemoteIpAddress;
        var fromRun = await _protected.IsInRunNetworkAsync(remote, HttpContext.RequestAborted);
        return ((fromRun ? remote : _proxies.ClientOf(remote, Request.Headers["X-Forwarded-For"]))?.ToString(), fromRun);
    }

    private ObjectResult TooManyAttempts(TimeSpan wait, string error)
    {
        Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return StatusCode(StatusCodes.Status429TooManyRequests, new { error });
    }

    /// <summary>
    /// The caller's own live sign-ins. Carries no token or token hash — a
    /// session is addressed by its id, which is useless as a credential.
    /// </summary>
    [HttpGet("sessions")]
    public async Task<IActionResult> Sessions()
    {
        var token = BearerToken();
        if (string.IsNullOrEmpty(token))
            return Unauthorized();

        return Ok(await _authService.GetSessionsAsync(token));
    }

    /// <summary>Signs one other device out. Revoking your own session is a logout.</summary>
    [HttpDelete("sessions/{id:guid}")]
    public async Task<IActionResult> RevokeSession(Guid id)
    {
        var token = BearerToken();
        if (string.IsNullOrEmpty(token))
            return Unauthorized();

        return await _authService.RevokeSessionAsync(token, id) ? NoContent() : NotFound();
    }

    /// <summary>
    /// Signs out everywhere else, keeping the calling session — revoking it too
    /// would just log the operator out of the page they pressed the button on.
    /// </summary>
    [HttpPost("sessions/revoke-others")]
    public async Task<IActionResult> RevokeOtherSessions()
    {
        var token = BearerToken();
        if (string.IsNullOrEmpty(token))
            return Unauthorized();

        return Ok(new { revoked = await _authService.RevokeOtherSessionsAsync(token) });
    }

    /// <summary>
    /// The raw session token behind this request. The principal carries a
    /// username but not the token, and revoking "this session" needs the token
    /// itself — so read it back the same way
    /// <c>IldAuthenticationHandler</c> did.
    /// </summary>
    private string? BearerToken()
    {
        var header = Request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(header))
        {
            return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? header["Bearer ".Length..].Trim()
                : header.Trim();
        }

        return Request.Query.TryGetValue("access_token", out var queryToken)
            ? queryToken.ToString()
            : null;
    }
}
