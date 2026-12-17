namespace DeployAI.Data.Entities;

/// <summary>
/// One database or cache a project has or declares, under the name references resolve against
/// (<c>${{postgres.DATABASE_URL}}</c>; doc 14 §2.2, plan item 3.30).
/// </summary>
/// <remarks>
/// <para>
/// Until this table, datastores were named on every deploy by engine and target age: the oldest
/// Postgres target was <c>postgres</c>, the next <c>postgres-2</c>. Deleting the older one silently
/// renamed the other, and every reference written against <c>postgres-2</c> moved. A name is now
/// chosen once, when the row is inserted, and never changed by a later sync.
/// </para>
/// <para>
/// <see cref="Engine"/> is a plain string holding a <c>DatastoreEngineValues</c> value so Data does
/// not depend on Core.
/// </para>
/// </remarks>
public class Datastore
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }

    /// <summary>The environment the datastore runs in; null for a declaration nothing provisioned yet.</summary>
    public Guid? EnvironmentId { get; set; }

    /// <summary>The name references use; unique within the project and stable once stored.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>A <c>DatastoreEngineValues</c> value (<c>postgres</c>, <c>redis</c>, …).</summary>
    public string Engine { get; set; } = string.Empty;

    /// <summary>The engine version, when known (the <c>16</c> of a compose <c>postgres:16</c>).</summary>
    public string? Version { get; set; }

    /// <summary>The deploy target that provisions it; null when nothing does (yet, or any longer).</summary>
    public Guid? DeployTargetId { get; set; }

    /// <summary>One of <see cref="DatastoreOriginValues"/>.</summary>
    public string Origin { get; set; } = DatastoreOriginValues.Target;

    /// <summary>The repository file that declares it, for a <see cref="DatastoreOriginValues.Declared"/> row.</summary>
    public string? DeclaredIn { get; set; }

    /// <summary>
    /// When the user chose to run this datastore; null while it is only known (declared in a file, or
    /// recorded from a target). A requested row is ensured on every deploy (plan item 3.36).
    /// </summary>
    public DateTimeOffset? RequestedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Project Project { get; set; } = null!;
    public DeployEnvironment? Environment { get; set; }
    public DeployTarget? DeployTarget { get; set; }
}

/// <summary>Where a <see cref="Datastore"/> row came from. Persisted: never rename one.</summary>
public static class DatastoreOriginValues
{
    /// <summary>Made from a database deploy target DeployAt provisioned.</summary>
    public const string Target = "target";

    /// <summary>Read from a repository declaration (a compose image-only service, a <c>render.yaml</c> database).</summary>
    public const string Declared = "declared";

    /// <summary>Added by the user, with no file declaring it.</summary>
    public const string User = "user";
}
