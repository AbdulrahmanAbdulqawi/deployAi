using System.Text.Json;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Providers;
using DeployAI.Data.Entities;

namespace DeployAI.Api.Services;

/// <summary>
/// Rewrites a project saved in the wrong shape to the shape its Coolify application actually has, on every
/// deploy, before readiness reads it (plan item 4.19). Idempotent: a project already in its shape is not
/// touched, so a second run returns no lines.
/// </summary>
/// <remarks>
/// <para>
/// Plan item 4.18 made the stored compose marker the only thing that says "one compose app". That fixed
/// projects made after it and left the ones saved before it wrong, which is the case a fix has to reach.
/// </para>
/// <para>
/// Applyat (2026-12-10) is the shape this repairs: one Coolify compose application saved as two plain
/// targets, a website and a server, both pointing at it. Each deploy ran both against the one application,
/// the website's deploy-time Dockerfile overwrote the compose one, and readiness then refused DeployAt's
/// own file, so the project could not deploy again.
/// </para>
/// </remarks>
internal static class ProjectShapeRepair
{
    private const string ComposeWebServiceName = "web";

    /// <summary>Repairs the live targets in place and returns one plain line per change, for the deploy log.</summary>
    internal static IReadOnlyList<string> Repair(IEnumerable<DeployTarget> targets, DateTimeOffset now)
    {
        var lines = new List<string>();
        var live = targets
            .Where(t => t.RemovedAt is null
                        && string.Equals(t.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(t.ProviderProjectId))
            .Select(t => (Target: t, Config: DeployTargetConfig.Parse(t.ConfigJson)))
            .Where(t => t.Config.IsDeployableTarget)
            .ToList();

        // A live server target of its own means the API is deployed apart from this target: either the
        // user chose two apps in Settings (plan item 4.17), leaving the site on the compose application
        // whose stored build pack still says dockercompose, or the second loop below is about to fold the
        // pair. Marking the site compose here would undo the first and deploy the API twice.
        var hasOwnServer = live.Any(t => IsRole(t.Config, DeploymentPartRoles.Server) && !t.Config.IsComposeTarget);

        foreach (var (target, config) in live)
        {
            if (!hasOwnServer && !config.IsComposeTarget && StoredBuildPack(config) == CoolifyBuildPackValues.DockerCompose)
            {
                config.ComposeFileLocation = ComposeGenerator.ComposeFileName;
                config.DomainServiceName ??= ComposeWebServiceName;
                target.ConfigJson = config.ToJson();
                lines.Add(
                    "This app is deployed on Coolify as one compose app, but that was not recorded. " +
                    $"DeployAt now records it as one app built from {ComposeGenerator.ComposeFileName}.");
            }
        }

        foreach (var group in live.GroupBy(t => t.Target.ProviderProjectId, StringComparer.Ordinal))
        {
            var members = group.ToList();
            if (members.Count != 2)
            {
                continue;
            }

            var website = members.FirstOrDefault(m => IsRole(m.Config, DeploymentPartRoles.Website));
            var server = members.FirstOrDefault(m => IsRole(m.Config, DeploymentPartRoles.Server));
            if (website.Target is null || server.Target is null || server.Config.IsComposeTarget)
            {
                continue;
            }

            FoldIntoCompose(website.Target, website.Config, server.Target, server.Config, now);
            lines.Add(
                "Your site and API were saved as two apps, but on Coolify they are one app. Deploying both " +
                "overwrote each other's files, so DeployAt now keeps them as one app and deploys it once.");
        }

        return lines;
    }

    /// <summary>
    /// Makes the website target the one compose target for the site and the API, recording where the API
    /// lives so readiness and setup see both halves, and soft-removes the server target. Shared by this
    /// repair and by a user turning two apps back into one in Settings (plan item 4.17), so both write
    /// the shape the same way.
    /// </summary>
    internal static void FoldIntoCompose(
        DeployTarget website,
        DeployTargetConfig websiteConfig,
        DeployTarget server,
        DeployTargetConfig serverConfig,
        DateTimeOffset now)
    {
        websiteConfig.ComposeFileLocation ??= ComposeGenerator.ComposeFileName;
        websiteConfig.DomainServiceName ??= ComposeWebServiceName;
        websiteConfig.ComposeServerDirectory ??= serverConfig.ServiceDirectory ?? serverConfig.RootDirectory;
        websiteConfig.ComposeServerRootDirectory ??= serverConfig.RootDirectory;
        websiteConfig.ComposeServerFramework ??= serverConfig.Framework;
        website.ConfigJson = websiteConfig.ToJson();

        // Soft-removed, never deleted: its past runs and their logs stay in the project's history (D-G).
        server.RemovedAt = now;
    }

    internal static bool IsRole(DeployTargetConfig config, string role) =>
        string.Equals(config.Role, role, StringComparison.OrdinalIgnoreCase);

    private static string? StoredBuildPack(DeployTargetConfig config) =>
        config.AdditionalProperties is { } extra
        && extra.TryGetValue("coolifyBuildPack", out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim().ToLowerInvariant()
            : null;
}
