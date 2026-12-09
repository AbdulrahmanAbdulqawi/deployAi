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
}
