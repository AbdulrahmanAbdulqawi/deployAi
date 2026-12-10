using DeployAI.Api.Services;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Adapters;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.Detection.Dotnet;
using static DeployAI.Tests.Detection.DotnetWorkspaceMapperTests;

namespace DeployAI.Tests.Detection;

/// <summary>
/// The .NET unit detector (plan item 1.11): role, framework, runtime, commands, port and health path
/// from what a project file declares, every value carrying the file that produced it.
///
/// The fixture numbers are research §6.4's; the D-numbers are incidents in
/// <c>docs/research/deployat-current-detection.md</c>. D6: a test project beside the app sorted first
/// and was deployed as the server. D7: the publish command was guessed from the folder name, so
/// <c>Api/Company.Api.csproj</c> was published as <c>Api/Api.csproj</c>, a file that does not exist.
/// Fixture 37: a console seeder beside the API must never be taken for the server.
/// </summary>
public class DotnetUnitDetectorTests
{
    private const string BlazorWasm = """<Project Sdk="Microsoft.NET.Sdk.BlazorWebAssembly"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""";
    private const string ConsoleApp = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""";

    private static DotnetUnitDetection Detect(RepositorySnapshot snapshot, string manifestPath, string workingDirectory = "")
    {
        var unit = Assert.Single(WorkspaceMap.Build(snapshot).Units, u => u.ManifestPath == manifestPath);
        return DotnetUnitDetector.Detect(unit, workingDirectory, snapshot);
    }

    private static void AssertDetected<T>(DetectedValue<T> value, T expected, string evidencePath)
    {
        Assert.Equal(DetectionStatus.Detected, value.Status);
        Assert.Equal(expected, value.Value);
        Assert.Contains(value.Evidence, e => e.Path == evidencePath && e.Detector == DotnetUnitDetector.DetectorName);
    }

    private static void AssertNotApplicable<T>(DetectedValue<T> value)
    {
        Assert.Equal(DetectionStatus.NotApplicable, value.Status);
        Assert.False(string.IsNullOrWhiteSpace(value.Reason));
    }

    private static IEnumerable<(string Name, DetectionStatus Status, IReadOnlyList<Evidence> Evidence, string? Reason)> Values(DotnetUnitDetection d) =>
    [
        (nameof(d.Framework), d.Framework.Status, d.Framework.Evidence, d.Framework.Reason),
        (nameof(d.RuntimeVersion), d.RuntimeVersion.Status, d.RuntimeVersion.Evidence, d.RuntimeVersion.Reason),
        (nameof(d.Builder), d.Builder.Status, d.Builder.Evidence, d.Builder.Reason),
        (nameof(d.BuildCommand), d.BuildCommand.Status, d.BuildCommand.Evidence, d.BuildCommand.Reason),
        (nameof(d.StartCommand), d.StartCommand.Status, d.StartCommand.Evidence, d.StartCommand.Reason),
        (nameof(d.OutputDirectory), d.OutputDirectory.Status, d.OutputDirectory.Evidence, d.OutputDirectory.Reason),
        (nameof(d.Port), d.Port.Status, d.Port.Evidence, d.Port.Reason),
        (nameof(d.HealthPath), d.HealthPath.Status, d.HealthPath.Evidence, d.HealthPath.Reason),
    ];

    // ---- Role ---------------------------------------------------------------------------------------

    [Fact]
    public void Fixture8_TheApiIsTheServer_TheWorkerIsAWorker_LibrariesAndTestsHaveNoRole()
    {
        var snapshot = Fixture8();

        var api = Detect(snapshot, "src/Api/Api.csproj");
        var worker = Detect(snapshot, "src/Worker/Worker.csproj");

        Assert.Equal(UnitRole.Server, api.Role);
        Assert.Equal(DotnetProjectType.Web, api.ProjectType);
        Assert.Equal(UnitRole.Worker, worker.Role);
        Assert.Equal(DotnetProjectType.Worker, worker.ProjectType);
        AssertDetected(worker.Framework, "dotnet-worker", "src/Worker/Worker.csproj");
        AssertDetected(worker.StartCommand, "dotnet out/Worker.dll", "src/Worker/Worker.csproj");
        AssertNotApplicable(worker.Port);
        AssertNotApplicable(worker.HealthPath);

        foreach (var (manifest, type) in new[]
                 {
                     ("src/Domain/Domain.csproj", DotnetProjectType.Library),
                     ("src/Infrastructure/Infrastructure.csproj", DotnetProjectType.Library),
                     ("tests/Api.Tests/Api.Tests.csproj", DotnetProjectType.Test),
                 })
        {
            var detection = Detect(snapshot, manifest);
            Assert.Null(detection.Role);
            Assert.Equal(type, detection.ProjectType);
            Assert.All(Values(detection), v => Assert.NotEqual(DetectionStatus.Detected, v.Status));
        }
    }

    [Fact]
    public void Fixture8_TheApi_HasFrameworkRuntimeBuilderCommandsAndPort_EachWithItsEvidence()
    {
        var api = Detect(Fixture8(), "src/Api/Api.csproj");

        AssertDetected(api.Framework, "dotnet", "src/Api/Api.csproj");
        Assert.Equal(1, api.Framework.Confidence);
        var sdk = Assert.Single(api.Framework.Evidence);
        Assert.Equal("Sdk=Microsoft.NET.Sdk.Web", sdk.Fact);
        Assert.Equal(EvidenceTiers.OwnManifest, sdk.Tier);

        AssertDetected(api.RuntimeVersion, "net8.0", "src/Api/Api.csproj");

        Assert.Equal(DetectionStatus.Defaulted, api.Builder.Status);
        Assert.Equal(Builder.OwnedDockerfile, api.Builder.Value);
        Assert.Contains("Nixpacks", api.Builder.Reason, StringComparison.Ordinal);

        AssertDetected(api.BuildCommand, "dotnet publish \"src/Api/Api.csproj\" -c Release -o out", "src/Api/Api.csproj");
        AssertDetected(api.StartCommand, "dotnet out/Api.dll", "src/Api/Api.csproj");
        AssertNotApplicable(api.OutputDirectory);

        Assert.Equal(DetectionStatus.Defaulted, api.Port.Status);
        Assert.Equal(DotnetServerDockerfile.ContainerPort, api.Port.Value);
        Assert.Equal(8080, api.Port.Value);
        Assert.Contains("8080", api.Port.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void D6_TheTestProjectBesideTheApp_HasNoRole_AndTheAppIsTheServer()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("App/App.csproj", Web())
            .File("App/App.Tests.csproj", Test("App.csproj"))
            .Build();

        var tests = Detect(snapshot, "App/App.Tests.csproj", "App");
        var app = Detect(snapshot, "App/App.csproj", "App");

        Assert.Null(tests.Role);
        Assert.Equal(DotnetProjectType.Test, tests.ProjectType);
        Assert.Equal(UnitRole.Server, app.Role);
        AssertDetected(app.BuildCommand, "dotnet publish \"App.csproj\" -c Release -o out", "App/App.csproj");
        AssertDetected(app.StartCommand, "dotnet out/App.dll", "App/App.csproj");
    }

    [Fact]
    public void Fixture36_BlazorWasm_IsAWebsite_PublishingStaticFilesUnderTheWorkingDirectory()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("Client/Client.csproj", BlazorWasm)
            .File("Api/Api.csproj", Web())
            .Build();

        var client = Detect(snapshot, "Client/Client.csproj", "Client");

        Assert.Equal(UnitRole.Website, client.Role);
        Assert.Equal(DotnetProjectType.BlazorWasm, client.ProjectType);
        AssertDetected(client.Framework, "blazor-wasm", "Client/Client.csproj");
        Assert.Equal("Sdk=Microsoft.NET.Sdk.BlazorWebAssembly", Assert.Single(client.Framework.Evidence).Fact);
        AssertDetected(client.BuildCommand, "dotnet publish \"Client.csproj\" -c Release -o out", "Client/Client.csproj");
        AssertDetected(client.OutputDirectory, "Client/out/wwwroot", "Client/Client.csproj");
        AssertNotApplicable(client.StartCommand);
        AssertNotApplicable(client.Port);
        AssertNotApplicable(client.HealthPath);
    }

    [Fact]
    public void Fixture37_AConsoleProjectBesideTheWebApi_IsAJob_NeverTheServer()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("Api/Api.csproj", Web())
            .File("Seeder/Seeder.csproj", ConsoleApp)
            .Build();

        var seeder = Detect(snapshot, "Seeder/Seeder.csproj");
        var api = Detect(snapshot, "Api/Api.csproj");

        Assert.Equal(UnitRole.Job, seeder.Role);
        Assert.Equal(DotnetProjectType.Console, seeder.ProjectType);
        AssertDetected(seeder.Framework, "dotnet-console", "Seeder/Seeder.csproj");
        Assert.Equal("OutputType=Exe", Assert.Single(seeder.Framework.Evidence).Fact);
        AssertDetected(seeder.StartCommand, "dotnet out/Seeder.dll", "Seeder/Seeder.csproj");
        AssertNotApplicable(seeder.Port);
        AssertNotApplicable(seeder.HealthPath);
        Assert.Equal(UnitRole.Server, api.Role);
    }

    // ---- Commands -----------------------------------------------------------------------------------

    [Fact]
    public void Fixture9_PublishPath_IsTheManifestRelativeToTheWorkingDirectory()
    {
        var snapshot = Fixture9();

        AssertDetected(
            Detect(snapshot, "src/Api/Api.csproj").BuildCommand,
            "dotnet publish \"src/Api/Api.csproj\" -c Release -o out",
            "src/Api/Api.csproj");
        AssertDetected(
            Detect(snapshot, "src/Api/Api.csproj", "src").BuildCommand,
            "dotnet publish \"Api/Api.csproj\" -c Release -o out",
            "src/Api/Api.csproj");
    }

    [Fact]
    public void D7_PublishAndStart_NameTheProjectFileAndAssembly_NotTheFolder()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("Api/Company.Api.csproj", Web())
            .File("Svc/Svc.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net9.0</TargetFramework><AssemblyName>Company.Service</AssemblyName></PropertyGroup></Project>""")
            .Build();

        var api = Detect(snapshot, "Api/Company.Api.csproj");
        var svc = Detect(snapshot, "Svc/Svc.csproj");

        AssertDetected(api.BuildCommand, "dotnet publish \"Api/Company.Api.csproj\" -c Release -o out", "Api/Company.Api.csproj");
        AssertDetected(api.StartCommand, "dotnet out/Company.Api.dll", "Api/Company.Api.csproj");
        AssertDetected(svc.StartCommand, "dotnet out/Company.Service.dll", "Svc/Svc.csproj");
        AssertDetected(svc.RuntimeVersion, "net9.0", "Svc/Svc.csproj");
    }

    [Fact]
    public void AManifestOutsideTheWorkingDirectory_HasNoPublishCommand_AndSaysWhy()
    {
        var api = Detect(Fixture9(), "src/Api/Api.csproj", "tests");

        Assert.Equal(DetectionStatus.Inconclusive, api.BuildCommand.Status);
        Assert.Contains("'src/Api/Api.csproj'", api.BuildCommand.Reason, StringComparison.Ordinal);
        Assert.Contains("'tests'", api.BuildCommand.Reason, StringComparison.Ordinal);
    }

    // ---- Runtime version ----------------------------------------------------------------------------

    [Fact]
    public void RuntimeVersion_IsTheFirstTargetFramework()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("Api/Api.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFrameworks>net9.0;net8.0</TargetFrameworks></PropertyGroup></Project>""")
            .Build();

        AssertDetected(Detect(snapshot, "Api/Api.csproj").RuntimeVersion, "net9.0", "Api/Api.csproj");
    }

    [Fact]
    public void ATargetFrameworkInheritedFromDirectoryBuildProps_IsDetectedFromThatFile()
    {
        // Applyat (2026-12-10): net10.0 in the root Directory.Build.props, none in the project. Reading it
        // as "could not tell" left the image generators to default to .NET 8, and the build had no SDK.
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("Directory.Build.props", "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>")
            .File("src/Api/Api.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""")
            .Build();

        var api = Detect(snapshot, "src/Api/Api.csproj");

        AssertDetected(api.RuntimeVersion, "net10.0", "Directory.Build.props");
        Assert.Equal(UnitRole.Server, api.Role);
    }

    [Fact]
    public void AMissingTargetFramework_IsInconclusive_NotAGuess_AndPointsAtDirectoryBuildProps()
    {
        // A props file that declares no framework (or a value DeployAt cannot read) is still "could not
        // tell", never a default.
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("Directory.Build.props", "<Project><PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>")
            .File("Api/Api.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""")
            .Build();

        var api = Detect(snapshot, "Api/Api.csproj");

        Assert.Equal(DetectionStatus.Inconclusive, api.RuntimeVersion.Status);
        Assert.Null(api.RuntimeVersion.Value);
        Assert.Contains("Directory.Build.props", api.RuntimeVersion.Reason, StringComparison.Ordinal);
        Assert.Contains("Api/Api.csproj", api.RuntimeVersion.Reason, StringComparison.Ordinal);
        // The rest of what the project says is still known.
        Assert.Equal(UnitRole.Server, api.Role);
    }

    // ---- An unread project --------------------------------------------------------------------------

    [Theory]
    [InlineData("read-failed")]
    [InlineData("unparseable")]
    public void Fixture38_AnUnreadableProject_IsInconclusiveEverywhere_NeverALibrary(string how)
    {
        var fixture = SnapshotFixture.Repo("o/r").File("src/Web/Web.csproj", Web());
        fixture = how == "read-failed"
            ? fixture.Path("src/Api/Api.csproj").Unreadable("src/Api/Api.csproj", UnreadableReason.ReadFailed, "403 Forbidden")
            : fixture.File("src/Api/Api.csproj", "<Project Sdk=");

        var api = Detect(fixture.Build(), "src/Api/Api.csproj");

        Assert.Null(api.Role);
        Assert.Null(api.ProjectType);
        Assert.All(Values(api), v =>
        {
            Assert.True(v.Status == DetectionStatus.Inconclusive, $"{v.Name} is {v.Status}");
            Assert.Contains("'src/Api/Api.csproj'", v.Reason, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void ANodeUnit_IsNotApplicable_ToTheDotnetDetector()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("web/package.json", """{"name":"web","dependencies":{"vite":"^5"}}""")
            .Build();

        var web = Detect(snapshot, "web/package.json", "web");

        Assert.Null(web.Role);
        Assert.Null(web.ProjectType);
        Assert.All(Values(web), v => Assert.Equal(DetectionStatus.NotApplicable, v.Status));
    }

    // ---- Health path --------------------------------------------------------------------------------

    [Fact]
    public void HealthPath_TheGeneratedControllerPresent_IsDetected_AtModerateConfidence()
    {
        foreach (var read in new[] { true, false })
        {
            var fixture = SnapshotFixture.Repo("o/r").File("src/Api/Api.csproj", Web());
            fixture = read
                ? fixture.File("src/Api/Controllers/HealthController.cs", "[Route(\"api/v1/health\")] public class HealthController {}")
                : fixture.Path("src/Api/Controllers/HealthController.cs");

            var health = Detect(fixture.Build(), "src/Api/Api.csproj").HealthPath;

            AssertDetected(health, "/api/v1/health", "src/Api/Controllers/HealthController.cs");
            Assert.Equal(0.6, health.Confidence);
            Assert.Contains(health.Evidence, e => e.Fact == "DeployAt's generated health controller is present");
        }
    }

    [Fact]
    public void HealthPath_NoController_IsNotApplicable_NamingThePathItLookedFor()
    {
        var health = Detect(Fixture8(), "src/Api/Api.csproj").HealthPath;

        AssertNotApplicable(health);
        Assert.Equal(
            "no health endpoint DeployAt knows of: src/Api/Controllers/HealthController.cs is not in the repository",
            health.Reason);
    }

    [Fact]
    public void HealthPath_UnderATruncatedRegion_IsInconclusive_NotAbsent_AndNamesTheRegion()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("src/Api/Api.csproj", Web())
            .Truncated("src/Api/Controllers")
            .Build();

        var health = Detect(snapshot, "src/Api/Api.csproj").HealthPath;

        Assert.Equal(DetectionStatus.Inconclusive, health.Status);
        Assert.Contains("'src/Api/Controllers'", health.Reason, StringComparison.Ordinal);
        Assert.Contains("src/Api/Controllers/HealthController.cs", health.Reason, StringComparison.Ordinal);
    }

    /// <summary>
    /// Infrastructure cannot reference the Api project that owns <see cref="GeneratedHealthEndpoint"/>,
    /// so the detector keeps its own copy of the file and route. This is what stops the two drifting:
    /// a fixture built from the Api's constants must be found by the detector's.
    /// </summary>
    [Fact]
    public void HealthPath_FileAndRoute_AreTheOnesTheSetupPrWritesAndTheReleaseGateChecks()
    {
        var controller = RepositoryPath.Combine("src/Api", GeneratedHealthEndpoint.ControllerFile)!;
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("src/Api/Api.csproj", Web())
            .Path(controller)
            .Build();

        var health = Detect(snapshot, "src/Api/Api.csproj").HealthPath;

        AssertDetected(health, GeneratedHealthEndpoint.Path, controller);
    }

    // ---- Every value says where it came from -------------------------------------------------------

    [Fact]
    public void EveryDetectedValue_CarriesEvidenceFromThisDetector_AndEveryOtherValueSaysWhy()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("App.slnx", Slnx("src/Api/Api.csproj", "src/Worker/Worker.csproj", "src/Client/Client.csproj", "src/Seeder/Seeder.csproj", "src/Domain/Domain.csproj"))
            .File("src/Api/Api.csproj", Web())
            .Path("src/Api/Controllers/HealthController.cs")
            .File("src/Worker/Worker.csproj", Worker())
            .File("src/Client/Client.csproj", BlazorWasm)
            .File("src/Seeder/Seeder.csproj", ConsoleApp)
            .File("src/Domain/Domain.csproj", Lib())
            .Build();

        foreach (var unit in WorkspaceMap.Build(snapshot).Units)
        {
            var detection = DotnetUnitDetector.Detect(unit, "", snapshot);
            Assert.All(Values(detection), v =>
            {
                if (v.Status == DetectionStatus.Detected)
                {
                    Assert.NotEmpty(v.Evidence);
                    Assert.All(v.Evidence, e => Assert.Equal(DotnetUnitDetector.DetectorName, e.Detector));
                }
                else
                {
                    Assert.False(string.IsNullOrWhiteSpace(v.Reason), $"{unit.ManifestPath} {v.Name} gives no reason");
                }
            });
        }
    }
}
