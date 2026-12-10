using DeployAI.Core.Deployments;

namespace DeployAI.Api.Services;

/// <summary>The one generator allowed to write a file DeployAt puts into a user's repository.</summary>
internal enum GeneratedFileOwner
{
    /// <summary>The setup flow: the files readiness asks for, written by templates or Claude in one PR.</summary>
    DeploymentSetup,

    /// <summary>The website Dockerfile regenerated on every Coolify deploy of a site that inlines its env at build time.</summary>
    WebsiteDockerfile,

    /// <summary>The server Dockerfile regenerated on every Coolify deploy.</summary>
    ServerDockerfile
}

/// <summary>Which generator owns which path, for one app shape (plan item 4.20).</summary>
internal static class GeneratedFileOwnership
{
    /// <summary>Whether a deploy-time writer may run for a target with this role and shape.</summary>
    /// <remarks>
    /// A compose app's Dockerfiles belong to setup: the compose file names them, and a deploy-time
    /// generator rewriting one turns a compose service into a standalone image. Every deploy-time writer
    /// asks here rather than keeping its own compose check, which is how the two drifted apart before.
    /// </remarks>
    internal static bool DeployTimeWriterRuns(GeneratedFileOwner writer, string? role, bool isCompose) =>
        !isCompose && writer switch
        {
            GeneratedFileOwner.WebsiteDockerfile => DeploymentPartRoles.Is(role, DeploymentPartRoles.Website),
            GeneratedFileOwner.ServerDockerfile => DeploymentPartRoles.Is(role, DeploymentPartRoles.Server),
            _ => false
        };

    /// <summary>Every path a generator can write for this plan, with the generator that writes it.</summary>
    internal static IReadOnlyList<(string Path, GeneratedFileOwner Owner)> Claims(IReadOnlyList<DeploymentPlanPart> parts)
    {
        var claims = new List<(string, GeneratedFileOwner)>();
        foreach (var (website, server) in SplitOriginDetection.ResolveProviderPairs(parts))
        {
            claims.AddRange(SplitOriginDetection.BuildReadinessFilePaths(website, server)
                .Select(path => (Normalize(path), GeneratedFileOwner.DeploymentSetup)));
        }

        foreach (var part in parts.Where(p => string.Equals(p.ProviderName, "coolify", StringComparison.OrdinalIgnoreCase)))
        {
            var isCompose = !string.IsNullOrWhiteSpace(part.ComposeFileLocation);
            if (DeployTimeWriterRuns(GeneratedFileOwner.WebsiteDockerfile, part.Role, isCompose))
            {
                claims.Add((Normalize($"{part.RootDirectory}/Dockerfile"), GeneratedFileOwner.WebsiteDockerfile));
            }

            if (DeployTimeWriterRuns(GeneratedFileOwner.ServerDockerfile, part.Role, isCompose))
            {
                claims.Add((Normalize($"{part.ServiceDirectory ?? part.RootDirectory}/Dockerfile"), GeneratedFileOwner.ServerDockerfile));
            }
        }

        return claims;
    }

    private static string Normalize(string path) => path.Replace('\\', '/').Trim('/').ToLowerInvariant();
}
