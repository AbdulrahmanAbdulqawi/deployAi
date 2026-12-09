using DeployAI.Infrastructure.Adapters;
using DeployAI.Core.Deployments.Generation;

namespace DeployAI.Tests.Adapters;

public class DotnetServerDockerfileTests
{
    [Fact]
    public void Build_ModularMonolith_PublishesEntryProjectFromBuildRoot()
    {
        // yemenConnect's shape: the API csproj is nested under backend/src and references sibling
        // projects, so the context is backend/src, COPY . . brings them all, and publish targets
        // the API by its path relative to the root — the shape nixpacks (single-project) can't do.
        var dockerfile = DotnetServerDockerfile.Build(
            buildRootDirectory: "backend/src",
            serviceDirectory: "backend/src/YemenHub.Api",
            csprojContent: "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
            csprojFileName: "YemenHub.Api.csproj");

        Assert.Contains("FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build", dockerfile);
        Assert.Contains("FROM mcr.microsoft.com/dotnet/aspnet:10.0", dockerfile);
        Assert.Contains("COPY . .", dockerfile);
        Assert.Contains("RUN dotnet publish YemenHub.Api/YemenHub.Api.csproj -c Release -o /app", dockerfile);
        Assert.Contains("exec dotnet YemenHub.Api.dll", dockerfile);
        Assert.Contains("EXPOSE 8080", dockerfile);
    }

    [Fact]
    public void Build_SingleProjectApi_PublishesCsprojDirectly()
    {
        var dockerfile = DotnetServerDockerfile.Build(
            buildRootDirectory: "api",
            serviceDirectory: "api",
            csprojContent: "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>",
            csprojFileName: "My.Api.csproj");

        Assert.Contains("FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build", dockerfile);
        Assert.Contains("RUN dotnet publish My.Api.csproj -c Release -o /app", dockerfile);
        Assert.Contains("exec dotnet My.Api.dll", dockerfile);
    }

    [Fact]
    public void Build_UnknownTargetFramework_DefaultsToNet8()
    {
        var dockerfile = DotnetServerDockerfile.Build("api", "api", csprojContent: "<Project></Project>", "My.Api.csproj");

        Assert.Contains("dotnet/sdk:8.0", dockerfile);
    }

    [Fact]
    public void Build_BundlesMigrationsAndRunsThemBeforeTheApp()
    {
        // A provisioned database starts empty and nothing else creates its schema. yemenconnect-api
        // deployed against one and failed every query with 42P01: relation "events" does not exist,
        // while reporting healthy -- it was listening, so only the responses gave it away.
        var dockerfile = DotnetServerDockerfile.Build(
            buildRootDirectory: "backend/src",
            serviceDirectory: "backend/src/YemenHub.Api",
            csprojContent: "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>",
            csprojFileName: "YemenHub.Api.csproj");

        Assert.Contains("dotnet ef migrations bundle", dockerfile);
        Assert.Contains($"--output /app/{DotnetServerDockerfile.MigrationBundleName}", dockerfile);

        // Bundled in the SDK stage, because the runtime image has no SDK to build one.
        var bundleAt = dockerfile.IndexOf("dotnet ef migrations bundle", StringComparison.Ordinal);
        var runtimeStageAt = dockerfile.IndexOf("FROM mcr.microsoft.com/dotnet/aspnet", StringComparison.Ordinal);
        Assert.True(bundleAt < runtimeStageAt, "the bundle must be produced before the runtime stage");
    }

    [Fact]
    public void Build_DoesNotFailTheBuildWhenThereAreNoMigrations()
    {
        // Plenty of services have no EF at all. Bundling is best effort: nothing to bundle is a
        // normal outcome, not a broken image.
        var dockerfile = DotnetServerDockerfile.Build(
            buildRootDirectory: "api",
            serviceDirectory: "api",
            csprojContent: "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>",
            csprojFileName: "My.Api.csproj");

        Assert.Contains("|| echo", dockerfile);
        Assert.Contains($"if [ -x ./{DotnetServerDockerfile.MigrationBundleName} ]", dockerfile);
    }

    [Fact]
    public void Build_StopsTheContainerWhenMigrationsFail()
    {
        // The alternative is an app that boots against a half-built schema and 500s on every
        // request while looking perfectly healthy -- which is precisely how this went unnoticed.
        var dockerfile = DotnetServerDockerfile.Build(
            buildRootDirectory: "api",
            serviceDirectory: "api",
            csprojContent: "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>",
            csprojFileName: "My.Api.csproj");

        Assert.Contains($"./{DotnetServerDockerfile.MigrationBundleName} || {{", dockerfile);
        Assert.Contains("exit 1; }", dockerfile);

        // And the app is only reached after that gate.
        var gateAt = dockerfile.IndexOf("exit 1", StringComparison.Ordinal);
        var appAt = dockerfile.IndexOf("exec dotnet My.Api.dll", StringComparison.Ordinal);
        Assert.True(gateAt < appAt, "the app must start only after migrations have succeeded");
    }

