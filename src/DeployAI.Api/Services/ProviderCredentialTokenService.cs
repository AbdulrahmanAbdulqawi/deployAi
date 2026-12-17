using DeployAI.Api.Services.Platform;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using DeployAI.Infrastructure.Railway;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services;

/// <summary>
/// The one place a stored connection becomes a usable token (for Coolify, the packed URL and token).
/// For Railway OAuth connections it also refreshes an expired access token and persists the new one,
/// so callers never deal with expiry; for a connection to DeployAt's own servers it answers with the
/// operator's Coolify from configuration, because that row stores no secret (plan item 6.1).
/// </summary>
/// <remarks>
/// Nothing else may decrypt a connection's <c>TokenEncrypted</c>:
/// <c>CredentialTokenResolverArchitectureTests</c> fails CI on a new call site that does.
/// </remarks>
public interface IProviderCredentialTokenService
{
    /// <summary>The credential's token: the operator's for a platform connection, else decrypted, refreshing an expired Railway OAuth token first.</summary>
    Task<string> GetTokenAsync(ProviderCredential credential, CancellationToken cancellationToken);
}

public sealed class ProviderCredentialTokenService : IProviderCredentialTokenService
{
    private readonly IEncryptionService _encryption;
    private readonly IRailwayOAuthService _railwayOAuth;
    private readonly DeployAIDbContext _db;
    private readonly PlatformOptions _platform;

    public ProviderCredentialTokenService(
        IEncryptionService encryption,
        IRailwayOAuthService railwayOAuth,
        DeployAIDbContext db,
        IOptions<PlatformOptions> platform)
    {
        _encryption = encryption;
        _railwayOAuth = railwayOAuth;
        _db = db;
        _platform = platform.Value;
    }

    public async Task<string> GetTokenAsync(ProviderCredential credential, CancellationToken cancellationToken)
    {
        if (credential.IsPlatform)
        {
            // Read at the moment of use, so rotating Platform__CoolifyToken and restarting reaches every
            // existing app at once; there is no copy per user to rotate.
            if (!_platform.Enabled)
            {
                throw new DeployAIException(
                    PlatformErrorCodes.Unavailable,
                    "DeployAt's servers are not available right now. Your app is safe; try again later.");
            }

            // What is stored, and nothing asked: ensuring the network here cost every read a Coolify call, the
            // whole HttpClient timeout when Coolify was down, and a save on the caller's context (review of 6.2).
            // The network is ensured where it is needed, on a create and on every deploy; a create beside an
            // existing app takes that app's network, and a new app is refused without one.
            return _platform.SerializedCoolifyCredentials(credential.PlatformDestinationUuid);
        }

        if (!string.Equals(credential.ProviderName, "railway", StringComparison.OrdinalIgnoreCase))
        {
            return _encryption.Decrypt(credential.TokenEncrypted);
        }

        var stored = _encryption.Decrypt(credential.TokenEncrypted);
        var payload = RailwayOAuthTokenStorage.TryParse(stored);
        if (payload is null)
        {
            return stored;
        }

        if (payload.ExpiresAtUtc > DateTimeOffset.UtcNow || string.IsNullOrWhiteSpace(payload.RefreshToken))
        {
            return payload.AccessToken;
        }

        var refreshed = await _railwayOAuth.RefreshTokenAsync(payload.RefreshToken, cancellationToken);
        credential.TokenEncrypted = _encryption.Encrypt(RailwayOAuthTokenStorage.Serialize(refreshed));
        await _db.SaveChangesAsync(cancellationToken);
        return refreshed.AccessToken;
    }
}
