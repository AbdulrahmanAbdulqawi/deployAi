using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Adapters;

namespace DeployAI.Infrastructure.Detection.Dotnet;

/// <summary>What the .NET detector concluded about one project.</summary>
/// <param name="Role">What the project does once deployed; <c>null</c> for a library, a test project, or a project that could not be read.</param>
/// <param name="ProjectType">The project's type; <c>null</c> when the project file could not be read.</param>
/// <param name="Framework">The framework slug (<c>dotnet</c>, <c>dotnet-worker</c>, <c>blazor-wasm</c>, <c>dotnet-console</c>).</param>
/// <param name="RuntimeVersion">The target framework moniker the project builds for (<c>net8.0</c>).</param>
/// <param name="Builder">How the image is built.</param>
/// <param name="BuildCommand">The publish command, run in the working directory.</param>
/// <param name="StartCommand">The command that runs the published assembly; not applicable to static output.</param>
/// <param name="OutputDirectory">The published static files, as a path from the repository root; Blazor WebAssembly only.</param>
/// <param name="Port">The port the server listens on in DeployAt's image.</param>
/// <param name="HealthPath">The HTTP path that proves the server is up.</param>
public sealed record DotnetUnitDetection(
    UnitRole? Role,
    DotnetProjectType? ProjectType,
    DetectedValue<string> Framework,
    DetectedValue<string> RuntimeVersion,
    DetectedValue<Builder> Builder,
    DetectedValue<string> BuildCommand,
    DetectedValue<string> StartCommand,
    DetectedValue<string> OutputDirectory,
    DetectedValue<int> Port,
    DetectedValue<string> HealthPath);

/// <summary>
/// The .NET counterpart of <see cref="Frameworks.NodeFrameworkDetector"/> (plan item 1.11): role,
/// framework, runtime, commands, port and health path from what a project file declares. Pure: reads
/// only the snapshot, and every detected value names the file that produced it.
/// </summary>
/// <remarks>
/// <para>
/// Everything is read from the project file through <see cref="CsprojFacts"/>, never from a folder
/// name. D7 in <c>docs/research/deployat-current-detection.md</c>: a folder <c>Api/</c> holding
/// <c>Company.Api.csproj</c> was published as <c>Api/Api.csproj</c>, a file that does not exist.
/// </para>
/// <para>
/// A project file that could not be read or parsed makes every value
/// <see cref="DetectionStatus.Inconclusive"/> naming the path (fixture 38). Treating it as a library
/// would turn "could not look" into "nothing here deploys".
/// </para>
/// </remarks>
public static class DotnetUnitDetector
{
    /// <summary>The detector name on every <see cref="Evidence"/> this writes.</summary>
    public const string DetectorName = "dotnet";

    // Copies of GeneratedHealthEndpoint.ControllerFile and .Path, which live in the Api project and
    // cannot be referenced from Infrastructure. DotnetUnitDetectorTests builds its fixture from the
    // Api's constants, so the two cannot drift without a test going red.
    private const string HealthControllerFile = "Controllers/HealthController.cs";
    private const string HealthRoute = "/api/v1/health";

    private const string PublishOutput = "out";

