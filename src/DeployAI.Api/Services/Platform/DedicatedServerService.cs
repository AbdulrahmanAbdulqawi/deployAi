using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services.Platform;

/// <summary>Where a user's new platform apps go (plan items 6.1 and 6.5).</summary>
/// <param name="ServerUuid">The Coolify server the app is created on.</param>
/// <param name="IsDedicated">The server is the user's own, not the shared one.</param>
/// <remarks>
/// The seam plan item 6.2 fills: a per-user Coolify destination on whichever server this names. It is
/// left out here on purpose: 6.2 decides how a destination is made and named, and a field nothing sets
/// would read as if it did.
/// </remarks>
public sealed record PlatformPlacement(string ServerUuid, bool IsDedicated);

/// <summary>Decides where a user's new platform app is created.</summary>
public interface IPlatformPlacement
{
    /// <summary>The user's dedicated server once Coolify validated it; the shared server otherwise.</summary>
    Task<PlatformPlacement> PlaceAsync(Guid userId, CancellationToken cancellationToken);
}

/// <summary>Switches a user's dedicated server on (plan item 6.5) and reports where each one has got.</summary>
public interface IDedicatedServerService
{
    /// <summary>
    /// Records that the user should have a dedicated server. Idempotent: switching on a server that is
    /// already wanted, building or ready changes nothing; a failed one resumes.
    /// </summary>
    Task<DedicatedServer> SwitchOnAsync(Guid userId, Guid operatorId, CancellationToken cancellationToken);

    Task<IReadOnlyList<DedicatedServer>> ListAsync(CancellationToken cancellationToken);
}

public sealed class DedicatedServerService : IDedicatedServerService, IPlatformPlacement
{
    private readonly DeployAIDbContext _db;
    private readonly PlatformOptions _options;
    private readonly TimeProvider _clock;

    public DedicatedServerService(DeployAIDbContext db, IOptions<PlatformOptions> options, TimeProvider clock)
    {
        _db = db;
        _options = options.Value;
        _clock = clock;
    }

    /// <summary>The name a user's server is created under: fixed per user, so a lost create can be found again.</summary>
    public static string ServerNameFor(Guid userId) => "deployat-" + PlatformUserTag.For(userId);

    public async Task<DedicatedServer> SwitchOnAsync(Guid userId, Guid operatorId, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var existing = await _db.DedicatedServers.FirstOrDefaultAsync(s => s.UserId == userId, cancellationToken);
        if (existing is not null)
        {
            if (existing.State == DedicatedServerState.Failed)
            {
                // Resumes rather than restarts: a server Coolify already made is waited on again, never
                // replaced by a second purchase.
                existing.State = string.IsNullOrWhiteSpace(existing.ServerUuid)
                    ? DedicatedServerState.Requested
                    : DedicatedServerState.Provisioning;
                existing.ProvisioningStartedAt = existing.State == DedicatedServerState.Provisioning ? now : null;
                existing.FailureReason = null;
                existing.LastNote = $"Switched on again by {operatorId}.";
                await _db.SaveChangesAsync(cancellationToken);
            }

            return existing;
        }

        var server = new DedicatedServer
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            State = DedicatedServerState.Requested,
            ServerName = ServerNameFor(userId),
            RequestedBy = operatorId,
            RequestedAt = now,
        };
        _db.DedicatedServers.Add(server);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return server;
        }
        catch (DbUpdateException)
        {
            // Two switch-ons at once: the unique user index kept one, and that one is the answer.
            _db.Entry(server).State = EntityState.Detached;
            return await _db.DedicatedServers.FirstAsync(s => s.UserId == userId, cancellationToken);
        }
    }

    public async Task<IReadOnlyList<DedicatedServer>> ListAsync(CancellationToken cancellationToken) =>
        (await _db.DedicatedServers.AsNoTracking().ToListAsync(cancellationToken))
        .OrderBy(s => s.RequestedAt)
        .ToList();

    public async Task<PlatformPlacement> PlaceAsync(Guid userId, CancellationToken cancellationToken)
    {
        // Only once Coolify has validated it: an app created on a server still installing Docker fails.
        var dedicated = await _db.DedicatedServers.AsNoTracking()
            .Where(s => s.UserId == userId && s.State == DedicatedServerState.Ready && s.ServerUuid != null)
            .Select(s => s.ServerUuid)
            .FirstOrDefaultAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(dedicated)
            ? new PlatformPlacement(_options.ServerUuid?.Trim() ?? string.Empty, false)
            : new PlatformPlacement(dedicated, true);
    }
}
