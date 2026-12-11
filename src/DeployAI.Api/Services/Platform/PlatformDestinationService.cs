using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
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

/// <summary>
/// Each user's own Docker network on DeployAt's shared server (plan item 6.2, owner decision D-Q).
/// </summary>
public interface IPlatformDestinationService
{
    /// <summary>
    /// The user's destination on the platform server, made when there is none and stored on the
    /// connection. Null for a connection the user brought. Throws when Coolify cannot answer.
    /// </summary>
    Task<string?> EnsureAsync(ProviderCredential credential, CancellationToken cancellationToken);

    /// <summary>
    /// Run on every deploy of a platform app: re-ensures the user's network and says whether the app
    /// is on it. Never throws for a Coolify answer; a failure is a <see cref="PlatformNetworkPlacement.CouldNotCheck"/> line.
    /// </summary>
    Task<PlatformNetworkCheck> CheckOnDeployAsync(
        ProviderCredential credential,
        string? applicationId,
        CancellationToken cancellationToken);
}

public sealed class PlatformDestinationService : IPlatformDestinationService
{
    /// <summary>The user's network name: the same 12 hex characters their Coolify project names end in.</summary>
    public static string NetworkNameFor(Guid userId) => $"deployat-u{userId.ToString("N")[..12]}";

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

    public async Task<string?> EnsureAsync(ProviderCredential credential, CancellationToken cancellationToken)
    {
        if (!credential.IsPlatform)
        {
            return null;
        }

        if (!_options.Enabled)
        {
            throw new DeployAIException(
                PlatformErrorCodes.Unavailable,
                "DeployAt's servers are not available right now. Your app is safe; try again later.");
        }

        // Asked every time rather than trusting the stored id: a destination deleted in Coolify's UI is
        // made again here, and the stored id follows (CLAUDE.md, "a fix has to reach the resources that
        // already exist"). One list read per deploy; the create happens once per user and server.
        // On the server placement picks for the user's new apps (6.5): a destination belongs to one
        // server, so once their dedicated server is ready the stored id becomes the one made there.
        var placement = await PlacementOfAsync(credential.UserId, cancellationToken);
        var destination = await EnsureOnAsync(placement.ServerUuid, credential.UserId, cancellationToken);

        if (!string.Equals(credential.PlatformDestinationUuid, destination.Id, StringComparison.Ordinal))
        {
            credential.PlatformDestinationUuid = destination.Id;
            await SaveAsync(credential, destination.Id, cancellationToken);
        }

        return destination.Id;
    }

    public async Task<PlatformNetworkCheck> CheckOnDeployAsync(
        ProviderCredential credential,
        string? applicationId,
        CancellationToken cancellationToken)
    {
        if (!credential.IsPlatform)
        {
            return new PlatformNetworkCheck(PlatformNetworkPlacement.NotChecked, []);
        }

        string destination;
        PlatformPlacement placement;
        try
        {
            placement = await PlacementOfAsync(credential.UserId, cancellationToken);
            destination = (await EnsureAsync(credential, cancellationToken))!;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PlatformNetworkCheck(PlatformNetworkPlacement.CouldNotCheck,
            [
                $"DeployAt could not check your private network on its servers: {Reason(ex)} " +
                "This deploy goes ahead; new apps and databases are not created there until the network can be checked.",
            ]);
        }

        if (string.IsNullOrWhiteSpace(applicationId))
        {
            return new PlatformNetworkCheck(PlatformNetworkPlacement.NotChecked, []);
        }

        var read = await _destinations.ReadApplicationDestinationAsync(
            new ProviderCredentials(_options.SerializedCoolifyCredentials()), applicationId, cancellationToken);

        // Nobody else runs anything on a user's dedicated server (6.5): every network on it is theirs.
        if (placement.IsDedicated && read.State == LiveReadState.Found &&
            string.Equals(read.ServerId, placement.ServerUuid, StringComparison.Ordinal))
        {
            return new PlatformNetworkCheck(PlatformNetworkPlacement.Private, []);
        }

        // An app on another server than new apps go to (one made on the shared server before the user's
        // dedicated server was ready) is judged against the user's network on that server, not this one.
        if (read is { State: LiveReadState.Found, ServerId: { } appServer } &&
            !string.Equals(appServer, placement.ServerUuid, StringComparison.Ordinal))
        {
            try
            {
                destination = (await EnsureOnAsync(appServer, credential.UserId, cancellationToken)).Id;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new PlatformNetworkCheck(PlatformNetworkPlacement.CouldNotCheck,
                [
                    $"DeployAt could not check your private network on the server this app runs on: {Reason(ex)}",
                ]);
            }
        }

        if (read is { State: LiveReadState.Found, DestinationId: { } on } &&
            string.Equals(on, destination, StringComparison.Ordinal))
        {
            return new PlatformNetworkCheck(PlatformNetworkPlacement.Private, []);
        }

        if (read is { State: LiveReadState.Found, DestinationId: not null })
        {
            // An app made before 6.2, on the network Coolify gives every server. DeployAt does not move it:
            // Coolify's move endpoint (POST /applications/{uuid}/migrate) is unverified for a move within
            // one server, and the app's databases would have to move with it or it loses them. Said on
            // every deploy instead of left silently reachable.
            return new PlatformNetworkCheck(PlatformNetworkPlacement.Shared,
            [
                "This app was set up on DeployAt's servers before each user had a private network, so it still " +
                "shares one with other users' apps, which can reach it and its databases by name. DeployAt cannot " +
                "move it for you yet; anything new DeployAt creates beside it stays on the same network so the two can still reach each other.",
            ]);
        }

        return new PlatformNetworkCheck(PlatformNetworkPlacement.CouldNotCheck,
        [
            $"DeployAt could not check which network this app is on: {read.Reason ?? "Coolify did not say."}",
        ]);
    }

    /// <summary>
    /// Stores the id through the row this context tracks, which is <paramref name="credential"/> itself
    /// when the caller loaded it here and a fresh read when the caller's copy is detached or untracked.
    /// </summary>
    private async Task SaveAsync(ProviderCredential credential, string destinationId, CancellationToken cancellationToken)
    {
        var stored = await _db.ProviderCredentials.FindAsync([credential.Id], cancellationToken);
        if (stored is null)
        {
            return;
        }

        stored.PlatformDestinationUuid = destinationId;
        await _db.SaveChangesAsync(cancellationToken);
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
