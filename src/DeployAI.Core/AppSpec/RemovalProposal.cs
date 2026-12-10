namespace DeployAI.Core.AppSpec;

/// <summary>
/// What a removal DeployAt proposes would delete (doc 14 DD-7, plan item 3.21). DD-7 lets the
/// reconciler delete only with the user's consent shown in the plan; this is the kind of thing that
/// consent is recorded for.
/// </summary>
public enum RemovalKind
{
    /// <summary>A provider application DeployAt made and the latest plan no longer wants.</summary>
    Application,

    /// <summary>An environment key DeployAt bound earlier and no longer binds.</summary>
    EnvKey,

    /// <summary>
    /// A persistent volume DeployAt created and the user or the repository no longer wants. Removing it
    /// deletes the data in it, so it is only ever removed with consent (plan item 3.42).
    /// </summary>
    Volume
}

/// <summary>
/// Where a proposed removal stands. Only <see cref="Approved"/> may ever be applied, and an approval
/// counts only while the latest plan still shows the same removal: a candidate the plan stops showing
/// becomes <see cref="Withdrawn"/>, so consent given for one situation never applies to another.
/// </summary>
public enum RemovalStatus
{
    /// <summary>The latest plan shows this removal and the user has not decided.</summary>
    Proposed,

    /// <summary>The user agreed to the removal; it has not been applied yet.</summary>
    Approved,

    /// <summary>The user said no. A later plan showing the same removal does not ask again.</summary>
    Dismissed,

    /// <summary>The latest plan no longer shows this removal, so any earlier approval no longer counts.</summary>
    Withdrawn,

    /// <summary>The removal was carried out.</summary>
    Applied,

    /// <summary>Carrying out the removal was tried and did not succeed.</summary>
    Failed
}

/// <summary>The persisted and wire string values of <see cref="RemovalKind"/>, following <see cref="ServiceKindValues"/>.</summary>
public static class RemovalKindValues
{
    /// <summary>Stored value of <see cref="RemovalKind.Application"/>.</summary>
    public const string Application = "application";

    /// <summary>Stored value of <see cref="RemovalKind.EnvKey"/>.</summary>
    public const string EnvKey = "env-key";

    /// <summary>Stored value of <see cref="RemovalKind.Volume"/>.</summary>
    public const string Volume = "volume";

    /// <summary>Converts a <see cref="RemovalKind"/> to its stored string value.</summary>
    public static string ToValue(RemovalKind kind) => kind switch
    {
        RemovalKind.Application => Application,
        RemovalKind.EnvKey => EnvKey,
        RemovalKind.Volume => Volume,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown removal kind.")
    };

    /// <summary>Parses a stored removal kind value, case-insensitively.</summary>
    public static bool TryParse(string? value, out RemovalKind kind)
    {
        foreach (var candidate in Enum.GetValues<RemovalKind>())
        {
            if (string.Equals(value, ToValue(candidate), StringComparison.OrdinalIgnoreCase))
            {
                kind = candidate;
                return true;
            }
        }

        kind = default;
        return false;
    }
}

/// <summary>The persisted and wire string values of <see cref="RemovalStatus"/>, following <see cref="ServiceKindValues"/>.</summary>
public static class RemovalStatusValues
{
    /// <summary>Stored value of <see cref="RemovalStatus.Proposed"/>.</summary>
    public const string Proposed = "proposed";

    /// <summary>Stored value of <see cref="RemovalStatus.Approved"/>.</summary>
    public const string Approved = "approved";

    /// <summary>Stored value of <see cref="RemovalStatus.Dismissed"/>.</summary>
    public const string Dismissed = "dismissed";

    /// <summary>Stored value of <see cref="RemovalStatus.Withdrawn"/>.</summary>
    public const string Withdrawn = "withdrawn";

    /// <summary>Stored value of <see cref="RemovalStatus.Applied"/>.</summary>
    public const string Applied = "applied";

    /// <summary>Stored value of <see cref="RemovalStatus.Failed"/>.</summary>
    public const string Failed = "failed";

    /// <summary>Converts a <see cref="RemovalStatus"/> to its stored string value.</summary>
    public static string ToValue(RemovalStatus status) => status switch
    {
        RemovalStatus.Proposed => Proposed,
        RemovalStatus.Approved => Approved,
        RemovalStatus.Dismissed => Dismissed,
        RemovalStatus.Withdrawn => Withdrawn,
        RemovalStatus.Applied => Applied,
        RemovalStatus.Failed => Failed,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown removal status.")
    };

    /// <summary>Parses a stored removal status value, case-insensitively.</summary>
    public static bool TryParse(string? value, out RemovalStatus status)
    {
        foreach (var candidate in Enum.GetValues<RemovalStatus>())
        {
            if (string.Equals(value, ToValue(candidate), StringComparison.OrdinalIgnoreCase))
            {
                status = candidate;
                return true;
            }
        }

        status = default;
        return false;
    }
}

/// <summary>
/// One removal the latest plan would make, as handed to the consent store.
/// </summary>
/// <param name="Kind">What would be removed.</param>
/// <param name="DeployTargetId">The deploy target the removal belongs to, or null for a project-wide one.</param>
/// <param name="ServiceId">The service the removal belongs to, when there is one.</param>
/// <param name="Subject">
/// What exactly would be removed: the provider application id for <see cref="RemovalKind.Application"/>,
/// the env key name for <see cref="RemovalKind.EnvKey"/>, the provider storage id for
/// <see cref="RemovalKind.Volume"/> (never the mount path, which a new volume may reuse). Never a value.
/// </param>
/// <param name="Reason">Why, in plain words for the user. Never contains a secret value.</param>
public sealed record RemovalCandidate(RemovalKind Kind, Guid? DeployTargetId, Guid? ServiceId, string Subject, string Reason);
