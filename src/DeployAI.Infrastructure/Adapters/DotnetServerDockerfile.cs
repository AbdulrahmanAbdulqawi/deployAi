using System.Text.RegularExpressions;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection.Dotnet;

namespace DeployAI.Infrastructure.Adapters;

/// <summary>
/// Generates a Dockerfile for an ASP.NET Core server that Coolify's Nixpacks can't build:
/// a modular monolith whose entry project references sibling projects, and/or a .NET version
/// newer than the SDK Nixpacks ships. The build context is the build root (the parent that
/// holds every referenced project), <c>COPY . .</c> brings them all in, and publish targets the
/// entry csproj by its path relative to that root — the shape a modular solution needs and the
/// one <c>COPY *.csproj . &amp;&amp; dotnet publish</c> (a single-project assumption) gets wrong.
/// </summary>
public static class DotnetServerDockerfile
{
    /// <summary>The ASP.NET Core in-container default, and the port Coolify's proxy routes to.</summary>
    public const int ContainerPort = 8080;

    /// <summary>
    /// The migration executable copied into the runtime image. Named for its origin so it is
    /// obvious in a container listing that DeployAI put it there.
    /// </summary>
    public const string MigrationBundleName = "deployai-migrate";

    /// <summary>
    /// The Node major put into the build stage when the csproj builds a SPA during publish and the
    /// SPA declares none DeployAt can use. Since plan item 2.21 the provisioner reads the SPA's own
    /// <c>package.json</c> engines field, else its <c>.nvmrc</c> or <c>.node-version</c>, and passes
    /// that major to <see cref="Build"/>.
    /// </summary>
    public const int SpaBuildNodeMajor = 22;

    /// <summary>
    /// The lowest Node major whose <c>node:{major}-bookworm-slim</c> image is known to exist. A
    /// declared major outside <see cref="MinSpaNodeMajor"/>..<see cref="MaxSpaNodeMajor"/> would name
    /// an image the build cannot pull, so it gets <see cref="SpaBuildNodeMajor"/> instead of a deploy
    /// that fails at <c>COPY --from</c>.
    /// </summary>
    public const int MinSpaNodeMajor = 18;

    /// <summary>The highest Node major with a known bookworm-slim image; see <see cref="MinSpaNodeMajor"/>.</summary>
    public const int MaxSpaNodeMajor = 25;

    /// <summary>
    /// <paramref name="buildRootDirectory"/> is the Docker build context (Coolify base directory).
    /// <paramref name="serviceDirectory"/> is where the entry csproj lives; when it is nested under
    /// the build root (a modular monolith), the publish path is made relative to the root.
    /// </summary>
    public static string Build(
        string buildRootDirectory,
        string serviceDirectory,
        string? csprojContent,
        string csprojFileName,
        int? spaNodeMajor = null,
        DotnetImageVersion? versions = null)
    {
        // The resolved versions read Directory.Build.props and global.json too (Applyat, 2026-12-10); the
        // csproj-only read stays for callers that have no snapshot.
        var major = versions?.RuntimeMajor ?? ResolveTargetFrameworkMajor(csprojContent) ?? 8;
        var sdkMajor = versions?.SdkMajor ?? major;
        var assemblyName = Path.GetFileNameWithoutExtension(csprojFileName);
        var relativeProjectDir = RelativePath(buildRootDirectory, serviceDirectory);
        var csprojPath = string.IsNullOrEmpty(relativeProjectDir)
            ? csprojFileName
            : $"{relativeProjectDir}/{csprojFileName}";
        var nodeStep = BuildsSpaDuringPublish(csprojContent)
            ? SpaBuildNodeStep(spaNodeMajor ?? SpaBuildNodeMajor)
            : string.Empty;

        // The marker is the first line so the provisioner can tell this file from one the user wrote
        // and never rewrite theirs. The lines after it must not repeat the pre-marker header
        // (GeneratedDockerfile's legacy fingerprint), or deleting the marker would not hand the file
        // over: the old header would still claim it.
        //
        // The ENTRYPOINT is the release step of doc 14 DD-10: migrations, then the app, and a failed
        // migration prints ReleaseLogMarkers.MigrationFailed and exits non-zero, so the analyzer can
        // say "its migrations failed" rather than "it never became healthy". The marker is spliced
        // into a single-quoted shell string inside a JSON array, which is why it holds no quotes.
        //
        // DD-10's lock: two new containers must not migrate one database at once. EF Core 9 and later
        // take a database-level migration lock inside the `migrations bundle` executable. EF Core 8
        // takes none at all -- for an EF 8 app the only guarantee is that one new container per app
        // starts at a time: Coolify runs a single container per application, and plan item 2.2
        // serialises an app's deployments. Two deploys racing before 2.2 can migrate concurrently.
        //
        // Changing this text gives every existing .NET app exactly one regenerated-Dockerfile commit
        // on its next deploy; ServerDockerfileProvisioner's message lists the changed ENTRYPOINT.
        return $$"""
            {{GeneratedDockerfile.Marker}}
            # The build context is this directory so the sibling projects the API references are
            # all present; publish targets the API project by its relative path.
            FROM mcr.microsoft.com/dotnet/sdk:{{sdkMajor}}.0 AS build
            WORKDIR /src
            COPY . .
            {{nodeStep}}RUN dotnet publish {{csprojPath}} -c Release -o /app

            # A provisioned database starts empty, and nothing else in the pipeline creates its
            # schema -- an app deployed against one runs and fails every query on a missing table.
            # `migrations bundle` produces a standalone executable that applies them using the app's
            # own configuration, so the runtime image needs no SDK. Best effort: a project with no
            # DbContext or no migrations is not an error, it just has nothing to bundle.
            RUN dotnet tool install --global dotnet-ef --version {{major}}.* \
             && export PATH="$PATH:/root/.dotnet/tools" \
             && dotnet ef migrations bundle --startup-project {{csprojPath}} --configuration Release --force --output /app/{{MigrationBundleName}} \
             || echo "DeployAI: no EF migrations to bundle; the app will start without applying any."

            FROM mcr.microsoft.com/dotnet/aspnet:{{major}}.0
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
            ENV ASPNETCORE_URLS=http://+:{{ContainerPort}}
            EXPOSE {{ContainerPort}}
            # Migrations run before the app, and a failure stops the container rather than letting it
            # serve against a half-built schema -- a running app with a broken database looks healthy
            # from every angle except the responses. The failure prints a line DeployAt reads back, so
            # the deploy says "its migrations failed" instead of "it never became healthy".
            ENTRYPOINT ["/bin/sh", "-c", "if [ -x ./{{MigrationBundleName}} ]; then ./{{MigrationBundleName}} || { echo '{{ReleaseLogMarkers.MigrationFailed}}' >&2; exit 1; }; fi; exec dotnet {{assemblyName}}.dll"]
            """;
    }

