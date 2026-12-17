using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services.Platform;

/// <summary>Where an app on DeployAt's servers runs, relative to its user's own network.</summary>
public enum PlatformNetworkPlacement
{
    /// <summary>Nothing was asked: not a platform connection, or no app yet.</summary>
    NotChecked = 0,

    /// <summary>On the user's own network.</summary>
    Private = 1,

    /// <summary>On a network other users' apps can share: made before plan item 6.2, or moved by hand.</summary>
    Shared = 2,

    /// <summary>The network could not be made or the app could not be read. Says nothing about the app.</summary>
    CouldNotCheck = 3,
}

/// <summary>What the every-deploy check found, with the lines the deploy log should carry.</summary>
public sealed record PlatformNetworkCheck(PlatformNetworkPlacement Placement, IReadOnlyList<string> Lines);

/// <summary>A server and the user's own network on it: a destination belongs to exactly one server.</summary>
public sealed record PlatformNetwork(string ServerUuid, string DestinationUuid);

/// <summary>
/// Each user's own Docker network on DeployAt's shared server (plan item 6.2, owner decision D-Q).
/// </summary>
public interface IPlatformDestinationService
{
    /// <summary>
    /// Where the user's next new app goes: the server placement picks and the user's network on it, decided
    /// from one placement read, made when missing and stored on the connection. Null for a connection the
    /// user brought. Throws when Coolify cannot answer.
    /// </summary>
    Task<PlatformNetwork?> EnsureForNewAppAsync(ProviderCredential credential, CancellationToken cancellationToken);

    /// <summary>
    /// Run on every deploy of a platform app: re-ensures the user's network on the server the app runs
    /// on and says whether the app is on it. <paramref name="applicationServerUuid"/> is the server
    /// DeployAt recorded for the target, used when Coolify does not say. Never throws for a Coolify
    /// answer; a failure is a <see cref="PlatformNetworkPlacement.CouldNotCheck"/> line.
    /// </summary>
    Task<PlatformNetworkCheck> CheckOnDeployAsync(
        ProviderCredential credential,
        string? applicationId,
        string? applicationServerUuid,
        CancellationToken cancellationToken);
}

public sealed class PlatformDestinationService : IPlatformDestinationService
{
    /// <summary>The user's network name: the same 12 hex characters their Coolify project names end in.</summary>
    public static string NetworkNameFor(Guid userId) => $"deployat-u{PlatformUserTag.For(userId)}";

    private readonly DeployAIDbContext _db;
    private readonly IProviderNetworkDestinations _destinations;
    private readonly PlatformOptions _options;
    private readonly IPlatformPlacement? _placement;

    public PlatformDestinationService(
        DeployAIDbContext db,
        IProviderNetworkDestinations destinations,
        IOptions<PlatformOptions> options,
        IPlatformPlacement? placement = null)
    {
        _db = db;
        _destinations = destinations;
        _options = options.Value;
        _placement = placement;
    }

    /// <summary>The destination half of <see cref="EnsureForNewAppAsync"/>.</summary>
    public async Task<string?> EnsureAsync(ProviderCredential credential, CancellationToken cancellationToken) =>
        (await EnsureForNewAppAsync(credential, cancellationToken))?.DestinationUuid;

    public async Task<PlatformNetwork?> EnsureForNewAppAsync(ProviderCredential credential, CancellationToken cancellationToken)
    {
        if (!credential.IsPlatform)
        {
            return null;
        }

        EnsureEnabled();

        // Asked every time rather than trusting the stored id: a destination deleted in Coolify's UI is
        // made again here, and the stored id follows (CLAUDE.md, "a fix has to reach the resources that
        // already exist"). One list read per create or deploy; the create happens once per user and server.
        // Placement is read once and both halves come from it: asked twice, a dedicated server that became
        // ready in between gave an app a server_uuid and a destination_uuid on different servers (review
        // of 6.2/6.5). Once the user's dedicated server is ready the stored id becomes the one made there.
        var placement = await PlacementOfAsync(credential.UserId, cancellationToken);
        var destination = await EnsureOnAsync(placement.ServerUuid, credential.UserId, cancellationToken);
        await StoreAsync(credential, destination.Id, cancellationToken);
        return new PlatformNetwork(placement.ServerUuid.Trim(), destination.Id);
    }

