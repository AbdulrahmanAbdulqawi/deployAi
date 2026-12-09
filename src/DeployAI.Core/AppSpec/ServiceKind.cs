namespace DeployAI.Core.AppSpec;

/// <summary>
/// What a service in an <see cref="AppSpec"/> is, as doc 14 §2.2 (DD-6) types it. The kind decides
/// what the service can be referenced for: only <see cref="Static"/> and <see cref="Web"/> have a
/// public address, and <see cref="Worker"/> and <see cref="Cron"/> listen on nothing at all.
/// </summary>
public enum ServiceKind
{
    /// <summary>A built site served as files, with a public domain.</summary>
    Static,

    /// <summary>A long-running process listening on a port, with a public domain.</summary>
    Web,

    /// <summary>A long-running process listening on a port, reachable only inside the environment.</summary>
    Private,

    /// <summary>A long-running process that listens on nothing (queue consumer, bot).</summary>
    Worker,

    /// <summary>A command run on a schedule; listens on nothing and needs a cron schedule.</summary>
    Cron
}

/// <summary>
/// The persisted and wire string values of <see cref="ServiceKind"/> (plan item 3.2 stores these),
/// following the <c>ProviderNameValues</c> pattern.
/// </summary>
public static class ServiceKindValues
{
    public const string Static = "static";
    public const string Web = "web";
    public const string Private = "private";
    public const string Worker = "worker";
    public const string Cron = "cron";

    /// <summary>Converts a <see cref="ServiceKind"/> to its stored string value.</summary>
    public static string ToValue(ServiceKind kind) => kind switch
    {
        ServiceKind.Static => Static,
        ServiceKind.Web => Web,
        ServiceKind.Private => Private,
        ServiceKind.Worker => Worker,
        ServiceKind.Cron => Cron,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown service kind.")
    };

    /// <summary>Parses a stored service kind value, case-insensitively.</summary>
    public static bool TryParse(string? value, out ServiceKind kind)
    {
        foreach (var candidate in Enum.GetValues<ServiceKind>())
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

    /// <summary>True only for kinds that get a public domain: <see cref="ServiceKind.Static"/> and <see cref="ServiceKind.Web"/>.</summary>
    public static bool HasPublicDomain(ServiceKind kind) => kind is ServiceKind.Static or ServiceKind.Web;

    /// <summary>True for kinds that run no listener at all: <see cref="ServiceKind.Worker"/> and <see cref="ServiceKind.Cron"/>.</summary>
    public static bool ListensOnNothing(ServiceKind kind) => kind is ServiceKind.Worker or ServiceKind.Cron;
}