    /// <summary>
    /// True when <c>dotnet publish</c> will run npm: the csproj sets <c>SpaRoot</c> (the SPA
    /// template's PublishRunWebpack target), references the SPA proxy, or has an <c>Exec</c> that
    /// runs npm.
    /// </summary>
    /// <summary>
    /// The repository path of the SPA a csproj builds during publish, by the rule
    /// <c>DotnetSpaClientMapper</c> uses: its <c>SpaRoot</c> (<c>ClientApp\</c>, <c>..\client\</c>)
    /// relative to <paramref name="projectDir"/>; else the template's <c>ClientApp</c> when the csproj
    /// references the SPA proxy or runs npm in an <c>Exec</c>; else null. Also null when the
    /// <c>SpaRoot</c> cannot be named as one repository path (it leaves the repository, or uses a
    /// property whose value is not in the file): a guess there would read some other folder's Node.
    /// </summary>
    public static string? SpaDirectory(string projectDir, string? csprojContent)
    {
        if (string.IsNullOrWhiteSpace(csprojContent))
        {
            return null;
        }

        var spaRoot = Regex.Match(csprojContent, @"<SpaRoot>\s*([^<]*?)\s*</SpaRoot>", RegexOptions.IgnoreCase);
        if (spaRoot.Success && spaRoot.Groups[1].Value.Length > 0)
        {
            return MsBuildPath.Resolve(projectDir, spaRoot.Groups[1].Value);
        }

        return BuildsSpaDuringPublish(csprojContent) ? RepositoryPath.Combine(projectDir, "ClientApp") : null;
    }

    public static bool BuildsSpaDuringPublish(string? csprojContent)
    {
        if (string.IsNullOrWhiteSpace(csprojContent))
        {
            return false;
        }

        return Regex.IsMatch(csprojContent, @"<SpaRoot>\s*[^<\s]", RegexOptions.IgnoreCase)
            || csprojContent.Contains("Microsoft.AspNetCore.SpaProxy", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(
                csprojContent,
                @"<Exec\b[^>]*\bCommand\s*=\s*(""[^""]*\bnpm\b[^""]*""|'[^']*\bnpm\b[^']*')",
                RegexOptions.IgnoreCase);
    }

    // Fixture 10: dotnet publish runs the ClientApp build through npm, and the SDK image has no Node,
    // so the image failed at publish. Node is copied from the official image rather than installed
    // through apt so the version is the one named here, not whatever the SDK's distribution ships.
    // Only a csproj that builds a SPA gets these lines: any other app's file must stay byte-identical,
    // or every existing .NET app would get a regenerated-Dockerfile commit for nothing.
    private static string SpaBuildNodeStep(int nodeMajor)
    {
        var image = $"node:{nodeMajor}-bookworm-slim";
        return
            "# fixture 10: dotnet publish runs the ClientApp build through npm, and the SDK image has no Node.\n" +
            $"COPY --from={image} /usr/local/bin/node /usr/local/bin/node\n" +
            $"COPY --from={image} /usr/local/lib/node_modules /usr/local/lib/node_modules\n" +
            "RUN ln -s ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm && ln -s ../lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx && node --version && npm --version\n";
    }

    /// <summary>Reads net8.0 / net10.0 from the csproj so the image tags match the code's runtime.</summary>
    public static int? ResolveTargetFrameworkMajor(string? csprojContent)
    {
        if (string.IsNullOrWhiteSpace(csprojContent))
        {
            return null;
        }

        var match = Regex.Match(
            csprojContent,
            @"<TargetFramework>\s*net(\d+)\.\d+\s*</TargetFramework>",
            RegexOptions.IgnoreCase);

        return match.Success && int.TryParse(match.Groups[1].Value, out var major) ? major : null;
    }

    private static string RelativePath(string root, string full)
    {
        var normalizedRoot = Normalize(root);
        var normalizedFull = Normalize(full);
        if (string.IsNullOrEmpty(normalizedRoot))
        {
            return normalizedFull;
        }

        if (normalizedFull.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return normalizedFull.StartsWith(normalizedRoot + "/", StringComparison.OrdinalIgnoreCase)
            ? normalizedFull[(normalizedRoot.Length + 1)..]
            : normalizedFull;
    }

    private static string Normalize(string? path) =>
        path?.Trim().Replace('\\', '/').Trim('/') ?? string.Empty;
}
