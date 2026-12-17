using DeployAI.Infrastructure.Adapters;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Tests.Detection;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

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

        // Since D-J the bundle runs through the lock holder or directly, and either failing stops here.
        Assert.Contains($"./{DotnetServerDockerfile.MigrationBundleName}; fi || {{", dockerfile);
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
        // Since D-J the bundle runs through the lock holder or directly; either one failing prints it.
        Assert.Contains(
            $"else ./{bundle}; fi || {{ echo '{ReleaseLogMarkers.MigrationFailed}' >&2; exit 1; }}",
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
    // Plan item 2.14. The output for a csproj with no SPA signal, pinned byte for byte before the
    // Node lines were added: every existing .NET app regenerates this file on every deploy, so a
    // stray change here is a commit in every one of their histories.
    private const string PlainWebCsproj = """
        <Project Sdk="Microsoft.NET.Sdk.Web">
          <PropertyGroup>
            <TargetFramework>net8.0</TargetFramework>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="Npgsql.EntityFrameworkCore.PostgreSQL" Version="8.0.0" />
          </ItemGroup>
        </Project>
        """;

    // Since D-J (plan item 4.31): the pre-lock file with the lock holder's build step before the runtime
    // stage and the ENTRYPOINT running the bundle through it. The program's own lines are spliced from
    // the generator; everything around them is pinned here.
    private static string PinnedPlainWebDockerfile()
    {
        var before = DockerfileBeforeTheMigrationLock().Replace("\r\n", "\n");
        var key = LockKeyText("My.Api");
        var lockStep = $$"""
            # Two containers starting together must not migrate one database at once, and EF Core 8
            # takes no migration lock of its own. For an app published with Npgsql's EF provider this
            # builds a small program that holds a PostgreSQL advisory lock -- key {{key}}, fixed for
            # this app -- on each PostgreSQL database named in the container's environment while the
            # bundle runs, and releases it when the bundle exits. Best effort: if it does not build,
            # migrations run exactly as they did without it.
            RUN if [ -x /app/deployai-migrate ] && [ -f /app/Npgsql.EntityFrameworkCore.PostgreSQL.dll ]; then \
                  mkdir -p /deployai-migrate-lock \
                  && printf '%s\n' '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>disable</Nullable></PropertyGroup><ItemGroup><PackageReference Include="Npgsql" Version="8.0.*" /></ItemGroup></Project>' > /deployai-migrate-lock/deployai-migrate-lock.csproj \
                  && printf '%s\n' \
            {{DotnetServerDockerfile.ShellQuotedLines(DotnetServerDockerfile.MigrationLockProgram)}}
                  > /deployai-migrate-lock/Program.cs \
                  && dotnet publish /deployai-migrate-lock/deployai-migrate-lock.csproj -c Release -o /app/deployai-migrate-lock \
                  || echo "DeployAI: the migration lock did not build; migrations will run without it."; \
                fi


            """;
        var oldEntrypoint =
            $"ENTRYPOINT [\"/bin/sh\", \"-c\", \"if [ -x ./deployai-migrate ]; then ./deployai-migrate || {{ echo '{ReleaseLogMarkers.MigrationFailed}' >&2; exit 1; }}; fi; exec dotnet My.Api.dll\"]";
        var newEntrypoint =
            $"ENTRYPOINT [\"/bin/sh\", \"-c\", \"if [ -x ./deployai-migrate ]; then if [ -f ./deployai-migrate-lock/deployai-migrate-lock.dll ]; then dotnet ./deployai-migrate-lock/deployai-migrate-lock.dll ./deployai-migrate {key}; else ./deployai-migrate; fi || {{ echo '{ReleaseLogMarkers.MigrationFailed}' >&2; exit 1; }}; fi; exec dotnet My.Api.dll\"]";
        Assert.Contains(oldEntrypoint, before);
        return before
            .Replace("FROM mcr.microsoft.com/dotnet/aspnet:8.0", lockStep.Replace("\r\n", "\n") + "FROM mcr.microsoft.com/dotnet/aspnet:8.0", StringComparison.Ordinal)
            .Replace(oldEntrypoint, newEntrypoint, StringComparison.Ordinal);
    }

    /// <summary>
    /// The plain-web output as it was before D-J's migration lock (plan item 4.31), frozen: what an
    /// existing .NET app already has in its repository, and what the next deploy must replace.
    /// </summary>
    internal static string DockerfileBeforeTheMigrationLock() => $$"""
        {{GeneratedDockerfile.Marker}}
        # The build context is this directory so the sibling projects the API references are
        # all present; publish targets the API project by its relative path.
        FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
        WORKDIR /src
        COPY . .
        RUN dotnet publish My.Api/My.Api.csproj -c Release -o /app

        # A provisioned database starts empty, and nothing else in the pipeline creates its
        # schema -- an app deployed against one runs and fails every query on a missing table.
        # `migrations bundle` produces a standalone executable that applies them using the app's
        # own configuration, so the runtime image needs no SDK. Best effort: a project with no
        # DbContext or no migrations is not an error, it just has nothing to bundle.
        RUN dotnet tool install --global dotnet-ef --version 8.* \
         && export PATH="$PATH:/root/.dotnet/tools" \
         && dotnet ef migrations bundle --startup-project My.Api/My.Api.csproj --configuration Release --force --output /app/deployai-migrate \
         || echo "DeployAI: no EF migrations to bundle; the app will start without applying any."

        FROM mcr.microsoft.com/dotnet/aspnet:8.0
        # Npgsql loads GSSAPI when it opens a connection, and the ASP.NET runtime image does not
        # ship it. Without this every Postgres query fails with "libgssapi_krb5.so.2: cannot open
        # shared object file" -- from an app that started cleanly and looks healthy, because the
        # failure is per-request rather than at boot.
        # curl is for Coolify's health check, which runs inside this container and needs curl or
        # wget; the runtime image ships neither, and with the check on and no client every new
        # container is unhealthy, so every deploy would fail while the old version kept serving.
        RUN apt-get update \
         && apt-get install -y --no-install-recommends libgssapi-krb5-2 curl \
         && rm -rf /var/lib/apt/lists/*
        WORKDIR /app
        COPY --from=build /app .
        ENV ASPNETCORE_URLS=http://+:8080
        EXPOSE 8080
        # Migrations run before the app, and a failure stops the container rather than letting it
        # serve against a half-built schema -- a running app with a broken database looks healthy
        # from every angle except the responses. The failure prints a line DeployAt reads back, so
        # the deploy says "its migrations failed" instead of "it never became healthy".
        ENTRYPOINT ["/bin/sh", "-c", "if [ -x ./deployai-migrate ]; then ./deployai-migrate || { echo '{{ReleaseLogMarkers.MigrationFailed}}' >&2; exit 1; }; fi; exec dotnet My.Api.dll"]
        """;

    private static readonly string[] NodeLines =
    [
        "COPY --from=node:22-bookworm-slim /usr/local/bin/node /usr/local/bin/node",
        "COPY --from=node:22-bookworm-slim /usr/local/lib/node_modules /usr/local/lib/node_modules",
        "RUN ln -s ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm && ln -s ../lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx && node --version && npm --version",
    ];

    private static string BuildFor(string csproj) => DotnetServerDockerfile.Build(
        buildRootDirectory: "src",
        serviceDirectory: "src/My.Api",
        csprojContent: csproj,
        csprojFileName: "My.Api.csproj");

    [Fact]
    public void Build_PlainWebCsproj_IsByteIdenticalToThePinnedOutput()
    {
        Assert.Equal(
            PinnedPlainWebDockerfile().Replace("\r\n", "\n"),
            BuildFor(PlainWebCsproj).Replace("\r\n", "\n"));
        Assert.DoesNotContain("node:", BuildFor(PlainWebCsproj), StringComparison.Ordinal);
    }

    public static TheoryData<string, string> SpaCsprojs() => new()
    {
        // Fixture 10, the SPA proxy template: SpaRoot plus the SpaProxy package.
        { "spa-root", DotnetSpaClientMapperTests.SpaProxyCsproj() },
        // The SpaProxy package alone, with no SpaRoot property.
        { "spa-proxy-package", DotnetSpaClientMapperTests.SpaProxyCsproj(spaRoot: null) },
        // A hand-written publish target that shells out to npm, no SPA template at all.
        {
            "exec-npm",
            """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
              <Target Name="BuildClient" BeforeTargets="Publish">
                <Exec WorkingDirectory="client" Command="NPM run build" />
              </Target>
            </Project>
            """
        },
    };

    [Theory]
    [MemberData(nameof(SpaCsprojs))]
    public void Build_CsprojThatBuildsASpa_PutsNodeInTheBuildStageBeforePublish(string _, string csproj)
    {
        // Fixture 10: dotnet publish runs the ClientApp build through npm, and the SDK image has no
        // Node, so the generated image failed at publish.
        var dockerfile = BuildFor(csproj).Replace("\r\n", "\n");
        var lines = dockerfile.Split('\n');

        var publishAt = Array.FindIndex(lines, l => l.StartsWith("RUN dotnet publish ", StringComparison.Ordinal));
        var buildStageAt = Array.FindIndex(lines, l => l.StartsWith("FROM mcr.microsoft.com/dotnet/sdk:", StringComparison.Ordinal));
        Assert.True(publishAt > 0);

        var previous = buildStageAt;
        foreach (var nodeLine in NodeLines)
        {
            var at = Array.IndexOf(lines, nodeLine);
            Assert.True(at > previous, $"'{nodeLine}' must follow the build stage's FROM and the line before it");
            Assert.True(at < publishAt, $"'{nodeLine}' must come before RUN dotnet publish");
            previous = at;
        }

        // The runtime stage is unchanged: the SPA's built files are inside /app after publish.
        static string RuntimeStage(string file) =>
            file[file.IndexOf("FROM mcr.microsoft.com/dotnet/aspnet:", StringComparison.Ordinal)..];
        Assert.Equal(RuntimeStage(PinnedPlainWebDockerfile().Replace("\r\n", "\n")), RuntimeStage(dockerfile));

        Assert.StartsWith(GeneratedDockerfile.Marker + "\n", dockerfile);
        Assert.Equal(DockerfileOwnership.DeployAt, GeneratedDockerfile.Classify(dockerfile));
        Assert.Equal(dockerfile, BuildFor(csproj).Replace("\r\n", "\n"));
    }

    // Plan item 2.21: the Node major comes from the SPA's own package.json or .nvmrc, read by the
    // provisioner; the generator only puts the number it is handed into the image tag.

    [Fact]
    public void Build_WithASpaNodeMajor_UsesThatMajorsImage()
    {
        var dockerfile = DotnetServerDockerfile.Build(
            "src", "src/My.Api", DotnetSpaClientMapperTests.SpaProxyCsproj(), "My.Api.csproj", spaNodeMajor: 20);

        Assert.Contains("COPY --from=node:20-bookworm-slim /usr/local/bin/node /usr/local/bin/node", dockerfile);
        Assert.Contains("COPY --from=node:20-bookworm-slim /usr/local/lib/node_modules /usr/local/lib/node_modules", dockerfile);
        Assert.DoesNotContain("node:22", dockerfile, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_WithNoSpaNodeMajor_IsByteIdenticalToTheOutputBeforeIt()
    {
        // Every SPA app that declares nothing keeps the file it already has: no regenerated commit.
        var csproj = DotnetSpaClientMapperTests.SpaProxyCsproj();
        var before = PinnedPlainWebDockerfile().Replace("\r\n", "\n").Replace(
            "COPY . .\nRUN dotnet publish",
            "COPY . .\n# fixture 10: dotnet publish runs the ClientApp build through npm, and the SDK image has no Node.\n"
            + string.Join("\n", NodeLines) + "\nRUN dotnet publish");

        Assert.Equal(before, BuildFor(csproj).Replace("\r\n", "\n"));
        Assert.Equal(before, DotnetServerDockerfile.Build("src", "src/My.Api", csproj, "My.Api.csproj", spaNodeMajor: null).Replace("\r\n", "\n"));
        // A plain csproj ignores a major it is handed: it has no Node stage to put it in.
        Assert.Equal(
            PinnedPlainWebDockerfile().Replace("\r\n", "\n"),
            DotnetServerDockerfile.Build("src", "src/My.Api", PlainWebCsproj, "My.Api.csproj", spaNodeMajor: 20).Replace("\r\n", "\n"));
    }

    [Theory]
    [InlineData("src/Shop.Web", @"ClientApp\", "src/Shop.Web/ClientApp")]
    [InlineData("src/Shop.Web", @"..\client\", "src/client")]
    [InlineData("Shop.Web", @"..\client\", "client")]
    [InlineData("src/Shop.Web", null, "src/Shop.Web/ClientApp")]
    [InlineData("", "ClientApp/", "ClientApp")]
    public void SpaDirectory_FollowsSpaRoot_ElseTheTemplatesClientApp(string projectDir, string? spaRoot, string expected)
    {
        Assert.Equal(expected, DotnetServerDockerfile.SpaDirectory(projectDir, DotnetSpaClientMapperTests.SpaProxyCsproj(spaRoot)));
    }

    [Fact]
    public void SpaDirectory_ExecNpmWithNoSpaRoot_IsClientApp()
    {
        var exec = (string)SpaCsprojs().Single(row => (string)row[0] == "exec-npm")[1];
        Assert.Equal("api/ClientApp", DotnetServerDockerfile.SpaDirectory("api", exec));
    }

    [Fact]
    public void SpaDirectory_NoSpa_IsNull()
    {
        Assert.Null(DotnetServerDockerfile.SpaDirectory("src/My.Api", PlainWebCsproj));
        Assert.Null(DotnetServerDockerfile.SpaDirectory("src/My.Api", null));
        // A SpaRoot that leaves the repository names no repository path.
        Assert.Null(DotnetServerDockerfile.SpaDirectory("api", DotnetSpaClientMapperTests.SpaProxyCsproj(@"..\..\client\")));
    }

    // D-J (plan item 4.31): two replicas starting together must not migrate one database at once. EF
    // Core 8 takes no migration lock of its own, so the generated release step takes a PostgreSQL
    // session advisory lock around the bundle, and releases it when the bundle is done.

    /// <summary>The documented key: the first 8 bytes, big-endian, of SHA-256("deployai-migrate-lock:" + assembly).</summary>
    private static long ExpectedLockKey(string assemblyName) =>
        BinaryPrimitives.ReadInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes("deployai-migrate-lock:" + assemblyName)));

    private static string LockKeyText(string assemblyName) =>
        ExpectedLockKey(assemblyName).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string EntrypointScript(string dockerfile)
    {
        var entrypoint = dockerfile.Replace("\r\n", "\n").Split('\n')
            .Single(line => line.StartsWith("ENTRYPOINT ", StringComparison.Ordinal));
        return System.Text.Json.JsonSerializer.Deserialize<string[]>(entrypoint["ENTRYPOINT ".Length..])![2];
    }

    [Fact]
    public void Build_RunsTheMigrationBundleUnderAPostgresAdvisoryLock_AndReleasesItInFinally()
    {
        var dockerfile = BuildFor(PlainWebCsproj).Replace("\r\n", "\n");
        var bundle = DotnetServerDockerfile.MigrationBundleName;

        var takes = dockerfile.IndexOf("pg_advisory_lock(", StringComparison.Ordinal);
        var runs = dockerfile.IndexOf("Process.Start(", StringComparison.Ordinal);
        var @finally = dockerfile.IndexOf("finally", StringComparison.Ordinal);
        var releases = dockerfile.IndexOf("pg_advisory_unlock(", StringComparison.Ordinal);
        Assert.True(takes > 0, "the generated Dockerfile takes no pg_advisory_lock");
        Assert.True(runs > takes, "the bundle must run after the lock is taken");
        Assert.True(@finally > runs, "the lock must be released in a finally after the bundle runs");
        Assert.True(releases > @finally, "pg_advisory_unlock must be inside the finally");

        // The release step runs the bundle through the lock holder, with this app's fixed key, and a
        // failure still prints the marker before the app would start.
        var script = EntrypointScript(dockerfile);
        Assert.Contains(
            $"dotnet ./deployai-migrate-lock/deployai-migrate-lock.dll ./{bundle} {LockKeyText("My.Api")}",
            script);
        Assert.Contains($"|| {{ echo '{ReleaseLogMarkers.MigrationFailed}' >&2; exit 1; }}", script);
        Assert.EndsWith("exec dotnet My.Api.dll", script);
    }

    [Fact]
    public void Build_TakesTheLockOnlyWhenTheAppIsPublishedWithTheNpgsqlProvider()
    {
        var dockerfile = BuildFor(PlainWebCsproj).Replace("\r\n", "\n");
        var bundle = DotnetServerDockerfile.MigrationBundleName;

        // The lock holder is built only when the published app carries Npgsql's EF provider; an app on
        // SQL Server or SQLite has no lock holder and runs the bundle exactly as before.
        Assert.Contains(
            $"RUN if [ -x /app/{bundle} ] && [ -f /app/Npgsql.EntityFrameworkCore.PostgreSQL.dll ]; then",
            dockerfile);
        Assert.Contains($"else ./{bundle}; fi", EntrypointScript(dockerfile));
    }

    [Fact]
    public void ShellQuotedLines_RefusesALineThatWouldBreakTheSingleQuotedPrintf()
    {
        // The program is written into the image one single-quoted word per line; a quote, a backslash
        // or a blank line would end the RUN somewhere else than intended, so it fails here, not in a build.
        Assert.Throws<InvalidOperationException>(() => DotnetServerDockerfile.ShellQuotedLines("var c = 'x';"));
        Assert.Throws<InvalidOperationException>(() => DotnetServerDockerfile.ShellQuotedLines("a\n\nb"));
        Assert.Throws<InvalidOperationException>(() => DotnetServerDockerfile.ShellQuotedLines("var p = \"a\\b\";"));
        Assert.Equal("        'a' \\\n        'b' \\", DotnetServerDockerfile.ShellQuotedLines("a\nb"));
    }

    [Fact]
    public void Build_TheLockKeyIsFixedPerApp_SoRegeneratingChangesNothing()
    {
        var first = BuildFor(PlainWebCsproj);
        Assert.Equal(first, BuildFor(PlainWebCsproj));
        Assert.Contains(LockKeyText("My.Api"), first);

        var other = DotnetServerDockerfile.Build("src", "src/Shop.Api", PlainWebCsproj, "Shop.Api.csproj");
        Assert.Contains(LockKeyText("Shop.Api"), other);
        Assert.DoesNotContain(LockKeyText("My.Api"), other);
    }
}
