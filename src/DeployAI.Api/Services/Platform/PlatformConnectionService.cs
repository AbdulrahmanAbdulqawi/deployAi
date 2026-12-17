using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services.Platform;

/// <summary>
/// A user's connection to DeployAt's own servers, and what they own there (plan item 6.1).
/// </summary>
public interface IPlatformConnectionService
{
    /// <summary>The shared server every platform app is placed on; the user never picks one.</summary>
    string ServerUuid { get; }

    /// <summary>
    /// The Coolify uuid of DeployAt's one GitHub App (plan item 6.7): the source of every platform app,
    /// whatever the client sent. Empty when unset, in which case the platform is not offered at all.
    /// </summary>
    string GithubAppUuid { get; }

    /// <summary>Where a user installs DeployAt's GitHub App on their repositories; null when not known yet.</summary>
    string? GithubAppInstallUrl { get; }

    /// <summary>
    /// The user's platform connection, created when DeployAt's servers are available and the user has
    /// none yet; an existing one is returned whatever the status, because deploy targets point at it.
    /// Null when there is none and the platform is not available.
    /// </summary>
    Task<ProviderCredential?> EnsureConnectionAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Records that DeployAt created <paramref name="applicationUuid"/> on the shared Coolify for this user.</summary>
    Task RecordApplicationAsync(Guid userId, string applicationUuid, CancellationToken cancellationToken);

    /// <summary>The applications this user created on DeployAt's servers.</summary>
    Task<IReadOnlySet<string>> OwnedApplicationsAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Passes for any connection the user brought; on a platform connection, refuses an application id
    /// this user did not create, as not found.
    /// </summary>
    Task EnsureMayUseApplicationAsync(ProviderCredential credential, string? applicationUuid, CancellationToken cancellationToken);

    /// <summary>
    /// The Coolify project name a platform app is created in: the name asked for, scoped to the user.
    /// </summary>
    string ScopedProjectName(Guid userId, string? requested, string fallback);
}

public sealed class PlatformConnectionService : IPlatformConnectionService
{
    /// <summary>What the connection is called in the wizard and in Settings.</summary>
    public const string ConnectionLabel = "DeployAt's servers";

    /// <summary>
    /// The label the platform row is stored under. Not <see cref="ConnectionLabel"/>: the label shares a
    /// unique (user, provider, label) index with the user's own connections, and a user who had named a
    /// Coolify of their own "DeployAt's servers" could then never get the platform row. Shown as
    /// <see cref="ConnectionLabel"/>; a user's own connection may not take either.
    /// </summary>
    public const string StoredLabel = "deployat:platform";

    /// <summary>Longest Coolify project name DeployAt writes for a user, suffix included.</summary>
    public const int MaxProjectNameLength = 64;

    /// <summary>A label no connection the user brings may have.</summary>
    public static bool IsReservedLabel(string? label) =>
        label is not null &&
        (string.Equals(label.Trim(), ConnectionLabel, StringComparison.OrdinalIgnoreCase) ||
         label.Trim().StartsWith("deployat:", StringComparison.OrdinalIgnoreCase));

    private readonly DeployAIDbContext _db;
    private readonly IPlatformStatus _status;
    private readonly PlatformOptions _options;
    private readonly TimeProvider _clock;

    public PlatformConnectionService(
        DeployAIDbContext db,
        IPlatformStatus status,
        IOptions<PlatformOptions> options,
        TimeProvider clock)
    {
        _db = db;
        _status = status;
        _options = options.Value;
        _clock = clock;
    }

    public string ServerUuid => _options.ServerUuid?.Trim() ?? string.Empty;

    public string GithubAppUuid => _options.GithubAppUuid?.Trim() ?? string.Empty;

    public string? GithubAppInstallUrl =>
        string.IsNullOrWhiteSpace(_options.GithubAppInstallUrl)
            ? _status.Current.GithubAppInstallUrl
            : _options.GithubAppInstallUrl.Trim();

    public async Task<ProviderCredential?> EnsureConnectionAsync(Guid userId, CancellationToken cancellationToken)
    {
        // Never waits on Coolify: a stale answer starts a check in the background for the next load.
        var status = _status.Snapshot();
        var existing = await FindAsync(userId, cancellationToken);
        if (existing is not null)
        {
            // Valid means "DeployAt's servers can take a write right now", never just "configured".
            existing.IsValid = status.IsAvailable;
            existing.LastValidatedAt = status.CheckedAt ?? existing.LastValidatedAt;
            return existing;
        }

        if (!status.IsAvailable)
        {
            return null;
        }

        var connection = new ProviderCredential
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            ProviderName = ProviderNameValues.Coolify,
            Kind = CredentialKind.Deployment,
            Label = StoredLabel,
            IsPlatform = true,
            // Deliberately empty: the operator token is read from configuration at the moment of use.
            TokenEncrypted = [],
            IsValid = true,
            LastValidatedAt = status.CheckedAt,
            CreatedAt = _clock.GetUtcNow(),
        };
        _db.ProviderCredentials.Add(connection);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return connection;
        }
        catch (DbUpdateException)
        {
            // Two first loads of the wizard at once: the unique (user, provider, label) index kept one.
            _db.Entry(connection).State = EntityState.Detached;
            return await FindAsync(userId, cancellationToken);
        }
    }

    public async Task RecordApplicationAsync(Guid userId, string applicationUuid, CancellationToken cancellationToken)
    {
        PlatformOwnership.Record(_db, userId, applicationUuid, await PlatformOwnership.OwnerAsync(_db, applicationUuid, cancellationToken), _clock);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlySet<string>> OwnedApplicationsAsync(Guid userId, CancellationToken cancellationToken) =>
        (await _db.PlatformApplications
            .Where(a => a.UserId == userId)
            .Select(a => a.ApplicationUuid)
            .ToListAsync(cancellationToken))
        .ToHashSet(StringComparer.Ordinal);

    public async Task EnsureMayUseApplicationAsync(
        ProviderCredential credential,
        string? applicationUuid,
        CancellationToken cancellationToken)
    {
        if (!credential.IsPlatform)
        {
            return;
        }

        var uuid = applicationUuid?.Trim();
        if (!string.IsNullOrEmpty(uuid) &&
            await _db.PlatformApplications.AnyAsync(
                a => a.UserId == credential.UserId && a.ApplicationUuid == uuid, cancellationToken))
        {
            return;
        }

        throw new DeployAIException(PlatformErrorCodes.NotFound, "We couldn't find that app on DeployAt's servers.");
    }

    public string ScopedProjectName(Guid userId, string? requested, string fallback)
    {
        // Coolify reuses a project by name, and every user shares this Coolify: two users each naming a
        // project "shop" would otherwise land in one project, side by side, and the second would be
        // told the first one's app was "already there" by the provider's reuse check.
        var name = string.IsNullOrWhiteSpace(requested) ? fallback : requested.Trim();
        var suffix = $"-u{PlatformUserTag.For(userId)}";
        // Capped before the suffix, never through it: a cut suffix would let two users' names meet.
        var room = MaxProjectNameLength - suffix.Length;
        return (name.Length > room ? name[..room].TrimEnd() : name) + suffix;
    }

    private Task<ProviderCredential?> FindAsync(Guid userId, CancellationToken cancellationToken) =>
        _db.ProviderCredentials.FirstOrDefaultAsync(
            c => c.UserId == userId && c.IsPlatform && c.Kind == CredentialKind.Deployment, cancellationToken);
}
