using DeployAI.Core.Deployments.Adapters;
using DeployAI.Core.Deployments.Graph;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Infrastructure.Adapters;

/// <summary>
/// ASP.NET Core as a plugin. Reads the csproj it is handed for the app it builds
/// and generates the multi-stage Dockerfile that previously lived in Dockerfile.api.tpl.
/// </summary>
public sealed class DotnetAdapter : IFrameworkAdapter
{
    public string Id => "dotnet";

    public string? HealthPath => "/api/health";

    public EnvKeyConvention EnvConvention => EnvKeyConvention.DotnetSectionKey;

    /// <summary>The ASP.NET Core in-container default, and what nginx proxies to.</summary>
    public const int ContainerPort = 8080;

    public AdapterDetection? Detect(RepositorySignals signals)
    {
        if (string.IsNullOrWhiteSpace(signals.CsprojContent))
        {
            return null;
        }

        // A csproj is as unambiguous as it gets. A repo-provided Dockerfile alongside it does
        // not lower confidence — the node just uses that Dockerfile instead of generating one.
        return new AdapterDetection(0.95, ServiceCapability.HttpService);
    }

    public ServiceNode CreateServiceNode(string serviceId, RepositorySignals signals)
    {
        var assemblyName = ResolveAssemblyName(signals);
        // Resolved from Directory.Build.props and global.json when the caller had the snapshot (Applyat,
        // 2026-12-10: net10.0 in the props file, a .NET 8 image from the csproj alone).
        var runtimeMajor = signals.DotnetRuntimeMajor ?? ResolveTargetFrameworkMajor(signals.CsprojContent) ?? 8;
        var sdkMajor = Math.Max(signals.DotnetSdkMajor ?? runtimeMajor, runtimeMajor);

        DockerfileSpec dockerfile;
        if (signals.HasDockerfile)
        {
            // The repo brought its own; respect it rather than generating a competing one.
            dockerfile = new DockerfileSpec(
                Content: null,
                ExistingPath: "Dockerfile",
                ExposedPort: ContainerPort);
        }
        else if (!string.IsNullOrWhiteSpace(signals.ProjectFilePath))
        {
            dockerfile = new DockerfileSpec(
                RootContextDockerfile(signals.Directory, signals.ProjectFilePath!, assemblyName, sdkMajor, runtimeMajor),
                ExistingPath: null,
                ExposedPort: ContainerPort);
        }
        else
        {
            var content = $"""
                # Built with ./{signals.Directory} as the context; COPY paths are relative to it.
                FROM mcr.microsoft.com/dotnet/sdk:{sdkMajor}.0 AS build
                WORKDIR /src
                COPY *.csproj .
                RUN dotnet restore
                COPY . .
                RUN dotnet publish -c Release -o /app

                FROM mcr.microsoft.com/dotnet/aspnet:{runtimeMajor}.0
                WORKDIR /app
                COPY --from=build /app .
                ENV ASPNETCORE_URLS=http://+:{ContainerPort}
                EXPOSE {ContainerPort}
                ENTRYPOINT ["dotnet", "{assemblyName}.dll"]
                """;

            dockerfile = new DockerfileSpec(content, ExistingPath: null, ExposedPort: ContainerPort);
        }

        return new ServiceNode(
            serviceId,
            ServiceCapability.HttpService,
            ServiceSource.FromBuild(signals.Directory, dockerfile),
            Framework: Id,
            Ports: [ContainerPort],
            HealthPath: HealthPath);
    }

    /// <summary>
    /// The image for a project that cannot build from its own folder.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An API that references sibling projects — TicketHub.Server needs TicketHub.Business, .Data
    /// and .Domain — has to build from the directory that contains them all, and that directory
    /// holds no project file. Restore and publish therefore name the project explicitly: a bare
    /// <c>dotnet restore</c> at a solution root restores every project in it, tests and worker and
    /// AppHost included, and publish would have nothing to pick.
    /// </para>
    /// <para>
    /// The whole context is copied before restore, which the single-project image deliberately
    /// does not do — it copies its csproj first so the restore layer survives a source edit. That
    /// trick cannot work here: which files the restore needs is exactly what the project graph
    /// decides, and copying a guess produces a build that fails on a missing reference. A
    /// <c>.dockerignore</c> is what keeps this context small, and it belongs to the repository.
    /// </para>
    /// </remarks>
    private static string RootContextDockerfile(
        string directory,
        string projectFilePath,
        string assemblyName,
        int sdkMajor,
        int runtimeMajor)
    {
        var project = projectFilePath.Replace('\\', '/').TrimStart('/');
        var context = string.IsNullOrEmpty(directory) ? string.Empty : directory;

        return $"""
            # Built with ./{context} as the context — the project references siblings inside it, so
            # the build cannot run from the project's own folder. COPY paths are relative to it.
            FROM mcr.microsoft.com/dotnet/sdk:{sdkMajor}.0 AS build
            WORKDIR /src
            COPY . .
            RUN dotnet restore "{project}"
            RUN dotnet publish "{project}" -c Release -o /app --no-restore

            FROM mcr.microsoft.com/dotnet/aspnet:{runtimeMajor}.0
            WORKDIR /app
            COPY --from=build /app .
            ENV ASPNETCORE_URLS=http://+:{ContainerPort}
            EXPOSE {ContainerPort}
            ENTRYPOINT ["dotnet", "{assemblyName}.dll"]
            """;
    }

    /// <summary>
    /// Convention: assembly name matches the csproj file name. The csproj file name beats the
    /// directory name because monorepos often nest ("server/YemeniBreeze.Api/YemeniBreeze.Api.csproj").
    /// </summary>
    private static string ResolveAssemblyName(RepositorySignals signals)
    {
        if (!string.IsNullOrWhiteSpace(signals.CsprojFileName))
        {
            var name = Path.GetFileNameWithoutExtension(signals.CsprojFileName);
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }

        var segment = signals.Directory
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault(s => !s.Equals("src", StringComparison.OrdinalIgnoreCase));

        return string.IsNullOrWhiteSpace(segment) ? "Api" : segment;
    }

    /// <summary>Reads net8.0/net10.0 from the csproj so image tags match the code's runtime.</summary>
    internal static int? ResolveTargetFrameworkMajor(string? csprojContent)
    {
        if (string.IsNullOrWhiteSpace(csprojContent))
        {
            return null;
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            csprojContent,
            @"<TargetFramework>\s*net(\d+)\.\d+\s*</TargetFramework>",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        return match.Success && int.TryParse(match.Groups[1].Value, out var major) ? major : null;
    }
}