    /// <summary>Detects what <paramref name="unit"/> is and how it is built and run.</summary>
    /// <param name="unit">A unit from <see cref="WorkspaceMap"/>.</param>
    /// <param name="workingDirectory">Where the build commands run, in <see cref="RepositoryPath"/> form.</param>
    /// <param name="snapshot">The snapshot the unit was mapped from.</param>
    public static DotnetUnitDetection Detect(Unit unit, string workingDirectory, RepositorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(snapshot);

        if (unit.Ecosystem != Ecosystem.DotNet)
            return AllNotApplicable(null, $"'{unit.AppRoot}' is a {unit.Ecosystem} unit, not a .NET one");

        if (!snapshot.TryReadText(unit.ManifestPath, out var text)
            || CsprojFacts.Parse(unit.ManifestPath, text) is not { } facts)
            return AllInconclusive($"'{unit.ManifestPath}' could not be read, so nothing about this project is known");

        var type = facts.ProjectType;
        if (type is DotnetProjectType.Library or DotnetProjectType.Test)
        {
            var what = type == DotnetProjectType.Test ? "a test project" : "a class library";
            return AllNotApplicable(type, $"'{facts.Path}' is {what}, which is not deployed on its own");
        }

        var workDir = RepositoryPath.Normalize(workingDirectory) ?? RepositoryPath.Root;
        var (role, slug, declaration) = type switch
        {
            DotnetProjectType.Web => (UnitRole.Server, "dotnet", $"Sdk={facts.Sdk}"),
            DotnetProjectType.Worker => (UnitRole.Worker, "dotnet-worker", $"Sdk={facts.Sdk}"),
            DotnetProjectType.BlazorWasm => (UnitRole.Website, "blazor-wasm", $"Sdk={facts.Sdk}"),
            // Fixture 37: a console seeder beside the API runs to completion; it is never the server.
            _ => (UnitRole.Job, "dotnet-console", $"OutputType={facts.OutputType}"),
        };

        return new DotnetUnitDetection(
            role,
            type,
            DetectedValue<string>.Detected(slug, 1, Fact(facts.Path, declaration)),
            RuntimeVersion(facts, snapshot),
            DetectedValue<Builder>.Defaulted(
                Builder.OwnedDockerfile,
                ".NET builds on DeployAt's Dockerfile; Nixpacks picks the first .csproj anywhere and defaults the port to 3000 (doc 14 §0.3 #7)"),
            BuildCommand(facts, workDir),
            StartCommand(facts, type),
            OutputDirectory(facts, type, workDir),
            Port(type),
            HealthPath(facts, type, snapshot));
    }

    private static DetectedValue<string> RuntimeVersion(CsprojFacts facts, RepositorySnapshot snapshot)
    {
        if (facts.TargetFrameworks.Count == 0)
        {
            // Applyat (2026-12-10): a shared Directory.Build.props is where a multi-project solution puts
            // its framework. Reading that as "could not tell" left the image on .NET 8 for a net10.0 app.
            var inherited = DotnetImageVersions.TargetFrameworkOf(snapshot, facts.Path);
            return inherited is { Major: { } major, Source: { } source }
                ? DetectedValue<string>.Detected(
                    $"net{major}.0", 1,
                    Fact(source, $"TargetFramework is net{major}.0, which {facts.Path} inherits"))
                : DetectedValue<string>.Inconclusive(
                    $"'{facts.Path}' sets no TargetFramework, and Directory.Build.props gave none DeployAt could read: {inherited.Detail}");
        }

        var property = facts.TargetFrameworks.Count == 1 ? "TargetFramework" : "TargetFrameworks";
        return DetectedValue<string>.Detected(
            facts.TargetFrameworks[0], 1,
            Fact(facts.Path, $"{property} is {string.Join(';', facts.TargetFrameworks)}"));
    }

    private static DetectedValue<string> BuildCommand(CsprojFacts facts, string workDir)
    {
        if (RepositoryPath.RelativeTo(facts.Path, workDir) is not { Length: > 0 } relative)
            return DetectedValue<string>.Inconclusive(
                $"'{facts.Path}' is not under the working directory '{workDir}', so it cannot be published from there");

        return DetectedValue<string>.Detected(
            $"dotnet publish \"{relative}\" -c Release -o {PublishOutput}", 1,
            Fact(facts.Path, $"the project file is {RepositoryPath.FileName(facts.Path)}"));
    }

    private static DetectedValue<string> StartCommand(CsprojFacts facts, DotnetProjectType type) =>
        type == DotnetProjectType.BlazorWasm
            ? DetectedValue<string>.NotApplicable("Blazor WebAssembly publishes static files; nothing runs on the server")
            : DetectedValue<string>.Detected(
                $"dotnet {PublishOutput}/{facts.AssemblyName}.dll", 1,
                Fact(facts.Path, $"builds the assembly {facts.AssemblyName}"));

