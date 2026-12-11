using DeployAI.Core.Deployments;
using DeployAI.Core.Domains;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services.Platform;

/// <summary>What writing an app's platform record did.</summary>
/// <param name="Hostname">The app's <c>&lt;label&gt;.deployat.com</c>, or null when none was given.</param>
/// <param name="Address">The server address it should point at, or null when that could not be read — a reason to stop, not to guess.</param>
/// <param name="Written">Whether the record now stands at <paramref name="Address"/>.</param>
/// <param name="Message">One line for the deploy log, written for the user.</param>
public sealed record PlatformRecordOutcome(string? Hostname, string? Address, bool Written, string Message);

/// <summary>
/// Gives every app on DeployAt's own servers the address <c>&lt;app&gt;.deployat.com</c> (plan item 6.6,
/// owner decision D-R): an A record in the platform zone, written through the operator's DNS account
/// (<c>Platform__DnsProvider</c>, <c>Platform__DnsCredentials__*</c>, D-S), pointed at the server the app
/// runs on.
/// </summary>
/// <remarks>
/// <para>
/// This replaces the single wildcard record (<c>AppOptions.PlatformDomain</c>), which can point at one
/// server only: the second server DeployAt runs, or a dedicated one (plan item 6.5), would have had every
/// name in the zone sent to the first.
/// </para>
/// <para>
/// The record is ensured on every successful deploy and retried on every DNS tick, never written only at
/// creation: a write that ran in one state only is how a bought domain once waited out its deadline for a
/// record DeployAt owed it (docs/gaps/domains-and-certificates.md). The https:// FQDN is still never written
/// here: the address goes into the ordinary <see cref="ProjectDomain"/> lifecycle, whose reconciler sets it
/// only after a public resolver proves the name reaches the server.
/// </para>
/// </remarks>
public interface IPlatformDomainService
{
    /// <summary>The operator's DNS account is configured, so DeployAt writes the platform zone.</summary>
    bool IsConfigured { get; }

    /// <summary>
    /// Whether the name is under the platform domain while DeployAt writes that zone. Such names are given
    /// out only by DeployAt; a user attaching one by hand could take another user's address on a shared server.
    /// </summary>
    bool IsPlatformHostname(string hostname);

    /// <summary>
    /// After a successful deploy: gives the target its address if it has none, writes the record at the
    /// target's current server, and puts the address on its way to https. Returns the deploy log line, or
    /// null when the target is not a web-facing app on DeployAt's servers (nothing was done).
    /// </summary>
    Task<string?> EnsureOnDeployAsync(Guid deployTargetId, CancellationToken cancellationToken);

    /// <summary>Writes (upserts) the target's record at its server's current address. Never throws for a provider failure.</summary>
    Task<PlatformRecordOutcome> WriteRecordAsync(Guid deployTargetId, CancellationToken cancellationToken);

    /// <summary>Whether the target's record was last written at <paramref name="address"/>.</summary>
    Task<bool> IsWrittenAtAsync(Guid deployTargetId, string address, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the targets' records and forgets them. A record that could not be deleted keeps its row, so
    /// <see cref="ReleaseOrphansAsync"/> tries again. Never throws for a provider failure.
    /// </summary>
    Task ReleaseAsync(IReadOnlyCollection<Guid> deployTargetIds, CancellationToken cancellationToken);

    /// <summary>Releases the record of every target that was removed or deleted. Run by the hourly sweep.</summary>
    Task<int> ReleaseOrphansAsync(CancellationToken cancellationToken);
}

public sealed class PlatformDomainService : IPlatformDomainService
{
    /// <summary>
    /// Domain states the next deploy starts over from. Each is a reconciler that gave up; leaving it there
    /// would mean an app whose address failed once never gets one, however many deploys follow.
    /// </summary>
    private static readonly DomainStatus[] GaveUp =
    [
        DomainStatus.DnsFailed,
        DomainStatus.DnsUnverifiable,
        DomainStatus.CertificateFailed,
        DomainStatus.CertificateUnverifiable,
        DomainStatus.Conflicted,
        DomainStatus.Retired,
    ];

    private readonly DeployAIDbContext _db;
    private readonly PlatformOptions _options;
    private readonly IDnsZoneProviderFactory _dnsZones;
    private readonly IServerAddressProviderFactory _serverAddresses;
    private readonly IProviderCredentialTokenService _tokens;
    private readonly IDomainReconciliationScheduler _scheduler;
    private readonly TimeProvider _clock;
    private readonly ILogger<PlatformDomainService> _logger;