    [Fact]
    public void Build_InstallsTheKerberosLibraryNpgsqlNeeds()
    {
        // Npgsql loads GSSAPI when opening a connection and the ASP.NET runtime image does not ship
        // it, so every Postgres query failed with "libgssapi_krb5.so.2: cannot open shared object
        // file" -- from an app that had started cleanly. The failure is per-request, so nothing
        // about the container's state gives it away.
        var dockerfile = DotnetServerDockerfile.Build(
            buildRootDirectory: "backend/src",
            serviceDirectory: "backend/src/YemenHub.Api",
            csprojContent: "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>",
            csprojFileName: "YemenHub.Api.csproj");

        Assert.Contains("libgssapi-krb5-2", dockerfile);

        // In the runtime stage: the build stage's image is discarded, so installing it there does
        // nothing for the app that actually runs.
        var runtimeStageAt = dockerfile.IndexOf("FROM mcr.microsoft.com/dotnet/aspnet", StringComparison.Ordinal);
        var installAt = dockerfile.IndexOf("libgssapi-krb5-2", StringComparison.Ordinal);
        Assert.True(installAt > runtimeStageAt, "the library must be installed into the runtime image");
    }

    [Fact]
    public void Build_PutsCurlInTheRuntimeImageForCoolifysHealthCheck()
    {
        // Coolify's HTTP health check runs curl or wget inside the container, and the ASP.NET runtime
        // image ships neither. With the check on and no client, every new container is unhealthy and
        // every deploy fails -- so turning health gating on for a .NET server depends on this line.
        var dockerfile = DotnetServerDockerfile.Build(
            buildRootDirectory: "api",
            serviceDirectory: "api",
            csprojContent: "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>",
            csprojFileName: "My.Api.csproj");

        var runtimeStageAt = dockerfile.IndexOf("FROM mcr.microsoft.com/dotnet/aspnet", StringComparison.Ordinal);
        var runtimeStage = dockerfile[runtimeStageAt..];
        Assert.Matches(@"apt-get install -y --no-install-recommends[^\n]*\bcurl\b", runtimeStage);
    }

    [Fact]
    public void Build_IsStillDeterministicAndMarkedWithTheHealthCheckClientAdded()
    {
        // Generated files are idempotent: regenerating an unchanged app must produce the same bytes,
        // or every deploy commits to the user's history. And the marker stays the first line, or the
        // provisioner would take DeployAt's own file for the user's and stop maintaining it.
        static string Generate() => DotnetServerDockerfile.Build(
            buildRootDirectory: "backend/src",
            serviceDirectory: "backend/src/YemenHub.Api",
            csprojContent: "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>",
            csprojFileName: "YemenHub.Api.csproj");

        var first = Generate();
        Assert.Equal(first, Generate());
        Assert.StartsWith(
            DeployAI.Core.Deployments.Generation.GeneratedDockerfile.Marker + "\n",
            first.Replace("\r\n", "\n"));
        Assert.Contains("curl", first);
    }

    [Fact]
    public void Build_PrintsTheReleaseMarkerAndExitsWhenMigrationsFail()
    {
        // Plan item 2.1 / DD-10. A container that exits on a failed migration looks, from the
        // deploy log, exactly like one that never answered its health check -- and that sends the
        // user to their HTTP handlers. The marker is how the analyzer names the real cause.
        var dockerfile = DotnetServerDockerfile.Build(
            buildRootDirectory: "api",
            serviceDirectory: "api",
            csprojContent: "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>",
            csprojFileName: "My.Api.csproj");

        var entrypoint = dockerfile.Replace("\r\n", "\n").Split('\n')
            .Single(line => line.StartsWith("ENTRYPOINT ", StringComparison.Ordinal));

        // Still exec form, and still valid JSON once the marker is inside it: a Dockerfile whose
        // array does not parse falls back to shell form and the whole line becomes the command.
        var argv = System.Text.Json.JsonSerializer.Deserialize<string[]>(entrypoint["ENTRYPOINT ".Length..]);
        Assert.NotNull(argv);
        Assert.Equal(["/bin/sh", "-c"], argv![..2]);
        var script = argv[2];

        var bundle = DotnetServerDockerfile.MigrationBundleName;
        Assert.Contains(
            $"./{bundle} || {{ echo '{ReleaseLogMarkers.MigrationFailed}' >&2; exit 1; }}",
            script);
        Assert.StartsWith($"if [ -x ./{bundle} ]; then", script);
        Assert.EndsWith("exec dotnet My.Api.dll", script);
        Assert.True(
            script.IndexOf(ReleaseLogMarkers.MigrationFailed, StringComparison.Ordinal)
            < script.IndexOf("exec dotnet", StringComparison.Ordinal));

        // The marker must not break out of the single-quoted shell string it is printed from.
        Assert.DoesNotContain('\'', ReleaseLogMarkers.MigrationFailed);
        Assert.DoesNotContain('"', ReleaseLogMarkers.MigrationFailed);
    }

    [Fact]
    public void Build_WithTheReleaseMarker_IsStillDeployAtsOwnFile()
    {
        var dockerfile = DotnetServerDockerfile.Build(
            buildRootDirectory: "backend/src",
            serviceDirectory: "backend/src/YemenHub.Api",
            csprojContent: "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>",
            csprojFileName: "YemenHub.Api.csproj");

        Assert.StartsWith(GeneratedDockerfile.Marker + "\n", dockerfile.Replace("\r\n", "\n"));
        Assert.Equal(DockerfileOwnership.DeployAt, GeneratedDockerfile.Classify(dockerfile));
        Assert.Contains("exec dotnet YemenHub.Api.dll", dockerfile);
    }
}
