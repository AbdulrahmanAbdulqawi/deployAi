using System.Text.RegularExpressions;
using DeployAI.Core.Deployments.Generation;

namespace DeployAI.Infrastructure.Detection.Dotnet;

/// <summary>
/// Brings a Dockerfile DeployAt generated onto the .NET the repository now pins, changing nothing but the
/// image versions.
/// </summary>
/// <remarks>
/// Applyat's live run (2026-12-10): its root Dockerfile, marked as DeployAt's, was generated on .NET 8 before
/// <see cref="DotnetImageVersions"/> read <c>Directory.Build.props</c> and <c>global.json</c>. A compose
/// app's Dockerfiles belong to setup (plan item 4.20), and setup wrote only files that were missing, so the
/// fix reached new apps and never this one: every Publish failed with <c>dotnet publish</c> exit code 145.
/// Regenerating the whole file would have dropped what an older generator put in it and the current one
/// writes elsewhere (the migration bundle, the Postgres client library), so only the versions move.
/// </remarks>
public static class DotnetImageRefresh
{
    private static readonly Regex SdkImage = new(
        @"(mcr\.microsoft\.com/dotnet/sdk:)(\d+)(\.\d+)", RegexOptions.CultureInvariant);

    private static readonly Regex RuntimeImage = new(
        @"(mcr\.microsoft\.com/dotnet/(?:aspnet|runtime|runtime-deps):)(\d+)(\.\d+)", RegexOptions.CultureInvariant);

    private static readonly Regex EfTool = new(
        @"(dotnet-ef\s+--version\s+)(\d+)(\.\*)", RegexOptions.CultureInvariant);

    /// <summary>
    /// The Dockerfile with its .NET images on <paramref name="versions"/>, or null when nothing should change:
    /// no file, a file DeployAt did not write, no declared version to move to, or images already on it.
    /// </summary>
    public static string? Refresh(string? dockerfile, DotnetImageVersion versions)
    {
        if (dockerfile is null || !versions.Known)
        {
            return null;
        }

        if (GeneratedDockerfile.Classify(dockerfile) is not (DockerfileOwnership.DeployAt or DockerfileOwnership.DeployAtLegacy))
        {
            return null;
        }

        var refreshed = SdkImage.Replace(dockerfile, m => Major(m, versions.SdkMajor));
        refreshed = RuntimeImage.Replace(refreshed, m => Major(m, versions.RuntimeMajor));
        refreshed = EfTool.Replace(refreshed, m => Major(m, versions.RuntimeMajor));

        return string.Equals(refreshed, dockerfile, StringComparison.Ordinal) ? null : refreshed;
    }

    private static string Major(Match match, int major) =>
        match.Groups[1].Value + major + match.Groups[3].Value;
}