    public PlatformDomainService(
        DeployAIDbContext db,
        IOptions<PlatformOptions> options,
        IDnsZoneProviderFactory dnsZones,
        IServerAddressProviderFactory serverAddresses,
        IProviderCredentialTokenService tokens,
        IDomainReconciliationScheduler scheduler,
        TimeProvider clock,
        ILogger<PlatformDomainService> logger)
    {
        _db = db;
        _options = options.Value;
        _dnsZones = dnsZones;
        _serverAddresses = serverAddresses;
        _tokens = tokens;
        _scheduler = scheduler;
        _clock = clock;
        _logger = logger;
    }

    public bool IsConfigured => _options.DnsConfigured && _options.NormalizedDomain.Length > 0;

    public bool IsPlatformHostname(string hostname) =>
        IsConfigured && PlatformAppLabel.IsUnder(hostname, _options.NormalizedDomain);

    public async Task<string?> EnsureOnDeployAsync(Guid deployTargetId, CancellationToken cancellationToken)
    {
        var target = await LoadTargetAsync(deployTargetId, cancellationToken);
        if (target is null || !Serves(target))
        {
            return null;
        }

        if (!IsConfigured)
        {
            return "This app runs on DeployAt's servers, but DeployAt's own DNS is not set up " +
                   $"({PlatformOptions.SectionName}__{nameof(PlatformOptions.DnsProvider)}), so it keeps its server address for now.";
        }

        var outcome = await WriteRecordAsync(target, cancellationToken);
        if (!outcome.Written || outcome.Address is null || outcome.Hostname is null)
        {
            return outcome.Message;
        }

        var domain = await _db.ProjectDomains.FirstOrDefaultAsync(
            d => d.DeployTargetId == target.Id && d.Hostname == outcome.Hostname, cancellationToken);
        var now = _clock.GetUtcNow();

        if (domain is null)
        {
            domain = new ProjectDomain
            {
                Id = Guid.NewGuid(),
                ProjectId = target.ProjectId,
                DeployTargetId = target.Id,
                Hostname = outcome.Hostname,
                DisplayHostname = outcome.Hostname,
                Source = DomainSource.PlatformSubdomain,
                Status = DomainStatus.Pending,
                IsPrimary = !await _db.ProjectDomains.AnyAsync(d => d.ProjectId == target.ProjectId, cancellationToken),
                StatusMessage = $"Checking that {outcome.Hostname} reaches this app's server.",
                CreatedAt = now,
                UpdatedAt = now,
            };
            _db.ProjectDomains.Add(domain);
            await _db.SaveChangesAsync(cancellationToken);
            _scheduler.Start(domain.Id);
            return $"Gave this app its address {outcome.Hostname}, pointed at {outcome.Address}. " +
                   "It switches to https once DeployAt sees the name reach the server.";
        }

        // A domain proven against another address (the app moved server) is proven again before anything
        // trusts its certificate; one whose reconciler gave up starts over, so every deploy is a retry.
        var moved = domain.ExpectedAddress is { Length: > 0 } expected &&
                    !string.Equals(expected, outcome.Address, StringComparison.Ordinal);
        if (moved || GaveUp.Contains(domain.Status))
        {
            domain.Status = DomainStatus.Pending;
            domain.AttemptCount = 0;
            domain.DeadlineAt = null;
            domain.LastConclusiveStatus = null;
            domain.RoutingDeployTriggeredForAttempt = null;
            domain.StatusMessage = moved
                ? $"This app moved to {outcome.Address}. Checking {outcome.Hostname} reaches it there."
                : $"Checking {outcome.Hostname} again.";
            domain.UpdatedAt = now;
            await _db.SaveChangesAsync(cancellationToken);
            _scheduler.Start(domain.Id);
            return moved
                ? $"Pointed {outcome.Hostname} at this app's new server, {outcome.Address}; checking it again before https."
                : $"Pointed {outcome.Hostname} at {outcome.Address} and started checking it again.";
        }

        return domain.Status == DomainStatus.Active
            ? $"This app's address https://{outcome.Hostname} still points at {outcome.Address}."
            : $"Pointed {outcome.Hostname} at {outcome.Address}; still checking it before https.";
    }

