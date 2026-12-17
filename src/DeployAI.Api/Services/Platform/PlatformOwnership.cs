using DeployAI.Core.Exceptions;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.Platform;

/// <summary>
/// The record of what DeployAt created for whom on its shared Coolify (plan item 6.1), written wherever a
/// resource is created on a platform connection: the wizard's create, the two-app switch, a worker, a
/// database, a preview copy.
/// </summary>
/// <remarks>
/// Only the wizard's create recorded at first, so an app DeployAt made itself (the API beside a compose
/// website, a worker, a database) was "not found" to the env, compose-domain and binding routes of the
/// user it was made for. A static over the context rather than a service: every creation path already
/// holds the context and saves it, and adding a dependency to each was the larger change.
/// </remarks>
public static class PlatformOwnership
{
    /// <summary>
    /// Adds the record when <paramref name="credentialId"/> is a platform connection; does nothing for a
    /// connection the user brought. The caller saves. Throws when the uuid is another user's.
    /// </summary>
    public static async Task RecordIfPlatformAsync(
        DeployAIDbContext db, Guid credentialId, string? uuid, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(uuid))
        {
            return;
        }

        var connection = db.ProviderCredentials.Local.FirstOrDefault(c => c.Id == credentialId)
            ?? await db.ProviderCredentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == credentialId, cancellationToken);
        if (connection is not { IsPlatform: true })
        {
            return;
        }

        Record(db, connection.UserId, uuid, await OwnerAsync(db, uuid, cancellationToken), TimeProvider.System);
    }

    /// <summary>Who the uuid is recorded for, counting records added but not yet saved.</summary>
    internal static async Task<Guid?> OwnerAsync(DeployAIDbContext db, string uuid, CancellationToken cancellationToken)
    {
        var trimmed = uuid.Trim();
        var pending = db.PlatformApplications.Local.FirstOrDefault(a => a.ApplicationUuid == trimmed);
        if (pending is not null)
        {
            return pending.UserId;
        }

        var stored = await db.PlatformApplications.AsNoTracking()
            .FirstOrDefaultAsync(a => a.ApplicationUuid == trimmed, cancellationToken);
        return stored?.UserId;
    }

    /// <summary>
    /// Adds the record unless it is already this user's. A uuid recorded for someone else used to be
    /// skipped quietly, and the caller went on to hand it to the new user as theirs.
    /// </summary>
    internal static void Record(DeployAIDbContext db, Guid userId, string uuid, Guid? currentOwner, TimeProvider clock)
    {
        if (currentOwner == userId)
        {
            return;
        }

        if (currentOwner is not null)
        {
            throw new DeployAIException(PlatformErrorCodes.NotFound, "We couldn't find that app on DeployAt's servers.");
        }

        db.PlatformApplications.Add(new PlatformApplication
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            ApplicationUuid = uuid.Trim(),
            CreatedAt = clock.GetUtcNow(),
        });
    }
}
