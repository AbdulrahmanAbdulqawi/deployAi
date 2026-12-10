using DeployAI.Core.Deployments.Generation;
using DeployAI.Infrastructure.Detection.Dotnet;

namespace DeployAI.Tests.Services;

/// <summary>
/// A Dockerfile DeployAt generated keeps the .NET it was generated for until something rewrites it, and
/// for a compose app nothing did. Applyat's live run (2026-12-10): the root Dockerfile, marked as
/// DeployAt's, said <c>sdk:8.0</c> while <c>global.json</c> pinned 10.0.102, and every Publish failed
/// with <c>dotnet publish</c> exit code 145.
/// </summary>
public class DotnetImageRefreshTests
{
    private static readonly DotnetImageVersion Net10 = new(10, 10, Known: true, "The image uses .NET 10, from Directory.Build.props.");

    private const string Body = """
        FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
        WORKDIR /src
        COPY . .
        RUN dotnet publish src/Applyat.Api/Applyat.Api.csproj -c Release -o /app
        RUN dotnet tool install --global dotnet-ef --version 8.* \
          && dotnet ef migrations bundle --force --output /app/deployai-migrate
        FROM mcr.microsoft.com/dotnet/aspnet:8.0
        RUN apt-get update && apt-get install -y --no-install-recommends libgssapi-krb5-2 curl
        WORKDIR /app
        COPY --from=build /app .
        ENTRYPOINT ["dotnet", "Applyat.Api.dll"]
        """;

    private static readonly string Marked = GeneratedDockerfile.Marker + "\n" + Body.Replace("\r\n", "\n");

    [Fact]
    public void A_marked_Dockerfile_on_an_older_dotnet_gets_the_pinned_images_and_keeps_everything_else()
    {
        var refreshed = DotnetImageRefresh.Refresh(Marked, Net10);

        Assert.NotNull(refreshed);
        Assert.Contains("FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build", refreshed);
        Assert.Contains("FROM mcr.microsoft.com/dotnet/aspnet:10.0", refreshed);
        Assert.Contains("dotnet-ef --version 10.*", refreshed);
        Assert.DoesNotContain(":8.0", refreshed);
        // Only the versions move: the migration bundle and the Postgres library stay as they were.
        Assert.Equal(
            Marked.Replace("sdk:8.0", "sdk:10.0").Replace("aspnet:8.0", "aspnet:10.0").Replace("--version 8.*", "--version 10.*"),
            refreshed);
    }

    [Fact]
    public void A_Dockerfile_already_on_the_pinned_dotnet_is_left_alone()
    {
        var current = DotnetImageRefresh.Refresh(Marked, Net10)!;

        Assert.Null(DotnetImageRefresh.Refresh(current, Net10));
    }

    [Fact]
    public void A_Dockerfile_without_the_marker_is_the_users_and_never_changed()
    {
        Assert.Null(DotnetImageRefresh.Refresh(Body, Net10));
    }

    [Fact]
    public void Nothing_is_changed_when_no_version_was_declared()
    {
        var unknown = new DotnetImageVersion(8, 8, Known: false, "DeployAt could not tell which .NET this app targets.");

        Assert.Null(DotnetImageRefresh.Refresh(Marked.Replace("8.0", "9.0"), unknown));
    }
}
