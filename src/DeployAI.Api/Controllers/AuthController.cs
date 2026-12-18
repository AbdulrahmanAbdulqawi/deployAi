using DeployAI.Api.Services;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Options;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Controllers;

/// <summary>
/// Handles GitHub OAuth sign-in and DeployAI's own session token lifecycle (access/refresh token
/// issuance, rotation, and revocation). Not protected by <c>[Authorize]</c> - each action either
/// starts a login flow or authenticates via a token/state value in the request itself.
/// </summary>
[ApiController]
[Route("api/auth")]
public sealed class AuthController : ControllerBase
{
    private readonly IGitHubService _gitHubService;
    private readonly DeployAIDbContext _db;
    private readonly IEncryptionService _encryption;
    private readonly IJwtTokenService _jwtTokenService;
    private readonly IOAuthStateStore _stateStore;
    private readonly AppOptions _appOptions;

    public AuthController(
        IGitHubService gitHubService,
        DeployAIDbContext db,
        IEncryptionService encryption,
        IJwtTokenService jwtTokenService,
        IOAuthStateStore stateStore,
        IOptions<AppOptions> appOptions)
    {
        _gitHubService = gitHubService;
        _db = db;
        _encryption = encryption;
        _jwtTokenService = jwtTokenService;
        _stateStore = stateStore;
        _appOptions = appOptions.Value;
    }

    /// <summary>Starts GitHub OAuth login by redirecting to GitHub's authorization page.</summary>
    /// <param name="loopback">
    /// Optional: a loopback address (<c>http://127.0.0.1:&lt;port&gt;/…</c>) where a tool on the user's
    /// own machine, such as the DeployAI MCP server, waits for the tokens instead of the web app.
    /// Anything that is not a bare loopback address is refused before GitHub is involved.
    /// </param>
    [HttpGet("github/login")]
    public IActionResult GitHubLogin([FromQuery] string? loopback = null)
    {
        string? loopbackRedirect = null;
        if (loopback is not null)
        {
            if (!LoopbackRedirect.TryParse(loopback, out var parsed))
            {
                return BadRequest(new
                {
                    error = new
                    {
                        code = "invalid_loopback",
                        message = "Sign-in can only hand tokens to a port on this machine, such as http://127.0.0.1:53123/callback."
                    }
                });
            }

            loopbackRedirect = parsed!.ToString();
        }

        var state = _stateStore.CreateState(new OAuthStatePayload(LoopbackRedirect: loopbackRedirect));
        var url = _gitHubService.BuildAuthorizationUrl(state);
        return Redirect(url);
    }

    /// <summary>
    /// Completes GitHub OAuth: exchanges the code for a token, creates or updates the local user
    /// record, issues a DeployAI access/refresh token pair, then redirects to the frontend with the
    /// tokens in the query string. Redirects with <c>?error=invalid_state</c> on a bad/expired
    /// state value instead of failing outright.
    /// </summary>
    /// <param name="code">The GitHub OAuth authorization code. Absent when GitHub refused.</param>
    /// <param name="state">The anti-CSRF state value issued by <see cref="GitHubLogin"/>.</param>
    /// <param name="error">GitHub's reason when there is no code, such as <c>access_denied</c> for a pressed Cancel.</param>
    [HttpGet("github/callback")]
    public async Task<IActionResult> GitHubCallback(
        [FromQuery] string? code,
        [FromQuery] string? state,
        [FromQuery] string? error,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(state) || !_stateStore.TryValidateAndConsume(state, out var statePayload))
        {
            return Redirect($"{_appOptions.FrontendUrl}/auth/callback?error=invalid_state");
        }

        // A loopback address reaches here only through the state DeployAI issued, already checked.
        var destination = statePayload?.LoopbackRedirect ?? $"{_appOptions.FrontendUrl}/auth/callback";

        // Pressing Cancel on GitHub's page comes back with no code. While code was a required
        // parameter, that person was shown a page of validation JSON.
        if (string.IsNullOrWhiteSpace(code))
        {
            return Redirect($"{destination}?error=github_{SignInRefusalCode(error ?? "refused")}");
        }

        string accessToken;
        try
        {
            accessToken = await _gitHubService.ExchangeCodeForTokenAsync(code, cancellationToken);
        }
        catch (GitHubOAuthException refused)
        {
            // Sent back with GitHub's reason rather than a 500: app.deployat.com's first sign-in
            // (2026-12-17) failed here and neither the screen nor the log said why.
            return Redirect($"{destination}?error=github_{SignInRefusalCode(refused.Error)}");
        }

