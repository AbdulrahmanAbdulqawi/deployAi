using DeployAI.Api.Services.Detection;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;
using DeployAI.Tests.Detection;

namespace DeployAI.Tests.Services;

/// <summary>
/// The adapters' signals for one detected unit, read from the repository snapshot instead of from
/// GitHub listings (plan item 1.32). D14: listing <c>backend/src</c> found no file there, so the
/// directory was called unreadable and setup refused a repository detection already understood.
/// </summary>
public class SnapshotSignalsTests
{
    private const string AngularPackageJson =
        """{ "name": "frontend", "dependencies": { "@angular/core": "^18.0.0" }, "scripts": { "build": "ng build" } }""";

    private const string AngularJson =
        """{ "projects": { "frontend": { "architect": { "build": { "options": { "outputPath": "dist/frontend" } } } } } }""";

    private static RepositorySnapshot YemenHub() => SnapshotFixture.Repo("o/r")
        .File("frontend/package.json", AngularPackageJson)
        .File("frontend/angular.json", AngularJson)
        .Path("frontend/package-lock.json")
        .File("backend/src/YemenHub.Api/YemenHub.Api.csproj", DotnetWorkspaceMapperTests.Web(
            @"..\YemenHub.Modules\YemenHub.Modules.csproj", @"..\YemenHub.Persistence\YemenHub.Persistence.csproj"))
        .File("backend/src/YemenHub.Api/appsettings.json", """{ "ConnectionStrings": { "Default": "" } }""")
        .File("backend/src/YemenHub.Modules/YemenHub.Modules.csproj", DotnetWorkspaceMapperTests.Lib(
            @"..\YemenHub.Persistence\YemenHub.Persistence.csproj"))
        .File("backend/src/YemenHub.Persistence/YemenHub.Persistence.csproj", DotnetWorkspaceMapperTests.Lib())
        .Build();

    private static DeployableUnit UnitAt(RepositorySnapshot snapshot, string appRoot) =>
        Assert.Single(new DetectionPipeline().Detect(snapshot, []).Deployables, d => d.AppRoot == appRoot);

    [Fact]
    public void DotnetUnit_BuiltFromTheDirectoryAboveIt_CarriesItsProjectAndItsPathFromTheContext()
    {
        var snapshot = YemenHub();
        var api = UnitAt(snapshot, "backend/src/YemenHub.Api");

        var (signals, unreadable) = SnapshotSignals.For(snapshot, api, "backend/src");

        Assert.Empty(unreadable);
        Assert.Equal("backend/src", signals.Directory);
        Assert.Contains("Microsoft.NET.Sdk.Web", signals.CsprojContent);
        Assert.Equal("YemenHub.Api.csproj", signals.CsprojFileName);
        Assert.Equal("YemenHub.Api/YemenHub.Api.csproj", signals.ProjectFilePath);
        Assert.Contains("ConnectionStrings", signals.AppsettingsJson);
        Assert.False(signals.HasDockerfile);
    }

    [Fact]
    public void DotnetUnit_CarriesTheDotnetVersionItInheritsAndTheSdkGlobalJsonPins()
    {
        // Applyat's setup PR (2026-12-10) built a net10.0 API on .NET 8 images: its framework is in
        // Directory.Build.props, and the setup generator only ever saw the csproj.
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("Directory.Build.props", "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>")
            .File("global.json", """{ "sdk": { "version": "10.0.102" } }""")
            .File("src/Applyat.Api/Applyat.Api.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""")
            .Build();
        var api = UnitAt(snapshot, "src/Applyat.Api");

        var (signals, _) = SnapshotSignals.For(snapshot, api, "");

        Assert.Equal(10, signals.DotnetRuntimeMajor);
        Assert.Equal(10, signals.DotnetSdkMajor);
    }

    [Fact]
    public void WebsiteUnit_CarriesTheOutputFolderDetectionFound_RelativeToItsContext()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("web/package.json", """{ "name": "web", "dependencies": { "@angular/core": "^20.0.0" }, "scripts": { "build": "ng build" } }""")
            .File("web/angular.json", """{ "projects": { "web": { "projectType": "application", "root": "", "architect": { "build": { "builder": "@angular/build:application" } } } } }""")
            .Path("web/package-lock.json")
            .Build();
        var web = UnitAt(snapshot, "web");

        var (signals, _) = SnapshotSignals.For(snapshot, web, "web");