    public async Task<PlatformRecordOutcome> WriteRecordAsync(Guid deployTargetId, CancellationToken cancellationToken)
    {
        var target = await LoadTargetAsync(deployTargetId, cancellationToken);
        if (target is null || !Serves(target))
        {
            return new PlatformRecordOutcome(null, null, false, "This app does not get an address on DeployAt's domain.");
        }

        if (!IsConfigured)
        {
            return new PlatformRecordOutcome(null, null, false, "DeployAt's own DNS is not set up.");
        }

        return await WriteRecordAsync(target, cancellationToken);
    }

    public async Task<bool> IsWrittenAtAsync(Guid deployTargetId, string address, CancellationToken cancellationToken)
    {
        var record = await _db.PlatformDnsRecords.AsNoTracking()
            .FirstOrDefaultAsync(r => r.DeployTargetId == deployTargetId, cancellationToken);
        return record is { RecordId: not null } && string.Equals(record.Address, address, StringComparison.Ordinal);
    }

    public async Task ReleaseAsync(IReadOnlyCollection<Guid> deployTargetIds, CancellationToken cancellationToken)
    {
        if (deployTargetIds.Count == 0)
        {
            return;
        }

        var records = await _db.PlatformDnsRecords
            .Where(r => deployTargetIds.Contains(r.DeployTargetId))
            .ToListAsync(cancellationToken);
        await ReleaseRecordsAsync(records, cancellationToken);
    }

    public async Task<int> ReleaseOrphansAsync(CancellationToken cancellationToken)
    {
        // Past the query filter: a removed target is hidden by it, and is exactly the one to release.
        var liveTargets = _db.DeployTargets.IgnoreQueryFilters()
            .Where(t => t.RemovedAt == null)
            .Select(t => t.Id);
        var orphans = await _db.PlatformDnsRecords
            .Where(r => !liveTargets.Contains(r.DeployTargetId))
            .ToListAsync(cancellationToken);
        return await ReleaseRecordsAsync(orphans, cancellationToken);
    }