    private static DetectedValue<string> OutputDirectory(CsprojFacts facts, DotnetProjectType type, string workDir) =>
        type == DotnetProjectType.BlazorWasm
            ? DetectedValue<string>.Detected(
                RepositoryPath.Combine(workDir, $"{PublishOutput}/wwwroot")!, 1,
                Fact(facts.Path, $"Sdk={facts.Sdk} publishes its site to wwwroot"))
            : DetectedValue<string>.NotApplicable("only Blazor WebAssembly publishes static files to serve");

    private static DetectedValue<int> Port(DotnetProjectType type) =>
        type == DotnetProjectType.Web
            ? DetectedValue<int>.Defaulted(DotnetServerDockerfile.ContainerPort, $"DeployAt's .NET image listens on {DotnetServerDockerfile.ContainerPort}")
            : DetectedValue<int>.NotApplicable("only an ASP.NET Core server listens on a port");

    /// <summary>
    /// The route of the health controller DeployAt's setup PR adds, when the file is in the tree. Only
    /// its presence is checked here; whether it admits the check (route, sign-in, AllowedHosts) is
    /// decided at deploy time, so confidence stays moderate.
    /// </summary>
    private static DetectedValue<string> HealthPath(CsprojFacts facts, DotnetProjectType type, RepositorySnapshot snapshot)
    {
        if (type != DotnetProjectType.Web)
            return DetectedValue<string>.NotApplicable("only an ASP.NET Core server has a health endpoint");

        var projectDir = RepositoryPath.Parent(facts.Path) ?? RepositoryPath.Root;
        var controller = RepositoryPath.Combine(projectDir, HealthControllerFile)!;
        switch (snapshot.Lookup(controller))
        {
            case PathState.FileRead or PathState.FileNotRead:
                return DetectedValue<string>.Detected(
                    HealthRoute, 0.6, Fact(controller, "DeployAt's generated health controller is present"));
            case PathState.Unreadable:
                return DetectedValue<string>.Inconclusive(
                    $"the repository listing could not show whether {controller} exists: {Region(snapshot, controller)} could not be read");
            default:
                return DetectedValue<string>.NotApplicable(
                    $"no health endpoint DeployAt knows of: {controller} is not in the repository");
        }
    }

    /// <summary>The narrowest unreadable region covering <paramref name="path"/>, quoted for a reason.</summary>
    private static string Region(RepositorySnapshot snapshot, string path)
    {
        var region = snapshot.Unreadable
            .Select(u => RepositoryPath.Normalize(u.Path))
            .Where(p => p is not null && RepositoryPath.IsUnder(path, p))
            .OrderByDescending(p => p!.Length)
            .FirstOrDefault();
        return region switch
        {
            null => "the listing",
            "" => "the repository root",
            _ => $"'{region}'",
        };
    }

    private static Evidence Fact(string path, string fact) => new(path, fact, DetectorName, EvidenceTiers.OwnManifest);

    private static DotnetUnitDetection AllInconclusive(string reason) => new(
        null,
        null,
        DetectedValue<string>.Inconclusive(reason),
        DetectedValue<string>.Inconclusive(reason),
        DetectedValue<Builder>.Inconclusive(reason),
        DetectedValue<string>.Inconclusive(reason),
        DetectedValue<string>.Inconclusive(reason),
        DetectedValue<string>.Inconclusive(reason),
        DetectedValue<int>.Inconclusive(reason),
        DetectedValue<string>.Inconclusive(reason));

    private static DotnetUnitDetection AllNotApplicable(DotnetProjectType? type, string reason) => new(
        null,
        type,
        DetectedValue<string>.NotApplicable(reason),
        DetectedValue<string>.NotApplicable(reason),
        DetectedValue<Builder>.NotApplicable(reason),
        DetectedValue<string>.NotApplicable(reason),
        DetectedValue<string>.NotApplicable(reason),
        DetectedValue<string>.NotApplicable(reason),
        DetectedValue<int>.NotApplicable(reason),
        DetectedValue<string>.NotApplicable(reason));
}
