using DeployAI.Core.Deployments;

namespace DeployAI.Core.Detection;

/// <summary>
/// Everything detection concluded about a repository at one commit (DD-2). The single answer to
/// "where is the app", "what is its build context" and "how is it built and run"; no other component
/// re-derives these by reading the repository. Every path follows the <see cref="RepositoryPath"/>
/// contract.
/// </summary>
/// <param name="CommitSha">The commit the snapshot was taken at.</param>
/// <param name="PipelineVersion">
/// The pipeline's version. A stored result from another version is stale and is re-detected.
/// </param>
/// <param name="Workspaces">Package-manager workspace roots found.</param>
/// <param name="Units">Every unit found, deployable or not.</param>
/// <param name="Deployables">The units that deploy, with their build and run settings.</param>
/// <param name="Ambiguities">Fields detection could not decide alone, with the candidates.</param>
/// <param name="OverridesApplied">The user's overrides that shaped this result.</param>
/// <param name="IsInconclusive">Detection could not see enough of the repository to trust its answer.</param>
/// <param name="InconclusiveReasons">Why, in words a user can read.</param>
/// <param name="PlanShape">
/// How the deployables are deployed together: one app, a website and a server on two origins, or one
/// compose resource. <see cref="DeploymentPlanKind.Default"/> when detection could not choose alone
/// (an <see cref="Ambiguity"/> says why); <c>null</c> when nothing deploys. Chosen by
/// <see cref="DetectionPlan.Choose"/>, and chosen again by <see cref="DetectionOverrides.Apply"/> over the
/// deployables the user's answers leave.
/// </param>
/// <param name="ComposePath">The compose file the plan deploys, when <paramref name="PlanShape"/> is <see cref="DeploymentPlanKind.CoolifyCompose"/>.</param>
/// <param name="Processes">
/// The non-web processes the repository declares beside a deployable (a Procfile's <c>worker:</c>, a
/// <c>render.yaml</c> worker or cron service rooted at a unit already deployed as a server). Recorded,
/// not deployed; see <see cref="DeclaredProcess"/>. <c>null</c> on a result from a pipeline that did
/// not look (version 1); empty when it looked and found none.
/// </param>
/// <param name="Datastores">
/// The datastores a compose file runs from a stock image beside the apps (<c>db: image: postgres:16</c>),
/// read from every compose file detection reads, whether or not the plan deploys that file: a
/// development database beside the apps is evidence the app needs one. <c>null</c> on a result from a
/// pipeline that did not look (before version 14); empty when it looked and found none.
/// </param>
/// <param name="Volumes">
/// The persistent volumes the repository declares for an app it builds: a named volume a compose service
/// with a <c>build:</c> mounts, a <c>render.yaml</c> service's <c>disk</c> (plan item 3.41). Recorded so the
/// app model can offer them; detection never creates one. <c>null</c> on a result from a pipeline that did
/// not look (before version 16); empty when it looked and found none.
/// </param>
public sealed record DetectionResult(
    string CommitSha,
    int PipelineVersion,
    IReadOnlyList<WorkspaceRoot> Workspaces,
    IReadOnlyList<Unit> Units,
    IReadOnlyList<DeployableUnit> Deployables,
    IReadOnlyList<Ambiguity> Ambiguities,
    IReadOnlyList<SpecOverride> OverridesApplied,
    bool IsInconclusive,
    IReadOnlyList<string> InconclusiveReasons,
    DeploymentPlanKind? PlanShape = null,
    string? ComposePath = null,
    IReadOnlyList<DeclaredProcess>? Processes = null,
    IReadOnlyList<DeclaredDatastore>? Datastores = null,
    IReadOnlyList<DeclaredVolume>? Volumes = null);

/// <summary>
/// A persistent volume the repository declares for an app DeployAt builds (plan item 3.41): a named volume
/// a compose service with a <c>build:</c> mounts (<c>data:/app/data</c>, or the long syntax with
/// <c>type: volume</c>), or a <c>render.yaml</c> service's <c>disk</c>. Recorded, never created by detection.
/// </summary>
/// <remarks>
/// Bind mounts (<c>./src:/app</c>, an absolute host path) and anonymous volumes are not recorded: they are
/// development conveniences, and a host path is exactly what DeployAt must never send to a server. A
/// volume an image-only datastore service mounts belongs to the datastore the provider manages, not to an app.
/// </remarks>
/// <param name="UnitPath">
/// The app root of the unit the declaring service builds: the compose service's resolved build context (or
/// the deployable its Dockerfile builds), a Render service's <c>rootDir</c>. <c>null</c> when the build
/// context does not resolve inside the repository.
/// </param>
/// <param name="ServiceName">The compose service or Render service that mounts it.</param>
/// <param name="Name">The volume's name (<c>data</c>; a Render disk's <c>name</c>).</param>
/// <param name="MountPath">Where it is mounted inside the container.</param>
/// <param name="SourcePath">The compose file or <c>render.yaml</c> that declares it.</param>
/// <param name="Evidence">The file and service it was read from, at the explicit-config tier.</param>
public sealed record DeclaredVolume(
    string? UnitPath,
    string ServiceName,
    string Name,
    string MountPath,
    string SourcePath,
    IReadOnlyList<Evidence> Evidence);