    public async Task<PlatformNetworkCheck> CheckOnDeployAsync(
        ProviderCredential credential,
        string? applicationId,
        string? applicationServerUuid,
        CancellationToken cancellationToken)
    {
        if (!credential.IsPlatform)
        {
            return new PlatformNetworkCheck(PlatformNetworkPlacement.NotChecked, []);
        }

        PlatformPlacement placement;
        ProviderDestination forNewApps;
        try
        {
            EnsureEnabled();
            placement = await PlacementOfAsync(credential.UserId, cancellationToken);
            forNewApps = await EnsureOnAsync(placement.ServerUuid, credential.UserId, cancellationToken);
            await StoreAsync(credential, forNewApps.Id, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A stored network still lets creates go ahead on it; only a user with none yet is held back.
            return new PlatformNetworkCheck(PlatformNetworkPlacement.CouldNotCheck,
            [
                $"DeployAt could not check your private network on its servers: {Reason(ex)} This deploy goes ahead" +
                (string.IsNullOrWhiteSpace(credential.PlatformDestinationUuid)
                    ? "; new apps are not created on DeployAt's servers until the network can be made."
                    : "."),
            ]);
        }

        if (string.IsNullOrWhiteSpace(applicationId))
        {
            return new PlatformNetworkCheck(PlatformNetworkPlacement.NotChecked, []);
        }

        var read = await _destinations.ReadApplicationDestinationAsync(
            new ProviderCredentials(_options.SerializedCoolifyCredentials()), applicationId, cancellationToken);
        if (read is not { State: LiveReadState.Found, DestinationId: { } on })
        {
            return new PlatformNetworkCheck(PlatformNetworkPlacement.CouldNotCheck,
            [
                $"DeployAt could not check which network this app is on: {read.Reason ?? "Coolify did not say."}",
            ]);
        }

        // A destination uuid names one network on one server, so the user's own is an answer by itself.
        if (string.Equals(on, forNewApps.Id, StringComparison.Ordinal))
        {
            return new PlatformNetworkCheck(PlatformNetworkPlacement.Private, []);
        }

        // The server the app runs on: what Coolify says, else what DeployAt recorded for the target. A
        // destination belongs to one server, so the app is judged against the user's network there.
        var appServer = !string.IsNullOrWhiteSpace(read.ServerId) ? read.ServerId.Trim()
            : !string.IsNullOrWhiteSpace(applicationServerUuid) ? applicationServerUuid.Trim()
            : null;
        if (appServer is null)
        {
            // Without a server, "shares one with other users" would be a guess about a network that may
            // be on another server altogether (review of 6.2).
            return new PlatformNetworkCheck(PlatformNetworkPlacement.CouldNotCheck,
            [
                "DeployAt could not check which network this app is on: Coolify did not say which server it runs on.",
            ]);
        }

        // Nobody else runs anything on a user's dedicated server (6.5): every network on it is theirs.
        if (placement.IsDedicated && string.Equals(appServer, placement.ServerUuid.Trim(), StringComparison.Ordinal))
        {
            return new PlatformNetworkCheck(PlatformNetworkPlacement.Private, []);
        }

        string mine;
        try
        {
            mine = string.Equals(appServer, placement.ServerUuid.Trim(), StringComparison.Ordinal)
                ? forNewApps.Id
                : (await EnsureOnAsync(appServer, credential.UserId, cancellationToken)).Id;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PlatformNetworkCheck(PlatformNetworkPlacement.CouldNotCheck,
            [
                $"DeployAt could not check your private network on the server this app runs on: {Reason(ex)}",
            ]);
        }

        if (string.Equals(on, mine, StringComparison.Ordinal))
        {
            return new PlatformNetworkCheck(PlatformNetworkPlacement.Private, []);
        }

        // An app made before 6.2, on the network Coolify gives every server. DeployAt does not move it:
        // Coolify's move endpoint (POST /applications/{uuid}/migrate) is unverified for a move within one
        // server, and the app's databases would have to move with it or it loses them. Said on every
        // deploy instead of left silently reachable.
        return new PlatformNetworkCheck(PlatformNetworkPlacement.Shared,
        [
            "This app was set up on DeployAt's servers before each user had a private network, so it still " +
            "shares one with other users' apps, which can reach it and its databases by name. DeployAt cannot " +
            "move it for you yet; anything new DeployAt creates beside it stays on the same network so the two can still reach each other.",
        ]);
    }

    private void EnsureEnabled()
    {
        if (!_options.Enabled)
        {
            throw new DeployAIException(
                PlatformErrorCodes.Unavailable,
                "DeployAt's servers are not available right now. Your app is safe; try again later.");
        }
    }

    /// <summary>
    /// Stores the id in a context of its own. The caller's context may hold changes that are not ready to
    /// save, and saving it here wrote them too (review of 6.2). The caller's copy is updated in memory so
    /// the token it reads next carries the id.
    /// </summary>
    private async Task StoreAsync(ProviderCredential credential, string destinationId, CancellationToken cancellationToken)
    {
        if (string.Equals(credential.PlatformDestinationUuid, destinationId, StringComparison.Ordinal))
        {
            return;
        }

        await using (var own = new DeployAIDbContext((DbContextOptions<DeployAIDbContext>)_db.GetService<IDbContextOptions>()))
        {
            var stored = await own.ProviderCredentials.FirstOrDefaultAsync(c => c.Id == credential.Id, cancellationToken);
            if (stored is not null)
            {
                stored.PlatformDestinationUuid = destinationId;
                await own.SaveChangesAsync(cancellationToken);
            }
        }

        // Written to the caller's copy as already saved, so its next save does not write it again.
        var entry = _db.Entry(credential);
        credential.PlatformDestinationUuid = destinationId;
        if (entry.State is EntityState.Modified or EntityState.Unchanged)
        {
            entry.Property(c => c.PlatformDestinationUuid).OriginalValue = destinationId;
            entry.Property(c => c.PlatformDestinationUuid).IsModified = false;
        }
    }

    /// <summary>Where the user's new platform apps go: placement's answer (6.5), the shared server without it.</summary>
    private async Task<PlatformPlacement> PlacementOfAsync(Guid userId, CancellationToken cancellationToken) =>
        _placement is null
            ? new PlatformPlacement(_options.ServerUuid?.Trim() ?? string.Empty, false)
            : await _placement.PlaceAsync(userId, cancellationToken);

    private Task<ProviderDestination> EnsureOnAsync(string serverUuid, Guid userId, CancellationToken cancellationToken) =>
        _destinations.EnsureDestinationAsync(
            new ProviderCredentials(_options.SerializedCoolifyCredentials()),
            serverUuid.Trim(),
            NetworkNameFor(userId),
            cancellationToken);

    private static string Reason(Exception ex) => ex is DeployAIException ? ex.Message : $"an unexpected {ex.GetType().Name}.";
}
