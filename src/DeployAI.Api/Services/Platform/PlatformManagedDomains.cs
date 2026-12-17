using DeployAI.Core.Domains;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.Platform;

/// <summary>
/// Which domains are the address plan item 6.6 gave an app on DeployAt's servers, and so DeployAt's to
/// write, rewrite and keep.
/// </summary>
/// <remarks>
/// Names under the platform domain predate 6.6: the old wildcard flow (<c>App__PlatformDomain</c>) gave
/// them out with the same <see cref="DomainSource.PlatformSubdomain"/> source, possibly to an app on a
/// user's own Coolify. Counting every such name as managed made them unremovable, sent their Pending tick
/// to write the record of a different hostname (or of none) until they stuck DnsUnverifiable, and had the
/// health check claim it rewrote a record it never wrote. Only the exact hostname recorded in
/// <see cref="PlatformDnsRecord"/> for the domain's own target, on a DeployAt connection, is managed;
/// every other name behaves as it did before 6.6.
/// </remarks>
public static class PlatformManagedDomains
{
    public static async Task<bool> IsManagedAsync(
        DeployAIDbContext db,
        IPlatformDomainService? platform,
        ProjectDomain domain,
        CancellationToken cancellationToken)
    {
        if (platform is null ||
            domain.Source != DomainSource.PlatformSubdomain ||
            !platform.IsPlatformHostname(domain.Hostname))
        {
            return false;
        }

        var hostname = domain.Hostname.Trim().TrimEnd('.').ToLowerInvariant();
        var recorded = await db.PlatformDnsRecords.AsNoTracking()
            .AnyAsync(r => r.DeployTargetId == domain.DeployTargetId && r.Hostname == hostname, cancellationToken);
        if (!recorded)
        {
            return false;
        }

        return await db.DeployTargets.AsNoTracking()
            .AnyAsync(t => t.Id == domain.DeployTargetId && t.Credential.IsPlatform, cancellationToken);
    }
}