/// <summary>
/// A process the repository declares that runs beside a deployable rather than as one: a Procfile's
/// <c>worker: node worker.js</c> next to its <c>web:</c>, or a <c>render.yaml</c> worker or cron service
/// whose root is a unit already deployed as a server.
/// </summary>
/// <remarks>
/// It is recorded here and deliberately not added to <see cref="DetectionResult.Deployables"/>. A
/// worker shares its web process's app root, and two deployables on one app root make
/// <c>DetectionUnitBinding</c> ambiguous: a deploy target bound by app root could no longer tell which
/// of the two it is. Workers and cron jobs become services of their own in Phase 3 (doc 14 §4, the
/// Worker and Cron rows); until then the declaration is kept so nothing has to read the repository
/// again to find it.
/// </remarks>
/// <param name="UnitPath">The app root of the unit it runs beside.</param>
/// <param name="Name">The process's name in its file (<c>worker</c>, a Render service name).</param>
/// <param name="Role">What it is: <see cref="UnitRole.Worker"/> or <see cref="UnitRole.Job"/>.</param>
/// <param name="Command">The command it runs.</param>
/// <param name="Evidence">
/// What it was read from: a declaration (a Procfile line, a Render service) at the explicit-config tier,
/// or, for a Go binary whose role is inferred from its name (<c>cmd/migrate</c>), its <c>main.go</c> at
/// the config-file-only tier.
/// </param>
/// <param name="Schedule">
/// When a <see cref="UnitRole.Job"/> runs: Detected with the declaring file as evidence when a Render
/// cron service's <c>schedule</c>, Railway's <c>deploy.cronSchedule</c> or <c>deployat.json</c>'s
/// <c>schedule</c> gives one; Inconclusive, naming the file, for a job declared with none.
/// NotApplicable for a <see cref="UnitRole.Worker"/>, which runs continuously. <c>null</c> on a result
/// from a pipeline that did not look (before version 14).
/// </param>
public sealed record DeclaredProcess(
    string UnitPath,
    string Name,
    UnitRole Role,
    string Command,
    IReadOnlyList<Evidence> Evidence,
    DetectedValue<string>? Schedule = null);

/// <summary>
/// A datastore a compose file runs from a stock image rather than building it (<c>db: image: postgres:16</c>),
/// or a <c>render.yaml</c> declares (a <c>databases[]</c> entry, a <c>keyvalue</c> service; plan item 3.29).
/// Recorded so the plan that provisions a database for the app can know which engine and version the
/// repository already runs, without reading the repository again (DD-2).
/// </summary>
/// <remarks>
/// Only images DeployAt recognises as a datastore (<see cref="DeclaredDatastoreEngines"/>) are recorded.
/// Any other image-only service — nginx, mailhog — is neither a datastore nor a unit, and is not recorded.
/// </remarks>
/// <param name="Name">The compose service's name (<c>db</c>).</param>
/// <param name="Engine">Which engine the image runs, one of <see cref="DeclaredDatastoreEngines"/>.</param>
/// <param name="Version">The image's tag (<c>16</c> in <c>postgres:16</c>); <c>null</c> when the image names none, or names it only
/// through a compose variable (<c>postgres:${PG_VERSION:-16}</c>), which DeployAt does not resolve; the
/// evidence keeps the reference as written.</param>
/// <param name="SourcePath">The compose file or <c>render.yaml</c> that declares it.</param>
/// <param name="Evidence">The compose file and service it was read from, at the explicit-config tier.</param>
public sealed record DeclaredDatastore(
    string Name,
    string Engine,
    string? Version,
    string SourcePath,
    IReadOnlyList<Evidence> Evidence);

/// <summary>The engines a <see cref="DeclaredDatastore"/> can be. Persisted in detection results: never rename one.</summary>
public static class DeclaredDatastoreEngines
{
    /// <summary>PostgreSQL (<c>postgres</c>, <c>postgis/postgis</c>, <c>bitnami/postgresql</c>, <c>timescale/timescaledb</c>).</summary>
    public const string Postgres = "postgres";

