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
    string? ComposePath = null);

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
public sealed record Unit(
    string AppRoot,
    string? Name,
    Ecosystem Ecosystem,
    string ManifestPath,
    string? WorkspaceRootPath,
    UnitKind Kind,
    IReadOnlyList<string> DependsOn,
    bool InExampleDirectory,
    bool ManifestReadable);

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
public sealed record DetectedRun(
    DetectedValue<string> StartCommand,
    DetectedValue<int> Port,
    DetectedValue<string> HealthPath);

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
public sealed record DeployableUnit(
    string AppRoot,
    UnitRole Role,
    DetectedValue<string> Framework,
    DetectedValue<string> RuntimeVersion,
    DetectedBuild Build,
    DetectedRun Run,
    double Confidence,
    string? ManifestPath = null);

/// <summary>A field detection could not decide alone, offered to the user as a choice.</summary>
/// <param name="Field">Which field; one of <see cref="SpecOverrideFields"/>.</param>
/// <param name="UnitPath">The unit's app root.</param>
/// <param name="Candidates">The values it could be.</param>
/// <param name="Reason">Why detection could not pick, in words a user can read.</param>
public sealed record Ambiguity(string Field, string UnitPath, IReadOnlyList<string> Candidates, string Reason);