        var profile = await _gitHubService.GetUserProfileAsync(accessToken, cancellationToken);

        var user = await _db.Users.FirstOrDefaultAsync(u => u.GitHubId == profile.Id, cancellationToken);
        if (user is null)
        {
            user = new User
            {
                Id = Guid.NewGuid(),
                GitHubId = profile.Id,
                GitHubLogin = profile.Login,
                Email = profile.Email,
                CreatedAt = DateTimeOffset.UtcNow
            };
            _db.Users.Add(user);
        }

        user.GitHubLogin = profile.Login;
        user.Email = profile.Email;
        user.GitHubTokenEncrypted = _encryption.Encrypt(accessToken);
        user.UpdatedAt = DateTimeOffset.UtcNow;

        var tokenPair = _jwtTokenService.CreateTokenPair(user.Id, user.GitHubLogin);
        _db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = _jwtTokenService.HashRefreshToken(tokenPair.RefreshToken),
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(7),
            CreatedAt = DateTimeOffset.UtcNow
        });

        await _db.SaveChangesAsync(cancellationToken);

        var redirect = destination +
                       $"?accessToken={Uri.EscapeDataString(tokenPair.AccessToken)}" +
                       $"&refreshToken={Uri.EscapeDataString(tokenPair.RefreshToken)}" +
                       $"&expiresIn={tokenPair.ExpiresIn}";
        return Redirect(redirect);
    }

    /// <summary>
    /// GitHub's error code as it may go into a URL: GitHub documents snake_case codes, and anything
    /// else is reported as a plain refusal rather than echoed into the address bar.
    /// </summary>
    private static string SignInRefusalCode(string error) =>
        System.Text.RegularExpressions.Regex.IsMatch(error, "^[a-z_]{1,64}$") ? error : "refused";

    /// <summary>
    /// Exchanges a valid, unexpired refresh token for a new access/refresh token pair. The old
    /// refresh token is deleted atomically as part of the lookup so two concurrent refreshes with
    /// the same token can't both succeed.
    /// </summary>
    /// <param name="request">The refresh token to redeem.</param>
    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh([FromBody] RefreshRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            return Unauthorized(new { error = new { code = "invalid_refresh", message = "Your session expired. Sign in again." } });
        }

        var hash = _jwtTokenService.HashRefreshToken(request.RefreshToken);
        var stored = await _db.RefreshTokens
            .AsNoTracking()
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.TokenHash == hash && t.ExpiresAt > DateTimeOffset.UtcNow, cancellationToken);

        if (stored is null)
        {
            return Unauthorized(new { error = new { code = "invalid_refresh", message = "Your session expired. Sign in again." } });
        }

        // Atomic delete avoids DbUpdateConcurrencyException when two requests refresh with the same token.
        var deleted = await _db.RefreshTokens
            .Where(t => t.Id == stored.Id && t.ExpiresAt > DateTimeOffset.UtcNow)
            .ExecuteDeleteAsync(cancellationToken);

        if (deleted == 0)
        {
            return Unauthorized(new { error = new { code = "invalid_refresh", message = "Your session expired. Sign in again." } });
        }

        var tokenPair = _jwtTokenService.CreateTokenPair(stored.UserId, stored.User.GitHubLogin);
        _db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = stored.UserId,
            TokenHash = _jwtTokenService.HashRefreshToken(tokenPair.RefreshToken),
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(7),
            CreatedAt = DateTimeOffset.UtcNow
        });
        await _db.SaveChangesAsync(cancellationToken);

        return Ok(new
        {
            accessToken = tokenPair.AccessToken,
            refreshToken = tokenPair.RefreshToken,
            expiresIn = tokenPair.ExpiresIn
        });
    }

    /// <summary>Revokes the given refresh token, ending that session. A no-op if it's already gone.</summary>
    /// <param name="request">The refresh token to revoke.</param>
    [HttpPost("logout")]
    public async Task<IActionResult> Logout([FromBody] RefreshRequest request, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            var hash = _jwtTokenService.HashRefreshToken(request.RefreshToken);
            var tokens = await _db.RefreshTokens.Where(t => t.TokenHash == hash).ToListAsync(cancellationToken);
            _db.RefreshTokens.RemoveRange(tokens);
            await _db.SaveChangesAsync(cancellationToken);
        }

        return NoContent();
    }

    public sealed record RefreshRequest(string RefreshToken);
}