    /// <summary>Redis or a wire-compatible fork (<c>redis</c>, <c>valkey/valkey</c>, <c>bitnami/redis</c>).</summary>
    public const string Redis = "redis";

    /// <summary>MySQL (<c>mysql</c>, <c>bitnami/mysql</c>).</summary>
    public const string MySql = "mysql";

    /// <summary>MariaDB (<c>mariadb</c>, <c>bitnami/mariadb</c>).</summary>
    public const string MariaDb = "mariadb";

    /// <summary>MongoDB (<c>mongo</c>, <c>bitnami/mongodb</c>).</summary>
    public const string MongoDb = "mongodb";
}

/// <summary>A package-manager workspace root: where install runs for its members.</summary>
/// <param name="Path">The workspace root directory.</param>
/// <param name="Ecosystem">Its ecosystem.</param>
/// <param name="Manager">The package manager (pnpm, npm, yarn, bun, …) and how it was known.</param>
/// <param name="ManifestPath">The manifest that declares the workspace.</param>
/// <param name="LockfilePath">The lockfile, when there is one.</param>
/// <param name="MemberGlobs">The member globs the manifest declares.</param>
/// <param name="Orchestrators">Monorepo tools configured here (turbo, nx, lerna, rush).</param>
public sealed record WorkspaceRoot(
    string Path,
    Ecosystem Ecosystem,
    DetectedValue<string> Manager,
    string? ManifestPath,
    string? LockfilePath,
    IReadOnlyList<string> MemberGlobs,
    IReadOnlyList<string> Orchestrators);

/// <summary>One buildable thing in the repository, identified by its manifest.</summary>
/// <param name="AppRoot">The directory holding the manifest.</param>
/// <param name="Name">The name the manifest gives, when it gives one.</param>
/// <param name="Ecosystem">Its ecosystem.</param>
/// <param name="ManifestPath">The manifest (<c>package.json</c>, <c>*.csproj</c>, …).</param>
/// <param name="WorkspaceRootPath">The workspace it is a member of, when it is one.</param>
/// <param name="Kind">Application, library, test or tooling.</param>
/// <param name="DependsOn">The app roots of the other units it references.</param>
/// <param name="InExampleDirectory">It lives under an examples/samples/fixtures-style directory.</param>
/// <param name="ManifestReadable">The manifest was read; when false, everything about the unit is a guess.</param>
/// <param name="NotDeployedReason">
/// Why detection read the unit and decided it does not deploy (documentation tooling, a library or
/// CLI), in words a user can read. <c>null</c> when it deploys, when no detector decided, and on a
/// result from a pipeline that did not say (version 2 and earlier). A "found nothing to deploy here",
/// kept apart from "could not look", which is an inconclusive reason instead.
/// </param>
/// <param name="BuiltByManifest">
/// The project that builds this unit as part of itself (an ASP.NET project whose <c>SpaRoot</c> is this
/// folder), when one does. That project's server then serves this unit's pages, so it is a website too.
/// </param>
public sealed record Unit(
    string AppRoot,
    string? Name,
    Ecosystem Ecosystem,
    string ManifestPath,
    string? WorkspaceRootPath,
    UnitKind Kind,
    IReadOnlyList<string> DependsOn,
    bool InExampleDirectory,
    bool ManifestReadable,
    string? NotDeployedReason = null,
    string? BuiltByManifest = null);

/// <summary>
/// How a deployable unit is built. Named so the Phase 3 <c>AppSpec</c> can keep <c>BuildSpec</c>.
/// </summary>
/// <param name="Builder">Which builder.</param>
/// <param name="BuildContext">The directory the build sees (DD-3: the lowest one containing the app and everything it depends on).</param>
/// <param name="WorkingDirectory">Where build commands run.</param>
/// <param name="InstallCommand">The dependency install command.</param>
/// <param name="BuildCommand">The build command.</param>
/// <param name="OutputDirectory">The build output, as a path from the repository root.</param>
/// <param name="DockerfilePath">The Dockerfile, for a Dockerfile builder.</param>
public sealed record DetectedBuild(
    DetectedValue<Builder> Builder,
    DetectedValue<string> BuildContext,
    DetectedValue<string> WorkingDirectory,
    DetectedValue<string> InstallCommand,
    DetectedValue<string> BuildCommand,
    DetectedValue<string> OutputDirectory,
    DetectedValue<string> DockerfilePath);

