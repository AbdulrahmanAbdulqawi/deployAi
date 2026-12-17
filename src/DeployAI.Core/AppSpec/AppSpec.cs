namespace DeployAI.Core.AppSpec;

/// <summary>Where the value of an <see cref="EnvBinding"/> comes from (doc 14 §2.2).</summary>
public enum ValueSource
{
    /// <summary>The value is written as-is.</summary>
    Literal,

    /// <summary>The value is a secret the user supplied; never logged.</summary>
    Secret,

    /// <summary>DeployAI generates the value once (a key, a password) and keeps it.</summary>
    Generated,

    /// <summary>The value contains one or more <c>${{name.FIELD}}</c> references, resolved per deploy (<see cref="EnvReference"/>).</summary>
    Reference,

    /// <summary>The value is one of DeployAI's own <see cref="SystemVariables"/>.</summary>
    System
}

/// <summary>The engine of a <see cref="DatastoreSpec"/> (doc 14 §2.2).</summary>
public enum DatastoreEngine
{
    Postgres,
    Redis,
    MySql,
    MariaDb,
    MongoDb
}

/// <summary>The persisted and wire string values of <see cref="DatastoreEngine"/>.</summary>
public static class DatastoreEngineValues
{
    public const string Postgres = "postgres";
    public const string Redis = "redis";
    public const string MySql = "mysql";
    public const string MariaDb = "mariadb";
    public const string MongoDb = "mongodb";

    /// <summary>Converts a <see cref="DatastoreEngine"/> to its stored string value.</summary>
    public static string ToValue(DatastoreEngine engine) => engine switch
    {
        DatastoreEngine.Postgres => Postgres,
        DatastoreEngine.Redis => Redis,
        DatastoreEngine.MySql => MySql,
        DatastoreEngine.MariaDb => MariaDb,
        DatastoreEngine.MongoDb => MongoDb,
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "Unknown datastore engine.")
    };

    /// <summary>Parses a stored datastore engine value, case-insensitively.</summary>
    public static bool TryParse(string? value, out DatastoreEngine engine)
    {
        foreach (var candidate in Enum.GetValues<DatastoreEngine>())
        {
            if (string.Equals(value, ToValue(candidate), StringComparison.OrdinalIgnoreCase))
            {
                engine = candidate;
                return true;
            }
        }

        engine = default;
        return false;
    }
}

/// <summary>
/// One environment variable of a service (doc 14 §2.2). <paramref name="Why"/> is the plain-words
/// reason the binding exists, shown to the user; <paramref name="BuildTime"/> marks values a
/// framework inlines into the build.
/// </summary>
public sealed record EnvBinding(
    string Key,
    ValueSource Source,
    string Value,
    bool BuildTime,
    bool Secret,
    string Why);

/// <summary>
/// One deployable unit of an <see cref="AppSpec"/> (doc 14 §2.2). <paramref name="Name"/> follows the
/// reference name grammar (<see cref="EnvReference.NamePattern"/>) and shares one namespace with the
/// spec's datastores. A <see cref="ServiceKind.Cron"/> service needs <paramref name="CronSchedule"/>.
/// </summary>
public sealed record ServiceSpec(
    string Name,
    ServiceKind Kind,
    string? UnitPath,
    IReadOnlyList<EnvBinding> Env,
    string? CronSchedule = null,
    string? StartCommand = null);

/// <summary>A managed datastore of an <see cref="AppSpec"/> (doc 14 §2.2), referenced by name.</summary>
public sealed record DatastoreSpec(string Name, DatastoreEngine Engine);

/// <summary>
/// The internal description of one environment of an app (doc 14 §2.2, DD-6): typed services,
/// datastores and env bindings expressed as references. Generated from detection plus overrides and
/// never written into the user's repository. Check it with <see cref="AppSpecValidator"/> and order
/// it with <see cref="ReferenceGraph"/>.
/// </summary>
public sealed record AppSpec(
    string EnvironmentName,
    EnvironmentKind EnvironmentKind,
    IReadOnlyList<ServiceSpec> Services,
    IReadOnlyList<DatastoreSpec> Datastores);
