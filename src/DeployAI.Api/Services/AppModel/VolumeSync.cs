using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.AppModel;

/// <summary>
/// Puts a service's confirmed volumes on its Coolify app on every deploy (doc 14 §5, plan item 3.44).
/// </summary>
public interface IVolumeSync
{
    /// <summary>
    /// Reconciles <paramref name="target"/>'s volumes and returns what happened as deploy-log lines.
    /// Advisory: never throws for a provider or database failure.
    /// </summary>
    Task<IReadOnlyList<string>> SyncAsync(Project project, DeployTarget target, ProviderCredentials creds, CancellationToken ct);
}

/// <inheritdoc />
/// <remarks>
/// <para>
/// Run on every deploy, not when a volume is confirmed: an operation that runs once at creation never
/// reaches the app that already exists, which is how a bucket's CORS rule and the server Dockerfile were
/// both lost (CLAUDE.md, "A fix has to reach the resources that already exist"). Ensuring is idempotent,
/// so a deploy with nothing to do writes nothing.
/// </para>
/// <para>
/// Deleting a volume deletes the user's files, so it is never done on the strength of a row alone: a
/// removed row is proposed through <see cref="IRemovalConsentService"/>, and only an approval that the
/// sync this very run made still shows is applied (DD-7). A live storage no row owns is someone else's —
/// a volume made in Coolify's UI, or a file storage — and is never proposed or touched.
/// </para>
/// <para>
/// When the storages cannot be read, nothing is created and no consent is synced: a blind run would
/// propose nothing, and syncing an empty proposal set withdraws every approval the user gave.
/// </para>
/// </remarks>
public sealed class VolumeSync(
    DeployAIDbContext db,
    IProviderFactory providers,
    IRemovalConsentService consent,
    ILogger<VolumeSync> logger) : IVolumeSync
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> SyncAsync(Project project, DeployTarget target, ProviderCredentials creds, CancellationToken ct)
    {
        var lines = new List<string>();
        var serviceName = "this app";
        try
        {
            if (target.ServiceId is not { } serviceId || string.IsNullOrWhiteSpace(target.ProviderProjectId))
                return lines;
            var applicationId = target.ProviderProjectId;

            serviceName = await db.Services.AsNoTracking()
                .Where(s => s.Id == serviceId)
                .Select(s => s.Name)
                .FirstOrDefaultAsync(ct) ?? serviceName;

            // A row created on another instance of the service belongs to that instance's deploy: ensuring
            // it here would make a second, empty volume, and proposing its removal here would delete the
            // wrong app's storage.
            var rows = (await db.Volumes
                    .Where(v => v.ProjectId == project.Id && v.ServiceId == serviceId)
                    .ToListAsync(ct))
                .Where(v => v.DeployTargetId is null || v.DeployTargetId == target.Id)
                .OrderBy(v => v.MountPath, StringComparer.Ordinal)
                .ToList();
            if (rows.Count == 0)
                return lines;

            foreach (var row in rows.Where(v => v.RemovedAt is null && v.ConfirmedAt is null))
            {
                lines.Add($"{row.DeclaredIn ?? "The repository"} declares a volume at {row.MountPath} for {serviceName}; " +
                          "confirm it in Settings, Volumes to keep its files across deploys.");
            }

            // Never created, so there are no files to protect: the row goes with no provider call.
            var uncreated = rows.Where(v => v.RemovedAt is not null && v.ProviderStorageId is null).ToList();
            if (uncreated.Count > 0)
            {
                db.Volumes.RemoveRange(uncreated);
                await db.SaveChangesAsync(ct);
            }

            var desired = rows.Where(v => v.RemovedAt is null && v.ConfirmedAt is not null).ToList();
            var removed = rows.Where(v => v.RemovedAt is not null && v.ProviderStorageId is not null).ToList();
            if (desired.Count == 0 && removed.Count == 0)
                return lines;

            if (providers.GetProvider(target.ProviderName) is not IProviderVolumes volumes)
            {
                lines.Add(CouldNotCheckLine(serviceName, "this provider does not manage volumes"));
                return lines;
            }

            var read = await volumes.ReadAsync(creds, applicationId, ct);
            if (read.State != LiveReadState.Found)
            {
                var reason = read.State == LiveReadState.NotFound
                    ? "the app was not found on the provider"
                    : read.Reason ?? "the app's storages could not be read";
                lines.Add(CouldNotCheckLine(serviceName, reason));
                return lines;
            }

            var now = DateTimeOffset.UtcNow;
            foreach (var row in desired)
            {
                var name = VolumeNames.For(applicationId, row.Name);
                var result = await volumes.EnsureAsync(creds, applicationId, new VolumeSpec(name, row.MountPath), ct);
                switch (result.Outcome)
                {
                    case VolumeEnsureOutcome.Created or VolumeEnsureOutcome.AlreadyPresent:
                        if (result.StorageId is not null &&
                            (row.ProviderStorageId != result.StorageId || row.DeployTargetId != target.Id))
                        {
                            row.ProviderStorageId = result.StorageId;
                            row.DeployTargetId = target.Id;
                            row.UpdatedAt = now;
                        }

                        if (result.Outcome == VolumeEnsureOutcome.Created)
                        {
                            lines.Add($"Created volume {name} at {row.MountPath} on {serviceName}.");
                            if (result.StorageId is null && result.Reason is not null)
                                lines.Add($"{result.Reason} DeployAt will look for it again on the next deploy.");
                        }

                        break;
                    default:
                        lines.Add($"Could not add the volume at {row.MountPath} on {serviceName}: " +
                                  $"{(result.Reason ?? "the provider did not say why").TrimEnd('.')}.");
                        break;
                }
            }

            await db.SaveChangesAsync(ct);

            var live = read.Volumes.Select(v => v.StorageId).ToHashSet(StringComparer.Ordinal);
            var candidates = new List<RemovalCandidate>();
            var removedByStorage = new Dictionary<string, Volume>(StringComparer.Ordinal);
            foreach (var row in removed)
            {
                if (!live.Contains(row.ProviderStorageId!))
                {
                    // Already gone from the app, so there is nothing left to consent to.
                    db.Volumes.Remove(row);
                    continue;
                }

                removedByStorage[row.ProviderStorageId!] = row;
                candidates.Add(new RemovalCandidate(RemovalKind.Volume, target.Id, serviceId, row.ProviderStorageId!,
                    $"The volume at {row.MountPath} on {serviceName} is no longer wanted; removing it deletes the files in it."));
            }

            await db.SaveChangesAsync(ct);

            // Every successful read, candidates or not: an approval the plan no longer shows is withdrawn.
            var proposals = await consent.SyncAsync(project.Id, RemovalKind.Volume, target.Id, candidates, ct);
            var approved = await consent.ApprovedAsync(project.Id, RemovalKind.Volume, target.Id, ct);
            var applied = new HashSet<string>(StringComparer.Ordinal);
            foreach (var proposal in approved)
            {
                if (!removedByStorage.TryGetValue(proposal.Subject, out var row))
                    continue;

                string? why = null;
                try
                {
                    if (!await volumes.DeleteAsync(creds, applicationId, proposal.Subject, ct))
                        why = "the provider did not confirm the removal";
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // The exception text stays in the server log: a provider's response can carry a token.
                    logger.LogWarning(ex, "Could not remove volume {StorageId} from {App}", proposal.Subject, applicationId);
                    why = CronTaskSync.Describe(ex);
                }

                if (why is not null)
                {
                    // Recorded as failed, so the next deploy proposes it again and asks for consent anew.
                    await consent.RecordOutcomeAsync(proposal.Id, applied: false, why, ct);
                    lines.Add($"Could not remove the volume at {row.MountPath} on {serviceName}: {why}.");
                    continue;
                }

                await consent.RecordOutcomeAsync(proposal.Id, applied: true, "Removed the volume and the files in it.", ct);
                db.Volumes.Remove(row);
                await db.SaveChangesAsync(ct);
                applied.Add(proposal.Subject);
                lines.Add($"Removed the volume at {row.MountPath} on {serviceName} and the files in it.");
            }

            foreach (var (subject, row) in removedByStorage)
            {
                if (!applied.Contains(subject) && proposals.TryGetValue(subject, out var proposal) &&
                    proposal.Status == RemovalStatusValues.Proposed)
                {
                    lines.Add($"The volume at {row.MountPath} on {serviceName} is kept, with its files, until you approve " +
                              "its removal in Removals.");
                }
            }

            var hasVolume = desired.Any(v => v.ProviderStorageId is not null) ||
                            removedByStorage.Keys.Any(k => !applied.Contains(k));
            if (hasVolume)
                lines.Add(VolumeWarnings.ZeroDowntime);

            return lines;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The exception text stays in the server log: a provider's response can carry a token.
            logger.LogWarning(ex, "Volume sync failed for deploy target {TargetId}", target.Id);
            lines.Add($"Could not check volumes on {serviceName} ({CronTaskSync.Describe(ex)}); " +
                      "some may not have been created or removed.");
            return lines;
        }
    }

    private static string CouldNotCheckLine(string serviceName, string reason) =>
        $"Could not check volumes on {serviceName} ({reason}); none were created or removed.";
}