/// <summary>
/// How a deployable unit runs. Named so the Phase 3 <c>AppSpec</c> can keep <c>RunSpec</c>.
/// </summary>
/// <param name="StartCommand">The start command.</param>
/// <param name="Port">The port it listens on.</param>
/// <param name="HealthPath">The HTTP path that proves it is up.</param>
/// <param name="ReleaseCommand">
/// The command run once per deploy before the new version starts (migrations): a Procfile's
/// <c>release:</c>, Render's <c>preDeployCommand</c>, Railway's <c>deploy.preDeployCommand</c>,
/// <c>deployat.json</c>'s <c>release</c>; failing those, the migrate step detection infers from a
/// Prisma, Django or Alembic setup (pipeline version 6). <see cref="DetectionStatus.NotApplicable"/> when the pipeline
/// looked and nothing declares one; <c>null</c> on a result from a pipeline that did not look (version 1).
/// </param>
public sealed record DetectedRun(
    DetectedValue<string> StartCommand,
    DetectedValue<int> Port,
    DetectedValue<string> HealthPath,
    DetectedValue<string>? ReleaseCommand = null);

/// <summary>A unit detection decided deploys, with everything needed to build and run it.</summary>
/// <param name="AppRoot">The unit's app root.</param>
/// <param name="Role">What it does once deployed.</param>
/// <param name="Framework">The framework slug.</param>
/// <param name="RuntimeVersion">The runtime version (Node major, .NET TFM, …).</param>
/// <param name="Build">How it is built.</param>
/// <param name="Run">How it runs.</param>
/// <param name="Confidence">0 to 1; how sure detection is that this is a deployable of this role.</param>
/// <param name="ManifestPath">
/// The exact project or package file the unit is built from. Two units can share an app root (D6: a
/// test project beside the app), so the directory alone does not say which project to publish. Null
/// only for a deployable that exists because of a user's Dockerfile whose entry project could not be read.
/// </param>
/// <param name="NamedByDeployConfig">
/// A deploy config file in a directory holding several apps picked this one out by its Dockerfile (a root
/// <c>railway.toml</c> whose <c>dockerfilePath</c> is inside it): the repository's own answer to which
/// app of its role deploys, which the plan takes when the user has given none.
/// </param>
public sealed record DeployableUnit(
    string AppRoot,
    UnitRole Role,
    DetectedValue<string> Framework,
    DetectedValue<string> RuntimeVersion,
    DetectedBuild Build,
    DetectedRun Run,
    double Confidence,
    string? ManifestPath = null,
    bool NamedByDeployConfig = false);

/// <summary>A field detection could not decide alone, offered to the user as a choice.</summary>
/// <param name="Field">Which field; one of <see cref="SpecOverrideFields"/>.</param>
/// <param name="UnitPath">The unit's app root.</param>
/// <param name="Candidates">The values it could be.</param>
/// <param name="Reason">Why detection could not pick, in words a user can read.</param>
/// <param name="Alternatives">
/// What each candidate would change, keyed by candidate: the values the answer sets, unit by unit and
/// field by field. A question whose answer is not itself a field of a deployable — which .NET solution
/// groups the projects, which Angular application deploys — can only be applied this way, because
/// <c>Detect(s, o) == Apply(Detect(s, []), o)</c> forbids <see cref="DetectionOverrides.Apply"/> from
/// detecting again. <c>null</c> for a question whose answer is the field's own value, and on a result
/// from a pipeline that did not record them (version 4 and earlier); such a question cannot be answered
/// by a <see cref="SpecOverrideFields.Solution"/> or <see cref="SpecOverrideFields.AngularProject"/>
/// choice and is asked again.
/// </param>
public sealed record Ambiguity(
    string Field,
    string UnitPath,
    IReadOnlyList<string> Candidates,
    string Reason,
    IReadOnlyDictionary<string, IReadOnlyList<CandidateValue>>? Alternatives = null);

/// <summary>One value an <see cref="Ambiguity"/>'s candidate sets when the user chooses it.</summary>
/// <param name="UnitPath">The app root of the unit the value is for.</param>
/// <param name="Field">
/// The field it sets: a <see cref="SpecOverrideFields"/> field of the deployable at
/// <paramref name="UnitPath"/>, or <see cref="WorkspaceRootField"/> for the unit's
/// <see cref="Unit.WorkspaceRootPath"/>.
/// </param>
/// <param name="Value">The value, as text.</param>
/// <param name="Evidence">The fact in the repository the value rests on.</param>
public sealed record CandidateValue(string UnitPath, string Field, string Value, Evidence Evidence)
{
    /// <summary>The <see cref="Field"/> that sets <see cref="Unit.WorkspaceRootPath"/>. Persisted: do not rename.</summary>
    public const string WorkspaceRootField = "workspaceRoot";
}
