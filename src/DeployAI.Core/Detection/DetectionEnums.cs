using DeployAI.Core.Deployments;

namespace DeployAI.Core.Detection;

/// <summary>What a path in a <see cref="PathIndex"/> is, as git's tree reports it.</summary>
public enum PathEntryKind
{
    /// <summary>A blob.</summary>
    File,

    /// <summary>A tree, listed or inferred from a path below it.</summary>
    Directory,

    /// <summary>A gitlink. Its contents live in another repository and were never listed.</summary>
    Submodule,
}

/// <summary>Why a path that exists, or may exist, could not be read.</summary>
public enum UnreadableReason
{
    /// <summary>The tree listing was cut short, so paths at or under this one may exist unlisted.</summary>
    TreeTruncated,

    /// <summary>A submodule: its contents are in another repository.</summary>
    Submodule,

    /// <summary>The file is larger than the snapshot reads.</summary>
    TooLarge,

    /// <summary>The file is not text.</summary>
    Binary,

    /// <summary>Reading the file failed (an error from the source, not a decision not to read).</summary>
    ReadFailed,

    /// <summary>The snapshot ran out of its request budget before reaching this file.</summary>
    ReadBudgetExceeded,
}

/// <summary>
/// The answer <see cref="RepositorySnapshot.Lookup"/> gives for one path. <see cref="Absent"/> and
/// <see cref="Unreadable"/> are the two absences the standing rule keeps apart: "found nothing" and
/// "could not look".
/// </summary>
public enum PathState
{
    /// <summary>The path is not in the repository, and the listing that says so was complete there.</summary>
    Absent,

    /// <summary>The path is a directory.</summary>
    Directory,

    /// <summary>The path is a file and its text is in the snapshot.</summary>
    FileRead,

    /// <summary>The path is a file the snapshot listed but chose not to read.</summary>
    FileNotRead,

    /// <summary>The snapshot could not tell, or could not read it: never treat this as absent.</summary>
    Unreadable,
}

/// <summary>How a <see cref="DetectedValue{T}"/> came to hold its value (DD-4).</summary>
public enum DetectionStatus
{
    /// <summary>Evidence in the repository produced the value.</summary>
    Detected,

    /// <summary>Nothing pointed at a value, so a stated default was used.</summary>
    Defaulted,

    /// <summary>The detector could not look, or the evidence conflicted: there is no value to trust.</summary>
    Inconclusive,

    /// <summary>The user chose the value; it is an override, kept across re-detection (DD-5).</summary>
    UserSet,

    /// <summary>The field does not apply to this unit (a start command for a static site).</summary>
    NotApplicable,
}

/// <summary>The language/package ecosystem a workspace or unit belongs to.</summary>
public enum Ecosystem
{
    /// <summary>JavaScript or TypeScript with a <c>package.json</c>.</summary>
    Node,

    /// <summary>.NET: a project or solution file.</summary>
    DotNet,

    /// <summary>Python.</summary>
    Python,

    /// <summary>Go.</summary>
    Go,

    /// <summary>Rust.</summary>
    Rust,

    /// <summary>PHP.</summary>
    Php,

    /// <summary>Ruby.</summary>
    Ruby,

    /// <summary>Java or another JVM language.</summary>
    Java,

    /// <summary>
    /// Elixir with a <c>mix.exs</c> (plan item 2.20): Phoenix and Plug servers built by Nixpacks' Elixir
    /// provider. Persisted by name inside a stored detection result, so it is appended, never reordered.
    /// </summary>
    Elixir,

    /// <summary>
    /// Deno with a <c>deno.json</c> or <c>deno.jsonc</c> (plan item 2.23): Fresh and plain Deno servers built by
    /// Nixpacks' Deno provider. Persisted by name inside a stored detection result, so it is appended, never
    /// reordered.
    /// </summary>
    Deno,

    /// <summary>Plain static files with no build.</summary>
    Static,

    /// <summary>Not recognised.</summary>
    Unknown,
}

/// <summary>What a <see cref="Unit"/> is, before deciding whether it deploys.</summary>
public enum UnitKind
{
    /// <summary>Something that runs or is served.</summary>
    Application,

    /// <summary>A package other units depend on.</summary>
    Library,

    /// <summary>A test project.</summary>
    Test,

    /// <summary>Build or developer tooling.</summary>
    Tooling,

    /// <summary>Not determined.</summary>
    Unknown,
}

/// <summary>What a <see cref="DeployableUnit"/> does once deployed.</summary>
public enum UnitRole
{
    /// <summary>Served to a browser.</summary>
    Website,

    /// <summary>An HTTP server.</summary>
    Server,

    /// <summary>A long-running process with no HTTP port.</summary>
    Worker,

    /// <summary>A process that runs to completion on a schedule or trigger.</summary>
    Job,
}

/// <summary>Conversions from <see cref="UnitRole"/> to the role strings deployments already use.</summary>
public static class UnitRoles
{
    /// <summary>
    /// The <see cref="DeploymentPartRoles"/> value for <paramref name="role"/>, or <c>null</c> for a
    /// role detection recognises but nothing deploys yet (<see cref="UnitRole.Worker"/>,
    /// <see cref="UnitRole.Job"/>).
    /// </summary>
    public static string? ToDeploymentPartRole(UnitRole role) => role switch
    {
        UnitRole.Website => DeploymentPartRoles.Website,
        UnitRole.Server => DeploymentPartRoles.Server,
        _ => null,
    };
}

/// <summary>
/// How a unit's image is built (doc 14 §2.2): the user's own files first, then the Dockerfile
/// DeployAI owns, then a builder that needs none. Phase 3's <c>AppSpec</c> reuses this type.
/// </summary>
public enum Builder
{
    /// <summary>A Dockerfile the user wrote.</summary>
    UserDockerfile,

    /// <summary>A compose file the user wrote.</summary>
    UserCompose,

    /// <summary>A Dockerfile DeployAI generates and owns.</summary>
    OwnedDockerfile,

    /// <summary>Railpack, with no Dockerfile.</summary>
    Railpack,

    /// <summary>Static files served as they are.</summary>
    Static,

    /// <summary>Nixpacks, with no Dockerfile.</summary>
    Nixpacks,
}