        Assert.Equal("dist/web/browser", signals.OutputDirectory);
    }

    [Fact]
    public void DotnetUnit_BuiltFromItsOwnDirectory_HasNoProjectFilePath()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("server/Breeze.Api.csproj", DotnetWorkspaceMapperTests.Web())
            .Build();
        var api = UnitAt(snapshot, "server");

        var (signals, unreadable) = SnapshotSignals.For(snapshot, api, "server");

        Assert.Empty(unreadable);
        Assert.Equal("Breeze.Api.csproj", signals.CsprojFileName);
        Assert.NotNull(signals.CsprojContent);
        Assert.Null(signals.ProjectFilePath);
    }

    [Fact]
    public void AngularWebsite_CarriesItsPackageJsonAndAngularJson()
    {
        var snapshot = YemenHub();
        var web = UnitAt(snapshot, "frontend");

        var (signals, unreadable) = SnapshotSignals.For(snapshot, web, "frontend");

        Assert.Empty(unreadable);
        Assert.Equal("frontend", signals.Directory);
        Assert.Equal(AngularPackageJson, signals.PackageJson);
        Assert.Equal(AngularJson, signals.AngularJson);
        Assert.Null(signals.CsprojContent);
        Assert.Null(signals.ProjectFilePath);
    }

    [Fact]
    public void ARepositoryDockerfile_InTheContext_IsCarried()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("server/Api.csproj", DotnetWorkspaceMapperTests.Web())
            .File("server/Dockerfile", "FROM mcr.microsoft.com/dotnet/aspnet:8.0\n")
            .Build();
        var api = UnitAt(snapshot, "server");

        var (signals, _) = SnapshotSignals.For(snapshot, api, "server");

        Assert.True(signals.HasDockerfile);
        Assert.Contains("aspnet:8.0", signals.DockerfileContent);
    }

    /// <summary>
    /// "Could not read" is not "not there": a manifest the snapshot lists as unreadable is named, never
    /// handed to an adapter as a silent null that reads as "this directory holds no package.json".
    /// </summary>
    [Fact]
    public void AnUnreadablePackageJson_IsReported_NotReadAsAbsent()
    {
        var snapshot = YemenHub();
        var web = UnitAt(snapshot, "frontend");
        var served = snapshot with
        {
            Unreadable = [.. snapshot.Unreadable, new UnreadablePath("frontend/package.json", UnreadableReason.ReadFailed)]
        };

        var (signals, unreadable) = SnapshotSignals.For(served, web, "frontend");

        Assert.Contains("frontend/package.json", unreadable);
        Assert.Null(signals.PackageJson);
    }

    /// <summary>
    /// A listing cut short is "could not look", not "could not read". A frontend with
    /// <c>node_modules</c> committed truncates the tree there; reported as unreadable, setup refused it
    /// naming five files the repository never had. The manifests that were read are still carried.
    /// </summary>
    [Fact]
    public void ATruncatedListing_IsNotReportedAsUnreadable()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("frontend/package.json", AngularPackageJson)
            .File("frontend/angular.json", AngularJson)
            .Truncated("frontend")
            .Build();
        var web = UnitAt(snapshot, "frontend");

        var (signals, unreadable) = SnapshotSignals.For(snapshot, web, "frontend");

        Assert.Empty(unreadable);
        Assert.Equal(AngularPackageJson, signals.PackageJson);
        // Might-exist is not a Dockerfile: claiming one with no content would build from a file nobody saw.
        Assert.False(signals.HasDockerfile);
    }

    [Fact]
    public void ATruncatedListing_NamesWhatItCouldNotVouchFor()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("frontend/package.json", AngularPackageJson)
            .File("frontend/angular.json", AngularJson)
            .Truncated("frontend")
            .Build();
        var web = UnitAt(snapshot, "frontend");

        var result = SnapshotSignals.For(snapshot, web, "frontend");

        Assert.Contains("frontend/Dockerfile", result.Unlisted);
        Assert.DoesNotContain("frontend/package.json", result.Unlisted);
    }

    /// <summary>A file the tree lists but the snapshot chose not to read is unreadable, not unlisted.</summary>
    [Fact]
    public void AListedFileTheSnapshotDidNotRead_IsUnreadable()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("server/Api.csproj", DotnetWorkspaceMapperTests.Web())
            .Path("server/appsettings.json")
            .Build();
        var api = UnitAt(snapshot, "server");

        var (_, unreadable) = SnapshotSignals.For(snapshot, api, "server");

        Assert.Contains("server/appsettings.json", unreadable);
    }

    /// <summary>
    /// A Dockerfile detection found beside the project, when the unit builds from the directory above
    /// it, is not the one the deployment builds from. It is named, so the caller can say so rather than
    /// let a generated Dockerfile stand in for the user's own without a word.
    /// </summary>
    [Fact]
    public void AUsersDockerfileOutsideTheContext_IsNamedAsNotUsed()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("backend/src/YemenHub.Api/YemenHub.Api.csproj", DotnetWorkspaceMapperTests.Web())
            .File("backend/src/YemenHub.Api/Dockerfile", "FROM mcr.microsoft.com/dotnet/aspnet:8.0\n")
            .Build();
        var detected = UnitAt(snapshot, "backend/src/YemenHub.Api");
        var api = detected with
        {
            Build = detected.Build with
            {
                DockerfilePath = DetectedValue<string>.Detected("backend/src/YemenHub.Api/Dockerfile", 1,
                    new Evidence("backend/src/YemenHub.Api/Dockerfile", "a Dockerfile the user wrote", "test", 1)),
            },
        };

        var result = SnapshotSignals.For(snapshot, api, "backend/src");

        Assert.False(result.Signals.HasDockerfile);
        Assert.Equal("backend/src/YemenHub.Api/Dockerfile", result.DockerfileNotUsed);
    }

    // ---- ForContext: a compose service's context, where only the directory is known (plan item 1.34) ----

    [Fact]
    public void ForContext_UsesTheUnitDetectionBuildsFromThatDirectory()
    {
        var snapshot = YemenHub();
        var result = new DetectionPipeline().Detect(snapshot, []);

        var (signals, unreadable) = SnapshotSignals.ForContext(snapshot, result, "backend/src");

        Assert.Empty(unreadable);
        Assert.Equal("backend/src", signals.Directory);
        Assert.Equal("YemenHub.Api.csproj", signals.CsprojFileName);
        Assert.Equal("YemenHub.Api/YemenHub.Api.csproj", signals.ProjectFilePath);
    }

    [Fact]
    public void ForContext_ReadsADirectoryNoUnitDeploysFrom_AsItsOwnAppRoot()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("worker/Worker.csproj", DotnetWorkspaceMapperTests.Lib())
            .File("worker/Dockerfile", "FROM mcr.microsoft.com/dotnet/runtime:8.0\n")
            .Build();
        var result = new DetectionPipeline().Detect(snapshot, []);

        var (signals, unreadable) = SnapshotSignals.ForContext(snapshot, result, "worker");

        Assert.Empty(unreadable);
        Assert.Equal("Worker.csproj", signals.CsprojFileName);
        Assert.True(signals.HasDockerfile);
        Assert.Null(signals.ProjectFilePath);
    }

    /// <summary>
    /// Signals are keyed by directory, so two deployables building from one context resolve to one of
    /// them: the more confident. Pinned so the choice is deliberate rather than list order — the known
    /// limit of reading a compose context by directory alone (review of plan item 1.34).
    /// </summary>
    [Theory]
    [InlineData(0.1, "YemenHub.Modules.csproj")]
    [InlineData(-0.1, "YemenHub.Api.csproj")]
    public void ForContext_TwoUnitsBuildingFromOneContext_TheMoreConfidentWins(double rivalDelta, string expectedProject)
    {
        var snapshot = YemenHub();
        var result = new DetectionPipeline().Detect(snapshot, []);
        var api = Assert.Single(result.Deployables, d => d.AppRoot == "backend/src/YemenHub.Api");
        var rival = api with
        {
            AppRoot = "backend/src/YemenHub.Modules",
            ManifestPath = "backend/src/YemenHub.Modules/YemenHub.Modules.csproj",
            Confidence = api.Confidence + rivalDelta,
        };
        result = result with { Deployables = [rival, .. result.Deployables] };

        var (signals, _) = SnapshotSignals.ForContext(snapshot, result, "backend/src");

        Assert.Equal(expectedProject, signals.CsprojFileName);
    }

    /// <summary>
    /// A file the listing names but could not read, and one a cut-short listing cannot vouch for, both
    /// leave the adapters with less than is there — both are reported, so the context reads as unreadable.
    /// </summary>
    [Fact]
    public void ForContext_ReportsUnreadAndUnlistedFilesAlike()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .Path("web/package.json")
            .Unreadable("web/package.json", UnreadableReason.TooLarge)
            .Dir("api")
            .Truncated("api")
            .Build();
        var result = new DetectionPipeline().Detect(snapshot, []);

        var (_, web) = SnapshotSignals.ForContext(snapshot, result, "web");
        var (_, api) = SnapshotSignals.ForContext(snapshot, result, "api");

        Assert.Contains("web/package.json", web);
        Assert.NotEmpty(api);
    }
}