    private async Task<int> ReleaseRecordsAsync(IReadOnlyList<PlatformDnsRecord> records, CancellationToken cancellationToken)
    {
        if (records.Count == 0)
        {
            return 0;
        }

        var released = 0;
        var provider = ZoneProvider();
        foreach (var record in records)
        {
            if (record is { ZoneId: { } zoneId, RecordId: { } recordId })
            {
                if (provider is null)
                {
                    // The record stands and nothing configured can delete it: keep the row so it is not lost.
                    _logger.LogWarning(
                        "The DNS record for {Hostname} cannot be released: DeployAt's own DNS is not configured.", record.Hostname);
                    continue;
                }

                try
                {
                    await provider.DeleteRecordAsync(OperatorCredentials(provider), zoneId, recordId, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Could not release the DNS record for {Hostname}; the hourly sweep will retry.", record.Hostname);
                    continue;
                }
            }

            _db.PlatformDnsRecords.Remove(record);
            released++;
        }

        await _db.SaveChangesAsync(cancellationToken);
        return released;
    }

    private async Task<PlatformRecordOutcome> WriteRecordAsync(DeployTarget target, CancellationToken cancellationToken)
    {
        var record = await AllocateAsync(target, cancellationToken);

        var addresses = _serverAddresses.GetServerAddressProvider(target.ProviderName);
        string? address = null;
        if (addresses is not null)
        {
            try
            {
                // The server this target runs on, not a constant: a dedicated server (plan item 6.5) has its
                // own address, and the shared server's default applies only to a target that names none.
                var credentials = new ProviderCredentials(await _tokens.GetTokenAsync(target.Credential, cancellationToken));
                var server = string.IsNullOrWhiteSpace(target.CoolifyServerUuid) ? _options.ServerUuid : target.CoolifyServerUuid;
                address = await addresses.TryGetServerAddressAsync(credentials, server, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not read the server address for {Hostname}.", record.Hostname);
            }
        }

        if (string.IsNullOrWhiteSpace(address))
        {
            return new PlatformRecordOutcome(record.Hostname, null, false,
                $"Could not work out which server address {record.Hostname} should point at, so it was not written this time.");
        }

        var provider = ZoneProvider();
        if (provider is null)
        {
            return new PlatformRecordOutcome(record.Hostname, address, false,
                $"DeployAt's DNS provider \"{_options.DnsProvider}\" is not one it can write to, so {record.Hostname} was not written.");
        }

        try
        {
            var credentials = OperatorCredentials(provider);
            var zones = await provider.ListZonesAsync(credentials, cancellationToken);
            var zone = zones
                .Where(z => z.IsReady && PlatformAppLabel.IsUnder(record.Hostname, z.Name))
                .OrderByDescending(z => z.Name.Length)
                .FirstOrDefault();
            if (zone is null)
            {
                return new PlatformRecordOutcome(record.Hostname, address, false,
                    $"DeployAt's DNS account does not serve {_options.NormalizedDomain}, so {record.Hostname} was not written.");
            }

            var written = await provider.UpsertAddressRecordAsync(credentials, zone.Id, record.Hostname, address, cancellationToken);
            record.ZoneId = zone.Id;
            record.RecordId = written.RecordId;
            record.Address = address;
            record.UpdatedAt = _clock.GetUtcNow();
            await _db.SaveChangesAsync(cancellationToken);
            return new PlatformRecordOutcome(record.Hostname, address, true, $"Pointed {record.Hostname} at {address}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not write the DNS record for {Hostname}.", record.Hostname);
            return new PlatformRecordOutcome(record.Hostname, address, false,
                $"Could not write {record.Hostname} this time; the next deploy or check tries again.");
        }
    }

    /// <summary>The target's stored label, or a new one that no other app holds. Saved before any write.</summary>
    private async Task<PlatformDnsRecord> AllocateAsync(DeployTarget target, CancellationToken cancellationToken)
    {
        var existing = await _db.PlatformDnsRecords.FirstOrDefaultAsync(r => r.DeployTargetId == target.Id, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var role = DeployTargetConfig.Parse(target.ConfigJson).Role;
        for (var length = PlatformAppLabel.DefaultSuffixLength; length <= PlatformAppLabel.MaxSuffixLength; length += 2)
        {
            var label = PlatformAppLabel.Build(target.Project.Name, target.Id, role, length);
            var hostname = $"{label}.{_options.NormalizedDomain}";
            var taken = await _db.PlatformDnsRecords.AnyAsync(r => r.Label == label || r.Hostname == hostname, cancellationToken) ||
                        await _db.ProjectDomains.AnyAsync(d => d.Hostname == hostname, cancellationToken);
            if (taken)
            {
                continue;
            }

            var now = _clock.GetUtcNow();
            var record = new PlatformDnsRecord
            {
                Id = Guid.NewGuid(),
                DeployTargetId = target.Id,
                UserId = target.Project.UserId,
                Label = label,
                Hostname = hostname,
                CreatedAt = now,
                UpdatedAt = now,
            };
            _db.PlatformDnsRecords.Add(record);
            // Saved now, so the unique indexes settle a race with another deploy before any record is written.
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
                return record;
            }
            catch (DbUpdateException)
            {
                // Lost the race: the reconciler's tick and a deploy's EnsureOnDeployAsync both allocate for a
                // target with no address. Left Added in this scoped context, the row made the orchestrator's next
                // SaveChangesAsync throw the same violation and failed a deploy that had succeeded. Detached, then
                // the winner's row is the answer; a label another target took is retried at the next length.
                _db.Entry(record).State = EntityState.Detached;
                var winner = await _db.PlatformDnsRecords.FirstOrDefaultAsync(r => r.DeployTargetId == target.Id, cancellationToken);
                if (winner is not null)
                {
                    return winner;
                }
            }
        }

        throw new InvalidOperationException($"No free address on {_options.NormalizedDomain} for deploy target {target.Id}.");
    }

    private async Task<DeployTarget?> LoadTargetAsync(Guid deployTargetId, CancellationToken cancellationToken) =>
        await _db.DeployTargets
            .Include(t => t.Project)
            .Include(t => t.Credential)
            .FirstOrDefaultAsync(t => t.Id == deployTargetId, cancellationToken);

    /// <summary>A website or server on DeployAt's own Coolify. A user's own Coolify and its domains are untouched.</summary>
    private static bool Serves(DeployTarget target)
    {
        if (target.Credential is not { IsPlatform: true } ||
            !string.Equals(target.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var role = DeployTargetConfig.Parse(target.ConfigJson).Role;
        return string.Equals(role, DeploymentPartRoles.Website, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(role, DeploymentPartRoles.Server, StringComparison.OrdinalIgnoreCase);
    }

    private IDnsZoneProvider? ZoneProvider() =>
        string.IsNullOrWhiteSpace(_options.DnsProvider) ? null : _dnsZones.GetZoneProvider(_options.DnsProvider.Trim());

    private ProviderCredentials OperatorCredentials(IDnsZoneProvider provider) =>
        provider.PackCredential(_options.DnsCredentials);
}
