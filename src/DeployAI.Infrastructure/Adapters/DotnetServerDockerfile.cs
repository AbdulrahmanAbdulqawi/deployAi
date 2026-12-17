using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
        // DD-10's lock (owner decision D-J, plan item 4.31): two new containers must not migrate one
        // database at once. EF Core 9 and later take a migration lock inside the `migrations bundle`
        // executable; EF Core 8 takes none at all, and before 4.31 an EF 8 app's only protection was
        // that Coolify runs one container per application and plan item 2.2 serialises its deploys --
        // nothing stopped two replicas, or a deploy racing a restart, from both running the bundle.
        // The bundle is a closed executable with no hook to run SQL in, so the lock is held by a
        // separate small program (MigrationLockProgram) that takes it on its own session, runs the
        // bundle as a child process, and releases it in `finally`. It is built only when the published
        // app carries Npgsql's EF provider; any other provider migrates exactly as before.
        //
        // Changing this text gives every existing .NET app exactly one regenerated-Dockerfile commit
        // on its next deploy; ServerDockerfileProvisioner's message lists the changed ENTRYPOINT.
        var lockKey = MigrationLockKey(assemblyName).ToString(CultureInfo.InvariantCulture);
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

            # Two containers starting together must not migrate one database at once, and EF Core 8
            # takes no migration lock of its own. For an app published with Npgsql's EF provider this
            # builds a small program that holds a PostgreSQL advisory lock -- key {{lockKey}}, fixed for
            # this app -- on each PostgreSQL database named in the container's environment while the
            # bundle runs, and releases it when the bundle exits. Best effort: if it does not build,
            # migrations run exactly as they did without it.
            RUN if [ -x /app/{{MigrationBundleName}} ] && [ -f /app/Npgsql.EntityFrameworkCore.PostgreSQL.dll ]; then \
                  mkdir -p /{{MigrationLockName}} \
                  && printf '%s\n' '{{MigrationLockProject(major)}}' > /{{MigrationLockName}}/{{MigrationLockName}}.csproj \
                  && printf '%s\n' \
            {{ShellQuotedLines(MigrationLockProgram)}}
                  > /{{MigrationLockName}}/Program.cs \
                  && dotnet publish /{{MigrationLockName}}/{{MigrationLockName}}.csproj -c Release -o /app/{{MigrationLockName}} \
                  || echo "DeployAI: the migration lock did not build; migrations will run without it."; \
                fi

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
            ENTRYPOINT ["/bin/sh", "-c", "if [ -x ./{{MigrationBundleName}} ]; then if [ -f ./{{MigrationLockName}}/{{MigrationLockName}}.dll ]; then dotnet ./{{MigrationLockName}}/{{MigrationLockName}}.dll ./{{MigrationBundleName}} {{lockKey}}; else ./{{MigrationBundleName}}; fi || { echo '{{ReleaseLogMarkers.MigrationFailed}}' >&2; exit 1; }; fi; exec dotnet {{assemblyName}}.dll"]
            """;
    }

    /// <summary>
    /// The program that holds the migration lock, and the folder it is published to inside the image.
    /// Named for its origin, like <see cref="MigrationBundleName"/>.
    /// </summary>
    public const string MigrationLockName = "deployai-migrate-lock";

    /// <summary>
    /// The PostgreSQL advisory-lock key an app's migrations run under (D-J): the first 8 bytes,
    /// big-endian, of SHA-256 over <c>deployai-migrate-lock:</c> followed by the entry assembly name.
    /// Fixed per app, so regenerating the Dockerfile writes the same number and makes no commit, and
    /// different apps sharing one database do not wait on each other's key.
    /// </summary>
    public static long MigrationLockKey(string assemblyName) =>
        BinaryPrimitives.ReadInt64BigEndian(
            SHA256.HashData(Encoding.UTF8.GetBytes("deployai-migrate-lock:" + assemblyName)));

    // Targets the app's own runtime so it runs in the same aspnet image. Npgsql 8 ships a net8.0 build
    // that every later runtime loads; it is published into its own folder so its Npgsql.dll can never
    // replace the app's.
    private static string MigrationLockProject(int major) =>
        "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType>"
        + $"<TargetFramework>net{major}.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>disable</Nullable>"
        + "</PropertyGroup><ItemGroup><PackageReference Include=\"Npgsql\" Version=\"8.0.*\" /></ItemGroup></Project>";

    /// <summary>
    /// The lock holder's source, written into the image with <c>printf</c>, one single-quoted shell
    /// word per line. It must therefore hold no single quote, no backslash and no blank line --
    /// <see cref="ShellQuotedLines"/> refuses one rather than writing a Dockerfile whose RUN breaks.
    /// <para>
    /// Which database: the bundle reads its connection string through the app's own configuration,
    /// which no outside program can replay, so this locks every PostgreSQL database the environment
    /// names -- each <c>ConnectionStrings__*</c> that parses as an Npgsql connection string, and each
    /// <c>postgres://</c> URL -- in one sorted order, so two containers can never hold one each and
    /// wait on the other. A lock on a database the app does not migrate costs nothing. Finding none
    /// is said in the container log, then the bundle runs as it did before: an absence that says
    /// which absence, never a silent unlocked run.
    /// </para>
    /// </summary>
    internal const string MigrationLockProgram = """
        using System.Diagnostics;
        using Npgsql;
        // Generated by DeployAt (D-J). Holds a PostgreSQL advisory lock while the EF Core migrations
        // bundle runs, so two containers starting together cannot migrate one database at once.
        var bundle = args[0];
        var key = long.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture);
        var held = new List<NpgsqlConnection>();
        try
        {
            foreach (var target in Targets())
            {
                var named = new NpgsqlConnectionStringBuilder(target);
                var place = named.Host + ":" + named.Port + "/" + named.Database;
                var connection = new NpgsqlConnection(target);
                try
                {
                    connection.Open();
                    using (var command = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", connection))
                    {
                        command.CommandTimeout = 0;
                        command.Parameters.AddWithValue("key", key);
                        command.ExecuteNonQuery();
                    }
                    held.Add(connection);
                    Console.WriteLine("DeployAt: holding migration lock " + key + " on " + place + ".");
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine("DeployAt: could not take the migration lock on " + place + ": " + error.Message);
                    connection.Dispose();
                }
            }
            if (held.Count == 0)
            {
                Console.Error.WriteLine("DeployAt: no PostgreSQL database in the environment could be locked, so migrations run without the lock.");
            }
            using var migration = Process.Start(new ProcessStartInfo(bundle) { UseShellExecute = false });
            migration.WaitForExit();
            return migration.ExitCode;
        }
        finally
        {
            foreach (var connection in held)
            {
                try
                {
                    using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", connection);
                    command.Parameters.AddWithValue("key", key);
                    command.ExecuteNonQuery();
                }
                catch (Exception)
                {
                    // Closing the session below releases the lock anyway.
                }
                connection.Dispose();
            }
        }
        static IEnumerable<string> Targets()
        {
            var found = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
            {
                var name = variable.Key.ToString();
                var value = variable.Value?.ToString() ?? "";
                try
                {
                    NpgsqlConnectionStringBuilder builder;
                    if (value.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
                    {
                        builder = FromUrl(new Uri(value));
                    }
                    else if (name.StartsWith("ConnectionStrings__", StringComparison.OrdinalIgnoreCase))
                    {
                        builder = new NpgsqlConnectionStringBuilder(value);
                    }
                    else
                    {
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(builder.Host))
                    {
                        continue;
                    }
                    builder.Pooling = false;
                    builder.Timeout = 15;
                    found.TryAdd(builder.Host + ":" + builder.Port + "/" + builder.Database, builder.ConnectionString);
                }
                catch (Exception)
                {
                    // Not a PostgreSQL connection string: a Redis or SQL Server setting, say. Not ours to lock.
                }
            }
            return found.Values;
        }
        static NpgsqlConnectionStringBuilder FromUrl(Uri url)
        {
            var credentials = url.UserInfo.Split(":".ToCharArray(), 2);
            var builder = new NpgsqlConnectionStringBuilder
            {
                Host = url.Host,
                Port = url.Port > 0 ? url.Port : 5432,
                Database = Uri.UnescapeDataString(url.AbsolutePath.TrimStart("/".ToCharArray())),
                Username = Uri.UnescapeDataString(credentials[0]),
            };
            if (credentials.Length > 1)
            {
                builder.Password = Uri.UnescapeDataString(credentials[1]);
            }
            return builder;
        }
        """;

    /// <summary>
    /// <paramref name="source"/> as the continued arguments of a <c>printf '%s\n'</c> inside a RUN:
    /// each line one single-quoted word ending in a line continuation.
    /// </summary>
    internal static string ShellQuotedLines(string source)
    {
        var lines = source.Replace("\r\n", "\n").Split('\n');
        foreach (var line in lines)
        {
            if (line.Length == 0 || line.Contains('\'') || line.Contains('\\'))
            {
                throw new InvalidOperationException(
                    $"The migration lock program cannot be written by printf: '{line}' is blank or holds a quote or backslash.");
            }
        }

        return string.Join("\n", lines.Select(line => $"        '{line}' \\"));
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
