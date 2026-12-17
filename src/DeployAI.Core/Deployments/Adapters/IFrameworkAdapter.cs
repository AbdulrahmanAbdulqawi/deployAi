using DeployAI.Core.Deployments.Graph;

namespace DeployAI.Core.Deployments.Adapters;

/// <summary>
/// The framework-specific plugin. Everything the deployment engine must never know — build
/// commands, Dockerfile layout, health endpoint conventions, env key style — lives behind this
/// interface. Adding a framework means writing an adapter; the shapes, planner, and generators
/// stay untouched.
/// </summary>
public interface IFrameworkAdapter
{
    /// <summary>Stable id recorded on the ServiceNode ("angular", "dotnet", "node-express").</summary>
    string Id { get; }

    /// <summary>Health path convention (/api/health, /health, /actuator/health, /up); null if none.</summary>
    string? HealthPath { get; }

    /// <summary>How this framework reads config, so wiring emits keys the app actually binds.</summary>
    EnvKeyConvention EnvConvention { get; }

    /// <summary>
    /// Does this directory look like mine? Null means no. Confidence lets the graph builder
    /// rank competing claims (a package.json with @angular/core is Angular's, not generic Node's).
    /// </summary>
    AdapterDetection? Detect(RepositorySignals signals);

    /// <summary>
    /// Builds the graph node for a directory this adapter claimed: capabilities, build source
    /// with a generated (or repo-provided) Dockerfile, ports, health, volumes.
    /// </summary>
    ServiceNode CreateServiceNode(string serviceId, RepositorySignals signals);
}

/// <summary>
/// The files that describe one candidate service directory. Assembled once by the graph
/// builder from what the discovery services already fetch — adapters never do I/O.
/// </summary>
public sealed record RepositorySignals(
    /// <summary>Repo-relative directory this bundle describes ("" for root, "client", "server/Api").</summary>
    string Directory,
    string? PackageJson = null,
    string? AngularJson = null,
    string? CsprojContent = null,
    string? CsprojFileName = null,
    bool HasDockerfile = false,
    string? DockerfileContent = null,
    string? RequirementsTxt = null,
    string? PyprojectToml = null,
    string? GoMod = null,
    string? CargoToml = null,
    string? AppsettingsJson = null,
    /// <summary>vite.config.{ts,js,mjs} — where a Vite build's output directory is declared.
    /// Without it the directory is a guess, and a wrong guess is a Dockerfile that copies from
    /// a path the build never wrote.</summary>
    string? ViteConfig = null,
    /// <summary>
    /// Where the project file sits inside this build context, when it is not the context itself.
    /// </summary>
    /// <remarks>
    /// Null is the ordinary case — one project, its own directory, build from there. It is set for
    /// the shape that cannot work that way: an API that references sibling projects has to build
    /// from the directory that contains them all, which holds no project file of its own. Without
    /// this the context looks like nothing an adapter recognises, and the deployment gets no
    /// Dockerfile at all.
    /// </remarks>
    string? ProjectFilePath = null,
    /// <summary>
    /// The .NET SDK major the build stage needs: the higher of the target framework and the SDK
    /// <c>global.json</c> pins. Null when the caller resolved none, and the adapter falls back to the
    /// project file alone.
    /// </summary>
    int? DotnetSdkMajor = null,
    /// <summary>
    /// The .NET runtime major the project targets, including one it inherits from
    /// <c>Directory.Build.props</c> — where a multi-project solution usually declares it.
    /// </summary>
    int? DotnetRuntimeMajor = null,
    /// <summary>
    /// Where the build writes its files, relative to <see cref="Directory"/>, as detection found it.
    /// Null when the caller had no detection; the adapter then reads the framework config itself.
    /// </summary>
    string? OutputDirectory = null);

public sealed record AdapterDetection(
    /// <summary>0..1. Specific signals (angular.json, a csproj) score high; generic ones (bare package.json) low.</summary>
    double Confidence,
    ServiceCapability Capabilities);

/// <summary>
/// The env key style the framework's configuration binder expects. Wiring that emits the
/// wrong style fails silently: the app reads nothing and falls back to defaults.
/// </summary>
public enum EnvKeyConvention
{
    /// <summary>ASP.NET Core configuration binding: Section__Key (Storage__Endpoint).</summary>
    DotnetSectionKey,

    /// <summary>Flat upper-snake (S3_ENDPOINT, DATABASE_URL) — Node/Python/Go convention.</summary>
    FlatUpperSnake
}

public interface IFrameworkAdapterFactory
{
    IReadOnlyList<IFrameworkAdapter> All { get; }

    IFrameworkAdapter? GetById(string id);
}
