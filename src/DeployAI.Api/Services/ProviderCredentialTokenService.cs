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
    private readonly IPlatformDestinationService? _destinations;
    private readonly ILogger<ProviderCredentialTokenService>? _logger;

    public ProviderCredentialTokenService(
        IEncryptionService encryption,
        IRailwayOAuthService railwayOAuth,
        DeployAIDbContext db,
        IOptions<PlatformOptions> platform,
        IPlatformDestinationService? destinations = null,
        ILogger<ProviderCredentialTokenService>? logger = null)
    {
        _encryption = encryption;
        _railwayOAuth = railwayOAuth;
        _db = db;
        _platform = platform.Value;
        _destinations = destinations;
        _logger = logger;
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

            return _platform.SerializedCoolifyCredentials(await PlatformDestinationAsync(credential, cancellationToken));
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

    /// <summary>
    /// The user's own network on DeployAt's servers, carried in the token so every Coolify create placed
    /// through it lands there (plan item 6.2). Made here when the user has none yet.
    /// </summary>
    /// <remarks>
    /// Every create (the wizard, a worker, a database, a preview copy, the API beside a website) reads
    /// this token, so this is the one place that guarantees a destination rather than each creating path
    /// remembering to ask. A user connected before 6.2 may next add a database in Settings, not deploy.
    /// A network that cannot be made leaves the token without one: reads (logs, status) still work, and
    /// the provider refuses a create that has nowhere private to go.
    /// </remarks>
    private async Task<string?> PlatformDestinationAsync(ProviderCredential credential, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(credential.PlatformDestinationUuid) || _destinations is null)
        {
            return credential.PlatformDestinationUuid;
        }

        try
        {
            return await _destinations.EnsureAsync(credential, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Could not make the platform network for user {UserId}; continuing without one.", credential.UserId);
            return null;
        }
    }
}
