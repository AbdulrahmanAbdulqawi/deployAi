namespace DeployAI.Data.Entities;

/// <summary>
/// An app's address on DeployAt's own domain (plan item 6.6, D-R): the label given to one deploy target
/// on DeployAt's servers, and the A record DeployAt wrote for it in the operator's DNS zone.
/// </summary>
/// <remarks>
/// <para>
/// Kept apart from <see cref="ProjectDomain"/> because it has to outlive it. A removed app's domains are
/// deleted with it (<c>SoftRemoveTargetAsync</c>), and a deleted project's cascade away, and a record id
/// that went with them would leave an A record in deployat.com pointing at a server that no longer runs
/// the app — the "a DNS record DeployAt wrote for such a domain is not released" gap, for a zone every
/// user shares. Nothing here is a foreign key for the same reason: the row stays until its record has
/// actually been deleted, and the hourly sweep deletes the records of targets that are gone.
/// </para>
/// <para>
/// <see cref="Label"/> and <see cref="Hostname"/> are unique across every user, so two apps can never be
/// given one address, whatever the allocator gets wrong or however two deploys race.
/// </para>
/// </remarks>
public class PlatformDnsRecord
{
    public Guid Id { get; set; }

    /// <summary>The deploy target the address belongs to. One address per target.</summary>
    public Guid DeployTargetId { get; set; }

    /// <summary>The user the target belonged to when the label was given; for audit, not authorisation.</summary>
    public Guid UserId { get; set; }

    /// <summary>The DNS label, e.g. <c>shop-k3x9q2</c>. Given once and never derived again.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary><c>{Label}.{platform domain}</c>, lowercase ASCII, no trailing dot.</summary>
    public string Hostname { get; set; } = string.Empty;

    /// <summary>The zone the record was written into; null until a write succeeded.</summary>
    public string? ZoneId { get; set; }

    /// <summary>The provider's id for the A record; null until a write succeeded.</summary>
    public string? RecordId { get; set; }

    /// <summary>The server address the record points at, as of the last successful write.</summary>
    public string? Address { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
